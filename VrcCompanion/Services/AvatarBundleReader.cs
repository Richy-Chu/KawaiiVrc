using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace VrcCompanion.Services;

/// <summary>
/// What a .vrca says about itself: the Unity build in its header, and the avatar id it
/// was built for. VRChat bakes the id into the bundle (the prefab is named after it), so
/// a file copied from one avatar still carries that avatar's id.
/// </summary>
public sealed record AvatarBundleIdentity(string? UnityVersion, string? AvatarId, string Note)
{
    /// <summary>Whether the id could be read at all.</summary>
    public bool KnowsAvatarId => !string.IsNullOrWhiteSpace(AvatarId);
}

/// <summary>
/// Everything one read of a bundle can say about it, whether it came from a saved .vrca or from
/// VRChat's own cache: the avatar or world id its prefab asset path names, the build it is, how
/// much data it holds, and whether it is VRChat's impostor stand-in rather than an avatar's upload.
/// </summary>
public sealed record AvatarBundleInspection(
    string Path,
    long FileBytes,
    long DecodedBytes,
    string? AvatarId,
    string? WorldId,
    string Platform,
    string UnityVersion,
    string BuildUnityVersion,
    string Note,
    DateTimeOffset WrittenUtc)
{
    public bool IsAvatar => !string.IsNullOrWhiteSpace(AvatarId);

    public bool IsWorld => !string.IsNullOrWhiteSpace(WorldId);

    /// <summary>A GCM envelope: the blocks are ciphertext and no offline reader can open them.</summary>
    public bool IsEncrypted => Note.StartsWith("encrypted", StringComparison.Ordinal);

    /// <summary>
    /// VRChat's impostor build of the avatar, which the client caches to draw distant players.
    /// It is named after the avatar and carries its SDK components, but it is not the avatar's
    /// uploaded bundle, so it cannot stand in for one.
    /// </summary>
    public bool IsImpostor { get; init; }

    /// <summary>The UnityFS container version from the header: 6, 7 or 8 today.</summary>
    public int BundleVersion { get; init; }

    /// <summary>
    /// The header's second string, which names the build that wrote the archive
    /// ("6000.0.67f1-DWR" for a cached bundle). The bundle's own metadata cannot be read, but
    /// this line is in the clear and still says what produced the file.
    /// </summary>
    public string Revision { get; init; } = string.Empty;

    /// <summary>The size the header claims for the whole archive.</summary>
    public long StatedBytes { get; init; }
}

/// <summary>
/// The one reader of UnityFS bundles in this app: a saved .vrca or .vrcw, and a file out of
/// VRChat's bundle cache. Both are the same container, so they are read by the same code:
///
///   * header and block table, in either layout - after the header, or at the end of the file
///     when the archive says so (flag 0x80, which every bundle VRChat's own cache holds uses);
///   * blocks decoded with LZ4, LZMA or nothing, up to <see cref="ScanLimitBytes"/>, which is
///     enough for a large avatar's metadata and asset list;
///   * the avatar id from the prefab path VRChat stores an avatar's own prefab at
///     ("assets/prefab-id-v1_avtr_&lt;id&gt;_&lt;version&gt;.prefab"), and the same for a world;
///   * the target platform from the SerializedFile header, which says PC or Quest;
///   * whether the bundle is VRChat's impostor build, which names VRC.Impostors.
///
/// A bundle whose blocks carry the GCM flag is reported as encrypted and never decoded: its key
/// is issued per file by VRChat's servers, so the blocks are not readable offline and this reader
/// does not guess at them.
/// </summary>
public static class AvatarBundleReader
{
    /// <summary>How much of a bundle is decoded: a large avatar is hundreds of megabytes.</summary>
    public const int ScanLimitBytes = 64 * 1024 * 1024;

    private const int EncryptionFlag = 0x400;
    private const int TableAtEndFlag = 0x80;
    private const int UuidLength = 36;
    private const int MaxBlocks = 65536;
    private const int MaxBlockBytes = 64 * 1024 * 1024;
    private const int MaxTableBytes = 8 * 1024 * 1024;
    private const int Alignment = 16;
    private const int PcBuild = 5;              // BuildTarget.StandaloneWindows
    private const int QuestBuild = 13;          // BuildTarget.Android (VRChat's Quest build)
    private const int PcBuild64 = 19;           // BuildTarget.StandaloneWindows64
    private const int SerializedVersion22 = 22;
    private const int SerializedHeader22 = 48;
    private const int SerializedHeaderLegacy = 20;

    private static ReadOnlySpan<byte> Signature => "UnityFS\0"u8;

    // The asset path VRChat stores an avatar's own prefab at. The id that follows is the
    // avatar the bundle was built for; every other avtr_ string in the bundle is a reference.
    private static ReadOnlySpan<byte> AvatarPrefab => "prefab-id-v1_avtr_"u8;

    private static ReadOnlySpan<byte> WorldPrefab => "prefab-id-v1_wrld_"u8;

    // An impostor bundle is built by VRChat's impostor pipeline, so its type tree and scripts
    // name VRC.Impostors. Every readable avatar bundle in a client cache has it; an avatar's
    // own upload does not.
    private static ReadOnlySpan<byte> ImpostorMarker => "VRC.Impostors"u8;

    /// <summary>The avatar id and build of a saved bundle, as the restore and the warnings read them.</summary>
    public static AvatarBundleIdentity Read(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new AvatarBundleIdentity(null, null, "No bundle was chosen.");
        }

        if (!File.Exists(path))
        {
            return new AvatarBundleIdentity(null, null, "That file is gone.");
        }

        var inspection = Inspect(path, out var decoded);
        if (inspection is null)
        {
            return new AvatarBundleIdentity(null, null, "This is not a Unity asset bundle.");
        }

        // A saved bundle's prefab path carries the id; older files that only name it inside an
        // object fall back to the first whole avtr_ id in the decoded data.
        var id = inspection.AvatarId ?? FindAvatarId(decoded);
        return new AvatarBundleIdentity(inspection.UnityVersion, id, inspection.Note);
    }

    /// <summary>Everything this reader can say about one file; null when it is not a UnityFS bundle.</summary>
    public static AvatarBundleInspection? Inspect(string? path) => Inspect(path, out _);

    /// <summary>Reads a bundle, whether it is a saved .vrca or a file from VRChat's cache.</summary>
    public static AvatarBundleInspection? Inspect(string? path, out byte[] decoded)
    {
        decoded = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        long fileBytes;
        DateTimeOffset written;
        try
        {
            var file = new FileInfo(path);
            fileBytes = file.Length;
            written = file.LastWriteTimeUtc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }

        if (fileBytes < 64)
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Inspect(stream, path, fileBytes, written, out decoded);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or EndOfStreamException or OverflowException
                                       or InvalidDataException)
        {
            return null;
        }
    }

    private static AvatarBundleInspection? Inspect(
        Stream stream,
        string path,
        long fileBytes,
        DateTimeOffset written,
        out byte[] decoded)
    {
        decoded = Array.Empty<byte>();

        Span<byte> signature = stackalloc byte[8];
        if (!Fill(stream, signature) || !signature.SequenceEqual(Signature))
        {
            return null;
        }

        var version = ReadInt32(stream);
        if (version is < 6 or > 8)
        {
            return new AvatarBundleInspection(path, fileBytes, 0, null, null, string.Empty, string.Empty,
                string.Empty, $"bundle format {version} is not one this reads", written);
        }

        var unityVersion = ReadText(stream);
        var revision = ReadText(stream);
        var statedBytes = ReadInt64(stream);   // the header's own total; the file's length is used instead
        var compressedInfo = ReadInt32(stream);
        var uncompressedInfo = ReadInt32(stream);
        var flags = ReadInt32(stream);
        var headerEnd = stream.Position;

        if ((flags & EncryptionFlag) != 0)
        {
            return new AvatarBundleInspection(path, fileBytes, 0, null, null, string.Empty,
                unityVersion, string.Empty,
                "encrypted (GCM): VRChat issues this file's key from its own servers, so it cannot be opened offline",
                written)
            {
                BundleVersion = version,
                Revision = revision,
                StatedBytes = statedBytes
            };
        }

        if (compressedInfo is <= 0 or > MaxTableBytes || uncompressedInfo is <= 0 or > MaxTableBytes)
        {
            return new AvatarBundleInspection(path, fileBytes, 0, null, null, string.Empty, unityVersion,
                string.Empty, "the block table's size is not readable", written);
        }

        // The block table sits right after the header, or at the end of the file when the
        // archive says so (flag 0x80). Its position is 16-byte aligned either way.
        var tableAtEnd = (flags & TableAtEndFlag) != 0;
        var infoOffset = tableAtEnd ? fileBytes - compressedInfo : AlignUp(headerEnd, Alignment);
        var dataStart = tableAtEnd ? AlignUp(headerEnd, Alignment) : AlignUp(infoOffset + compressedInfo, Alignment);
        if (infoOffset < headerEnd || infoOffset + compressedInfo > fileBytes || dataStart >= fileBytes)
        {
            return new AvatarBundleInspection(path, fileBytes, 0, null, null, string.Empty, unityVersion,
                string.Empty, "the block table does not fit the file", written);
        }

        stream.Seek(infoOffset, SeekOrigin.Begin);
        var infoBytes = new byte[compressedInfo];
        if (!Fill(stream, infoBytes))
        {
            return new AvatarBundleInspection(path, fileBytes, 0, null, null, string.Empty, unityVersion,
                string.Empty, "the file ends inside its block table", written);
        }

        var info = DecodeBlock(infoBytes, uncompressedInfo, flags & 0x3F);
        if (info is null || info.Length < 20)
        {
            return new AvatarBundleInspection(path, fileBytes, 0, null, null, string.Empty, unityVersion,
                string.Empty, $"the block table uses compression {flags & 0x3F}, which this does not read", written);
        }

        var blockCount = BinaryPrimitives.ReadInt32BigEndian(info.AsSpan(16, 4));
        if (blockCount is <= 0 or > MaxBlocks)
        {
            return new AvatarBundleInspection(path, fileBytes, 0, null, null, string.Empty, unityVersion,
                string.Empty, "the block table is malformed", written);
        }

        var blocks = new (int Uncompressed, int Compressed, int Kind)[blockCount];
        var position = 20;
        for (var index = 0; index < blockCount; index++)
        {
            if (position + 10 > info.Length)
            {
                return new AvatarBundleInspection(path, fileBytes, 0, null, null, string.Empty, unityVersion,
                    string.Empty, "the block table ends inside a block entry", written);
            }

            blocks[index] = (
                BinaryPrimitives.ReadInt32BigEndian(info.AsSpan(position, 4)),
                BinaryPrimitives.ReadInt32BigEndian(info.AsSpan(position + 4, 4)),
                BinaryPrimitives.ReadUInt16BigEndian(info.AsSpan(position + 8, 2)) & 0x3F);
            position += 10;
        }

        stream.Seek(dataStart, SeekOrigin.Begin);
        var decodedStream = new MemoryStream();
        for (var index = 0; index < blockCount; index++)
        {
            var block = blocks[index];
            if (block.Compressed is <= 0 or > MaxBlockBytes || block.Uncompressed is <= 0 or > MaxBlockBytes)
            {
                break;
            }

            var compressed = new byte[block.Compressed];
            if (!Fill(stream, compressed))
            {
                break;
            }

            var room = ScanLimitBytes - (int)decodedStream.Length;
            if (room <= 0)
            {
                break;
            }

            // A block that would pass the scan limit is cut there instead of being refused.
            var data = DecodeBlock(compressed, block.Uncompressed, block.Kind,
                room < block.Uncompressed ? room : null);
            if (data is null || data.Length == 0)
            {
                break;
            }

            decodedStream.Write(data, 0, data.Length);
        }

        decoded = decodedStream.ToArray();
        if (decoded.Length == 0)
        {
            return new AvatarBundleInspection(path, fileBytes, 0, null, null, string.Empty, unityVersion,
                string.Empty, "no block of this bundle could be decoded", written);
        }

        var avatarId = FindPrefabId(decoded, AvatarPrefab, "avtr_");
        var worldId = FindPrefabId(decoded, WorldPrefab, "wrld_");
        var (platform, buildVersion) = ReadSerializedInfo(decoded);
        var note = avatarId is null && worldId is null
            ? "no avatar or world prefab path: this is some other cached asset"
            : string.Empty;
        return new AvatarBundleInspection(path, fileBytes, decoded.Length, avatarId, worldId, platform,
            unityVersion, buildVersion, note, written)
        {
            IsImpostor = decoded.AsSpan().IndexOf(ImpostorMarker) >= 0,
            BundleVersion = version,
            Revision = revision,
            StatedBytes = statedBytes
        };
    }

    /// <summary>The build a bundle was made for, from its SerializedFile's own header.</summary>
    private static (string Platform, string BuildVersion) ReadSerializedInfo(ReadOnlySpan<byte> data)
    {
        if (data.Length < 20)
        {
            return (string.Empty, string.Empty);
        }

        var version = BinaryPrimitives.ReadInt32BigEndian(data[8..12]);
        if (version is < 6 or > 24)
        {
            return (string.Empty, string.Empty);
        }

        // The fixed words are big-endian, but the metadata after them follows the build's own
        // byte order, which the header states at byte 16 (0 = little, 1 = big).
        var start = version >= SerializedVersion22 ? SerializedHeader22 : SerializedHeaderLegacy;
        if (start >= data.Length)
        {
            return (string.Empty, string.Empty);
        }

        var window = data[start..Math.Min(data.Length, start + 64)];
        var end = window.IndexOf((byte)0);
        if (end <= 0)
        {
            return (string.Empty, string.Empty);
        }

        var buildVersion = Encoding.ASCII.GetString(window[..end]);
        if (end + 5 > window.Length)
        {
            return (string.Empty, buildVersion);
        }

        var platform = data[16] == 1
            ? BinaryPrimitives.ReadInt32BigEndian(window[(end + 1)..])
            : BinaryPrimitives.ReadInt32LittleEndian(window[(end + 1)..]);
        return (platform switch
        {
            PcBuild or PcBuild64 => "PC",
            QuestBuild => "Quest",
            _ => string.Empty
        }, buildVersion);
    }

    /// <summary>The avatar id a decoded bundle carries, or null when it carries none.</summary>
    public static string? FindAvatarId(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> marker = "avtr_"u8;
        var from = 0;
        while (from <= data.Length - marker.Length)
        {
            var index = data[from..].IndexOf(marker);
            if (index < 0)
            {
                return null;
            }

            var start = from + index;
            var value = start + marker.Length;
            if (value + 36 <= data.Length && LooksLikeId(data.Slice(value, 36)))
            {
                return Encoding.ASCII.GetString(data.Slice(start, marker.Length + 36));
            }

            from = start + marker.Length;
        }

        return null;
    }

    /// <summary>The 36-character id after a prefab marker, or null when the bundle carries none.</summary>
    private static string? FindPrefabId(ReadOnlySpan<byte> data, ReadOnlySpan<byte> marker, string prefix)
    {
        var from = 0;
        while (from <= data.Length - marker.Length)
        {
            var index = data[from..].IndexOf(marker);
            if (index < 0)
            {
                return null;
            }

            var start = from + index + marker.Length;
            if (start + UuidLength <= data.Length && LooksLikeId(data.Slice(start, UuidLength)))
            {
                return prefix + Encoding.ASCII.GetString(data.Slice(start, UuidLength));
            }

            from = start;
        }

        return null;
    }

    private static bool LooksLikeId(ReadOnlySpan<byte> value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            var ch = value[index];
            var separator = index is 8 or 13 or 18 or 23;
            if (separator)
            {
                if (ch != (byte)'-')
                {
                    return false;
                }

                continue;
            }

            var hex = ch is >= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f' or >= (byte)'A' and <= (byte)'F';
            if (!hex)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Decodes one block or the block table; null when its compression is not handled.
    /// The rewriter decodes with the same rules, so a bundle this can read is a bundle it
    /// can write back.
    /// </summary>
    internal static byte[]? DecodeBlock(byte[] source, int outputSize, int kind, int? limit = null)
    {
        var count = source.Length;
        var size = Math.Min(outputSize, limit ?? outputSize);
        if (size <= 0)
        {
            return Array.Empty<byte>();
        }

        switch (kind)
        {
            case 0:
                var raw = new byte[Math.Min(count, size)];
                Array.Copy(source, raw, raw.Length);
                return raw;

            case 1:
                // Unity's LZMA block is the five property bytes then the raw stream.
                if (count < 5)
                {
                    return null;
                }

                var properties = source.AsSpan(0, 5).ToArray();
                return LzmaDecoder.Decode(source, 5, count - 5, properties, size);

            case 2:
            case 3:
                var target = new byte[size];
                // A scan stops at its own limit part-way through a block, so a block that
                // runs past the buffer is cut there instead of being refused.
                return Lz4Block.Decompress(source.AsSpan(0, count), target, allowTruncated: limit.HasValue)
                    ? target
                    : null;

            default:
                return null;
        }
    }

    private static long AlignUp(long value, int alignment)
        => (value + alignment - 1) / alignment * alignment;

    private static bool Fill(Stream stream, Span<byte> buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var got = stream.Read(buffer[read..]);
            if (got <= 0)
            {
                return false;
            }

            read += got;
        }

        return true;
    }

    private static int ReadInt32(Stream stream)
    {
        Span<byte> buffer = stackalloc byte[4];
        if (!Fill(stream, buffer))
        {
            throw new EndOfStreamException();
        }

        return BinaryPrimitives.ReadInt32BigEndian(buffer);
    }

    private static long ReadInt64(Stream stream)
    {
        Span<byte> buffer = stackalloc byte[8];
        if (!Fill(stream, buffer))
        {
            throw new EndOfStreamException();
        }

        return BinaryPrimitives.ReadInt64BigEndian(buffer);
    }

    private static string ReadText(Stream stream)
    {
        var builder = new StringBuilder(16);
        for (var index = 0; index < 64; index++)
        {
            var next = stream.ReadByte();
            if (next <= 0)
            {
                break;
            }

            builder.Append((char)next);
        }

        return builder.ToString();
    }
}

/// <summary>LZ4 block compression and decompression, the other compression a UnityFS bundle uses.</summary>
internal static class Lz4Block
{
    private const int MinMatch = 4;
    private const int MaxOffset = 65535;
    private const int MatchFindLimit = 12;
    private const int LastLiterals = 5;
    private const int HashLog = 16;

    /// <summary>
    /// Compresses one block with LZ4, which is what a rewritten block is stored as: a bundle's
    /// blocks each carry their own compression, so replacing an LZMA block with an LZ4 one needs
    /// no LZMA encoder and keeps a large avatar well under the upload limit. Greedy matching over
    /// a hash table; the output is checked by decompressing it again before it is written.
    /// </summary>
    public static byte[] Compress(ReadOnlySpan<byte> source)
    {
        var bound = source.Length + (source.Length / 255) + 64;
        var output = new byte[bound];
        var table = new int[1 << HashLog];
        Array.Fill(table, -1);
        var written = 0;
        var anchor = 0;
        var position = 0;

        while (position <= source.Length - MatchFindLimit)
        {
            var sequence = BinaryPrimitives.ReadUInt32LittleEndian(source[position..]);
            var slot = (int)((sequence * 2654435761u) >> (32 - HashLog));
            var candidate = table[slot];
            table[slot] = position;

            if (candidate >= 0 && position - candidate <= MaxOffset &&
                BinaryPrimitives.ReadUInt32LittleEndian(source[candidate..]) == sequence)
            {
                var length = MinMatch;
                var limit = source.Length - LastLiterals - position;
                while (length < limit && source[candidate + length] == source[position + length])
                {
                    length++;
                }

                written = WriteSequence(output, written, source[anchor..position], position - candidate, length - MinMatch);
                position += length;
                anchor = position;
                continue;
            }

            position++;
        }

        written = WriteLastLiterals(output, written, source[anchor..]);
        return output[..written];
    }

    private static int WriteSequence(byte[] output, int written, ReadOnlySpan<byte> literals, int offset, int matchLength)
    {
        var tokenIndex = written++;
        var token = 0;
        token |= (literals.Length >= 15 ? 15 : literals.Length) << 4;
        if (literals.Length >= 15)
        {
            written = WriteLength(output, written, literals.Length - 15);
        }

        literals.CopyTo(output.AsSpan(written));
        written += literals.Length;
        output[written++] = (byte)(offset & 0xFF);
        output[written++] = (byte)(offset >> 8);
        token |= matchLength >= 15 ? 15 : matchLength;
        if (matchLength >= 15)
        {
            written = WriteLength(output, written, matchLength - 15);
        }

        output[tokenIndex] = (byte)token;
        return written;
    }

    private static int WriteLastLiterals(byte[] output, int written, ReadOnlySpan<byte> literals)
    {
        output[written++] = (byte)((literals.Length >= 15 ? 15 : literals.Length) << 4);
        if (literals.Length >= 15)
        {
            written = WriteLength(output, written, literals.Length - 15);
        }

        literals.CopyTo(output.AsSpan(written));
        return written + literals.Length;
    }

    private static int WriteLength(byte[] output, int written, int remaining)
    {
        while (remaining >= 255)
        {
            output[written++] = 255;
            remaining -= 255;
        }

        output[written++] = (byte)remaining;
        return written;
    }

    public static bool Decompress(ReadOnlySpan<byte> source, Span<byte> target, bool allowTruncated = false)
    {
        var read = 0;
        var written = 0;
        while (read < source.Length)
        {
            var token = source[read++];
            var literals = token >> 4;
            if (literals == 15)
            {
                int next;
                do
                {
                    if (read >= source.Length)
                    {
                        return false;
                    }

                    next = source[read++];
                    literals += next;
                }
                while (next == 255);
            }

            if (read + literals > source.Length)
            {
                return false;
            }

            if (written + literals > target.Length)
            {
                if (!allowTruncated)
                {
                    return false;
                }

                source.Slice(read, target.Length - written).CopyTo(target[written..]);
                return true;
            }

            source.Slice(read, literals).CopyTo(target[written..]);
            read += literals;
            written += literals;
            if (written == target.Length)
            {
                return true;
            }

            if (read >= source.Length)
            {
                break;
            }

            if (read + 2 > source.Length)
            {
                return false;
            }

            var offset = source[read] | (source[read + 1] << 8);
            read += 2;
            if (offset == 0 || offset > written)
            {
                return false;
            }

            var length = token & 0x0F;
            if (length == 15)
            {
                int next;
                do
                {
                    if (read >= source.Length)
                    {
                        return false;
                    }

                    next = source[read++];
                    length += next;
                }
                while (next == 255);
            }

            length += 4;
            if (written + length > target.Length)
            {
                if (!allowTruncated)
                {
                    return false;
                }

                length = target.Length - written;
            }

            for (var index = 0; index < length; index++)
            {
                target[written] = target[written - offset];
                written++;
            }

            if (written == target.Length)
            {
                return true;
            }
        }

        return true;
    }
}

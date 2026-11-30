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
/// Reads a UnityFS bundle far enough to find the avatar id inside it. A bundle's blocks
/// are compressed with LZ4, LZMA or nothing; the id itself is a plain string in the
/// decoded data, so the first few blocks are decoded and searched.
/// </summary>
public static class AvatarBundleReader
{
    /// <summary>Only the start of a bundle is decoded: a large avatar is hundreds of megabytes.</summary>
    public const int ScanLimitBytes = 64 * 1024 * 1024;

    private static ReadOnlySpan<byte> Signature => "UnityFS\0"u8;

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

        try
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Read(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                       or ArgumentException or NotSupportedException or OverflowException)
        {
            return new AvatarBundleIdentity(null, null, ex.Message);
        }
    }

    private static AvatarBundleIdentity Read(Stream stream)
    {
        Span<byte> signature = stackalloc byte[8];
        if (!Fill(stream, signature) || !signature.SequenceEqual(Signature))
        {
            return new AvatarBundleIdentity(null, null, "This is not a Unity asset bundle.");
        }

        var version = ReadInt32(stream);
        if (version is < 6 or > 8)
        {
            return new AvatarBundleIdentity(null, null, $"Bundle format {version} is not one this reads.");
        }

        var unityVersion = ReadText(stream);
        _ = ReadText(stream); // the revision, not needed
        _ = ReadInt64(stream); // total size
        var compressedInfoSize = ReadInt32(stream);
        var uncompressedInfoSize = ReadInt32(stream);
        var flags = ReadInt32(stream);
        if (compressedInfoSize is < 0 or > 8 * 1024 * 1024 || uncompressedInfoSize is < 0 or > 8 * 1024 * 1024)
        {
            return new AvatarBundleIdentity(unityVersion, null, "The bundle's block table is not readable.");
        }

        if (version >= 7)
        {
            SkipTo(stream, 16);
        }

        var infoBytes = new byte[compressedInfoSize];
        if (!Fill(stream, infoBytes))
        {
            return new AvatarBundleIdentity(unityVersion, null, "The bundle ends before its block table.");
        }

        // The block table is padded to 16 bytes before the data starts (a 111-byte table
        // in a 16-aligned bundle is followed by one pad byte, not none).
        if (version >= 7)
        {
            SkipTo(stream, 16);
        }

        var info = DecodeBlock(infoBytes, uncompressedInfoSize, flags & 0x3F);
        if (info is null || info.Length < 20)
        {
            return new AvatarBundleIdentity(unityVersion, null, "The bundle's block table uses a compression this does not read.");
        }

        var blockCount = BinaryPrimitives.ReadInt32BigEndian(info.AsSpan(16, 4));
        if (blockCount is <= 0 or > 4096)
        {
            return new AvatarBundleIdentity(unityVersion, null, "The bundle's block table is malformed.");
        }

        var blocks = new List<(int Uncompressed, int Compressed, int Kind)>(blockCount);
        var position = 20;
        for (var index = 0; index < blockCount && position + 10 <= info.Length; index++)
        {
            blocks.Add((
                BinaryPrimitives.ReadInt32BigEndian(info.AsSpan(position, 4)),
                BinaryPrimitives.ReadInt32BigEndian(info.AsSpan(position + 4, 4)),
                BinaryPrimitives.ReadUInt16BigEndian(info.AsSpan(position + 8, 2)) & 0x3F));
            position += 10;
        }

        if (blocks.Count == 0)
        {
            return new AvatarBundleIdentity(unityVersion, null, "The bundle lists no data blocks.");
        }

        var decoded = 0;
        foreach (var block in blocks)
        {
            if (decoded >= ScanLimitBytes)
            {
                break;
            }

            if (block.Compressed <= 0 || block.Compressed > 1 << 30 || block.Uncompressed <= 0 || block.Uncompressed > 1 << 30)
            {
                break;
            }

            var compressed = new byte[block.Compressed];
            if (!Fill(stream, compressed))
            {
                break;
            }

            var take = Math.Min(block.Uncompressed, ScanLimitBytes - decoded);
            var data = DecodeBlock(compressed, block.Uncompressed, block.Kind, take);
            if (data is null)
            {
                continue;
            }

            decoded += data.Length;
            var id = FindAvatarId(data);
            if (id is not null)
            {
                return new AvatarBundleIdentity(unityVersion, id, string.Empty);
            }
        }

        return new AvatarBundleIdentity(
            unityVersion,
            null,
            decoded >= ScanLimitBytes
                ? $"No avatar id in the first {ScanLimitBytes / (1024 * 1024)} MB of this bundle."
                : "No avatar id was found in this bundle.");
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

    private static void SkipTo(Stream stream, int alignment)
    {
        var remainder = (int)(stream.Position % alignment);
        if (remainder != 0)
        {
            stream.Seek(alignment - remainder, SeekOrigin.Current);
        }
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
    /// Compresses one block with LZ4, which is what a rewritten block is stored as: a
    /// bundle's blocks each carry their own compression, so replacing an LZMA block with
    /// an LZ4 one needs no LZMA encoder and keeps a large avatar well under the upload
    /// limit. Greedy matching over a hash table; the output is checked by decompressing it
    /// again before it is written.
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

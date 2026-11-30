using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace VrcCompanion.Services;

/// <summary>What rewriting a bundle changed.</summary>
public sealed record AvatarBundleRewrite(
    string Path,
    string AvatarId,
    int IdsReplaced,
    long OriginalBytes,
    long RewrittenBytes);

/// <summary>
/// Rewrites the avatar id a .vrca was built for. VRChat's security check compares the id
/// baked into the bundle (the prefab is named after it) with the avatar record it is
/// uploaded to, so a restored copy has to carry the id of the avatar it becomes. The
/// reference uploader does this with UBZig before it uploads; this does the same to the
/// block that holds the id and leaves every other byte of the decoded data alone.
/// </summary>
/// <remarks>
/// A UnityFS bundle stores its data as blocks, each compressed on its own (LZMA, LZ4 or
/// nothing). Only the blocks that carry an avatar id are touched: they are decoded, the
/// 41-byte id is replaced with the new one and the block is written back as LZ4, which
/// every Unity build and VRChat itself read. Untouched blocks are copied byte for byte,
/// so nothing else in the bundle is rebuilt or recompressed.
/// </remarks>
public static class AvatarBundlePatcher
{
    /// <summary>"avtr_" and the 36 characters of a VRChat id: a replacement is the same length.</summary>
    public const int AvatarIdLength = 41;

    private const int InfoLimitBytes = 8 * 1024 * 1024;

    private static ReadOnlySpan<byte> Signature => "UnityFS\0"u8;

    /// <summary>The id this bundle names, read the same way the restore warning reads it.</summary>
    public static string? ReadAvatarId(string sourcePath) => AvatarBundleReader.Read(sourcePath).AvatarId;

    /// <summary>
    /// Writes a copy of <paramref name="sourcePath"/> that names <paramref name="newAvatarId"/>
    /// instead of the avatar it was built for. Returns false with a reason when the bundle
    /// cannot be rewritten, so the caller can still upload it as it is.
    /// </summary>
    public static bool TryRewrite(
        string sourcePath,
        string destinationPath,
        string newAvatarId,
        out AvatarBundleRewrite? rewrite,
        out string message)
    {
        rewrite = null;
        message = string.Empty;

        if (!IsAvatarId(newAvatarId))
        {
            message = "A new avatar id must look like avtr_00000000-0000-0000-0000-000000000000.";
            return false;
        }

        try
        {
            using var source = new FileStream(
                sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var header = ReadHeader(source);
            if (header is null)
            {
                message = "This is not a Unity asset bundle this can rewrite.";
                return false;
            }

            var plan = header.Value;
            source.Position = plan.DataStart;
            var blocks = new List<(int Uncompressed, int Compressed, int Kind)>(plan.Blocks.Count);
            var replaced = 0;

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath) ?? ".");

            // The rewritten blocks are written as they are produced; the block table needs
            // their new sizes, so the data goes to a scratch file first and the finished
            // file is assembled from it once the table is known.
            var scratch = destinationPath + ".blocks";
            using (var data = new FileStream(scratch, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                foreach (var block in plan.Blocks)
                {
                    var compressed = new byte[block.Compressed];
                    if (!Fill(source, compressed))
                    {
                        data.Dispose();
                        File.Delete(scratch);
                        message = "The bundle ends before its data does.";
                        return false;
                    }

                    var decoded = AvatarBundleReader.DecodeBlock(compressed, block.Uncompressed, block.Kind);
                    if (decoded is null)
                    {
                        // A compression this does not write back: keep the block as it is so
                        // a bundle with nothing to change in it still restores.
                        data.Write(compressed, 0, compressed.Length);
                        blocks.Add((block.Uncompressed, compressed.Length, block.Kind));
                        continue;
                    }

                    var hits = ReplaceAvatarIds(decoded, newAvatarId);
                    if (hits == 0)
                    {
                        data.Write(compressed, 0, compressed.Length);
                        blocks.Add((block.Uncompressed, compressed.Length, block.Kind));
                        continue;
                    }

                    replaced += hits;
                    var rewritten = Lz4Block.Compress(decoded);
                    data.Write(rewritten, 0, rewritten.Length);
                    blocks.Add((decoded.Length, rewritten.Length, 2));
                }
            }

            if (replaced == 0)
            {
                File.Delete(scratch);
                message = "This bundle does not name an avatar, so there is nothing to replace.";
                return false;
            }

            var info = BuildBlockTable(plan.BlocksInfo, blocks);
            var infoBytes = Lz4Block.Compress(info);
            var infoStart = Aligned(plan.HeaderEnd, plan.Version);
            var dataStart = Aligned(infoStart + infoBytes.Length, plan.Version);
            var totalSize = dataStart + blocks.Sum(block => (long)block.Compressed);

            // Header: the total size, the block table sizes and its compression all follow
            // what was written, so Unity and VRChat read the file it now is.
            var headerBytes = plan.RawHeader.ToArray();
            BinaryPrimitives.WriteInt64BigEndian(headerBytes.AsSpan(plan.TotalSizeOffset, 8), totalSize);
            BinaryPrimitives.WriteInt32BigEndian(headerBytes.AsSpan(plan.InfoSizeOffset, 4), infoBytes.Length);
            BinaryPrimitives.WriteInt32BigEndian(headerBytes.AsSpan(plan.InfoSizeOffset + 4, 4), info.Length);
            BinaryPrimitives.WriteInt32BigEndian(
                headerBytes.AsSpan(plan.InfoSizeOffset + 8, 4),
                (plan.Flags & ~0x3F) | 3);

            using (var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                output.Write(headerBytes, 0, headerBytes.Length);
                Pad(output, plan.HeaderEnd, plan.Version);
                output.Write(infoBytes, 0, infoBytes.Length);
                Pad(output, infoStart + infoBytes.Length, plan.Version);
                using (var data = new FileStream(scratch, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    data.CopyTo(output);
                }
            }

            File.Delete(scratch);
            var written = new FileInfo(destinationPath).Length;
            rewrite = new AvatarBundleRewrite(destinationPath, newAvatarId, replaced, new FileInfo(sourcePath).Length, written);
            message = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                       or ArgumentException or NotSupportedException or OverflowException)
        {
            message = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Every data block decoded and concatenated, which is what a rewrite is checked
    /// against: the rewritten bundle must decode to the same bytes apart from the id.
    /// </summary>
    internal static byte[]? DecodeAllBlocks(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var header = ReadHeader(stream);
            if (header is null)
            {
                return null;
            }

            stream.Position = header.Value.DataStart;
            using var decoded = new MemoryStream();
            foreach (var block in header.Value.Blocks)
            {
                var compressed = new byte[block.Compressed];
                if (!Fill(stream, compressed))
                {
                    return null;
                }

                var data = AvatarBundleReader.DecodeBlock(compressed, block.Uncompressed, block.Kind);
                if (data is null)
                {
                    return null;
                }

                decoded.Write(data, 0, data.Length);
            }

            return decoded.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                       or ArgumentException or NotSupportedException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>Whether this text is a well-formed VRChat avatar id.</summary>
    public static bool IsAvatarId(string? value)
    {
        if (value is null || value.Length != AvatarIdLength || !value.StartsWith("avtr_", StringComparison.Ordinal))
        {
            return false;
        }

        for (var index = 5; index < value.Length; index++)
        {
            var ch = value[index];
            var separator = index is 13 or 18 or 23 or 28;
            if (separator)
            {
                if (ch != '-')
                {
                    return false;
                }

                continue;
            }

            if (ch is not (>= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Replaces every avatar id in decoded data; returns how many were replaced.</summary>
    private static int ReplaceAvatarIds(Span<byte> data, string newAvatarId)
    {
        var replacement = Encoding.ASCII.GetBytes(newAvatarId);
        ReadOnlySpan<byte> marker = "avtr_"u8;
        var replaced = 0;
        var from = 0;
        while (from <= data.Length - marker.Length)
        {
            var index = data[from..].IndexOf(marker);
            if (index < 0)
            {
                break;
            }

            var start = from + index;
            if (start + AvatarIdLength <= data.Length && LooksLikeId(data.Slice(start + marker.Length, 36)))
            {
                replacement.CopyTo(data[start..]);
                replaced++;
                from = start + AvatarIdLength;
                continue;
            }

            from = start + marker.Length;
        }

        return replaced;
    }

    private static bool LooksLikeId(ReadOnlySpan<byte> value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            var ch = value[index];
            if (index is 8 or 13 or 18 or 23)
            {
                if (ch != (byte)'-')
                {
                    return false;
                }

                continue;
            }

            if (ch is not (>= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f' or >= (byte)'A' and <= (byte)'F'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The block table with the new sizes, keeping its own first 20 bytes.</summary>
    private static byte[] BuildBlockTable(byte[] original, List<(int Uncompressed, int Compressed, int Kind)> blocks)
    {
        var table = new byte[20 + (blocks.Count * 10)];
        Array.Copy(original, table, Math.Min(20, original.Length));
        var position = 20;
        foreach (var block in blocks)
        {
            BinaryPrimitives.WriteInt32BigEndian(table.AsSpan(position, 4), block.Uncompressed);
            BinaryPrimitives.WriteInt32BigEndian(table.AsSpan(position + 4, 4), block.Compressed);
            BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(position + 8, 2), (ushort)block.Kind);
            position += 10;
        }

        return table;
    }

    private readonly record struct Header(
        int Version,
        int HeaderEnd,
        int TotalSizeOffset,
        int InfoSizeOffset,
        int Flags,
        int DataStart,
        byte[] RawHeader,
        byte[] BlocksInfo,
        List<(int Uncompressed, int Compressed, int Kind)> Blocks);

    private static Header? ReadHeader(FileStream stream)
    {
        Span<byte> signature = stackalloc byte[8];
        if (!Fill(stream, signature) || !signature.SequenceEqual(Signature))
        {
            return null;
        }

        var version = ReadInt32(stream);
        if (version is < 6 or > 8)
        {
            return null;
        }

        ReadText(stream);
        ReadText(stream);
        var totalSizeOffset = (int)stream.Position;
        _ = ReadInt64(stream);
        var infoSizeOffset = (int)stream.Position;
        var compressedInfoSize = ReadInt32(stream);
        var uncompressedInfoSize = ReadInt32(stream);
        var flags = ReadInt32(stream);
        var headerEnd = (int)stream.Position;
        if (compressedInfoSize is < 0 or > InfoLimitBytes || uncompressedInfoSize is < 0 or > InfoLimitBytes)
        {
            return null;
        }

        SkipTo(stream, 16, version);
        var infoBytes = new byte[compressedInfoSize];
        if (!Fill(stream, infoBytes))
        {
            return null;
        }

        var info = compressedInfoSize == uncompressedInfoSize
            ? infoBytes
            : AvatarBundleReader.DecodeBlock(infoBytes, uncompressedInfoSize, flags & 0x3F);
        if (info is null || info.Length < 20)
        {
            return null;
        }

        var count = BinaryPrimitives.ReadInt32BigEndian(info.AsSpan(16, 4));
        if (count is <= 0 or > 4096 || 20 + (count * 10) > info.Length)
        {
            return null;
        }

        var blocks = new List<(int Uncompressed, int Compressed, int Kind)>(count);
        var position = 20;
        for (var index = 0; index < count; index++)
        {
            blocks.Add((
                BinaryPrimitives.ReadInt32BigEndian(info.AsSpan(position, 4)),
                BinaryPrimitives.ReadInt32BigEndian(info.AsSpan(position + 4, 4)),
                BinaryPrimitives.ReadUInt16BigEndian(info.AsSpan(position + 8, 2)) & 0x3F));
            position += 10;
        }

        if (blocks.Any(block => block.Compressed <= 0 || block.Uncompressed <= 0))
        {
            return null;
        }

        var dataStart = Aligned((int)stream.Position, version);
        stream.Position = 0;
        var rawHeader = new byte[headerEnd];
        if (!Fill(stream, rawHeader))
        {
            return null;
        }

        return new Header(
            version,
            headerEnd,
            totalSizeOffset,
            infoSizeOffset,
            flags,
            dataStart,
            rawHeader,
            info,
            blocks);
    }

    private static int Alignment(int position, int version) =>
        version >= 7 ? Aligned(position, version) - position : 0;

    private static int Aligned(int position, int version)
    {
        if (version < 7)
        {
            return position;
        }

        var remainder = position % 16;
        return remainder == 0 ? position : position + (16 - remainder);
    }

    private static void Pad(Stream stream, int position, int version)
    {
        var padding = Alignment(position, version);
        if (padding <= 0)
        {
            return;
        }

        stream.Write(new byte[padding], 0, padding);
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

    private static void SkipTo(Stream stream, int alignment, int version)
    {
        if (version < 7)
        {
            return;
        }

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

    private static void ReadText(Stream stream)
    {
        for (var index = 0; index < 64; index++)
        {
            if (stream.ReadByte() <= 0)
            {
                return;
            }
        }
    }
}

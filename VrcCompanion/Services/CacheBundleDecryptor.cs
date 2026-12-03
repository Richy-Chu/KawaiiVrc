using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace VrcCompanion.Services;

/// <summary>
/// Opens a bundle from VRChat's cache that its GCM flag says is encrypted, given the key for it.
///
/// The header and the block table are plaintext; only the data region is ciphertext, as a run of
/// AES-GCM envelopes, each [12 B nonce][4 B little-endian ciphertext length][ciphertext][16 B tag].
/// One envelope carries at most 64 KiB of a block's compressed bytes, so a larger block spans
/// several of them, and its stored compressed size counts the 32 bytes of framing per envelope.
///
/// Decrypting strips the framing, clears the flag, and rewrites the table with the sizes the plain
/// blocks now have, which is the bundle VRChat's client and this app's reader expect. It streams the
/// data region through one 64 KiB pair of buffers, so a several-hundred-megabyte cache file costs its
/// payload, not two more whole copies.
///
/// The key is not in the file. A world's follows from its id (<see cref="WorldKey"/>); an avatar's
/// is handed to VRChat's client per file version and cannot be derived from the id or the file, so
/// it has to be supplied.
/// </summary>
public static class CacheBundleDecryptor
{
    /// <summary>VRChat's GCM marker in the header's dataflags.</summary>
    public const int EncryptionFlag = 0x400;

    /// <summary>The framing one envelope adds around its plaintext.</summary>
    private const int EnvelopeOverhead = NonceBytes + LengthBytes + TagBytes;

    /// <summary>The largest plaintext one envelope carries.</summary>
    public const int MaxEnvelopePlaintext = 65536;

    /// <summary>The salt the published derivation appends to a world id.</summary>
    public const string WorldKeySalt =
        "-MKEf6MXxgp5zN4YZkSdoj3oVygj6rLDTLXk6BQHnpyCRdv6R7d8Hm4nGs6LwQ9Ce";

    private const int NonceBytes = 12;
    private const int LengthBytes = 4;
    private const int TagBytes = 16;
    private const int TableAtEndFlag = 0x80;
    private const int TableCodecMask = 0x3F;
    private const int Alignment = 16;
    private const int MinFileBytes = 64;
    private const int MaxBlocks = 65536;
    private const int BlockEntryBytes = 10;
    private const int TablePrefixBytes = 20;
    private const int MinKeyBytes = 16;
    private const int MaxKeyBytes = 32;
    private const int MaxTableBytes = 8 * 1024 * 1024;

    private static ReadOnlySpan<byte> Signature => "UnityFS\0"u8;

    /// <summary>The key for a world bundle, from the world id its prefab path names.</summary>
    public static byte[] WorldKey(string worldId)
    {
        if (string.IsNullOrWhiteSpace(worldId))
        {
            throw new ArgumentException("A world id is needed to derive its key.", nameof(worldId));
        }

        return SHA256.HashData(Encoding.UTF8.GetBytes(worldId.Trim() + WorldKeySalt));
    }

    /// <summary>
    /// Parses a key typed as hexadecimal or base64. A string of only hex digits at a key length is
    /// read as hex; anything else is read as base64, which is how VRChat's client holds one.
    /// </summary>
    public static bool TryParseKey(string? text, out byte[] key)
    {
        key = Array.Empty<byte>();
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        if (trimmed.Length is 32 or 48 or 64 && IsHex(trimmed))
        {
            var hex = new byte[trimmed.Length / 2];
            for (var index = 0; index < hex.Length; index++)
            {
                hex[index] = (byte)((HexValue(trimmed[index * 2]) << 4) | HexValue(trimmed[(index * 2) + 1]));
            }

            if (hex.Length is MinKeyBytes or 24 or MaxKeyBytes)
            {
                key = hex;
                return true;
            }
        }

        try
        {
            var base64 = Convert.FromBase64String(trimmed);
            if (base64.Length is MinKeyBytes or 24 or MaxKeyBytes)
            {
                key = base64;
                return true;
            }
        }
        catch (FormatException)
        {
            // Not base64 either; the caller gets the same false as any other unusable text.
        }

        return false;
    }

    /// <summary>
    /// Decrypts one cache file into a bundle in memory. False with a reason when the file is not
    /// encrypted, its table cannot be read, or the key does not authenticate it.
    /// </summary>
    public static bool TryDecrypt(string? sourcePath, byte[] key, out byte[] bundle, out string message)
    {
        bundle = Array.Empty<byte>();

        using var source = OpenSource(sourcePath, out var fileLength, out message);
        if (source is null || !ValidateKey(key, out message))
        {
            return false;
        }

        using var destination = new MemoryStream();
        if (!Decrypt(source, fileLength, destination, key, out message))
        {
            return false;
        }

        bundle = destination.ToArray();
        return true;
    }

    /// <summary>
    /// Decrypts one cache file into a bundle at <paramref name="destinationPath"/>, streaming the
    /// data region so the file is never held in memory whole. The bundle appears only when it is
    /// complete: a refused key leaves nothing behind.
    /// </summary>
    public static bool TryDecryptTo(
        string? sourcePath, string? destinationPath, byte[] key, out string message)
    {
        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            message = "No destination was given for the opened bundle.";
            return false;
        }

        using var source = OpenSource(sourcePath, out var fileLength, out message);
        if (source is null || !ValidateKey(key, out message))
        {
            return false;
        }

        var staging = destinationPath + ".tmp";
        try
        {
            using (var destination = new FileStream(
                       staging, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16,
                       FileOptions.SequentialScan))
            {
                if (!Decrypt(source, fileLength, destination, key, out message))
                {
                    return false;
                }
            }

            File.Move(staging, destinationPath, overwrite: true);
            message = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            message = $"The decrypted bundle could not be written: {ex.Message}";
            return false;
        }
        finally
        {
            TryDelete(staging);
        }
    }

    private static FileStream? OpenSource(string? path, out long fileLength, out string message)
    {
        fileLength = 0;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            message = "No cache file was chosen.";
            return null;
        }

        try
        {
            var info = new FileInfo(path);
            if (info.Length < MinFileBytes || info.Length > int.MaxValue)
            {
                message = "That file's size is not one a bundle can have.";
                return null;
            }

            fileLength = info.Length;
            message = string.Empty;
            return new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                1 << 16, FileOptions.RandomAccess);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            message = $"The file could not be read: {ex.Message}";
            return null;
        }
    }

    private static bool ValidateKey(byte[] key, out string message)
    {
        if (key.Length is < MinKeyBytes or > MaxKeyBytes || key.Length % 8 != 0)
        {
            message = "A GCM key is 16, 24 or 32 bytes.";
            return false;
        }

        message = string.Empty;
        return true;
    }

    /// <summary>
    /// The one pass: read the header and the table, write the result's header, then stream every
    /// block's envelopes into the destination and finish with the rewritten table.
    /// </summary>
    private static bool Decrypt(
        Stream source, long fileLength, Stream destination, byte[] key, out string message)
    {
        var plan = ReadHeader(source, fileLength);
        if (plan is null)
        {
            message = "This is not a UnityFS bundle.";
            return false;
        }

        var header = plan.Value;
        if ((header.Flags & EncryptionFlag) == 0)
        {
            message = "This bundle is not GCM-encrypted, so there is nothing to open.";
            return false;
        }

        source.Seek(header.InfoOffset, SeekOrigin.Begin);
        var compressedInfo = new byte[header.CompressedInfoBytes];
        if (!Fill(source, compressedInfo))
        {
            message = "The bundle's block table could not be read.";
            return false;
        }

        var table = AvatarBundleReader.DecodeBlock(
            compressedInfo, header.UncompressedInfoBytes, header.Flags & TableCodecMask);
        if (table is null || table.Length < TablePrefixBytes)
        {
            message = "The bundle's block table could not be decoded.";
            return false;
        }

        var count = BinaryPrimitives.ReadInt32BigEndian(table.AsSpan(16, 4));
        if (count is <= 0 or > MaxBlocks ||
            TablePrefixBytes + (count * BlockEntryBytes) > table.Length)
        {
            message = "The bundle's block table is not readable.";
            return false;
        }

        var stored = new int[count];
        for (var index = 0; index < count; index++)
        {
            stored[index] = BinaryPrimitives.ReadInt32BigEndian(
                table.AsSpan(TablePrefixBytes + (index * BlockEntryBytes) + 4, 4));
            if (stored[index] <= 0)
            {
                message = "A block's stored size is not readable.";
                return false;
            }
        }

        // The result's header: the same one, its flag and the table codec cleared, the table at the
        // end, and both info sizes equal to the table's own length, which is known already.
        source.Seek(0, SeekOrigin.Begin);
        var headerBytes = new byte[header.HeaderEnd];
        if (!Fill(source, headerBytes))
        {
            message = "The bundle's header could not be read.";
            return false;
        }

        var flags = (header.Flags & ~EncryptionFlag & ~TableCodecMask) | TableAtEndFlag;
        BinaryPrimitives.WriteInt32BigEndian(headerBytes.AsSpan(header.FlagsOffset, 4), flags);
        BinaryPrimitives.WriteInt32BigEndian(headerBytes.AsSpan(header.SizeOffset + 8, 4), table.Length);
        BinaryPrimitives.WriteInt32BigEndian(headerBytes.AsSpan(header.SizeOffset + 12, 4), table.Length);
        destination.Write(headerBytes, 0, headerBytes.Length);
        while (destination.Position % Alignment != 0)
        {
            destination.WriteByte(0);
        }

        source.Seek(header.DataStart, SeekOrigin.Begin);
        var rewritten = new int[count];
        var plaintext = ArrayPool<byte>.Shared.Rent(MaxEnvelopePlaintext);
        var ciphertext = ArrayPool<byte>.Shared.Rent(MaxEnvelopePlaintext);
        var tag = ArrayPool<byte>.Shared.Rent(TagBytes);
        Span<byte> nonce = stackalloc byte[NonceBytes];
        Span<byte> size = stackalloc byte[LengthBytes];
        try
        {
            using var aes = new AesGcm(key, TagBytes);
            for (var index = 0; index < count; index++)
            {
                var remaining = stored[index];
                var produced = 0;
                while (remaining > 0)
                {
                    if (source.Position + EnvelopeOverhead > header.DataEnd)
                    {
                        message = "The data region ends inside a block's envelopes.";
                        return false;
                    }

                    if (!Fill(source, nonce) || !Fill(source, size))
                    {
                        message = "An envelope's header could not be read.";
                        return false;
                    }

                    var length = BinaryPrimitives.ReadInt32LittleEndian(size);
                    if (length <= 0 || length > MaxEnvelopePlaintext)
                    {
                        message = $"An envelope's length ({length}) is not one a block can carry.";
                        return false;
                    }

                    if (source.Position + length + TagBytes > header.DataEnd)
                    {
                        message = "An envelope overruns the data region.";
                        return false;
                    }

                    if (!Fill(source, ciphertext.AsSpan(0, length)) || !Fill(source, tag))
                    {
                        message = "An envelope could not be read.";
                        return false;
                    }

                    try
                    {
                        aes.Decrypt(nonce, ciphertext.AsSpan(0, length), tag, plaintext.AsSpan(0, length));
                    }
                    catch (CryptographicException)
                    {
                        message = "The key did not authenticate this bundle.";
                        return false;
                    }

                    destination.Write(plaintext, 0, length);
                    produced += length;
                    remaining -= EnvelopeOverhead + length;
                }

                if (remaining != 0)
                {
                    message = "A block's envelopes overrun its stored size.";
                    return false;
                }

                rewritten[index] = produced;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(plaintext);
            ArrayPool<byte>.Shared.Return(ciphertext);
            ArrayPool<byte>.Shared.Return(tag);
        }

        if (source.Position != header.DataEnd)
        {
            message = "The data region does not end where the table says its blocks do.";
            return false;
        }

        for (var index = 0; index < count; index++)
        {
            BinaryPrimitives.WriteInt32BigEndian(
                table.AsSpan(TablePrefixBytes + (index * BlockEntryBytes) + 4, 4), rewritten[index]);
        }

        destination.Write(table, 0, table.Length);
        var total = destination.Position;
        destination.Seek(header.SizeOffset, SeekOrigin.Begin);
        Span<byte> totalBytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(totalBytes, total);
        destination.Write(totalBytes);
        destination.Seek(0, SeekOrigin.End);
        destination.Flush();
        message = string.Empty;
        return true;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A staging file left behind is harmless; the next export does not read it.
        }
    }

    private static bool IsHex(string text)
    {
        foreach (var ch in text)
        {
            if (HexValue(ch) < 0)
            {
                return false;
            }
        }

        return true;
    }

    private static int HexValue(char ch) => ch switch
    {
        >= '0' and <= '9' => ch - '0',
        >= 'a' and <= 'f' => ch - 'a' + 10,
        >= 'A' and <= 'F' => ch - 'A' + 10,
        _ => -1
    };

    private readonly record struct Header(
        int HeaderEnd,
        int SizeOffset,
        int FlagsOffset,
        int Flags,
        int CompressedInfoBytes,
        int UncompressedInfoBytes,
        int InfoOffset,
        int DataStart,
        int DataEnd);

    /// <summary>The plaintext header facts, read the same way the bundle reader reads them.</summary>
    private static Header? ReadHeader(Stream stream, long fileLength)
    {
        Span<byte> head = stackalloc byte[12];
        if (!Fill(stream, head) || !head[..8].SequenceEqual(Signature))
        {
            return null;
        }

        var version = BinaryPrimitives.ReadInt32BigEndian(head[8..12]);
        if (version is < 6 or > 8)
        {
            return null;
        }

        if (!SkipText(stream) || !SkipText(stream))
        {
            return null;
        }

        Span<byte> tail = stackalloc byte[20];
        if (!Fill(stream, tail))
        {
            return null;
        }

        var sizeOffset = (int)stream.Position - 20;
        var compressedInfo = BinaryPrimitives.ReadInt32BigEndian(tail[8..12]);
        var uncompressedInfo = BinaryPrimitives.ReadInt32BigEndian(tail[12..16]);
        var flags = BinaryPrimitives.ReadInt32BigEndian(tail[16..20]);
        var headerEnd = (int)stream.Position;
        if (compressedInfo <= 0 || compressedInfo > MaxTableBytes || uncompressedInfo <= 0)
        {
            return null;
        }

        var tableAtEnd = (flags & TableAtEndFlag) != 0;
        var infoOffset = tableAtEnd ? fileLength - compressedInfo : Aligned(headerEnd);
        var dataStart = tableAtEnd ? Aligned(headerEnd) : Aligned(infoOffset + (long)compressedInfo);
        var dataEnd = tableAtEnd ? infoOffset : fileLength;
        if (infoOffset < headerEnd || infoOffset + (long)compressedInfo > fileLength ||
            dataStart > dataEnd || dataEnd > int.MaxValue)
        {
            return null;
        }

        return new Header(
            headerEnd, sizeOffset, sizeOffset + 16, flags, compressedInfo, uncompressedInfo,
            (int)infoOffset, (int)dataStart, (int)dataEnd);
    }

    /// <summary>Skips one NUL-terminated header string, bounded so a corrupt file cannot spin here.</summary>
    private static bool SkipText(Stream stream)
    {
        for (var index = 0; index < 256; index++)
        {
            var value = stream.ReadByte();
            if (value < 0)
            {
                return false;
            }

            if (value == 0)
            {
                return true;
            }
        }

        return false;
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

    private static int Aligned(int position) => (position + Alignment - 1) / Alignment * Alignment;

    private static long Aligned(long position) => (position + Alignment - 1) / Alignment * Alignment;
}

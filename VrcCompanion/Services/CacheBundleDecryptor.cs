using System;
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
/// blocks now have, which is the bundle VRChat's client and this app's reader expect.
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
    /// Decrypts one cache file into a bundle a restore can read. False with a reason when the file
    /// is not encrypted, its table cannot be read, or the key does not authenticate it.
    /// </summary>
    public static bool TryDecrypt(string? sourcePath, byte[] key, out byte[] bundle, out string message)
    {
        bundle = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            message = "No cache file was chosen.";
            return false;
        }

        if (key.Length is < MinKeyBytes or > MaxKeyBytes || key.Length % 8 != 0)
        {
            message = "A GCM key is 16, 24 or 32 bytes.";
            return false;
        }

        byte[] file;
        try
        {
            var info = new FileInfo(sourcePath);
            if (info.Length < MinFileBytes || info.Length > int.MaxValue)
            {
                message = "That file's size is not one a bundle can have.";
                return false;
            }

            file = File.ReadAllBytes(sourcePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            message = $"The file could not be read: {ex.Message}";
            return false;
        }

        var header = ReadHeader(file);
        if (header is null)
        {
            message = "This is not a UnityFS bundle.";
            return false;
        }

        var plan = header.Value;
        if ((plan.Flags & EncryptionFlag) == 0)
        {
            message = "This bundle is not GCM-encrypted, so there is nothing to open.";
            return false;
        }

        var table = AvatarBundleReader.DecodeBlock(
            file.AsSpan(plan.InfoOffset, plan.CompressedInfoBytes).ToArray(),
            plan.UncompressedInfoBytes,
            plan.Flags & TableCodecMask);
        if (table is null || table.Length < TablePrefixBytes)
        {
            message = "The bundle's block table could not be decoded.";
            return false;
        }

        var count = BinaryPrimitives.ReadInt32BigEndian(table.AsSpan(16, 4));
        if (count is <= 0 or > MaxBlocks || TablePrefixBytes + (count * BlockEntryBytes) > table.Length)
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

        // Every block's envelopes in turn: the plaintext is that block's compressed bytes, and the
        // number of envelopes is however many its stored size's framing says it carried.
        var plaintext = new byte[plan.DataEnd - plan.DataStart];
        var written = 0;
        var rewritten = new int[count];
        var cursor = plan.DataStart;
        using var aes = new AesGcm(key, TagBytes);
        for (var index = 0; index < count; index++)
        {
            var remaining = stored[index];
            var produced = 0;
            while (remaining > 0)
            {
                if (cursor + EnvelopeOverhead > plan.DataEnd)
                {
                    message = "The data region ends inside a block's envelopes.";
                    return false;
                }

                var nonce = file.AsSpan(cursor, NonceBytes);
                var length = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(cursor + NonceBytes, LengthBytes));
                if (length <= 0 || length > MaxEnvelopePlaintext)
                {
                    message = $"An envelope's length ({length}) is not one a block can carry.";
                    return false;
                }

                var cipherStart = cursor + NonceBytes + LengthBytes;
                if (cipherStart + length + TagBytes > plan.DataEnd)
                {
                    message = "An envelope overruns the data region.";
                    return false;
                }

                try
                {
                    aes.Decrypt(
                        nonce,
                        file.AsSpan(cipherStart, length),
                        file.AsSpan(cipherStart + length, TagBytes),
                        plaintext.AsSpan(written, length));
                }
                catch (CryptographicException)
                {
                    message = "The key did not authenticate this bundle.";
                    return false;
                }

                written += length;
                produced += length;
                remaining -= EnvelopeOverhead + length;
                cursor = cipherStart + length + TagBytes;
            }

            if (remaining != 0)
            {
                message = "A block's envelopes overrun its stored size.";
                return false;
            }

            rewritten[index] = produced;
        }

        if (cursor != plan.DataEnd)
        {
            message = "The data region does not end where the table says its blocks do.";
            return false;
        }

        bundle = Rebuild(file, plan, table, rewritten, plaintext.AsSpan(0, written));
        message = string.Empty;
        return true;
    }

    /// <summary>
    /// The bundle as it is once decrypted: the same header with the flag and the table's codec
    /// cleared, its data region plain, and the table at the end describing the plain blocks.
    /// </summary>
    private static byte[] Rebuild(
        byte[] file, Header plan, byte[] table, int[] rewritten, ReadOnlySpan<byte> plaintext)
    {
        var newTable = table.ToArray();
        for (var index = 0; index < rewritten.Length; index++)
        {
            BinaryPrimitives.WriteInt32BigEndian(
                newTable.AsSpan(TablePrefixBytes + (index * BlockEntryBytes) + 4, 4), rewritten[index]);
        }

        var headerBytes = file.AsSpan(0, plan.HeaderEnd).ToArray();
        var flags = (plan.Flags & ~EncryptionFlag & ~TableCodecMask) | TableAtEndFlag;
        BinaryPrimitives.WriteInt32BigEndian(headerBytes.AsSpan(plan.FlagsOffset, 4), flags);
        BinaryPrimitives.WriteInt32BigEndian(headerBytes.AsSpan(plan.SizeOffset + 8, 4), newTable.Length);
        BinaryPrimitives.WriteInt32BigEndian(headerBytes.AsSpan(plan.SizeOffset + 12, 4), newTable.Length);

        using var output = new MemoryStream(headerBytes.Length + plaintext.Length + newTable.Length + Alignment);
        output.Write(headerBytes);

        // The data region starts on a 16-byte boundary, exactly as the table-at-end flag tells a
        // reader to look for it.
        while (output.Position % Alignment != 0)
        {
            output.WriteByte(0);
        }

        output.Write(plaintext);
        output.Write(newTable);

        var bundle = output.ToArray();
        BinaryPrimitives.WriteInt64BigEndian(bundle.AsSpan(plan.SizeOffset, 8), bundle.Length);
        return bundle;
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
    private static Header? ReadHeader(ReadOnlySpan<byte> file)
    {
        if (file.Length < MinFileBytes || !file[..8].SequenceEqual(Signature))
        {
            return null;
        }

        var version = BinaryPrimitives.ReadInt32BigEndian(file[8..12]);
        if (version is < 6 or > 8)
        {
            return null;
        }

        var cursor = SkipText(file, SkipText(file, 12));
        if (cursor + 20 > file.Length)
        {
            return null;
        }

        var sizeOffset = cursor;
        var compressedInfo = BinaryPrimitives.ReadInt32BigEndian(file[(sizeOffset + 8)..]);
        var uncompressedInfo = BinaryPrimitives.ReadInt32BigEndian(file[(sizeOffset + 12)..]);
        var flags = BinaryPrimitives.ReadInt32BigEndian(file[(sizeOffset + 16)..]);
        var headerEnd = sizeOffset + 20;
        if (compressedInfo <= 0 || uncompressedInfo <= 0)
        {
            return null;
        }

        var tableAtEnd = (flags & TableAtEndFlag) != 0;
        var infoOffset = tableAtEnd ? file.Length - compressedInfo : Aligned(headerEnd);
        var dataStart = tableAtEnd ? Aligned(headerEnd) : Aligned(infoOffset + compressedInfo);
        var dataEnd = tableAtEnd ? infoOffset : file.Length;
        if (infoOffset < headerEnd || infoOffset + compressedInfo > file.Length || dataStart > dataEnd)
        {
            return null;
        }

        return new Header(headerEnd, sizeOffset, sizeOffset + 16, flags, compressedInfo,
            uncompressedInfo, infoOffset, dataStart, dataEnd);
    }

    /// <summary>Skips one NUL-terminated header string, bounded so a corrupt file cannot spin here.</summary>
    private static int SkipText(ReadOnlySpan<byte> file, int cursor)
    {
        var limit = Math.Min(file.Length, cursor + 256);
        while (cursor < limit && file[cursor] != 0)
        {
            cursor++;
        }

        return Math.Min(cursor + 1, file.Length);
    }

    private static int Aligned(int position) => (position + Alignment - 1) / Alignment * Alignment;
}

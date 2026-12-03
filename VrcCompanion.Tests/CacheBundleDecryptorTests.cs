using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using VrcCompanion.Services;
using Xunit;

namespace VrcCompanion.Tests;

/// <summary>
/// VRChat's cache bundles keep their header and block table in the clear and encrypt only the data
/// region, as a run of [12B nonce][4B LE length][ciphertext][16B tag] envelopes. The decryptor is
/// checked against bundles built here the same way: what it must produce is a UnityFS file whose
/// flag is gone, whose blocks decode to the original data, and whose prefab path still names the
/// avatar it was built for.
/// </summary>
public sealed class CacheBundleDecryptorTests : IDisposable
{
    private const string AvatarId = "avtr_36561a31-ba9b-4774-8912-51693cf5ba1d";

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "VrcCompanionDecryptorTests",
        Guid.NewGuid().ToString("N"));

    private readonly byte[] _key = SHA256.HashData(Encoding.UTF8.GetBytes("kawaii cache key"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch (IOException)
        {
            // A scratch folder that cannot be removed is not a test failure.
        }
    }

    [Fact]
    public void TheEnvelopesAreOpenedAndTheGcmFlagIsCleared()
    {
        var written = WriteBundle("one", AvatarId, 19, _key, extraBytes: 0, encrypted: true);

        Assert.True(CacheBundleDecryptor.TryDecrypt(written.Path, _key, out var bundle, out var message), message);
        Assert.Equal(0, ReadFlags(bundle) & CacheBundleDecryptor.EncryptionFlag);

        var output = Path.Combine(_directory, "one.vrca");
        File.WriteAllBytes(output, bundle);

        var info = AvatarBundleReader.Inspect(output, out var decoded);
        Assert.NotNull(info);
        Assert.False(info!.IsEncrypted);
        Assert.Equal(AvatarId, info.AvatarId);
        Assert.Equal("PC", info.Platform);
        Assert.Equal(written.Body, decoded);
    }

    [Fact]
    public void ABlockThatSpansSeveralEnvelopesIsRebuiltAtItsPlainSize()
    {
        // 150,112 bytes of body is three envelopes (65,536 + 65,536 + the rest), so the block's
        // stored size carries 96 bytes of framing that the rewrite has to take back out.
        var written = WriteBundle("big", AvatarId, 19, _key, extraBytes: 150_000, encrypted: true);

        Assert.True(CacheBundleDecryptor.TryDecrypt(written.Path, _key, out var bundle, out var message), message);

        var output = Path.Combine(_directory, "big.vrca");
        File.WriteAllBytes(output, bundle);
        var info = AvatarBundleReader.Inspect(output, out var decoded);
        Assert.Equal(AvatarId, info!.AvatarId);
        Assert.Equal(written.Body.Length, decoded.Length);
        Assert.Equal(written.Body, decoded);
    }

    [Fact]
    public void EachOfTwoBlocksGetsItsOwnEnvelopesBack()
    {
        // Two blocks, each with its own envelopes: the walk has to stop at the first block's stored
        // size and start the second block there, or the second block's plaintext is shifted.
        var body = BuildBody(AvatarId, 19);
        var split = body.Length / 2;
        var first = body.AsSpan(0, split).ToArray();
        var second = body.AsSpan(split).ToArray();
        var path = WriteRaw("two", new[] { first, second }, _key);

        Assert.True(CacheBundleDecryptor.TryDecrypt(path, _key, out var bundle, out var message), message);

        var output = Path.Combine(_directory, "two.vrca");
        File.WriteAllBytes(output, bundle);
        var info = AvatarBundleReader.Inspect(output, out var decoded);
        Assert.Equal(AvatarId, info!.AvatarId);
        Assert.Equal(body, decoded);
    }

    [Fact]
    public void TheWrongKeyIsRefusedWithoutWritingAnything()
    {
        var written = WriteBundle("wrong", AvatarId, 19, _key, extraBytes: 0, encrypted: true);
        var other = SHA256.HashData(Encoding.UTF8.GetBytes("a different key"));

        Assert.False(CacheBundleDecryptor.TryDecrypt(written.Path, other, out var bundle, out var message));
        Assert.Empty(bundle);
        Assert.Contains("authenticate", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AnUnencryptedBundleIsLeftAlone()
    {
        var written = WriteBundle("plain", AvatarId, 19, _key, extraBytes: 0, encrypted: false);

        Assert.False(CacheBundleDecryptor.TryDecrypt(written.Path, _key, out _, out var message));
        Assert.Contains("not GCM", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AWorldKeyFollowsFromItsId()
    {
        const string worldId = "wrld_7e10376a-29b6-43af-ac5d-6eb72732e90c";

        var expected = SHA256.HashData(
            Encoding.UTF8.GetBytes(worldId + CacheBundleDecryptor.WorldKeySalt));

        Assert.Equal(expected, CacheBundleDecryptor.WorldKey(worldId));
        Assert.Throws<ArgumentException>(() => CacheBundleDecryptor.WorldKey(" "));
    }

    [Fact]
    public void HexAndBase64KeysBothParse()
    {
        Assert.True(CacheBundleDecryptor.TryParseKey(Convert.ToHexString(_key), out var fromHex));
        Assert.Equal(_key, fromHex);

        Assert.True(CacheBundleDecryptor.TryParseKey(Convert.ToBase64String(_key), out var fromBase64));
        Assert.Equal(_key, fromBase64);

        Assert.False(CacheBundleDecryptor.TryParseKey("not a key", out _));
        Assert.False(CacheBundleDecryptor.TryParseKey(string.Empty, out _));
    }

    [Fact]
    public void TheStreamedDecryptWritesTheSameBundleTheBytesVersionDoes()
    {
        // 150,112 bytes of body makes the block span three envelopes, so the streamed walk has to
        // write each one's plaintext in order and patch the same table the bytes version does.
        var written = WriteBundle("streamed", AvatarId, 19, _key, extraBytes: 150_000, encrypted: true);

        Assert.True(CacheBundleDecryptor.TryDecrypt(written.Path, _key, out var expected, out var message), message);

        var output = Path.Combine(_directory, "streamed.vrca");
        Assert.True(CacheBundleDecryptor.TryDecryptTo(written.Path, output, _key, out message), message);
        Assert.Equal(expected, File.ReadAllBytes(output));
    }

    [Fact]
    public void ARefusedStreamedDecryptLeavesNoFile()
    {
        var written = WriteBundle("refused", AvatarId, 19, _key, extraBytes: 0, encrypted: true);
        var other = SHA256.HashData(Encoding.UTF8.GetBytes("a different key"));
        var output = Path.Combine(_directory, "refused.vrca");

        Assert.False(CacheBundleDecryptor.TryDecryptTo(written.Path, output, other, out var message));
        Assert.Contains("authenticate", message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(output));
    }

    private static byte[] BuildBody(string avatarId, int platform)
    {
        var body = new MemoryStream();
        body.Write(new byte[48]);

        var header = body.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(8, 4), 22);   // SerializedFile version
        header[16] = 0;                                                  // body is little-endian
        body.Position = 0;
        body.Write(header);

        body.Write(Encoding.ASCII.GetBytes("2022.3.22f1\0"));
        var platformBytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(platformBytes, platform);
        body.Write(platformBytes);
        body.Write(Encoding.ASCII.GetBytes($"assets/prefab-id-v1_{avatarId}_1234.prefab"));
        return body.ToArray();
    }

    private TestBundle WriteBundle(
        string name, string avatarId, int platform, byte[] key, int extraBytes, bool encrypted)
    {
        var body = BuildBody(avatarId, platform);
        if (extraBytes > 0)
        {
            Array.Resize(ref body, body.Length + extraBytes);
        }

        var path = Path.Combine(_directory, name, "0", "__data");
        var data = encrypted ? Encrypt(body, key) : body;
        WriteFile(path, new[] { new Block(body, data) }, encrypted);
        return new TestBundle(path, body);
    }

    /// <summary>Two blocks, each encrypted into its own envelopes, written as one data region.</summary>
    private string WriteRaw(string name, byte[][] blocks, byte[] key)
    {
        var described = new List<Block>(blocks.Length);
        foreach (var block in blocks)
        {
            described.Add(new Block(block, Encrypt(block, key)));
        }

        var path = Path.Combine(_directory, name, "0", "__data");
        WriteFile(path, described, encrypted: true);
        return path;
    }

    private static void WriteFile(string path, IReadOnlyList<Block> blocks, bool encrypted)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var data = new MemoryStream();
        var table = new MemoryStream();
        table.Write(new byte[16]);                                       // data hash
        WriteBigEndian(table, blocks.Count);

        foreach (var block in blocks)
        {
            WriteBigEndian(table, block.Uncompressed.Length);
            WriteBigEndian(table, block.Stored.Length);
            table.Write(new byte[] { 0, 0 });                            // codec none
            data.Write(block.Stored);
        }

        WriteBigEndian(table, 0);                                        // no directory nodes

        var file = new MemoryStream();
        file.Write("UnityFS\0"u8);
        WriteBigEndian(file, 6);
        file.Write(Encoding.ASCII.GetBytes("2022.3.22f1\0"));
        file.Write(Encoding.ASCII.GetBytes("0\0"));
        WriteBigEndian(file, 0, 8);                                      // total size, not read back
        WriteBigEndian(file, (int)table.Length);
        WriteBigEndian(file, (int)table.Length);
        WriteBigEndian(file, (encrypted ? CacheBundleDecryptor.EncryptionFlag : 0) | 0x80);
        PadTo(file, 16);
        file.Write(data.ToArray());
        file.Write(table.ToArray());

        File.WriteAllBytes(path, file.ToArray());
    }

    /// <summary>The bundle's dataflags, read straight out of the header the same way a reader does.</summary>
    private static int ReadFlags(byte[] bundle)
    {
        var cursor = 12;
        while (bundle[cursor] != 0)
        {
            cursor++;
        }

        cursor++;
        while (bundle[cursor] != 0)
        {
            cursor++;
        }

        cursor++;
        return BinaryPrimitives.ReadInt32BigEndian(bundle.AsSpan(cursor + 16, 4));
    }

    private static byte[] Encrypt(byte[] plain, byte[] key)
    {
        using var aes = new AesGcm(key, 16);
        var output = new MemoryStream();
        Span<byte> size = stackalloc byte[4];
        for (var offset = 0; offset < plain.Length; offset += CacheBundleDecryptor.MaxEnvelopePlaintext)
        {
            var length = Math.Min(CacheBundleDecryptor.MaxEnvelopePlaintext, plain.Length - offset);
            var chunk = plain.AsSpan(offset, length);
            var nonce = RandomNumberGenerator.GetBytes(12);
            var ciphertext = new byte[length];
            var tag = new byte[16];
            aes.Encrypt(nonce, chunk, ciphertext, tag);

            output.Write(nonce);
            BinaryPrimitives.WriteInt32LittleEndian(size, length);
            output.Write(size);
            output.Write(ciphertext);
            output.Write(tag);
        }

        return output.ToArray();
    }

    private static void WriteBigEndian(Stream stream, int value, int width = 4)
    {
        Span<byte> buffer = stackalloc byte[width];
        if (width == 8)
        {
            BinaryPrimitives.WriteInt64BigEndian(buffer, value);
        }
        else
        {
            BinaryPrimitives.WriteInt32BigEndian(buffer, value);
        }

        stream.Write(buffer);
    }

    private static void PadTo(Stream stream, int alignment)
    {
        while (stream.Position % alignment != 0)
        {
            stream.WriteByte(0);
        }
    }

    private sealed record TestBundle(string Path, byte[] Body);

    private sealed record Block(byte[] Uncompressed, byte[] Stored);
}

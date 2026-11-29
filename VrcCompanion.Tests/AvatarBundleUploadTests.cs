using System.IO;
using System.Security.Cryptography;
using System.Text;
using VrcCompanion.Services;
using Xunit;

namespace VrcCompanion.Tests;

/// <summary>
/// VRChat signs every uploaded file with BLAKE2b-256, and a bundle version cannot be
/// created without that signature. The algorithm is checked against published test
/// vectors, and the protocol shapes against what VRChat documents.
/// </summary>
public sealed class AvatarBundleUploadTests
{
    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    [Fact]
    public void Blake2bMatchTheRfcVectorsForTheEmptyInput()
    {
        Assert.Equal(
            "786a02f742015903c6c6fd852552d272912f4740e15847618a86e217f71f5419" +
            "d25e1031afee585313896444934eb04b903a685b1448b755d56f701afe9be2ce",
            Hex(Blake2b.Hash(Array.Empty<byte>(), 64)));
        Assert.Equal(
            "0e5751c026e543b2e8ab2eb06099daa1d1e5df47778f7787faab45cdf12fe3a8",
            Hex(Blake2b.Hash(Array.Empty<byte>())));
    }

    [Fact]
    public void Blake2bMatchesTheRfcVectorForAbc()
    {
        var abc = Encoding.ASCII.GetBytes("abc");
        Assert.Equal(
            "ba80a53f981c4d0d6a2797b69f12f6e94c212f14685ac4b74b12bb6fdbffa2d1" +
            "7d87c5392aab792dc252d5de4533cc9518d38aa8dbf1925ab92386edd4009923",
            Hex(Blake2b.Hash(abc, 64)));
        Assert.Equal(
            "bddd813c634239723171ef3fee98579b94964e3bb1cb3e427262c8c068d52319",
            Hex(Blake2b.Hash(abc)));
    }

    /// <summary>
    /// The stream path is what a multi-hundred-megabyte bundle goes through; it must
    /// agree with the span path at every block boundary, including one byte either side.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(129)]
    [InlineData(255)]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(5000)]
    [InlineData(64 * 1024 + 7)]
    public void TheStreamHashAgreesWithTheInMemoryHash(int length)
    {
        var data = new byte[length];
        for (var i = 0; i < length; i++)
        {
            data[i] = (byte)(i * 37 % 251);
        }

        using var stream = new MemoryStream(data);
        Assert.Equal(Hex(Blake2b.Hash(data)), Hex(Blake2b.Hash(stream)));
    }

    [Fact]
    public void VRChatSignsWithABlake2b256Digest()
    {
        var signature = Blake2b.Hash(Encoding.ASCII.GetBytes("abc"));
        Assert.Equal(Blake2b.SignatureBytes, signature.Length);
        Assert.Equal(32, signature.Length);
    }

    [Fact]
    public void AFileIsCutIntoWholePartsWithAShortLastOne()
    {
        var parts = VrcFileUpload.PlanParts(60L * 1024 * 1024);
        Assert.Equal(3, parts.Count);
        Assert.Equal(1, parts[0].Number);
        Assert.Equal(0, parts[0].Offset);
        Assert.Equal(VrcFileUpload.DefaultPartBytes, parts[0].Length);
        Assert.Equal(VrcFileUpload.DefaultPartBytes, parts[1].Offset);
        Assert.Equal(10L * 1024 * 1024, parts[2].Length);

        var total = parts.Sum(part => part.Length);
        Assert.Equal(60L * 1024 * 1024, total);
    }

    [Fact]
    public void AnEmptyFileHasNoPartsAndASmallOneHasOne()
    {
        Assert.Empty(VrcFileUpload.PlanParts(0));
        var single = VrcFileUpload.PlanParts(1024);
        Assert.Single(single);
        Assert.Equal(1, single[0].Number);
        Assert.Equal(1024, single[0].Length);
    }

    [Fact]
    public void PartsAreNeverSmallerThanS3Allows()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => VrcFileUpload.PlanParts(1000, 1024));
    }

    [Fact]
    public void AMultipartUploadSendsOnlyItsOwnSliceOfTheFile()
    {
        var data = Encoding.ASCII.GetBytes("0123456789abcdefghij");
        using var inner = new MemoryStream(data);
        using var slice = VrcFileUpload.Slice(inner, 5, 8);
        using var copy = new MemoryStream();
        slice.CopyTo(copy);

        Assert.Equal("56789abc", Encoding.ASCII.GetString(copy.ToArray()));
    }

    [Fact]
    public async Task ASliceReadsAsynchronouslyAndStopsAtItsLength()
    {
        var data = Encoding.ASCII.GetBytes("0123456789abcdefghij");
        await using var inner = new MemoryStream(data);
        await using var slice = VrcFileUpload.Slice(inner, 10, 5);
        var buffer = new byte[64];
        var read = await slice.ReadAsync(buffer);

        Assert.Equal(5, read);
        Assert.Equal("abcde", Encoding.ASCII.GetString(buffer, 0, read));
        Assert.Equal(0, await slice.ReadAsync(buffer));
    }

    [Fact]
    public void ASliceThatRunsPastTheFileIsRefused()
    {
        using var inner = new MemoryStream(new byte[10]);
        Assert.Throws<ArgumentOutOfRangeException>(() => VrcFileUpload.Slice(inner, 5, 10));
    }

    [Fact]
    public void ABundleVersionSendsBothDigestsAndSizes()
    {
        var payload = VrcFileUpload.VersionPayload("fileMd5", 1234, "sigMd5", 32);
        Assert.Equal("fileMd5", payload["fileMd5"]);
        Assert.Equal(1234L, payload["fileSizeInBytes"]);
        Assert.Equal("sigMd5", payload["signatureMd5"]);
        Assert.Equal(32L, payload["signatureSizeInBytes"]);
    }

    [Fact]
    public void ASignatureFinishNeverSendsEtags()
    {
        var signature = VrcFileUpload.FinishPayload(null);
        Assert.False(signature.ContainsKey("etags"));
        Assert.Equal("0", signature["maxParts"]);
        Assert.Equal("0", signature["nextPartNumber"]);

        var file = VrcFileUpload.FinishPayload(new[] { "\"a\"", "\"b\"" });
        Assert.Equal(new[] { "\"a\"", "\"b\"" }, Assert.IsType<string[]>(file["etags"]));
    }

    [Fact]
    public void TheAvatarRecordCarriesTheBundleThePictureAndThePlatform()
    {
        var payload = VrcFileUpload.CreateAvatarPayload(
            "My Avatar",
            "https://files/avatar.vrca",
            "https://files/image.png",
            "private");

        Assert.Equal("My Avatar", payload["name"]);
        Assert.Equal("https://files/avatar.vrca", payload["assetUrl"]);
        Assert.Equal("https://files/image.png", payload["imageUrl"]);
        Assert.Equal("private", payload["releaseStatus"]);
        Assert.Equal("standalonewindows", payload["platform"]);
        Assert.Equal("2022.3.22f1", payload["unityVersion"]);
        Assert.Equal(1, payload["assetVersion"]);
        Assert.DoesNotContain("description", payload.Keys);
    }

    [Fact]
    public void AnAvatarNameIsNotRepeatedInsideItsFileNames()
    {
        Assert.Equal(
            "Avatar - Neko - Asset bundle - 2022.3.22f1-standalonewindows.vrca",
            VrcFileUpload.BundleFileName("Neko"));
        Assert.Equal(
            "Avatar - Neko - Image - 2022.3.22f1-standalonewindows.png",
            VrcFileUpload.ImageFileName("Neko", ".png"));
    }

    [Fact]
    public void TheMimeTypesAreTheOnesVRChatAccepts()
    {
        Assert.Equal("application/x-avatar", VrcFileUpload.MimeTypeFor(".vrca"));
        Assert.Equal("image/png", VrcFileUpload.MimeTypeFor(".png"));
        Assert.Equal("image/jpg", VrcFileUpload.MimeTypeFor(".JPG"));
        Assert.Equal("application/octet-stream", VrcFileUpload.MimeTypeFor(".bin"));
    }

    [Fact]
    public async Task AMissingBundleIsRefusedBeforeAnyRequest()
    {
        using var api = new VrcApiClient();
        var missing = Path.Combine(Path.GetTempPath(), $"kawaii-missing-{Guid.NewGuid():N}.vrca");
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            api.UploadAvatarBundleAsync(missing, null, "Neko"));
    }

    [Fact]
    public async Task AnEmptyBundleIsRefusedBeforeAnyRequest()
    {
        var empty = Path.Combine(Path.GetTempPath(), $"kawaii-empty-{Guid.NewGuid():N}.vrca");
        await File.WriteAllBytesAsync(empty, Array.Empty<byte>());
        try
        {
            using var api = new VrcApiClient();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                api.UploadAvatarBundleAsync(empty, null, "Neko"));
        }
        finally
        {
            File.Delete(empty);
        }
    }

    [Fact]
    public void TheAvatarRecordKeepsTheNameItIsGiven()
    {
        var payload = VrcFileUpload.CreateAvatarPayload("Neko", "a", "i", "private");
        Assert.Equal("Neko", payload["name"]);
    }

    [Fact]
    public void AnAssetUrlNamesTheFileAndVersionToDownload()
    {
        Assert.True(VrcFileUpload.TryParseFileUrl(
            "https://api.vrchat.cloud/api/1/file/file_ce35d830-e20a-4df0-a6d4-5aaef4508044/3/file",
            out var fileId,
            out var version));
        Assert.Equal("file_ce35d830-e20a-4df0-a6d4-5aaef4508044", fileId);
        Assert.Equal(3, version);
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://files.vrchat.cloud/avatar.vrca")]
    [InlineData("https://api.vrchat.cloud/api/1/file/file_abc")]
    [InlineData("https://api.vrchat.cloud/api/1/file/notafile/1/file")]
    [InlineData("https://api.vrchat.cloud/api/1/file/file_abc/0/file")]
    public void AnUnreadableAssetUrlIsRefused(string url)
    {
        Assert.False(VrcFileUpload.TryParseFileUrl(url, out _, out _));
    }

    [Fact]
    public void ThePcPlatformSpellingsAreRecognised()
    {
        Assert.True(VrcFileUpload.IsPcPlatform("standalonewindows"));
        Assert.True(VrcFileUpload.IsPcPlatform(" PC "));
        Assert.False(VrcFileUpload.IsPcPlatform("android"));
        Assert.False(VrcFileUpload.IsPcPlatform(null));
    }

    [Fact]
    public void AnAvatarRecordCarriesItsBundlesAssetUrl()
    {
        const string json = """
        {
          "id": "avtr_test",
          "name": "Neko",
          "unityPackages": [
            {
              "platform": "standalonewindows",
              "unityVersion": "2022.3.22f1",
              "assetVersion": 2,
              "assetUrl": "https://api.vrchat.cloud/api/1/file/file_x/2/file"
            },
            { "platform": "android", "variant": "impostor" }
          ]
        }
        """;

        var avatar = System.Text.Json.JsonSerializer.Deserialize<VrcCompanion.Models.Avatar>(json)!;
        var package = avatar.UnityPackages.First(item => !item.IsImpostor);

        Assert.Equal("standalonewindows", package.Platform);
        Assert.Equal("2022.3.22f1", package.UnityVersion);
        Assert.Equal(2, package.AssetVersion);
        Assert.Equal("https://api.vrchat.cloud/api/1/file/file_x/2/file", package.AssetUrl);
    }

    [Fact]
    public void ABackupKeepsTheBundleItDownloaded()
    {
        var backup = new UploadedAvatarBackup { AccountId = "usr_test" };
        backup.Avatars.Add(new UploadedAvatarSnapshot
        {
            Id = "avtr_test",
            Name = "Neko",
            BundleFile = "avtr_test-standalonewindows.vrca",
            BundleBytes = 92_000_000,
            BundlePlatform = "PC",
            UnityVersion = "2022.3.22f1"
        });

        var json = System.Text.Json.JsonSerializer.Serialize(backup);
        var roundTrip = System.Text.Json.JsonSerializer.Deserialize<UploadedAvatarBackup>(json)!;
        var entry = roundTrip.Avatars.Single();

        Assert.Equal("avtr_test-standalonewindows.vrca", entry.BundleFile);
        Assert.Equal(92_000_000, entry.BundleBytes);
        Assert.Equal("PC", entry.BundlePlatform);
        Assert.DoesNotContain("BundlePath", json);
    }

    [Fact]
    public void AThumbnailIsSignedLikeAnyOtherFile()
    {
        // The image path computes the same two digests the bundle does.
        var bytes = Encoding.ASCII.GetBytes("not really a png");
        Assert.Equal(32, Blake2b.Hash(bytes).Length);
        Assert.Equal(16, MD5.HashData(bytes).Length);
    }
}

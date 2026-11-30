using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using VrcCompanion.Services;
using Xunit;

namespace VrcCompanion.Tests;

/// <summary>
/// A restore is not "upload a file and create a record": VRChat compares the id baked into
/// the bundle with the record it is uploaded to, so the picture goes up, the record is
/// created, the bundle is rewritten to that new id, uploaded, and the record is filled in.
/// A restore that stops half-way must not leave a bundle-less avatar on the account.
/// </summary>
public sealed class AvatarBundleRestoreFlowTests
{
    private const string NewAvatarId = "avtr_01234567-89ab-cdef-0123-456789abcdef";
    private const string FixtureId = "avtr_11111111-2222-3333-4444-555555555555";

    private static string Fixture(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static string TempPng()
    {
        var path = Path.Combine(Path.GetTempPath(), "kawaiivrc-restore-" + Guid.NewGuid().ToString("N") + ".png");
        // Only the extension is read before the upload, so any bytes stand in for a picture.
        File.WriteAllBytes(path, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4 });
        return path;
    }

    [Fact]
    public async Task ARestorePutsThePictureFirstThenCreatesRewritesUploadsAndFillsInTheRecord()
    {
        var server = new RestoreServer();
        var picture = TempPng();
        var uploads = Path.Combine(Path.GetTempPath(), "kawaiivrc-restore-" + Guid.NewGuid().ToString("N") + ".vrca");
        try
        {
            using var client = Api(server);

            var result = await client.UploadAvatarBundleAsync(
                Fixture("avatar-bundle-lzma.vrca"),
                picture,
                "Restored Neko",
                "private");

            Assert.Equal(NewAvatarId, result.AvatarId);

            var calls = server.Calls;
            // The picture's upload is the first part started: it happens before any avatar exists.
            var pictureUpload = calls.FindIndex(call => call.EndsWith("/file/start", StringComparison.Ordinal));
            var create = calls.FindIndex(call => call == "POST /api/1/avatars");
            var bundleRecords = calls.FindAll(call => call == "POST /api/1/file");

            // The picture is uploaded before the record exists: creating one needs an image URL.
            Assert.True(pictureUpload >= 0, "the picture was never uploaded");
            Assert.True(pictureUpload < create, "the picture must be uploaded before the avatar is created");

            // Two file records: the picture's and the bundle's. The bundle's comes after the
            // record, because its bytes have to carry the id the record was given.
            Assert.Equal(2, bundleRecords.Count);
            var secondRecord = calls.FindLastIndex(call => call == "POST /api/1/file");
            Assert.True(create < secondRecord, "the bundle must be uploaded after the avatar is created");

            // And the rewrite really happened: the bytes sent to storage decode to the new id.
            Assert.NotNull(server.BundleUploaded);
            File.WriteAllBytes(uploads, server.BundleUploaded!);
            var uploaded = AvatarBundleReader.Read(uploads);
            Assert.Equal(NewAvatarId, uploaded.AvatarId);
            Assert.NotEqual(FixtureId, uploaded.AvatarId);

            // The record is filled in last, with the bundle's URL and the new id in its path.
            var fillIn = calls.FindLastIndex(call => call.StartsWith("PUT /api/1/avatars/", StringComparison.Ordinal));
            Assert.Equal(calls.Count - 1, fillIn);
            Assert.Contains(NewAvatarId, calls[fillIn], StringComparison.Ordinal);
            Assert.Contains("\"assetUrl\"", server.FillInBody, StringComparison.Ordinal);
            Assert.Contains("/1/file", server.FillInBody!, StringComparison.Ordinal);
            Assert.Contains("\"imageUrl\"", server.FillInBody, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(picture);
            File.Delete(uploads);
        }
    }

    [Fact]
    public async Task ANewAvatarRecordCarriesItsOwnPlatformAndTheBundlesUnityBuild()
    {
        // A record created without these takes VRChat's own old default, and the upload is
        // then refused with 418 "Unity version 2018.1.1a1 too old".
        var server = new RestoreServer();
        var picture = TempPng();
        try
        {
            using var client = Api(server);

            await client.UploadAvatarBundleAsync(
                Fixture("avatar-bundle-lzma.vrca"),
                picture,
                "Restored Neko",
                "private");

            Assert.NotNull(server.CreateBody);
            Assert.Contains("\"unityVersion\":\"2019.4.31f1\"", server.CreateBody, StringComparison.Ordinal);
            Assert.Contains("\"platform\":\"standalonewindows\"", server.CreateBody, StringComparison.Ordinal);
            Assert.Contains("\"releaseStatus\":\"private\"", server.CreateBody, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(picture);
        }
    }

    [Fact]
    public async Task ARestoreThatFailsWhileFillingInTheRecordDeletesTheHalfMadeAvatar()
    {
        var server = new RestoreServer(failFillIn: true);
        var picture = TempPng();
        try
        {
            using var client = Api(server);

            await Assert.ThrowsAsync<VrcApiException>(() => client.UploadAvatarBundleAsync(
                Fixture("avatar-bundle-lzma.vrca"),
                picture,
                "Restored Neko",
                "private"));

            // The avatar was created before the failure, so it has to be removed again: a
            // record with no bundle can never be worn and only clutters the account.
            var deleted = server.Calls.FindIndex(call =>
                call == $"DELETE /api/1/avatars/{NewAvatarId}");
            Assert.True(deleted >= 0, "the created avatar was not deleted again");
            Assert.Empty(server.Calls.Skip(deleted + 1).Where(call => call.Contains("avatars", StringComparison.Ordinal)));
        }
        finally
        {
            File.Delete(picture);
        }
    }

    [Fact]
    public void ARewrittenBundleOverTheLimitSaysWhatItGrewToAndWhatTheLimitIs()
    {
        const long mb = 1024 * 1024;
        var message = VrcFileUpload.RewrittenBundleTooLargeMessage(
            190 * mb, 291 * mb, VrcFileUpload.MaxPcBundleBytes, VrcFileUpload.PcPlatform);

        Assert.NotNull(message);
        Assert.Contains("190 MB", message, StringComparison.Ordinal);
        Assert.Contains("291 MB", message, StringComparison.Ordinal);
        Assert.Contains("200 MB", message, StringComparison.Ordinal);
        Assert.Contains("cannot be restored", message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARewrittenBundleThatStillFitsHasNoMessage()
    {
        const long mb = 1024 * 1024;
        Assert.Null(VrcFileUpload.RewrittenBundleTooLargeMessage(60 * mb, 93 * mb, VrcFileUpload.MaxPcBundleBytes));
        Assert.Null(VrcFileUpload.RewrittenBundleTooLargeMessage(1 * mb, 1 * mb, VrcFileUpload.MaxAndroidBundleBytes));
    }

    private static VrcApiClient Api(RestoreServer server)
    {
        var sessions = Path.Combine(Path.GetTempPath(), "vrc-restore-flow-" + Guid.NewGuid().ToString("N"));
        return new VrcApiClient(new SessionStore(sessions), server, server);
    }

    /// <summary>
    /// VRChat's file API and the storage host it hands back, answering the smallest set of
    /// shapes the upload reads: a file record, the file with its versions, a part's upload
    /// URL, the finished URL, the created avatar and the record it is filled into.
    /// </summary>
    private sealed class RestoreServer : HttpMessageHandler
    {
        private readonly bool _failFillIn;
        private int _fileRecords;

        public RestoreServer(bool failFillIn = false) => _failFillIn = failFillIn;

        public List<string> Calls { get; } = new();

        public byte[]? BundleUploaded { get; private set; }

        public string? FillInBody { get; private set; }

        public string? CreateBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;

            if (uri.Host == "storage.test")
            {
                var bytes = request.Content is null
                    ? Array.Empty<byte>()
                    : await request.Content.ReadAsByteArrayAsync(cancellationToken);
                if (bytes.Length > 6 && bytes[0] == (byte)'U' && bytes[1] == (byte)'n')
                {
                    BundleUploaded = bytes;
                }

                Calls.Add($"{request.Method} storage {bytes.Length}");
                var stored = new HttpResponseMessage(HttpStatusCode.OK);
                stored.Headers.ETag = new EntityTagHeaderValue("\"etag\"");
                return stored;
            }

            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Calls.Add($"{request.Method} {path}");

            if (path.EndsWith("/start", StringComparison.Ordinal))
            {
                return Json($"{{\"url\":\"https://storage.test/put/{Calls.Count}\"}}");
            }

            if (path.EndsWith("/finish", StringComparison.Ordinal))
            {
                return Json("{}");
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/file", StringComparison.Ordinal))
            {
                _fileRecords++;
                return Json($"{{\"id\":\"file_{_fileRecords}\"}}");
            }

            if (request.Method == HttpMethod.Post && path.Contains("/file/", StringComparison.Ordinal))
            {
                // Version 0 is the record's own entry; the upload belongs to version 1.
                return Json(
                    "{\"versions\":[{\"version\":0}," +
                    "{\"version\":1,\"file\":{\"category\":\"simple\"},\"signature\":{\"category\":\"simple\"}}]}");
            }

            if (request.Method == HttpMethod.Get && path.Contains("/file/", StringComparison.Ordinal))
            {
                var fileId = path.Split('/').Last();
                return Json($"{{\"versions\":[{{\"version\":1,\"file\":{{\"url\":" +
                            $"\"https://api.vrchat.cloud/api/1/file/{fileId}/1/file\"}}}}]}}");
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/avatars", StringComparison.Ordinal))
            {
                CreateBody = body;
                return Json($"{{\"id\":\"{NewAvatarId}\"}}");
            }

            if (request.Method == HttpMethod.Put && path.Contains("/avatars/", StringComparison.Ordinal))
            {
                FillInBody = body;
                return _failFillIn
                    ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    {
                        Content = new StringContent(
                            "{\"error\":{\"message\":\"Internal Server Error\"}}",
                            Encoding.UTF8,
                            "application/json")
                    }
                    : Json("{}");
            }

            if (request.Method == HttpMethod.Delete && path.Contains("/avatars/", StringComparison.Ordinal))
            {
                return Json("{}");
            }

            return Json("{}");
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
    }
}

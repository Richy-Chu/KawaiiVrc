using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using VrcCompanion.Models;
using VrcCompanion.Services;
using VrcCompanion.ViewModels;
using Xunit;

namespace VrcCompanion.Tests;

/// <summary>
/// The save-bundle buttons used to report only into the page header, which is off-screen
/// while the grid is scrolled, so a refused download looked like a dead button. These
/// pin the card-level answer and the detail popup's choice of folder.
/// </summary>
[Collection(Seams.Collection)]
[ResetSeams]
public class AvatarBundleSaveTests
{
    private const string AvatarId = "avtr_save-note";

    private sealed class RefusingHandler : HttpMessageHandler
    {
        public List<string> Paths { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            Paths.Add(path);
            return Task.FromResult(new HttpResponseMessage(
                path.Contains("/file/", StringComparison.Ordinal)
                    ? HttpStatusCode.Forbidden
                    : HttpStatusCode.NotFound));
        }
    }

    [Fact]
    public async Task TheCardThatWasClickedSaysVRChatRefusedItsBundle()
    {
        var sessionFolder = Path.Combine(Path.GetTempPath(), "vrc-bundle-save-" + Guid.NewGuid().ToString("N"));
        try
        {
            var handler = new RefusingHandler();
            using var api = new VrcApiClient(new SessionStore(sessionFolder), handler);
            var vm = new AvatarViewModel(api);
            var card = new Avatar { Id = AvatarId, Name = "Save Note Neko", AuthorName = "Tester" };
            card.UnityPackages.Add(new AvatarUnityPackage
            {
                Platform = VrcFileUpload.PcPlatform,
                AssetUrl = "https://api.vrchat.cloud/api/1/file/file_test_pc/1/file"
            });
            vm.SeedFavoritesForTests(new[] { card });

            vm.SaveFavoriteBundleCommand.Execute(AvatarId);

            for (var i = 0; i < 300 && vm.IsSavingBundle; i++)
            {
                await Task.Delay(10);
            }

            Assert.False(vm.IsSavingBundle);
            Assert.Equal("VRChat won't share this file", card.BundleSaveNote);
            Assert.Contains("owns it", vm.BundleSaveStatus, StringComparison.Ordinal);
            Assert.Contains(
                handler.Paths,
                path => path.Contains("/file/file_test_pc/", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(sessionFolder))
            {
                Directory.Delete(sessionFolder, true);
            }
        }
    }

    [Fact]
    public async Task AnAvatarWhoseFileVRChatWithholdsSaysSoOnTheCard()
    {
        var handler = new PublicAvatarHandler();
        using var api = new VrcApiClient(null, handler);
        var vm = new AvatarViewModel(api);

        // A community card has no bundles at all, so the click reads the record; the
        // record lists the PC build but without a file URL, which is what VRChat returns
        // for an avatar uploaded by another account.
        var card = new Avatar { Id = AvatarId, Name = "Chiyo SFW 1.0", AuthorName = "Nahvy" };
        vm.SeedFavoritesForTests(new[] { card });

        vm.SaveFavoriteBundleCommand.Execute(AvatarId);

        for (var i = 0; i < 300 && vm.IsSavingBundle; i++)
        {
            await Task.Delay(10);
        }

        Assert.False(vm.IsSavingBundle);
        Assert.Equal("VRChat won't share this file", card.BundleSaveNote);
        Assert.Contains("uploaded it", vm.BundleSaveStatus, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASaveDownloadsTheStandardBundleNotTheScannedCopy()
    {
        // The reader's own library lists the security scan of an upload, not its standard
        // bundle, so a save that trusted the card wrote the scan. The fresh record is what
        // names the standard file, and only that file is downloaded.
        var handler = new DownloadingHandler();
        using var api = new VrcApiClient(null, handler);
        var vm = new AvatarViewModel(api);
        var card = new Avatar { Id = AvatarId, Name = "Standard Save", AuthorName = "Tester" };
        card.UnityPackages.Add(new AvatarUnityPackage
        {
            Platform = VrcFileUpload.PcPlatform,
            Variant = "security",
            AssetUrl = "https://api.vrchat.cloud/api/1/file/file_scan_pc/1/variant/security"
        });
        vm.SeedFavoritesForTests(new[] { card });

        try
        {
            vm.SaveFavoriteBundleCommand.Execute(AvatarId);

            for (var i = 0; i < 300 && vm.IsSavingBundle; i++)
            {
                await Task.Delay(10);
            }

            Assert.False(vm.IsSavingBundle);
            Assert.Contains(handler.Paths, path =>
                path.Contains("/avatars/", StringComparison.Ordinal));
            Assert.Contains(handler.Paths, path =>
                path.Contains("/file/file_pc/3", StringComparison.Ordinal));
            Assert.DoesNotContain(handler.Paths, path =>
                path.Contains("/file/file_scan_pc/", StringComparison.Ordinal));
        }
        finally
        {
            try
            {
                Directory.Delete(AvatarBundleExport.FolderFor(AvatarBundleTarget.Favorites), true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A scratch folder that cannot be removed is not a test failure.
            }
        }
    }

    [Fact]
    public async Task ARecordWithOnlyAScanStillSavesItRatherThanNothing()
    {
        // With no standard bundle named, the scan is the only file VRChat offers for that
        // avatar, so it is saved rather than the click doing nothing.
        var handler = new DownloadingHandler(onlyScan: true);
        using var api = new VrcApiClient(null, handler);
        var vm = new AvatarViewModel(api);
        var card = new Avatar { Id = AvatarId, Name = "Scan Only", AuthorName = "Tester" };
        vm.SeedFavoritesForTests(new[] { card });

        try
        {
            vm.SaveFavoriteBundleCommand.Execute(AvatarId);

            for (var i = 0; i < 300 && vm.IsSavingBundle; i++)
            {
                await Task.Delay(10);
            }

            Assert.False(vm.IsSavingBundle);
            Assert.Contains(handler.Paths, path =>
                path.Contains("/file/file_scan_pc/", StringComparison.Ordinal));
        }
        finally
        {
            try
            {
                Directory.Delete(AvatarBundleExport.FolderFor(AvatarBundleTarget.Favorites), true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A scratch folder that cannot be removed is not a test failure.
            }
        }
    }

    private sealed class DownloadingHandler : HttpMessageHandler
    {
        private readonly bool _onlyScan;

        public DownloadingHandler(bool onlyScan = false) => _onlyScan = onlyScan;

        public List<string> Paths { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            Paths.Add(path);
            if (!path.Contains("/avatars/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(new byte[] { 1, 2, 3, 4 })
                });
            }

            // The fresh record lists both: the scan first, then the standard upload.
            var scan = """
                { "platform": "standalonewindows", "variant": "security",
                  "assetUrl": "https://api.vrchat.cloud/api/1/file/file_scan_pc/1/variant/security" }
                """;
            var standard = """
                , { "platform": "standalonewindows", "variant": "standard",
                  "assetUrl": "https://api.vrchat.cloud/api/1/file/file_pc/3/file" }
                """;
            var json = $$"""
                {
                  "id": "{{AvatarId}}",
                  "name": "Standard Save",
                  "authorId": "usr_me",
                  "authorName": "Tester",
                  "releaseStatus": "private",
                  "unityPackages": [ {{scan}}{{(_onlyScan ? string.Empty : standard)}} ]
                }
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class PublicAvatarHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            const string json = """
                {
                  "id": "avtr_save-note",
                  "name": "Chiyo SFW 1.0",
                  "authorId": "usr_nahvy",
                  "authorName": "Nahvy",
                  "releaseStatus": "public",
                  "unityPackages": [
                    { "platform": "standalonewindows", "unityVersion": "2022.3.22f1" }
                  ]
                }
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }

    [Fact]
    public void TheDetailSaveUsesTheFolderThatAvatarBelongsTo()
    {
        using var api = new VrcApiClient();
        var vm = new AvatarViewModel(api);
        var favourite = new Avatar { Id = "avtr_detail_favourite", Name = "Favourite" };
        vm.SeedFavoritesForTests(new[] { favourite });

        vm.SelectedAvatar = favourite;
        Assert.Equal(AvatarBundleTarget.Favorites, vm.DetailBundleTarget);
        Assert.Contains(
            AvatarBundleExport.TargetName(AvatarBundleTarget.Favorites),
            vm.DetailBundleFolderText,
            StringComparison.Ordinal);

        vm.SelectedAvatar = new Avatar { Id = "avtr_detail_other", Name = "Other" };
        Assert.Equal(AvatarBundleTarget.AvatarSearch, vm.DetailBundleTarget);
        Assert.Contains(
            AvatarBundleExport.TargetName(AvatarBundleTarget.AvatarSearch),
            vm.DetailBundleFolderText,
            StringComparison.Ordinal);
    }
}

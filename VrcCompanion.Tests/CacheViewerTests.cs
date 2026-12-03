using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using VrcCompanion.Models;
using VrcCompanion.Services;
using VrcCompanion.ViewModels;
using Xunit;

namespace VrcCompanion.Tests;

/// <summary>
/// The cache viewer copies a bundle out of VRChat's cache, names it the way a restore reads
/// it, and writes the record beside it. Its own file layout is what a restore depends on: the
/// PC and Quest builds of one avatar have to sit side by side under the same name.
/// </summary>
public sealed class CacheViewerTests : IDisposable
{
    private const string AvatarId = "avtr_36561a31-ba9b-4774-8912-51693cf5ba1d";
    private const string QuestAvatarId = "avtr_1aa97fd6-1efd-4c30-8e37-5eddd2da4c3a";

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "VrcCompanionCacheViewerTests",
        Guid.NewGuid().ToString("N"));

    private readonly string _previousRoot = CacheViewStore.FolderRoot;

    private readonly string _previousCache = CacheViewExporter.CacheRoot;

    public CacheViewerTests()
    {
        CacheViewStore.FolderRoot = Path.Combine(_directory, "cache view");
        CacheViewExporter.CacheRoot = Path.Combine(_directory, "Cache-WindowsPlayer");
    }

    public void Dispose()
    {
        CacheViewStore.FolderRoot = _previousRoot;
        CacheViewExporter.CacheRoot = _previousCache;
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
    public void ACachedPairIsNamedTheWayARestorePairsIt()
    {
        CacheViewStore.EnsureFolders();
        var pc = CacheViewStore.FileNameFor("avatar", AvatarId, "Neko", "Kawaii", "PC");
        var quest = CacheViewStore.FileNameFor("avatar", QuestAvatarId, "Neko", "Kawaii", "Quest");

        // The names the app's own bundle save writes, so the restore finds the other build.
        Assert.Equal("Neko (PC) - Kawaii.vrca", pc);
        Assert.Equal("Neko (Quest) - Kawaii.vrca", quest);

        var pcPath = Path.Combine(CacheViewStore.AvatarFolder, pc);
        var questPath = Path.Combine(CacheViewStore.AvatarFolder, quest);
        File.WriteAllText(pcPath, "pc");
        File.WriteAllText(questPath, "quest");

        Assert.Equal(questPath, AvatarBundleExport.CompanionBundlePath(pcPath));
        Assert.Equal(pcPath, AvatarBundleExport.CompanionBundlePath(questPath));
    }

    [Fact]
    public void ANameWithNoRecordFallsBackToTheIdAndKeepsItsPlatform()
    {
        var named = CacheViewStore.FileNameFor("avatar", AvatarId, string.Empty, string.Empty, "PC");
        Assert.Equal(AvatarId + " (PC).vrca", named);

        var world = CacheViewStore.FileNameFor("world", "wrld_11111111-2222-3333-4444-555555555555", "Kaguya", "Someone", "PC");
        Assert.Equal("Kaguya.vrcw", world);
    }

    [Fact]
    public void TheRecordSurvivesARestart()
    {
        var entry = new CacheViewEntry
        {
            Id = AvatarId,
            Kind = "avatar",
            Name = "261018",
            AuthorName = "黒菊Kurogiku",
            ReleaseStatus = "private",
            ImageUrl = "https://api.vrchat.cloud/api/1/image/file_x/1/512",
            Platform = "PC",
            FileName = "261018 (PC) - 黒菊Kurogiku.vrca",
            FileBytes = 72_500_000,
            DecodedBytes = 69_000_000,
            UnityVersion = "2022.3.22f1",
            Source = @"C:\cache\__data"
        };

        CacheViewStore.Save(entry);
        var loaded = Assert.Single(CacheViewStore.Load());

        // The name is written as the person typed it, not as an escape sequence.
        Assert.Contains("黒菊Kurogiku", File.ReadAllText(CacheViewStore.JsonPathFor(entry)));
        Assert.Equal(entry.Id, loaded.Id);
        Assert.Equal(entry.Name, loaded.Name);
        Assert.Equal(entry.FileName, loaded.FileName);
        Assert.Equal(entry.Platform, loaded.Platform);
        Assert.Equal(entry.FileBytes, loaded.FileBytes);
        Assert.Equal(entry.DecodedBytes, loaded.DecodedBytes);
    }

    [Fact]
    public void APageUsesTheNameTheRecordSavedAndDoesNotResolveItAgain()
    {
        CacheViewStore.EnsureFolders();
        var entry = new CacheViewEntry
        {
            Id = AvatarId,
            Kind = "avatar",
            Name = "Neko",
            AuthorName = "Kawaii",
            Platform = "PC",
            FileName = "Neko (PC) - Kawaii.vrca"
        };

        // The file is held open exclusively: resolving the name again would decode it, which
        // cannot open a locked file, and the card would come back under a suffixed name.
        var path = Path.Combine(CacheViewStore.AvatarFolder, entry.FileName);
        using (new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            var item = new CacheViewItem(entry);

            // The card is built from the record alone, so it shows the name that was saved.
            Assert.Equal(path, item.FilePath);
            Assert.EndsWith("Neko (PC) - Kawaii.vrca", item.FilePath, StringComparison.Ordinal);
            Assert.True(item.FileExists);
        }
    }

    [Fact]
    public async Task ASecondScanContinuesPastTheBundlesAlreadyCopied()
    {
        UbzigHotSwap.ConfiguredPath = null;
        for (var index = 0; index < 3; index++)
        {
            WriteBundle(
                Path.Combine(_directory, "Cache-WindowsPlayer", "s" + index, "0", "__data"),
                $"avtr_0000000{index}-0000-0000-0000-000000000000",
                platform: 19,
                encrypted: false);
        }

        var first = await CacheViewExporter.RunAsync(null, null);
        Assert.Equal(3, first.Files);

        // Nothing new the second time: the three already here are not copied again.
        var second = await CacheViewExporter.RunAsync(null, null);
        Assert.Equal(0, second.Files);
        Assert.Contains("already copied out", second.Message, StringComparison.OrdinalIgnoreCase);

        // A bundle that appears later is still reached, which is what repeated scans never did.
        WriteBundle(
            Path.Combine(_directory, "Cache-WindowsPlayer", "late", "0", "__data"),
            QuestAvatarId,
            platform: 19,
            encrypted: false);
        var third = await CacheViewExporter.RunAsync(null, null);
        Assert.Equal(1, third.Files);
        Assert.Equal(QuestAvatarId, third.Entries[0].Id);

        // A deleted copy is exported again rather than counted as done.
        File.Delete(CacheViewStore.PathOf(first.Entries[0]));
        var fourth = await CacheViewExporter.RunAsync(null, null);
        Assert.Equal(1, fourth.Files);
        Assert.Equal(first.Entries[0].Id, fourth.Entries[0].Id);
    }

    [Fact]
    public async Task AScanThatStopsAtItsCapDoesNotCallTheRestAlreadyCopied()
    {
        // One more than the cap: the first scan takes exactly the cap, and the summary must not
        // count the ones it merely deferred as though they were already in the folder.
        const int total = CacheViewExporter.MaxExportsPerRun + 1;
        for (var index = 0; index < total; index++)
        {
            WriteBundle(
                Path.Combine(_directory, "Cache-WindowsPlayer", "cap", index.ToString(), "__data"),
                $"avtr_{index:00000000}-0000-0000-0000-000000000000",
                platform: 19,
                encrypted: false);
        }

        var first = await CacheViewExporter.RunAsync(null, null);
        Assert.Equal(CacheViewExporter.MaxExportsPerRun, first.Files);
        Assert.DoesNotContain("already", first.Message, StringComparison.OrdinalIgnoreCase);

        // The deferred ones are reached on the next scan, and then the count is honest.
        var second = await CacheViewExporter.RunAsync(null, null);
        Assert.Equal(total - CacheViewExporter.MaxExportsPerRun, second.Files);
        Assert.Contains($"{CacheViewExporter.MaxExportsPerRun} readable bundle(s) were already here",
            second.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnImpostorBuildIsSkippedCountedAndNeverCopiedOut()
    {
        WriteBundle(
            Path.Combine(_directory, "Cache-WindowsPlayer", "real", "0", "__data"),
            AvatarId, platform: 19, encrypted: false);
        WriteBundle(
            Path.Combine(_directory, "Cache-WindowsPlayer", "stand-in", "0", "__data"),
            QuestAvatarId, platform: 19, encrypted: false, impostor: true);

        static Task<Avatar?> Lookup(string id) => Task.FromResult<Avatar?>(new Avatar
        {
            Id = id,
            Name = id == AvatarId ? "Neko" : "Stand-in",
            AuthorName = "Kawaii",
            ImageUrl = "https://api.vrchat.cloud/api/1/file/file_x/1/file"
        });

        var result = await CacheViewExporter.RunAsync(Lookup, null);

        // The real build is copied; the impostor is counted and named in the summary instead.
        Assert.Equal(1, result.Files);
        Assert.Equal(AvatarId, Assert.Single(result.Entries).Id);
        Assert.Single(Directory.GetFiles(CacheViewStore.AvatarFolder, "*.vrca"));
        Assert.Contains("1 impostor build(s) were skipped", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("impostor, PC", result.Entries[0].FileName, StringComparison.Ordinal);

        // It is still listed, with the record's name and picture, and nothing written for it.
        var skipped = Assert.Single(result.Skipped);
        Assert.Equal(QuestAvatarId, skipped.Id);
        Assert.Equal("Stand-in", skipped.Name);
        Assert.Contains("file_x", skipped.ImageUrl, StringComparison.Ordinal);
        Assert.Equal(QuestAvatarId, result.Skipped[0].Id);
        Assert.DoesNotContain(result.Entries, entry => entry.Id == QuestAvatarId);

        // The page shows the skipped row and only the real card, over the same folder.
        var page = new CacheViewerViewModel { AvatarLookup = Lookup };
        await page.ScanAsync();
        Assert.True(page.HasSkipped);
        Assert.Single(page.Page.Items);
        var listed = Assert.Single(page.Skipped);
        Assert.Equal("Stand-in", listed.Title);
        Assert.True(listed.HasPicture);
        Assert.EndsWith("MB", listed.SizeText, StringComparison.Ordinal);
        Assert.Contains("impostor build(s)", page.SkippedHeader, StringComparison.Ordinal);
    }

    [Fact]
    public void AnImpostorCopyAnEarlierScanLeftIsDeleted()
    {
        CacheViewStore.EnsureFolders();
        var entry = new CacheViewEntry
        {
            Id = AvatarId,
            Kind = "avatar",
            Platform = "PC",
            FileName = "Neko (impostor, PC) - Kawaii.vrca",
            IsImpostor = true
        };
        var file = Path.Combine(CacheViewStore.AvatarFolder, entry.FileName);
        File.WriteAllText(file, "impostor");
        CacheViewStore.Save(entry);

        Assert.Equal(1, CacheViewStore.RemoveImpostorCopies());
        Assert.False(File.Exists(file));
        Assert.Empty(CacheViewStore.Load());

        // A name that is not this store's own folder is never deleted.
        Assert.Equal(0, CacheViewStore.RemoveImpostorCopies());
    }

    [Fact]
    public async Task TheSkippedListIsStillThereWhenThePageIsOpenedAgain()
    {
        WriteBundle(
            Path.Combine(_directory, "Cache-WindowsPlayer", "keep", "0", "__data"),
            AvatarId, platform: 19, encrypted: false);
        WriteBundle(
            Path.Combine(_directory, "Cache-WindowsPlayer", "stand-in", "0", "__data"),
            QuestAvatarId, platform: 19, encrypted: false, impostor: true);

        var first = new CacheViewerViewModel();
        await first.ScanAsync();
        Assert.Equal(QuestAvatarId, Assert.Single(first.Skipped).Build.Id);
        Assert.Contains("1 of 1 impostor build(s)", first.SkippedHeader, StringComparison.Ordinal);
        Assert.Contains("(scanned ", first.SkippedHeader, StringComparison.Ordinal);
        var header = first.SkippedHeader;

        // Leaving the section drops the rows, as it always does.
        first.ReleaseData();
        Assert.False(first.HasSkipped);

        // Opening it again reads the last scan's list off disk: no scan, no cache read, same strip.
        var second = new CacheViewerViewModel();
        await second.EnsureLoadedAsync();
        Assert.True(second.HasSkipped);
        Assert.Equal(QuestAvatarId, Assert.Single(second.Skipped).Build.Id);
        Assert.Equal(header, second.SkippedHeader);
    }

    [Fact]
    public async Task AnEncryptedFileIsListedWithItsSizeTimeAndHeaderAndNeverCopied()
    {
        var path = Path.Combine(
            _directory, "Cache-WindowsPlayer", "3A1965BEB81BACE1",
            "00000000000000000000000001000000", "__data");
        WriteBundle(path, QuestAvatarId, platform: 19, encrypted: true);

        var result = await CacheViewExporter.RunAsync(null, null);
        Assert.Equal(0, result.Files);

        var locked = CacheViewStore.LoadLocked();
        Assert.NotNull(locked);
        Assert.Equal(1, locked!.Total);
        Assert.Equal(new FileInfo(path).Length, locked.TotalBytes);

        var entry = Assert.Single(locked.Builds);
        Assert.Equal(path, entry.Path);
        Assert.Equal("3A1965BEB81BACE1", entry.Folder);
        Assert.True(entry.FileBytes > 0);
        Assert.NotEqual(default, entry.WrittenUtc);
        Assert.Equal("2022.3.22f1", entry.UnityVersion);
        Assert.Equal("0", entry.Revision);
        Assert.Equal(6, entry.BundleVersion);

        // Nothing of it reaches the folders that hold uploadable bundles.
        Assert.Empty(Directory.GetFiles(CacheViewStore.AvatarFolder));
        Assert.Empty(Directory.GetFiles(CacheViewStore.WorldFolder));

        // The page shows it as its own group, and keeps showing it after a reopen.
        var page = new CacheViewerViewModel();
        await page.EnsureLoadedAsync();
        Assert.True(page.HasLocked);
        var item = Assert.Single(page.Locked);
        Assert.EndsWith("MB", item.SizeText, StringComparison.Ordinal);
        Assert.Contains("2022.3.22f1", item.HeaderText, StringComparison.Ordinal);
        Assert.Equal("GCM v6", item.KindText);
        Assert.Equal("3A1965BEB81BACE1", item.FolderText);
        Assert.Contains("1 of 1 file(s)", page.LockedHeader, StringComparison.Ordinal);

        page.ReleaseData();
        Assert.False(page.HasLocked);
        var again = new CacheViewerViewModel();
        await again.EnsureLoadedAsync();
        Assert.Equal(path, Assert.Single(again.Locked).Path);
    }

    [Fact]
    public void ALockedFileThatCannotBeReadIsJustNoGroup()
    {
        CacheViewStore.EnsureFolders();
        File.WriteAllText(CacheViewStore.LockedPath, "] this is not json");

        Assert.Null(CacheViewStore.LoadLocked());
    }

    [Fact]
    public void ASkippedFileThatCannotBeReadIsJustAnEmptyStrip()
    {
        CacheViewStore.EnsureFolders();
        File.WriteAllText(CacheViewStore.SkippedPath, "{ this is not json");

        Assert.Null(CacheViewStore.LoadSkipped());
    }

    [Fact]
    public void ACopyAnOlderScanLeftCannotStandInForTheOtherPlatform()
    {
        var path = Path.Combine(_directory, "cache", "i", "0", "__data");
        WriteBundle(path, AvatarId, platform: 19, encrypted: false, impostor: true);

        var info = AvatarBundleReader.Inspect(path);
        Assert.NotNull(info);
        Assert.True(info!.IsImpostor);

        // The scan writes no such name any more; a file an older build wrote still cannot pair.
        var name = "Neko (impostor, PC) - Kawaii.vrca";

        // A real Quest build beside it is not taken for the other half of one avatar.
        CacheViewStore.EnsureFolders();
        var impostor = Path.Combine(CacheViewStore.AvatarFolder, name);
        var quest = Path.Combine(CacheViewStore.AvatarFolder, "Neko (Quest) - Kawaii.vrca");
        File.WriteAllText(impostor, "impostor");
        File.WriteAllText(quest, "quest");
        Assert.Null(AvatarBundleExport.CompanionBundlePath(impostor));
    }

    [Fact]
    public void ABundleWithItsBlockTableAtTheEndStillGivesItsAvatarId()
    {
        var path = Path.Combine(_directory, "cache", "eof", "0", "__data");
        WriteBundle(path, AvatarId, platform: 19, encrypted: false, tableAtEnd: true);

        // The restore reads this id to decide whether a bundle needs its id swapped; a cache
        // bundle keeps its table at the end, and the reader used to report it as malformed.
        var identity = AvatarBundleReader.Read(path);
        Assert.Equal(AvatarId, identity.AvatarId);
        Assert.Equal("PC", AvatarBundleReader.Inspect(path)!.Platform);
    }

    [Fact]
    public void ABundleIsNamedByItsOwnPrefabPathAndItsOwnTargetPlatform()
    {
        var pcBundle = Path.Combine(_directory, "cache", "a", "b", "__data");
        WriteBundle(pcBundle, AvatarId, platform: 19, encrypted: false);

        var info = AvatarBundleReader.Inspect(pcBundle);
        Assert.NotNull(info);
        Assert.Equal(AvatarId, info!.AvatarId);
        Assert.Equal("PC", info.Platform);
        Assert.False(info.IsEncrypted);
        Assert.True(info.DecodedBytes > 0);
        Assert.True(info.FileBytes > 0);

        var questBundle = Path.Combine(_directory, "cache", "c", "d", "__data");
        WriteBundle(questBundle, QuestAvatarId, platform: 13, encrypted: false);
        Assert.Equal("Quest", AvatarBundleReader.Inspect(questBundle)!.Platform);
    }

    [Fact]
    public void AGcmBundleIsReportedAsUnreadableInsteadOfBeingOpened()
    {
        var path = Path.Combine(_directory, "cache", "e", "f", "__data");
        WriteBundle(path, AvatarId, platform: 19, encrypted: true);

        var info = AvatarBundleReader.Inspect(path);
        Assert.NotNull(info);
        Assert.True(info!.IsEncrypted);
        Assert.Null(info.AvatarId);
        Assert.False(info.IsAvatar);
        Assert.Equal(0, info.DecodedBytes);
    }

    [Fact]
    public async Task AScanCopiesTheReadableBundleOutAndLeavesTheEncryptedOneAlone()
    {
        WriteBundle(Path.Combine(_directory, "Cache-WindowsPlayer", "1", "0", "__data"),
            AvatarId, platform: 19, encrypted: false);
        WriteBundle(Path.Combine(_directory, "Cache-WindowsPlayer", "2", "0", "__data"),
            QuestAvatarId, platform: 13, encrypted: true);

        var result = await CacheViewExporter.RunAsync(
            id => Task.FromResult<Avatar?>(new Avatar
            {
                Id = id,
                Name = "Neko",
                AuthorName = "Kawaii",
                ReleaseStatus = "private",
                ImageUrl = "https://api.vrchat.cloud/api/1/file/file_x/1/file"
            }),
            _ => Task.FromResult<VrcWorld?>(null));

        Assert.Equal(1, result.Files);
        Assert.Equal(1, result.Encrypted);
        var copied = Assert.Single(result.Entries);
        Assert.True(File.Exists(Path.Combine(CacheViewStore.AvatarFolder, "Neko (PC) - Kawaii.vrca")));
        Assert.True(File.Exists(CacheViewStore.JsonPathFor(copied)));
        Assert.Contains("1 GCM-encrypted", result.Message, StringComparison.Ordinal);

        // The page reads the folder back, not the scan's own list.
        var page = new CacheViewerViewModel();
        await page.EnsureLoadedAsync();
        Assert.Single(page.Page.Items);
        Assert.Equal("Neko", page.Page.Items[0].Title);
    }

    [Fact]
    public async Task AnEncryptedAvatarOpensWithTheKeyVrchatIssuesForItsFiles()
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes("issued for this file"));
        WriteBundle(
            Path.Combine(_directory, "Cache-WindowsPlayer", "gcm-avatar", "0", "__data"),
            AvatarId, platform: 19, encrypted: true, key: key);

        await CacheViewExporter.RunAsync(null, null);

        static Task<Avatar?> Lookup(string id) => Task.FromResult<Avatar?>(new Avatar
        {
            Id = id,
            Name = "Neko",
            AuthorName = "Kawaii",
            ImageUrl = "https://api.vrchat.cloud/api/1/file/file_x/1/file"
        });

        var asked = default(string);
        var page = new CacheViewerViewModel
        {
            AvatarLookup = Lookup,
            BundleKeyLookup = (id, _) =>
            {
                asked = id;
                return Task.FromResult<IReadOnlyList<BundleKeyCandidate>>(
                    new[] { new BundleKeyCandidate("PC", "file_x", 1, key) });
            }
        };

        await page.EnsureLoadedAsync();
        var locked = Assert.Single(page.Locked);

        // An avatar id is all that is pasted: VRChat issues that file's key for the signed-in
        // account, so no key has to be dug out of anywhere.
        page.DecryptKey = AvatarId;
        await page.DecryptAsync(locked);

        Assert.Equal(AvatarId, asked);
        Assert.Contains("Wrote", page.DecryptStatus, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(CacheViewStore.AvatarFolder, "*.tmp"));
        Assert.True(File.Exists(Path.Combine(CacheViewStore.AvatarFolder, "Neko (PC) - Kawaii.vrca")));

        // The record and the card carry the opened avatar's own picture.
        var entry = Assert.Single(CacheViewStore.Load());
        Assert.Equal(AvatarId, entry.Id);
        Assert.Equal("avatar", entry.Kind);
        Assert.Contains("file_x", entry.ImageUrl, StringComparison.Ordinal);

        var card = Assert.Single(page.Page.Items);
        Assert.True(card.HasPicture);
        Assert.EndsWith("/api/1/image/file_x/1/512", card.ImageUrl, StringComparison.Ordinal);
        Assert.True(AvatarBundleReader.Inspect(card.FilePath)!.IsAvatar);
    }

    [Fact]
    public async Task AnAvatarWithNoIssuedKeySaysWhyTheFileStaysShut()
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes("kept by the server"));
        WriteBundle(
            Path.Combine(_directory, "Cache-WindowsPlayer", "no-key", "0", "__data"),
            AvatarId, platform: 19, encrypted: true, key: key);

        await CacheViewExporter.RunAsync(null, null);

        var page = new CacheViewerViewModel
        {
            BundleKeyLookup = (_, _) =>
                Task.FromResult<IReadOnlyList<BundleKeyCandidate>>(Array.Empty<BundleKeyCandidate>())
        };

        await page.EnsureLoadedAsync();
        page.DecryptKey = AvatarId;
        await page.DecryptAsync(Assert.Single(page.Locked));

        Assert.Contains("did not issue a key", page.DecryptStatus, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.GetFiles(CacheViewStore.AvatarFolder));
    }

    [Fact]
    public void AnEncryptionKeyIsReadFromTheFileVersionsAnalysisRecord()
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes("analysis"));
        var body = $"{{\"encryptionKey\":\"{Convert.ToBase64String(key)}\"}}";

        Assert.Equal(key, VrcApiClient.ParseEncryptionKey(body));
        Assert.Null(VrcApiClient.ParseEncryptionKey("{\"encryptionKey\":\"\"}"));
        Assert.Null(VrcApiClient.ParseEncryptionKey("{\"success\":true}"));
        Assert.Null(VrcApiClient.ParseEncryptionKey("not json"));
        Assert.Null(VrcApiClient.ParseEncryptionKey(null));
    }

    [Fact]
    public void AnAvatarRecordNamesTheFileEachPlatformsKeyIsIssuedFor()
    {
        var avatar = new Avatar
        {
            Id = AvatarId,
            UnityPackages =
            {
                new AvatarUnityPackage
                {
                    Platform = "standalonewindows",
                    AssetUrl = "https://api.vrchat.cloud/api/1/file/file_pc/3/file"
                },
                new AvatarUnityPackage
                {
                    Platform = "android",
                    AssetUrl = "https://api.vrchat.cloud/api/1/file/file_quest/1/file"
                },
                new AvatarUnityPackage
                {
                    Platform = "android",
                    Variant = "impostor",
                    AssetUrl = "https://api.vrchat.cloud/api/1/file/file_impostor/1/file"
                }
            }
        };

        var refs = CacheBundleKeys.PackageFileRefs(avatar);
        Assert.Equal(2, refs.Count);
        Assert.Equal(("PC", "file_pc", 3), refs[0]);
        Assert.Equal(("Quest", "file_quest", 1), refs[1]);
    }

    [Fact]
    public void AnAvatarRecordAsksAboutItsStandardBundleBeforeTheSecurityVariant()
    {
        // A record names a scanned copy of an upload as its "security" variant, sometimes ahead
        // of the real one. The standard bundle is what the avatar was published as and what a
        // restore can use, so its key is asked for first; the scan is kept behind it because the
        // copy in the cache can be the one VRChat downloaded to analyse.
        var avatar = new Avatar
        {
            Id = AvatarId,
            UnityPackages =
            {
                new AvatarUnityPackage
                {
                    Platform = "standalonewindows",
                    Variant = "security",
                    AssetUrl = "https://api.vrchat.cloud/api/1/file/file_pc_scan/1/variant/security"
                },
                new AvatarUnityPackage
                {
                    Platform = "standalonewindows",
                    Variant = "standard",
                    AssetUrl = "https://api.vrchat.cloud/api/1/file/file_pc/1/file"
                },
                new AvatarUnityPackage
                {
                    Platform = "android",
                    Variant = "security",
                    AssetUrl = "https://api.vrchat.cloud/api/1/file/file_quest_scan/2/variant/security"
                },
                new AvatarUnityPackage
                {
                    Platform = "android",
                    Variant = "standard",
                    AssetUrl = "https://api.vrchat.cloud/api/1/file/file_quest/2/file"
                }
            }
        };

        var refs = CacheBundleKeys.PackageFileRefs(avatar);

        Assert.Equal(
            new[]
            {
                ("PC", "file_pc", 1),
                ("Quest", "file_quest", 2),
                ("PC", "file_pc_scan", 1),
                ("Quest", "file_quest_scan", 2)
            },
            refs);

        // A record that names only the scanned copy still gets that file asked about.
        var scanOnly = new Avatar
        {
            Id = AvatarId,
            UnityPackages =
            {
                new AvatarUnityPackage
                {
                    Platform = "standalonewindows",
                    Variant = "security",
                    AssetUrl = "https://api.vrchat.cloud/api/1/file/file_pc_scan/1/variant/security"
                }
            }
        };

        Assert.Equal(new[] { ("PC", "file_pc_scan", 1) }, CacheBundleKeys.PackageFileRefs(scanOnly));
    }

    [Fact]
    public async Task AnExportedCardShowsTheRecordThumbnailWhenTheFullPictureIsMissing()
    {
        // A world's record can list only its thumbnail; the card's picture came from the full
        // image alone, so the world was drawn as a letter with nothing to look at.
        WriteBundle(
            Path.Combine(_directory, "Cache-WindowsPlayer", "thumb", "0", "__data"),
            AvatarId, platform: 19, encrypted: false);
        WriteBundle(
            Path.Combine(_directory, "Cache-WindowsPlayer", "thumb-world", "0", "__data"),
            "wrld_11111111-2222-3333-4444-555555555555", platform: 19, encrypted: false);

        static Task<Avatar?> AvatarLookup(string id) => Task.FromResult<Avatar?>(new Avatar
        {
            Id = id,
            Name = "Thumbnail Neko",
            AuthorName = "Kawaii",
            ImageUrl = string.Empty,
            ThumbnailImageUrl = "https://api.vrchat.cloud/api/1/file/file_thumb/1/file"
        });

        static Task<VrcWorld?> WorldLookup(string id) => Task.FromResult<VrcWorld?>(new VrcWorld
        {
            Id = id,
            Name = "Thumbnail world",
            AuthorName = "Kawaii",
            ImageUrl = string.Empty,
            ThumbnailImageUrl = "https://api.vrchat.cloud/api/1/file/file_wthumb/1/file"
        });

        var result = await CacheViewExporter.RunAsync(AvatarLookup, WorldLookup);

        var avatar = new CacheViewItem(
            result.Entries.First(entry => !entry.IsWorld));
        Assert.True(avatar.HasPicture);
        Assert.EndsWith("/api/1/image/file_thumb/1/512", avatar.ImageUrl, StringComparison.Ordinal);

        var world = new CacheViewItem(
            result.Entries.First(entry => entry.IsWorld));
        Assert.True(world.HasPicture);
        Assert.EndsWith("/api/1/image/file_wthumb/1/512", world.ImageUrl, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARecordVrchatNoLongerHasSaysSoOnTheCard()
    {
        const string WorldId = "wrld_33333333-4444-5555-6666-777777777777";
        var key = CacheBundleDecryptor.WorldKey(WorldId);
        WriteBundle(
            Path.Combine(_directory, "Cache-WindowsPlayer", "world-gone", "0", "__data"),
            WorldId, platform: 19, encrypted: true, key: key);

        await CacheViewExporter.RunAsync(null, null);

        // The world was deleted on VRChat, so its record answers 404 and there is no picture
        // to show. The card has to say that instead of leaving a blank image and no author.
        var page = new CacheViewerViewModel
        {
            WorldLookup = _ => throw new VrcApiException(404, "World not found")
        };

        await page.EnsureLoadedAsync();
        page.DecryptKey = WorldId;
        await page.DecryptAsync(Assert.Single(page.Locked));

        var entry = Assert.Single(CacheViewStore.Load());
        Assert.Contains("no longer has this world's record", entry.Note, StringComparison.Ordinal);

        var card = Assert.Single(page.Page.Items);
        Assert.True(card.HasNote);
        Assert.Contains("no longer has this world's record", card.NoteText, StringComparison.Ordinal);
        Assert.False(card.HasPicture);
    }

    [Fact]
    public async Task AReadableBundleThatNamesNoAssetIsCountedAndNeverNamedAsAnAvatar()
    {
        // A world's bundle is a scene: it carries no prefab path, so there is no id to record.
        // Reading one as an avatar with no id would stop the whole scan.
        WriteBundle(
            Path.Combine(_directory, "Cache-WindowsPlayer", "scene", "0", "__data"),
            AvatarId, platform: 19, encrypted: false, namesAnAsset: false);

        var result = await CacheViewExporter.RunAsync(null, null);

        Assert.Equal(0, result.Files);
        Assert.Empty(result.Entries);
        Assert.Contains("are not one", result.Message, StringComparison.Ordinal);
        Assert.Contains("No uploadable avatar or world bundle", result.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// One minimal UnityFS archive: a plaintext block holding a SerializedFile header, its
    /// target platform, and the prefab path VRChat stores an avatar's own prefab at. The
    /// encrypted variant sets the GCM flag and its blocks are never asked for.
    /// </summary>
    private static void WriteBundle(string path, string avatarId, int platform, bool encrypted,
        bool tableAtEnd = false, bool impostor = false, byte[]? key = null,
        bool namesAnAsset = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var body = new MemoryStream();
        body.Write(new byte[48]);
        var header = body.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(8, 4), 22);   // SerializedFile version
        header[16] = 0;                                                  // body is little-endian
        body.Position = 0;
        body.Write(header);
        var unityVersion = Encoding.ASCII.GetBytes("2022.3.22f1\0");
        body.Write(unityVersion);
        var platformBytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(platformBytes, platform);
        body.Write(platformBytes);
        if (namesAnAsset)
        {
            body.Write(Encoding.ASCII.GetBytes(
                $"assets/prefab-id-v1_{avatarId}_1234.prefab"));
        }
        if (impostor)
        {
            body.Write(Encoding.ASCII.GetBytes("VRC.Impostors") );
            body.Write(Encoding.ASCII.GetBytes("ImpostorAvatar"));
        }

        var plain = body.ToArray();
        var data = key is null ? plain : Encrypt(plain, key);
        var table = new MemoryStream();
        table.Write(new byte[16]);                                       // data hash
        WriteBigEndian(table, 1);                                        // one block
        WriteBigEndian(table, plain.Length);                             // uncompressed
        WriteBigEndian(table, data.Length);                              // stored, framing included
        table.Write(new byte[] { 0, 0 });                                // codec none
        WriteBigEndian(table, 0);                                        // no directory nodes
        var tableBytes = table.ToArray();

        var file = new MemoryStream();
        file.Write(Encoding.ASCII.GetBytes("UnityFS\0"));
        WriteBigEndian(file, 6);                                         // format version
        file.Write(Encoding.ASCII.GetBytes("2022.3.22f1\0"));
        file.Write(Encoding.ASCII.GetBytes("0\0"));
        WriteBigEndian(file, 0, 8);                                      // total size, not read back
        WriteBigEndian(file, tableBytes.Length);
        WriteBigEndian(file, tableBytes.Length);
        WriteBigEndian(file, (encrypted || key is not null ? 0x400 : 0) | (tableAtEnd ? 0x80 : 0));
        PadTo(file, 16);
        if (tableAtEnd)
        {
            // The data follows the header and the table sits at the very end of the file.
            file.Write(data);
            PadTo(file, 16);
            file.Write(tableBytes);
        }
        else
        {
            file.Write(tableBytes);
            PadTo(file, 16);
            file.Write(data);
        }

        File.WriteAllBytes(path, file.ToArray());
    }

    /// <summary>
    /// The data region the way VRChat's client writes it: one [12B nonce][4B LE length]
    /// [ciphertext][16B tag] envelope per 64 KiB of a block, so the stored size counts 32 bytes
    /// of framing per envelope.
    /// </summary>
    private static byte[] Encrypt(byte[] plain, byte[] key)
    {
        using var aes = new AesGcm(key, 16);
        var output = new MemoryStream();
        var size = new byte[4];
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
        => stream.Write(width == 8
            ? BitConverter.GetBytes((long)value).ReverseBytes()
            : BitConverter.GetBytes(value).ReverseBytes());

    private static void PadTo(Stream stream, int alignment)
    {
        while (stream.Position % alignment != 0)
        {
            stream.WriteByte(0);
        }
    }
}

internal static class CacheViewerTestBytes
{
    public static byte[] ReverseBytes(this byte[] value)
    {
        Array.Reverse(value);
        return value;
    }
}

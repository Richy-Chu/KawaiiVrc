using System.IO;
using System.Text.Json;
using VrcCompanion.Models;
using VrcCompanion.Services;
using Xunit;

namespace VrcCompanion.Tests;

/// <summary>
/// A backup has to be readable without the app, keep both platform builds of one avatar,
/// and restore an avatar that exists on PC and Quest as a single avatar on both.
/// </summary>
public sealed class AvatarBundleRestoreTests
{
    private static UploadedAvatarSnapshot Entry(string id, string name) => new()
    {
        Id = id,
        Name = name
    };

    [Fact]
    public void ABundleIsNamedAfterTheAvatarItsPlatformAndTheAccount()
    {
        var backup = new UploadedAvatarBackup { AccountId = "usr_naming", AccountName = "Kawaii" };
        var entry = Entry("avtr_one", "Neko: Maid?");
        backup.Avatars.Add(entry);

        var pc = AvatarBackupService.ResolveBundlePath(backup, entry, VrcFileUpload.PcPlatform, "Kawaii");
        var quest = AvatarBackupService.ResolveBundlePath(backup, entry, VrcFileUpload.AndroidPlatform, "Kawaii");

        Assert.Equal("Neko Maid (PC) - Kawaii.vrca", Path.GetFileName(pc));
        Assert.Equal("Neko Maid (Quest) - Kawaii.vrca", Path.GetFileName(quest));
        Assert.Equal(AvatarBackupService.FolderFor("usr_naming"), Path.GetDirectoryName(pc));
    }

    [Fact]
    public void TwoAvatarsWithTheSameNameDoNotOverwriteEachOther()
    {
        var backup = new UploadedAvatarBackup { AccountId = "usr_naming2", AccountName = "Kawaii" };
        var first = Entry("avtr_first0001", "Neko");
        var second = Entry("avtr_second002", "Neko");
        backup.Avatars.Add(first);
        backup.Avatars.Add(second);

        var firstPath = AvatarBackupService.ResolveBundlePath(backup, first, VrcFileUpload.PcPlatform, "Kawaii");
        var secondPath = AvatarBackupService.ResolveBundlePath(backup, second, VrcFileUpload.PcPlatform, "Kawaii");
        first.BundleFile = Path.GetFileName(firstPath);

        // The first claim is recorded in the index, so the second has to move aside.
        secondPath = AvatarBackupService.ResolveBundlePath(backup, second, VrcFileUpload.PcPlatform, "Kawaii");

        Assert.NotEqual(Path.GetFileName(firstPath), Path.GetFileName(secondPath));
        Assert.EndsWith(".vrca", secondPath);
    }

    [Fact]
    public void ABundleAlreadyChosenIsReused()
    {
        var backup = new UploadedAvatarBackup { AccountId = "usr_naming3" };
        var entry = Entry("avtr_keep", "Neko");
        entry.BundlePath = Path.Combine("C:\\somewhere", "Neko (PC).vrca");
        backup.Avatars.Add(entry);

        var path = AvatarBackupService.ResolveBundlePath(backup, entry, VrcFileUpload.PcPlatform, "Kawaii");
        Assert.Equal(entry.BundlePath, path);
    }

    [Fact]
    public void TheQuestBuildGoesInItsOwnSlot()
    {
        var backup = new UploadedAvatarBackup { AccountId = "usr_quest" };
        var entry = Entry("avtr_quest", "Neko");
        backup.Avatars.Add(entry);

        AvatarBackupService.SetBundle(backup, entry.Id, "C:\\backups\\Neko (Quest).vrca", VrcFileUpload.AndroidPlatform, "2022.3.22f1", writeIndex: false);
        Assert.False(string.IsNullOrWhiteSpace(entry.QuestBundleFile));
        Assert.True(string.IsNullOrWhiteSpace(entry.BundleFile));

        AvatarBackupService.SetBundle(backup, entry.Id, "C:\\backups\\Neko (PC).vrca", VrcFileUpload.PcPlatform, "2022.3.22f1", writeIndex: false);
        Assert.Equal("Neko (PC).vrca", entry.BundleFile);
        Assert.Equal("Neko (Quest).vrca", entry.QuestBundleFile);
        Assert.Equal("PC", entry.BundlePlatform);
    }

    [Fact]
    public void ABundleSurvivesTheIndexWithBothPlatforms()
    {
        var backup = new UploadedAvatarBackup { AccountId = "usr_json", AccountName = "Kawaii" };
        backup.Avatars.Add(new UploadedAvatarSnapshot
        {
            Id = "avtr_both",
            Name = "Neko",
            BundleFile = "Neko (PC) - Kawaii.vrca",
            BundleBytes = 92_000_000,
            BundlePlatform = "PC",
            UnityVersion = "2022.3.22f1",
            QuestBundleFile = "Neko (Quest) - Kawaii.vrca",
            QuestBundleBytes = 8_500_000,
            QuestUnityVersion = "2022.3.22f1"
        });

        var json = JsonSerializer.Serialize(backup);
        var roundTrip = JsonSerializer.Deserialize<UploadedAvatarBackup>(json)!;
        var entry = roundTrip.Avatars.Single();

        Assert.Equal("Neko (Quest) - Kawaii.vrca", entry.QuestBundleFile);
        Assert.Equal(8_500_000, entry.QuestBundleBytes);
        Assert.Equal("PC", entry.BundlePlatform);
        Assert.Equal("Kawaii", roundTrip.AccountName);
        Assert.Equal(1, roundTrip.BundleCount);
    }

    [Fact]
    public void DeletingARestoredCopyLetsTheSameAccountRestoreItAgain()
    {
        var backup = new UploadedAvatarBackup { AccountId = "usr_source", AccountName = "Kawaii" };
        var entry = new UploadedAvatarSnapshot { Id = "avtr_x", Name = "Neko" };
        backup.Avatars.Add(entry);
        AvatarBackupService.MarkRestoredOn(backup, "avtr_x", "usr_other", writeIndex: false);

        Assert.True(entry.WasRestoredOn("usr_other"));
        Assert.True(AvatarBackupService.ClearRestoredOn(backup, "avtr_x", "usr_other", writeIndex: false));

        Assert.False(entry.WasRestoredOn("usr_other"));
        Assert.Empty(entry.ReuploadedOn ?? new List<string>());
    }

    [Fact]
    public void DeletingTheCopyOnTheBackupsOwnAccountClearsItsLegacyFlag()
    {
        var backup = new UploadedAvatarBackup { AccountId = "usr_source" };
        var entry = new UploadedAvatarSnapshot { Id = "avtr_y", Reuploaded = true };
        backup.Avatars.Add(entry);

        Assert.True(AvatarBackupService.ClearRestoredOn(backup, "avtr_y", "usr_source", writeIndex: false));

        Assert.False(entry.Reuploaded);
        Assert.False(entry.WasRestoredOn("usr_source", "usr_source"));
    }

    [Fact]
    public void ClearingARestoreThatWasNeverRecordedChangesNothing()
    {
        var backup = new UploadedAvatarBackup { AccountId = "usr_source" };
        var entry = new UploadedAvatarSnapshot { Id = "avtr_z" };
        backup.Avatars.Add(entry);

        Assert.False(AvatarBackupService.ClearRestoredOn(backup, "avtr_z", "usr_other", writeIndex: false));
        Assert.False(AvatarBackupService.ClearRestoredOn(backup, "avtr_missing", "usr_other", writeIndex: false));
        Assert.False(entry.Reuploaded);
    }

    [Fact]
    public void AnAvatarOnBothPlatformsIsOneRecordWithTwoBundles()
    {
        var payload = VrcFileUpload.CreateAvatarPayload(
            "Neko",
            "https://files/image.png",
            "private",
            new[]
            {
                new AvatarBundlePackage("https://files/pc.vrca", "2022.3.22f1", VrcFileUpload.PcPlatform),
                new AvatarBundlePackage("https://files/quest.vrca", "2022.3.22f1", VrcFileUpload.AndroidPlatform)
            });

        var packages = Assert.IsType<object[]>(payload["unityPackages"]);
        Assert.Equal(2, packages.Length);
        var quest = Assert.IsType<Dictionary<string, object>>(packages[1]);
        Assert.Equal("android", quest["platform"]);
        Assert.Equal("https://files/quest.vrca", quest["assetUrl"]);
        Assert.Equal("Neko", payload["name"]);
        Assert.DoesNotContain("platform", payload.Keys);
    }

    [Fact]
    public void EachExtraPlatformIsAttachedWithItsOwnBundlePayload()
    {
        var payload = VrcFileUpload.CreatePlatformPackagePayload(
            new AvatarBundlePackage("https://files/quest.vrca", "2022.3.22f1", VrcFileUpload.AndroidPlatform));

        Assert.Equal("android", payload["platform"]);
        Assert.Equal("https://files/quest.vrca", payload["assetUrl"]);
        Assert.Equal("2022.3.22f1", payload["unityVersion"]);
        Assert.Equal(1, payload["assetVersion"]);
        Assert.DoesNotContain("name", payload.Keys);
    }

    [Fact]
    public void AFavouriteCardSavesIntoItsOwnFolderWithTheBackupNaming()
    {
        var path = AvatarBundleExport.PathFor(
            AvatarBundleTarget.Favorites, "avtr_1234", "Neko: Maid?", "Kawaii", VrcFileUpload.PcPlatform,
            "Richy");

        Assert.Equal("Neko Maid (PC) - Kawaii.vrca", Path.GetFileName(path));
        Assert.Equal(
            AvatarBundleExport.FolderFor(AvatarBundleTarget.Favorites, "Richy"),
            Path.GetDirectoryName(path));

        // "uploaded avatar\vrca\<account>", so a second account keeps its own copies.
        Assert.Contains(
            Path.DirectorySeparatorChar + UploadedAvatarStore.BundleFolderName + Path.DirectorySeparatorChar,
            Path.GetDirectoryName(path));
        Assert.EndsWith("Richy", Path.GetDirectoryName(path));
        Assert.Contains(UploadedAvatarStore.RootFolderName, Path.GetDirectoryName(path));
    }

    [Fact]
    public void ASavedBundleKeepsItsRecordInTheJsonFolderUnderTheSameAccount()
    {
        var path = AvatarBundleExport.PathFor(
            AvatarBundleTarget.Favorites, "avtr_json", "Neko", "Kawaii", VrcFileUpload.PcPlatform, "Richy");
        UploadedAvatarStore.WriteRecord(
            path,
            new Avatar
            {
                Id = "avtr_json",
                Name = "Neko",
                AuthorName = "Kawaii",
                ReleaseStatus = "private"
            },
            VrcFileUpload.PcPlatform);

        try
        {
            var record = UploadedAvatarStore.RecordPathFor(path);
            Assert.Equal(
                Path.Combine(UploadedAvatarStore.RecordFolder("Richy"), "Neko (PC) - Kawaii.json"),
                record);
            Assert.Contains(
                Path.DirectorySeparatorChar + UploadedAvatarStore.RecordFolderName + Path.DirectorySeparatorChar,
                Path.GetDirectoryName(record));

            // Written indented, so it reads as a record rather than one long line.
            var text = File.ReadAllText(record);
            Assert.Contains("\n  \"id\": \"avtr_json\"", text, StringComparison.Ordinal);
            Assert.Contains("\"file\": \"Neko (PC) - Kawaii.vrca\"", text, StringComparison.Ordinal);
        }
        finally
        {
            try
            {
                Directory.Delete(UploadedAvatarStore.RecordFolder("Richy"), true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A scratch folder that cannot be removed is not a test failure.
            }
        }
    }

    [Fact]
    public void ASearchCardSavesIntoTheSearchFolderAndAQuestFileSaysQuest()
    {
        var path = AvatarBundleExport.PathFor(
            AvatarBundleTarget.AvatarSearch, "avtr_1234", "Neko", "Kawaii", VrcFileUpload.AndroidPlatform,
            "Richy");

        Assert.Equal("Neko (Quest) - Kawaii.vrca", Path.GetFileName(path));
        Assert.Contains(
            Path.DirectorySeparatorChar + UploadedAvatarStore.BundleFolderName + Path.DirectorySeparatorChar,
            Path.GetDirectoryName(path));
        Assert.EndsWith("Richy", Path.GetDirectoryName(path));
    }

    [Fact]
    public void AChosenBundleFindsTheOtherPlatformSavedBesideIt()
    {
        var folder = AvatarBundleExport.FolderFor(AvatarBundleTarget.AvatarSearch, "Richy");
        Directory.CreateDirectory(folder);
        var pc = Path.Combine(folder, "Pair (PC) - Kawaii.vrca");
        var quest = Path.Combine(folder, "Pair (Quest) - Kawaii.vrca");
        File.WriteAllText(pc, "pc");
        File.WriteAllText(quest, "quest");

        Assert.Equal(quest, AvatarBundleExport.CompanionBundlePath(pc));
        Assert.Equal(pc, AvatarBundleExport.CompanionBundlePath(quest));
        Assert.Null(AvatarBundleExport.CompanionBundlePath(Path.Combine(folder, "Solo (PC) - Kawaii.vrca")));
    }

    [Fact]
    public void TwoAvatarsWithTheSameNameDoNotOverwriteEachOthersSavedBundle()
    {
        var folder = AvatarBundleExport.FolderFor(AvatarBundleTarget.Favorites, "Richy");
        Directory.CreateDirectory(folder);
        var first = AvatarBundleExport.PathFor(
            AvatarBundleTarget.Favorites, "avtr_11111111", "CollideMe", "Kawaii", VrcFileUpload.PcPlatform,
            "Richy");
        File.WriteAllText(first, "not a bundle");

        var second = AvatarBundleExport.PathFor(
            AvatarBundleTarget.Favorites, "avtr_22222222", "CollideMe", "Kawaii", VrcFileUpload.PcPlatform,
            "Richy");

        Assert.Equal("CollideMe (PC) - Kawaii.vrca", Path.GetFileName(first));
        Assert.Equal("CollideMe (PC) - Kawaii - 22222222.vrca", Path.GetFileName(second));
    }

    [Fact]
    public void AQuestOnlyAvatarKeepsTheSingleBundleShape()
    {
        var payload = VrcFileUpload.CreateAvatarPayload(
            "Neko",
            "https://files/image.png",
            "private",
            new[] { new AvatarBundlePackage("https://files/quest.vrca", "2022.3.22f1", VrcFileUpload.AndroidPlatform) });

        Assert.Equal("android", payload["platform"]);
        Assert.Equal("https://files/quest.vrca", payload["assetUrl"]);
        Assert.DoesNotContain("unityPackages", payload.Keys);
    }

    [Theory]
    [InlineData("android")]
    [InlineData(" Quest ")]
    [InlineData("oculus")]
    public void TheQuestPlatformSpellingsAreRecognised(string platform)
    {
        Assert.True(VrcFileUpload.IsAndroidPlatform(platform));
        Assert.False(VrcFileUpload.IsPcPlatform(platform));
        Assert.Equal("Quest", VrcFileUpload.PlatformLabel(platform));
    }

    [Fact]
    public async Task AFavouriteIsSavedNextToTheUploads()
    {
        var accountId = "usr_fav_" + Guid.NewGuid().ToString("N");
        try
        {
            var backup = await AvatarBackupService.SaveAsync(
                accountId,
                new[] { new Avatar { Id = "avtr_upload", Name = "Uploaded" } });

            var saved = await AvatarBackupService.SaveFavoritesAsync(
                backup,
                new[] { new Avatar { Id = "avtr_favorite", Name = "Favourite" } });

            Assert.Equal(1, saved);
            var reloaded = AvatarBackupService.Load(accountId);
            Assert.NotNull(reloaded);
            Assert.Equal("Favourite", reloaded!.Favorites.Single().Name);
            Assert.Equal("avtr_favorite", reloaded.Favorites.Single().Id);
            Assert.Equal("Uploaded", reloaded.Avatars.Single().Name);
        }
        finally
        {
            var folder = AvatarBackupService.FolderFor(accountId);
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AnUploadBodyDeclaresItsLengthInsteadOfGoingChunked()
    {
        // S3 answers 501 "a header you provided implies functionality that is not implemented"
        // (Header: Transfer-Encoding) to a chunked PUT, and a sliced bundle cannot say its size.
        await using var stream = new MemoryStream(new byte[8]);
        using var content = VrcFileUpload.CreateUploadContent(stream, 8);

        // A declared length is what stops HttpClient falling back to a chunked upload.
        Assert.Equal(8, content.Headers.ContentLength);
    }

    [Fact]
    public async Task AWholeFileUploadKeepsItsChecksumAndType()
    {
        await using var stream = new MemoryStream(new byte[8]);
        var md5 = Convert.ToBase64String(System.Security.Cryptography.MD5.HashData(new byte[8]));
        using var content = VrcFileUpload.CreateUploadContent(stream, 8, md5, "application/x-avatar");

        Assert.Equal(md5, Convert.ToBase64String(content.Headers.ContentMD5!));
        Assert.Equal("application/x-avatar", content.Headers.ContentType!.MediaType);
        Assert.Equal(8, content.Headers.ContentLength);
    }

    [Fact]
    public void EveryUploadBodyGoesThroughTheContentThatDeclaresItsLength()
    {
        var source = File.ReadAllText(SourceFile("VrcCompanion", "Services", "VrcApiClient.cs"));

        Assert.DoesNotContain("new StreamContent(", source, StringComparison.Ordinal);
        Assert.Contains("VrcFileUpload.CreateUploadContent(", source, StringComparison.Ordinal);
    }

    private static string SourceFile(params string[] parts)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            var candidate = Path.Combine(new[] { directory.FullName }.Concat(parts).ToArray());
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException(
            $"Could not find {string.Join('/', parts)} above {AppContext.BaseDirectory}.");
    }

    [Fact]
    public void TheUploadTargetsTheLatestVersionNotTheFilesCreationEntry()
    {
        // POST file/{id} answers with the whole file: version 0 is the record's own creation
        // entry, and starting an upload there is refused with "latest version ... : 0, 1".
        const string answer = """
        {
          "id": "file_one",
          "versions": [
            { "created_at": "2019-08-15T11:04:37.910Z", "status": "complete", "version": 0 },
            { "version": 1, "status": "waiting",
              "file": { "category": "multipart" },
              "signature": { "category": "simple" } }
          ]
        }
        """;

        using var document = JsonDocument.Parse(answer);
        var (version, fileCategory, signatureCategory) = VrcFileUpload.LatestVersion(document.RootElement);

        Assert.Equal(1, version);
        Assert.Equal("multipart", fileCategory);
        Assert.Equal("simple", signatureCategory);
    }

    [Fact]
    public void ABareVersionAnswerIsReadAsItStands()
    {
        using var document = JsonDocument.Parse(
            "{ \"version\": 2, \"file\": { \"category\": \"simple\" }, \"signature\": { \"category\": \"simple\" } }");

        var (version, fileCategory, signatureCategory) = VrcFileUpload.LatestVersion(document.RootElement);

        Assert.Equal(2, version);
        Assert.Equal("simple", fileCategory);
        Assert.Equal("simple", signatureCategory);
    }

    [Fact]
    public void TheHighestVersionWinsWhateverOrderTheAnswerLists()
    {
        using var document = JsonDocument.Parse("""
        { "versions": [
            { "version": 2, "file": { "category": "multipart" } },
            { "version": 1, "file": { "category": "simple" } }
        ] }
        """);

        var (version, fileCategory, _) = VrcFileUpload.LatestVersion(document.RootElement);

        Assert.Equal(2, version);
        Assert.Equal("multipart", fileCategory);
    }

    [Fact]
    public void ANameTooLongForVrchatIsCappedWithoutBreakingAnEmoji()
    {
        var name = string.Concat(Enumerable.Repeat("neko ", 20)) + "✨";

        var clean = VrcFileUpload.SanitizeAvatarName(name);

        Assert.True(clean.Length <= VrcFileUpload.MaxAvatarNameLength);
        Assert.False(char.IsHighSurrogate(clean[^1]) || char.IsLowSurrogate(clean[^1]));
        Assert.StartsWith("neko neko", clean);
    }

    [Fact]
    public void InvisibleAndControlCharactersAreRemovedFromAName()
    {
        var clean = VrcFileUpload.SanitizeAvatarName("  Neko\u0000\u200B\u200E  Maid\t \u2028");

        Assert.Equal("Neko Maid", clean);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\u200B\u200E")]
    public void ANameWithNothingVisibleFallsBackToAReadableOne(string name)
    {
        Assert.Equal("Restored avatar", VrcFileUpload.SanitizeAvatarName(name));
    }

    [Fact]
    public void OrdinaryPunctuationAndEmojiStayInAName()
    {
        Assert.Equal("Neko (Maid) ✨ - v2", VrcFileUpload.SanitizeAvatarName("Neko (Maid) ✨ - v2"));
    }

    [Fact]
    public async Task ASavedBackupIsListedForRestoreWithoutAnAccountSession()
    {
        // The account may never be signed in again; the folder is what a restore reads.
        var accountId = "usr_list_" + Guid.NewGuid().ToString("N");
        try
        {
            var backup = await AvatarBackupService.SaveAsync(
                accountId,
                new[] { new Avatar { Id = "avtr_list", Name = "Neko" } },
                accountName: "chebe");

            var path = AvatarBackupService.BundlePathFor(
                accountId, "avtr_list", VrcFileUpload.PcPlatform, "Neko", "chebe");
            await File.WriteAllBytesAsync(path, new byte[8]);
            AvatarBackupService.SetBundle(backup, "avtr_list", path, VrcFileUpload.PcPlatform, "2022.3.22f1");

            var listed = AvatarBackupService.ListBackups()
                .Single(item => item.AccountId == accountId);

            Assert.Equal("chebe", listed.DisplayName);
            Assert.Equal(1, listed.AvatarCount);
            Assert.Equal(1, listed.BundleCount);
        }
        finally
        {
            var folder = AvatarBackupService.FolderFor(accountId);
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public void AnUnreadableBackupFolderDoesNotHideTheOthers()
    {
        var good = "usr_good_" + Guid.NewGuid().ToString("N");
        var broken = "usr_broken_" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(AvatarBackupService.FolderFor(good));
            File.WriteAllText(
                Path.Combine(AvatarBackupService.FolderFor(good), "index.json"),
                $"{{\"accountId\":\"{good}\",\"accountName\":\"Good\",\"avatars\":[{{\"id\":\"avtr_a\",\"bundleFile\":\"a.vrca\"}}]}}");
            Directory.CreateDirectory(AvatarBackupService.FolderFor(broken));
            File.WriteAllText(Path.Combine(AvatarBackupService.FolderFor(broken), "index.json"), "{not json");

            var listed = AvatarBackupService.ListBackups();

            Assert.Contains(listed, item =>
                item.AccountId == good && item.AvatarCount == 1 && item.BundleCount == 1);
            Assert.DoesNotContain(listed, item => item.AccountId == broken);
        }
        finally
        {
            foreach (var accountId in new[] { good, broken })
            {
                var folder = AvatarBackupService.FolderFor(accountId);
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, recursive: true);
                }
            }
        }
    }

    /// <summary>A real UnityFS header: signature, big-endian format, then the editor version.</summary>
    private static byte[] UnityFsHeader(string unityVersion)
    {
        using var stream = new MemoryStream();
        stream.Write("UnityFS\0"u8);
        stream.Write(new byte[] { 0, 0, 0, 6 });
        var text = System.Text.Encoding.ASCII.GetBytes(unityVersion);
        stream.Write(text);
        stream.WriteByte(0);
        stream.Write(text);
        stream.WriteByte(0);
        return stream.ToArray();
    }

    [Fact]
    public void TheBundleHeaderDecidesTheUnityVersionARestoreSends()
    {
        // A hard-coded default describes every restore as the same build. The file itself
        // says which Unity made it, so that is what the avatar record is told.
        var path = Path.Combine(Path.GetTempPath(), "kawaiivrc-" + Guid.NewGuid().ToString("N") + ".vrca");
        try
        {
            File.WriteAllBytes(path, UnityFsHeader("2019.4.31f1"));

            Assert.Equal("2019.4.31f1", VrcFileUpload.ReadBundleUnityVersion(path));
            Assert.Equal("2019.4.31f1", VrcFileUpload.UnityVersionFor(path, "2022.3.22f1"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ARecordedUnityVersionIsUsedWhenTheBundleHasNoReadableHeader()
    {
        Assert.Equal("2022.3.22f1", VrcFileUpload.UnityVersionFor(null, "2022.3.22f1"));
        Assert.Equal(
            VrcFileUpload.DefaultUnityVersion,
            VrcFileUpload.UnityVersionFor(null, string.Empty));
    }

    [Fact]
    public void AFileThatIsNotAUnityBundleDoesNotBecomeAVersion()
    {
        var path = Path.Combine(Path.GetTempPath(), "kawaiivrc-" + Guid.NewGuid().ToString("N") + ".vrca");
        try
        {
            File.WriteAllBytes(path, System.Text.Encoding.ASCII.GetBytes("not a bundle at all"));

            Assert.Null(VrcFileUpload.ReadBundleUnityVersion(path));
            Assert.Equal(
                VrcFileUpload.DefaultUnityVersion,
                VrcFileUpload.UnityVersionFor(path, "not-a-version"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("Neko (Quest) - Kawaii.vrca", "android")]
    [InlineData("Neko (PC) - Kawaii.vrca", "standalonewindows")]
    [InlineData("Avatar - Neko - Asset bundle - 2022.3.22f1-android.vrca", "android")]
    [InlineData("Avatar - Neko - Asset bundle - 2022.3.22f1-standalonewindows.vrca", "standalonewindows")]
    public void ABundleFileNameSaysWhichPlatformItIs(string file, string platform)
    {
        Assert.Equal(platform, VrcFileUpload.PlatformForBundleFile(file));
    }

    [Fact]
    public void ANameWithoutAPlatformKeepsTheFallback()
    {
        Assert.Equal(
            VrcFileUpload.AndroidPlatform,
            VrcFileUpload.PlatformForBundleFile("avatar.vrca", VrcFileUpload.AndroidPlatform));
        Assert.Equal(
            VrcFileUpload.PcPlatform,
            VrcFileUpload.PlatformForBundleFile("avatar.vrca"));
    }

    [Fact]
    public void AnAvatarIsMarkedPerAccountAndStaysInTheBackup()
    {
        // Restoring onto one account must not remove the entry: another account still needs
        // it, and a second run on the same account must not make a duplicate.
        var backup = new UploadedAvatarBackup { AccountId = "usr_marks" };
        backup.Avatars.Add(Entry("avtr_marks", "Neko"));
        var entry = backup.Avatars.Single();

        Assert.True(AvatarBackupService.MarkRestoredOn(backup, "avtr_marks", "usr_a", writeIndex: false));

        Assert.True(entry.WasRestoredOn("usr_a"));
        Assert.False(entry.WasRestoredOn("usr_b"));
        Assert.False(entry.WasRestoredOn(null));
        Assert.Single(backup.Avatars);

        var roundTrip = JsonSerializer.Deserialize<UploadedAvatarBackup>(JsonSerializer.Serialize(backup))!;
        Assert.True(roundTrip.Avatars.Single().WasRestoredOn("usr_a"));
    }

    [Fact]
    public async Task BackingUpAgainKeepsTheBundlesAlreadySaved()
    {
        var accountId = "usr_keep_" + Guid.NewGuid().ToString("N");
        try
        {
            var bundle = AvatarBackupService.FolderFor(accountId);
            Directory.CreateDirectory(bundle);
            var pcPath = AvatarBackupService.BundlePathFor(accountId, "avtr_kept", VrcFileUpload.PcPlatform, "Neko", "Kawaii");
            await File.WriteAllBytesAsync(pcPath, new byte[16]);

            var first = await AvatarBackupService.SaveAsync(
                accountId,
                new[] { new Avatar { Id = "avtr_kept", Name = "Neko" } });
            AvatarBackupService.SetBundle(first, "avtr_kept", pcPath, VrcFileUpload.PcPlatform, "2022.3.22f1");

            var second = await AvatarBackupService.SaveAsync(
                accountId,
                new[] { new Avatar { Id = "avtr_kept", Name = "Neko" } });

            Assert.Equal("Neko (PC) - Kawaii.vrca", second.Avatars.Single().BundleFile);
            Assert.Equal(16, second.Avatars.Single().BundleBytes);
        }
        finally
        {
            var folder = AvatarBackupService.FolderFor(accountId);
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }
}

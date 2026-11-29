using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Data.Sqlite;
using VrcCompanion.Models;
using VrcCompanion.Services;
using VrcCompanion.ViewModels;
using Xunit;

namespace VrcCompanion.Tests;

public sealed class NotificationPolicyTests
{
    [Fact]
    public void QuietHoursCoverBothSidesOfMidnight()
    {
        var start = TimeSpan.FromHours(23);
        var end = TimeSpan.FromHours(8);

        Assert.True(NotificationPolicy.IsQuiet(TimeSpan.FromHours(23.5), start, end));
        Assert.True(NotificationPolicy.IsQuiet(TimeSpan.FromHours(3), start, end));
        Assert.False(NotificationPolicy.IsQuiet(TimeSpan.FromHours(12), start, end));
        Assert.False(NotificationPolicy.IsQuiet(TimeSpan.FromHours(21), start, end));
    }

    [Fact]
    public void AQuietWindowThatStartsWhenItEndsIsOff()
        => Assert.False(NotificationPolicy.IsQuiet(TimeSpan.FromHours(12), TimeSpan.FromHours(9), TimeSpan.FromHours(9)));

    [Fact]
    public void DoNotDisturbStopsEveryKind()
    {
        var settings = new CompanionSettings { AlertsDoNotDisturb = true };
        var now = DateTimeOffset.Now;

        foreach (var kind in Enum.GetValues<NotificationKind>())
        {
            Assert.False(NotificationPolicy.ShouldAnnounce(kind, settings, now));
        }
    }

    [Fact]
    public void ADisabledKindIsNeverAnnouncedAndTheOthersStillAre()
    {
        var settings = new CompanionSettings
        {
            AlertsFriendOnline = false,
            AlertsInvite = true
        };
        var now = DateTimeOffset.Now;

        Assert.False(NotificationPolicy.ShouldAnnounce(NotificationKind.FriendOnline, settings, now));
        Assert.True(NotificationPolicy.ShouldAnnounce(NotificationKind.Invite, settings, now));
    }

    [Fact]
    public void QuietHoursSilenceAnnouncementsInsideTheWindow()
    {
        var settings = new CompanionSettings
        {
            AlertsQuietHours = true,
            AlertsQuietStart = "23:00",
            AlertsQuietEnd = "08:00"
        };

        var inside = new DateTimeOffset(DateTime.Today.AddHours(2));
        var outside = new DateTimeOffset(DateTime.Today.AddHours(14));

        Assert.False(NotificationPolicy.ShouldAnnounce(NotificationKind.FriendOnline, settings, inside));
        Assert.True(NotificationPolicy.ShouldAnnounce(NotificationKind.FriendOnline, settings, outside));
    }

    [Fact]
    public void AnEmptyWebhookAndNoChannelsMeansNothingIsEnabled()
    {
        var settings = new CompanionSettings
        {
            AlertsToast = false,
            AlertsSound = false,
            AlertsSpeech = false,
            AlertsWebhookUrl = string.Empty
        };

        Assert.False(NotificationPolicy.AnyChannelEnabled(settings));
        settings.AlertsWebhookUrl = "https://discord.com/api/webhooks/x";
        Assert.True(NotificationPolicy.AnyChannelEnabled(settings));
    }
}

public sealed class PinLockTests
{
    [Fact]
    public void TheRightCodeUnlocksAndNothingElseDoes()
    {
        var stored = PinLock.Create("2468");

        Assert.True(PinLock.Verify("2468", stored));
        Assert.False(PinLock.Verify("2469", stored));
        Assert.False(PinLock.Verify(string.Empty, stored));
        Assert.False(PinLock.Verify("2468", null));
    }

    [Fact]
    public void AStoredCodeNeverContainsTheCodeItself()
    {
        var stored = PinLock.Create("hunter2");

        Assert.DoesNotContain("hunter2", stored, StringComparison.Ordinal);
        Assert.StartsWith("v1$", stored, StringComparison.Ordinal);
    }

    [Fact]
    public void AMalformedStoredCodeRefusesEveryCode()
    {
        Assert.False(PinLock.Verify("1234", "not-a-hash"));
        Assert.False(PinLock.Verify("1234", "v1$0$AAAA$AAAA"));
        Assert.False(PinLock.Verify("1234", "v2$1000$AAAA$AAAA"));
    }

    [Fact]
    public void AutoLockHonoursZeroAndTheThreshold()
    {
        Assert.False(PinLock.ShouldAutoLock(0, TimeSpan.FromHours(5)));
        Assert.False(PinLock.ShouldAutoLock(10, TimeSpan.FromMinutes(9)));
        Assert.True(PinLock.ShouldAutoLock(10, TimeSpan.FromMinutes(10)));
    }
}

public sealed class StatusAutomationTests
{
    private static StatusContext Context(int friendsHere, int hour = 14)
        => new(true, friendsHere, 20, new DateTimeOffset(DateTime.Today.AddHours(hour)));

    [Fact]
    public void TheFirstMatchingRuleWins()
    {
        var rules = new List<StatusRule>
        {
            new() { When = "alone", Status = "busy" },
            new() { When = "in-world", Status = "active" }
        };

        var decision = StatusAutomation.Decide(rules, Context(0));

        Assert.NotNull(decision);
        Assert.Equal("busy", decision!.Status);
    }

    [Fact]
    public void AWithFriendsRuleNeedsItsMinimum()
    {
        var rules = new List<StatusRule> { new() { When = "with-friends", MinFriends = 3, Status = "join me" } };

        Assert.Null(StatusAutomation.Decide(rules, Context(2)));
        Assert.Equal("join me", StatusAutomation.Decide(rules, Context(3))!.Status);
    }

    [Fact]
    public void ADisabledRuleIsSkipped()
    {
        var rules = new List<StatusRule> { new() { When = "alone", Status = "busy", Enabled = false } };

        Assert.Null(StatusAutomation.Decide(rules, Context(0)));
    }

    [Fact]
    public void AnAloneRuleDoesNotFireOutsideAWorld()
    {
        var rules = new List<StatusRule> { new() { When = "alone", Status = "busy" } };
        var offline = new StatusContext(false, 0, 10, DateTimeOffset.Now);

        Assert.Null(StatusAutomation.Decide(rules, offline));
    }

    [Fact]
    public void AScheduleRuleFiresAcrossMidnight()
    {
        var rule = new StatusRule { When = "schedule", Status = "offline", StartTime = "23:00", EndTime = "08:00" };

        Assert.NotNull(StatusAutomation.Decide(new[] { rule }, Context(0, 1)));
        Assert.Null(StatusAutomation.Decide(new[] { rule }, Context(0, 12)));
    }

    [Fact]
    public void StatusNamesAreNormalised()
    {
        Assert.Equal("join me", StatusAutomation.NormalizeStatus("Join Me"));
        Assert.Equal("active", StatusAutomation.NormalizeStatus("Online"));
        Assert.Equal("busy", StatusAutomation.NormalizeStatus(" BUSY "));
    }
}

public sealed class SocialSummaryTests
{
    private static InstanceHistoryEntry Session(
        string worldId,
        string worldName,
        DateTimeOffset joined,
        TimeSpan length,
        params (string Id, string Name, TimeSpan Time)[] players)
    {
        var entry = new InstanceHistoryEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            WorldId = worldId,
            WorldName = worldName,
            Location = worldId + ":1",
            JoinedAt = joined,
            LastSeenAt = joined + length
        };

        foreach (var (id, name, time) in players)
        {
            var player = entry.GetOrAddPlayer(id, name);
            player.StartVisit(joined);
            player.Visits[^1].LeftAt = joined + time;
        }

        return entry;
    }

    [Fact]
    public void TotalsAndRankingComeFromTheSessions()
    {
        var now = new DateTimeOffset(2026, 5, 20, 12, 0, 0, TimeSpan.Zero);
        var entries = new[]
        {
            Session("wrld_a", "Alpha", now.AddDays(-1), TimeSpan.FromHours(2),
                ("usr_1", "One", TimeSpan.FromHours(2))),
            Session("wrld_a", "Alpha", now.AddDays(-2), TimeSpan.FromHours(1),
                ("usr_1", "One", TimeSpan.FromHours(1)), ("usr_2", "Two", TimeSpan.FromMinutes(30))),
            Session("wrld_b", "Beta", now.AddDays(-3), TimeSpan.FromMinutes(30))
        };

        var summary = SocialSummary.Build(entries, rangeDays: 7, now);

        Assert.Equal(TimeSpan.FromHours(3.5), summary.TotalDuration);
        Assert.Equal(3, summary.SessionCount);
        Assert.Equal(2, summary.WorldCount);
        Assert.Equal(2, summary.PeopleCount);
        Assert.Equal("One", summary.People[0].DisplayName);
        Assert.Equal(TimeSpan.FromHours(3), summary.People[0].Duration);
        Assert.Equal(2, summary.People[0].Sessions);
        Assert.Equal("Alpha", summary.Worlds[0].WorldName);
        Assert.Equal(7, summary.Days.Count);
        Assert.Equal(TimeSpan.FromHours(2), summary.Days[^2].Duration);
    }

    [Fact]
    public void ASessionOlderThanTheRangeIsExcluded()
    {
        var now = new DateTimeOffset(2026, 5, 20, 12, 0, 0, TimeSpan.Zero);
        var entries = new[] { Session("wrld_a", "Alpha", now.AddDays(-30), TimeSpan.FromHours(2)) };

        Assert.True(SocialSummary.Build(entries, rangeDays: 7, now).IsEmpty);
        Assert.False(SocialSummary.Build(entries, rangeDays: 0, now).IsEmpty);
    }

    [Fact]
    public void APictureSnapshotIsNotASession()
    {
        var now = DateTimeOffset.UtcNow;
        var entry = Session("wrld_a", "Alpha", now, TimeSpan.FromHours(1));
        entry.IsPhotoSnapshot = true;

        Assert.True(SocialSummary.Build(new[] { entry }, 7, now).IsEmpty);
    }
}

public sealed class DataBackupServiceTests
{
    private static string TemporaryFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "KawaiiVrcTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    [Fact]
    public void ABackupHoldsTheDataAndARestoreBringsItBack()
    {
        var root = TemporaryFolder();
        try
        {
            var data = Path.Combine(root, "data");
            Directory.CreateDirectory(data);
            File.WriteAllText(Path.Combine(data, "activity.json"), "{\"rows\":1}");
            File.WriteAllText(Path.Combine(data, "chat.log"), "not data");
            // Pooling off: a pooled handle keeps the file open and the cleanup below would fail.
            using (var connection = new SqliteConnection($"Data Source={Path.Combine(data, "instance-history.db")};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "CREATE TABLE t (x INTEGER); INSERT INTO t (x) VALUES (1);";
                command.ExecuteNonQuery();
            }

            var backup = Path.Combine(root, "backup.zip");
            var created = DataBackupService.CreateBackup(data, backup);

            Assert.True(created.Success, created.Error);
            using (var zip = ZipFile.OpenRead(backup))
            {
                Assert.Contains(zip.Entries, entry => entry.FullName == "activity.json");
                Assert.Contains(zip.Entries, entry => entry.FullName == "instance-history.db");
                Assert.DoesNotContain(zip.Entries, entry => entry.FullName == "chat.log");
            }

            var target = Path.Combine(root, "restored");
            Directory.CreateDirectory(target);
            var staged = DataBackupService.StageRestore(backup, target);
            Assert.True(staged.Success, staged.Error);
            Assert.Equal(2, staged.Files);
            Assert.True(File.Exists(Path.Combine(target, DataBackupService.MarkerName)));

            Assert.Equal(2, DataBackupService.ApplyPendingRestore(target));
            Assert.Equal("{\"rows\":1}", File.ReadAllText(Path.Combine(target, "activity.json")));
            Assert.False(File.Exists(Path.Combine(target, DataBackupService.MarkerName)));
            Assert.False(Directory.Exists(Path.Combine(target, DataBackupService.StagingFolderName)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ARestoreNeverWritesAPathFromInsideTheArchive()
    {
        var root = TemporaryFolder();
        try
        {
            var archivePath = Path.Combine(root, "bad.zip");
            using (var zip = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("../escape.json");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("{}");
            }

            var target = Path.Combine(root, "data");
            Directory.CreateDirectory(target);

            var staged = DataBackupService.StageRestore(archivePath, target);

            // It is written inside the staging folder by its file name, never at the
            // path the archive spelled, so nothing lands outside the data folder.
            Assert.True(staged.Success);
            Assert.False(File.Exists(Path.Combine(root, "escape.json")));
            Assert.True(File.Exists(Path.Combine(target, DataBackupService.StagingFolderName, "escape.json")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ASessionExportIsQuotedCsv()
    {
        var entry = new InstanceHistoryEntry
        {
            WorldName = "The, Great \"Pug\"",
            WorldId = "wrld_1",
            Location = "wrld_1:123",
            JoinedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
            LastSeenAt = new DateTimeOffset(2026, 1, 2, 5, 4, 5, TimeSpan.Zero)
        };
        entry.GetOrAddPlayer("usr_1", "One");

        var csv = DataBackupService.BuildSessionsCsv(new[] { entry });
        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.StartsWith("started_utc,ended_utc,minutes", lines[0]);
        Assert.Contains("\"The, Great \"\"Pug\"\"\"", lines[1]);
        Assert.EndsWith(",1", lines[1].TrimEnd('\r'));
    }

    [Fact]
    public void AStarredPicturesZipKeepsEveryFile()
    {
        var root = TemporaryFolder();
        try
        {
            var first = Path.Combine(root, "one.png");
            var second = Path.Combine(root, "two.png");
            File.WriteAllText(first, "a");
            File.WriteAllText(second, "b");
            var zipPath = Path.Combine(root, "stars.zip");

            var result = DataBackupService.CreateFileZip(new[] { first, second }, zipPath);

            Assert.True(result.Success, result.Error);
            using var zip = ZipFile.OpenRead(zipPath);
            Assert.Equal(2, zip.Entries.Count);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

public sealed class IntegrationApiTests
{
    private static IntegrationSnapshot Snapshot()
        => new(
            "usr_me",
            "Me",
            "active",
            string.Empty,
            "wrld_1:2",
            "wrld_1",
            "Alpha",
            "avtr_1",
            "Vesta",
            5,
            2,
            new[] { new IntegrationPerson("usr_1", "One", "active", "wrld_1:2", "Misu") },
            DateTimeOffset.UtcNow);

    [Fact]
    public void HealthAndStateAnswerWithoutAToken()
    {
        using var api = new IntegrationApi();

        Assert.Equal(200, api.Handle("GET", "/health", null, null).Status);
        var state = api.Handle("GET", "/state", null, Snapshot());
        Assert.Equal(200, state.Status);
        Assert.Contains("\"displayName\":\"Me\"", state.Body);
        Assert.Contains("\"friendsInInstance\":2", state.Body);
    }

    [Fact]
    public void ATokenIsRequiredWhenOneIsSet()
    {
        using var api = new IntegrationApi { Token = "secret" };

        Assert.Equal(401, api.Handle("GET", "/state", null, Snapshot()).Status);
        Assert.Equal(200, api.Handle("GET", "/state", "secret", Snapshot()).Status);
        Assert.Equal(200, api.Handle("GET", "/state?token=secret", null, Snapshot()).Status);
    }

    [Fact]
    public void FriendsEventsAndUnknownPathsAreHandled()
    {
        using var api = new IntegrationApi();
        api.Publish("friend", new { id = "usr_1" });

        Assert.Equal(200, api.Handle("GET", "/friends", null, Snapshot()).Status);
        var events = api.Handle("GET", "/events", null, Snapshot());
        Assert.Equal(200, events.Status);
        Assert.Contains("\"seq\":0", events.Body);
        Assert.Equal(404, api.Handle("GET", "/nope", null, Snapshot()).Status);
        Assert.Equal(405, api.Handle("POST", "/state", null, Snapshot()).Status);
    }
}

public sealed class GlobalHotkeyTests
{
    [Fact]
    public void AGestureWithAModifierParses()
    {
        Assert.True(GlobalHotkey.TryParse("Ctrl+Shift+P", out var modifiers, out var key));
        Assert.Equal(6u, modifiers);
        Assert.NotEqual(0u, key);
    }

    [Fact]
    public void AModifierAloneOrAnUnknownKeyDoesNot()
    {
        Assert.False(GlobalHotkey.TryParse("P", out _, out _));
        Assert.False(GlobalHotkey.TryParse("Ctrl+", out _, out _));
        Assert.False(GlobalHotkey.TryParse("Ctrl+Nonsense", out _, out _));
    }

    [Fact]
    public void FunctionKeysParse()
    {
        Assert.True(GlobalHotkey.TryParse("Ctrl+F5", out var modifiers, out var key));
        Assert.Equal(2u, modifiers);
        Assert.Equal(0x74u, key);
    }
}

public sealed class AvatarPlatformLimitsTests
{
    [Fact]
    public void RatingsReadAsSentences()
    {
        Assert.Contains("Excellent", AvatarPlatformLimits.Describe("Excellent"), StringComparison.Ordinal);
        Assert.Contains("Very Poor", AvatarPlatformLimits.Describe("VeryPoor"), StringComparison.Ordinal);
    }

    [Fact]
    public void SeverityRanksTheRatings()
    {
        Assert.Equal(5, AvatarPlatformLimits.Severity("Excellent"));
        Assert.Equal(1, AvatarPlatformLimits.Severity("Very Poor"));
        Assert.Equal(0, AvatarPlatformLimits.Severity(null));
    }

    [Fact]
    public void PlatformNamesAreSpelledTheWayPlayersSayThem()
        => Assert.Equal(
            "Wearable on: PC, Quest.",
            AvatarPlatformLimits.Platforms(new[] { "standalonewindows", "android" }));
}

public sealed class PinnedWorldsTests
{
    [Fact]
    public void PinnedRowsCarryTheirActionsAndShowTheRail()
    {
        var viewModel = new PinnedWorldsViewModel();
        var item = new PinnedWorldItem("wrld_1", "Alpha", string.Empty, 3, 2, "One, Two", "wrld_1:2", canJoin: true);

        viewModel.Apply(new[] { item });

        Assert.True(viewModel.ShowRail);
        Assert.True(viewModel.HasWorlds);
        Assert.NotNull(item.JoinCommand);
        Assert.True(item.JoinCommand!.CanExecute(item));
        Assert.Equal("3 public instances", item.InstanceText);
    }

    [Fact]
    public void AClearedRailCollapses()
    {
        var viewModel = new PinnedWorldsViewModel();
        viewModel.Apply(new[] { new PinnedWorldItem("wrld_1", "Alpha", string.Empty, 0, 0, string.Empty, string.Empty, false) });
        viewModel.Clear();

        Assert.False(viewModel.ShowRail);
    }
}

public sealed class MediaFavoritesTests
{
    private static MediaLibraryViewModel Create(out string folder)
    {
        folder = Path.Combine(Path.GetTempPath(), "KawaiiVrcTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return new MediaLibraryViewModel(
            root: folder,
            scan: (_, _) => Array.Empty<MediaGroup>(),
            cachePath: Path.Combine(folder, "cache.json"),
            photoCachePath: Path.Combine(folder, "photos.json"));
    }

    [Fact]
    public void StarringAPictureTogglesItAndRaisesTheSaveEvent()
    {
        var viewModel = Create(out var folder);
        try
        {
            var item = new MediaItem(Path.Combine(folder, "one.png"), "Alpha", DateTime.Now);
            var changed = 0;
            viewModel.FavoritesChanged += () => changed++;

            viewModel.ToggleFavoriteCommand.Execute(item);
            Assert.True(viewModel.IsFavorite(item));
            Assert.Equal(1, viewModel.FavoriteCount);

            viewModel.ToggleFavoriteCommand.Execute(item);
            Assert.False(viewModel.IsFavorite(item));
            Assert.Equal(0, viewModel.FavoriteCount);
            Assert.Equal(2, changed);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void ExportingAsksForExactlyTheStarredFiles()
    {
        var viewModel = Create(out var folder);
        try
        {
            var item = new MediaItem(Path.Combine(folder, "one.png"), "Alpha", DateTime.Now);
            IReadOnlyList<string>? exported = null;
            viewModel.ExportFavoritesRequested += paths => exported = paths;
            viewModel.SetFavorites(new[] { item.Path });

            viewModel.ExportFavoritesCommand.Execute(null);

            Assert.NotNull(exported);
            Assert.Equal(item.Path, Assert.Single(exported!));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}

/// <summary>
/// The desktop features are meant to drive the app's own screens, not a copy:
/// a person opens the profile popup the friends list opens, the sidebar's Alerts
/// button lands on the Alerts tab, and a rule saved from the window keeps the
/// hours the reader typed.
/// </summary>
[Collection(Seams.Collection)]
[ResetSeams]
public sealed class DesktopWiringTests
{
    [Fact]
    public void AProfileFromTheSidebarOpensTheInAppPopupAndSurfacesTheWindow()
    {
        WpfTestHost.Run(() =>
        {
            using var api = new VrcApiClient(null, new OfflineHandler());
            using var shell = new MainViewModel(api);
            TestHooks.SetCurrentUser(shell, new VrcUser { Id = "usr_me", DisplayName = "Me" });
            TestHooks.SetLoggedIn(shell);

            var shown = 0;
            shell.ShowMainWindowRequested += () => shown++;

            var friend = new FriendItem(new VrcUser { Id = "usr_friend", DisplayName = "Tree Bear" });
            shell.OpenFriendProfilePopupCommand.Execute(friend);

            Settle.Until(
                () => shell.SelectedFriendDetail is { } detail &&
                      string.Equals(detail.Id, "usr_friend", StringComparison.Ordinal),
                "the sidebar never opened the in-app profile popup");

            Assert.True(shell.HasSelectedFriend);
            Assert.Equal(1, shown);
        });
    }

    [Fact]
    public void TheAlertsButtonOpensTheAlertsSettingsTab()
    {
        WpfTestHost.Run(() =>
        {
            using var api = new VrcApiClient(null, new OfflineHandler());
            using var shell = new MainViewModel(api);

            shell.OpenAlertsCommand.Execute(null);

            Assert.Equal("settings", shell.SelectedSection.Key);
            Assert.Equal(MainViewModel.SettingsAlertsTabIndex, shell.SettingsTabIndex);
        });
    }

    [Fact]
    public void AScheduledRuleKeepsTheHoursTheReaderTyped()
    {
        WpfTestHost.Run(() =>
        {
            using var api = new VrcApiClient(null, new OfflineHandler());
            using var shell = new MainViewModel(api);

            shell.NewRuleWhen = "schedule";
            shell.NewRuleStatus = "join me";
            shell.NewRuleStart = "21:30";
            shell.NewRuleEnd = "06:45";
            shell.AddStatusRuleCommand.Execute(null);

            var rule = Assert.Single(shell.StatusRules);
            Assert.Equal("schedule", rule.When);
            Assert.Equal("21:30", rule.StartTime);
            Assert.Equal("06:45", rule.EndTime);
            Assert.Contains("21:30", rule.Summary);
        });
    }

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("""{"error":{"message":"offline"}}""")
            });
    }
}

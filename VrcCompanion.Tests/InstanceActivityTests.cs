using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using VrcCompanion.Controls;
using VrcCompanion.Models;
using VrcCompanion.Services;
using VrcCompanion.ViewModels;
using Xunit;

namespace VrcCompanion.Tests;

/// <summary>
/// The instance activity box is drawn in three places from one feed. These pin the log
/// lines it accepts, the window it keeps, the fold that stops one world's Udon loop
/// filling it, and that the box updates without the page re-reading VRChat.
/// </summary>
public class InstanceActivityTests
{
    private const string WorldId = "wrld_11111111-1111-1111-1111-111111111111";
    private const string Location = WorldId + ":12345~region(us)";
    private const string OtherLocation = WorldId + ":99999~region(us)";
    private const string SomeoneId = "usr_22222222-2222-2222-2222-222222222222";
    private const string OtherId = "usr_33333333-3333-3333-3333-333333333333";

    [Fact]
    public void TheLogRecordsJoinsLeavesAndUdonEventsWithTheirOwnTime()
    {
        using var log = new LogFile(
            $"2026.11.27 12:00:00 Log        -  [Behaviour] Joining {Location}",
            $"2026.11.27 12:00:05 Log        -  [Behaviour] OnPlayerJoined Someone ({SomeoneId})",
            $"2026.11.27 12:00:10 Log        -  [Behaviour] OnPlayerLeft Someone ({SomeoneId})",
            "2026.11.27 12:00:12 Error      -  [UdonBehaviour] An exception occurred during Udon execution, this UdonBehaviour will be halted.",
            "2026.11.27 12:00:20 Log        -  [Behaviour] Configuring Udon");

        var service = new VrChatLogPlayerService(() => log.Path);
        var snapshot = service.Poll();

        Assert.NotNull(snapshot);
        var activity = snapshot!.Activity;
        Assert.NotNull(activity);
        Assert.Collection(
            activity!,
            entry =>
            {
                Assert.Equal(VrChatLogActivityKind.Joined, entry.Kind);
                Assert.Equal("Someone", entry.DisplayName);
                Assert.Equal(SomeoneId, entry.UserId);
                // The row shows the log line's time, not the moment the app read it.
                Assert.Equal(new DateTime(2026, 11, 27, 12, 0, 5), entry.At.LocalDateTime);
                Assert.Equal(1, entry.RepeatCount);
            },
            entry =>
            {
                Assert.Equal(VrChatLogActivityKind.Left, entry.Kind);
                Assert.Equal("Someone", entry.DisplayName);
                Assert.Equal(new DateTime(2026, 11, 27, 12, 0, 10), entry.At.LocalDateTime);
            },
            entry =>
            {
                Assert.Equal(VrChatLogActivityKind.Udon, entry.Kind);
                Assert.Contains("Udon execution", entry.Detail, StringComparison.Ordinal);
            },
            entry =>
            {
                Assert.Equal(VrChatLogActivityKind.Udon, entry.Kind);
                Assert.Equal("Udon configured for this world", entry.Detail);
            });
    }

    [Fact]
    public void ActivityBelongsToTheInstanceItHappenedIn()
    {
        using var log = new LogFile(
            $"2026.11.27 12:00:00 Log        -  [Behaviour] Joining {Location}",
            $"2026.11.27 12:00:05 Log        -  [Behaviour] OnPlayerJoined Someone ({SomeoneId})");

        var service = new VrChatLogPlayerService(() => log.Path);
        var first = service.Poll();
        Assert.Single(first!.Activity!);

        log.Append(
            $"2026.11.27 12:05:00 Log        -  [Behaviour] Joining {OtherLocation}",
            $"2026.11.27 12:05:05 Log        -  [Behaviour] OnPlayerJoined Other ({SomeoneId})");

        var second = service.Poll();
        Assert.Equal(OtherLocation, second!.Location);
        // The previous room's joins do not carry into this one.
        var only = Assert.Single(second.Activity!);
        Assert.Equal("Other", only.DisplayName);
    }

    [Fact]
    public void RejoiningShowsEveryAvatarAgainWithoutDuplicatingTheSwitch()
    {
        using var log = new LogFile(
            $"2026.11.27 12:00:00 Log        -  [Behaviour] Joining {Location}",
            $"2026.11.27 12:00:05 Log        -  [Behaviour] OnPlayerJoined Someone ({SomeoneId})",
            "2026.11.27 12:00:06 Log        -  [Behaviour] Switching Someone to avatar Hays 2.0 (mixed)");

        var service = new VrChatLogPlayerService(() => log.Path);
        var first = service.Poll();
        Assert.Single(first!.Activity!.Where(entry =>
            entry.Kind == VrChatLogActivityKind.AvatarChanged));

        // Leave and rejoin the same instance. VRChat does not log a switch for an avatar
        // it still has loaded, so the avatar has to come from what we already knew.
        log.Append(
            "2026.11.27 12:00:20 Log        -  [Behaviour] OnLeftRoom",
            $"2026.11.27 12:02:00 Log        -  [Behaviour] Joining {Location}",
            $"2026.11.27 12:02:05 Log        -  [Behaviour] OnPlayerJoined Someone ({SomeoneId})",
            "2026.11.27 12:02:06 Log        -  [Behaviour] Switching Someone to avatar Hays 2.0 (mixed)");

        var second = service.Poll();
        var row = Assert.Single(second!.Activity!.Where(entry =>
            entry.Kind == VrChatLogActivityKind.AvatarChanged));
        Assert.Equal("Someone", row.DisplayName);
        Assert.Equal(SomeoneId, row.UserId);
        Assert.Equal("Hays 2.0 (mixed)", row.AvatarName);
        // The row is stamped with the join, and the switch line that follows it does not
        // add a second row for the same avatar.
        Assert.Equal(new DateTime(2026, 11, 27, 12, 2, 5), row.At.LocalDateTime);
        // The roster keeps the avatar too.
        Assert.True(second.Avatars!.ContainsKey(SomeoneId));
    }

    [Fact]
    public void TheActivityListKeepsItsNewestHundredRowsAndDoesNotRepeatAPoll()
    {
        var lines = new List<string> { $"2026.11.27 11:00:00 Log        -  [Behaviour] Joining {Location}" };
        for (var index = 0; index < 120; index++)
        {
            lines.Add(
                $"2026.11.27 12:00:00 Log        -  [Behaviour] OnPlayerJoined Person {index} " +
                $"(usr_{index:D8}-0000-0000-0000-000000000000)");
        }

        using var log = new LogFile(lines.ToArray());
        var service = new VrChatLogPlayerService(() => log.Path);
        var first = service.Poll();
        Assert.Equal(100, first!.Activity!.Count);
        // The cap drops the oldest rows, not the newest ones.
        Assert.Equal("Person 20", first.Activity[0].DisplayName);
        Assert.Equal("Person 119", first.Activity[^1].DisplayName);
        // The revision counts every event recorded, so the cap never hides a change.
        Assert.Equal(120, first.ActivityRevision);

        // A poll that finds no new line returns the same list, so the list bound to the
        // page is never re-walked and Context's signature does not move.
        var second = service.Poll();
        Assert.Same(first.Activity, second!.Activity);
        Assert.Equal(first.ActivityRevision, second.ActivityRevision);
    }

    [Fact]
    public void RepeatingTheSameUdonLineFoldsIntoOneRow()
    {
        var lines = new List<string> { $"2026.11.27 12:00:00 Log        -  [Behaviour] Joining {Location}" };
        for (var index = 0; index < 150; index++)
        {
            // One world writing the same warning every frame: 150 lines, one event.
            lines.Add("2026.11.27 12:00:01 Error      -  [UdonBehaviour] Script is looping again.");
        }

        lines.Add($"2026.11.27 12:00:02 Log        -  [Behaviour] OnPlayerJoined Late ({SomeoneId})");

        using var log = new LogFile(lines.ToArray());
        var service = new VrChatLogPlayerService(() => log.Path);
        var activity = service.Poll()!.Activity!;

        // The run of identical lines is one Udon row with the count, not 150 rows that
        // push every other event out of the 100-row window.
        Assert.Equal(2, activity.Count);
        Assert.Equal(VrChatLogActivityKind.Udon, activity[0].Kind);
        Assert.Equal("Script is looping again.", activity[0].Detail);
        Assert.Equal(150, activity[0].RepeatCount);
        // The folded row keeps the time of the last time it happened.
        Assert.Equal(new DateTime(2026, 11, 27, 12, 0, 1), activity[0].At.LocalDateTime);
        Assert.Equal(VrChatLogActivityKind.Joined, activity[1].Kind);
        Assert.Equal("Late", activity[1].DisplayName);
    }

    [Fact]
    public void AFoldedUdonRowShowsItsCountInTheBox()
    {
        var feed = new InstanceActivityFeed();
        feed.Apply(new[]
        {
            new VrChatLogActivity(
                VrChatLogActivityKind.Udon,
                string.Empty,
                string.Empty,
                "Script is looping again.",
                new DateTimeOffset(2026, 11, 27, 12, 0, 1, TimeSpan.Zero),
                RepeatCount: 12)
        });

        var row = Assert.Single(feed.Activity);
        Assert.True(row.HasRepeat);
        Assert.Equal("× 12", row.RepeatText);
        Assert.Contains("× 12", row.ToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRowsShowATwelveHourTime()
    {
        // A quarter to one in the afternoon, in this machine's zone, so the stamp is
        // predictable whichever zone the suite runs in.
        var day = new DateTime(2026, 11, 27, 12, 45, 0, DateTimeKind.Local);
        var row = new InstanceActivityItem(new VrChatLogActivity(
            VrChatLogActivityKind.Joined,
            "A",
            SomeoneId,
            "Joined the instance",
            new DateTimeOffset(day)));

        // The three surfaces share this row, so the stamp is fixed once: 12:45:00 PM,
        // never 24-hour "12:45:00" or "00:45".
        Assert.Matches(@"^12:45:00 PM$", row.TimeText);
    }

    [Fact]
    public void TheActivityBoxFiltersJoinsLeavesAndUdonEvents()
    {
        var feed = new InstanceActivityFeed();
        feed.Apply(new[]
        {
            Entry(VrChatLogActivityKind.Joined, "A", 1),
            Entry(VrChatLogActivityKind.Left, "B", 2),
            Entry(VrChatLogActivityKind.Udon, string.Empty, 3)
        });

        Assert.Equal(3, feed.Activity.Count);
        // Newest first, so the Udon line written last is at the top.
        Assert.Equal("Udon event", feed.Activity[0].Title);
        Assert.True(feed.HasActivity);
        Assert.Equal("3 event(s)", feed.ActivityText);

        feed.SelectedActivityFilter = feed.ActivityFilters.Single(filter => filter.Key == "joined");
        var joined = Assert.Single(feed.Activity);
        Assert.Equal(VrChatLogActivityKind.Joined, joined.Kind);
        Assert.Single(feed.ActivityPage.Items);
        Assert.Equal("1 of 3 event(s)", feed.ActivityText);

        feed.SelectedActivityFilter = feed.ActivityFilters.Single(filter => filter.Key == "left");
        Assert.Equal(VrChatLogActivityKind.Left, Assert.Single(feed.Activity).Kind);

        feed.SelectedActivityFilter = feed.ActivityFilters.Single(filter => filter.Key == "udon");
        var udon = Assert.Single(feed.Activity);
        Assert.Equal("UDON", udon.KindLabel);
        Assert.Equal("Udon", udon.DisplayName);

        // Back to everything: the filter keeps the cached rows instead of rebuilding them.
        var before = feed.Activity.ToArray();
        feed.SelectedActivityFilter = feed.ActivityFilters[0];
        Assert.Equal(3, feed.Activity.Count);
        Assert.Contains(feed.Activity, row => before.Contains(row));
    }

    [Fact]
    public void AnEmptyActivityListShowsItsOwnTextAndNoRows()
    {
        var feed = new InstanceActivityFeed();
        feed.Apply(Array.Empty<VrChatLogActivity>());

        Assert.False(feed.HasActivity);
        Assert.Empty(feed.ActivityPage.Items);
        Assert.Equal("Nothing yet in this instance.", feed.ActivityText);
        Assert.Contains("VRChat's log", feed.ActivityEmptyText, StringComparison.Ordinal);
    }

    [Fact]
    public void TheContextActivityBoxUpdatesWithoutReadingVrChat()
    {
        using var handler = new CountingHandler();
        using var api = new VrcApiClient(null, handler);
        using var shell = new MainViewModel(api);
        var context = new ContextViewModel();
        TestHooks.AttachContextViewModel(shell, context);

        var snapshot = Snapshot(
            7,
            Entry(VrChatLogActivityKind.Joined, "A", 1),
            Entry(VrChatLogActivityKind.Udon, string.Empty, 2));

        // A world that writes Udon lines calls exactly this: the rows move, the instance
        // is not read again, so the box cannot turn a log line into an API call.
        Assert.True(shell.UpdateContextActivity(snapshot));
        Assert.Equal(0, handler.Requests);
        Assert.Equal(2, context.ActivityFeed.Activity.Count);

        // Leaving the room empties it through the same path.
        Assert.True(shell.UpdateContextActivity(null));
        Assert.Equal(0, handler.Requests);
        Assert.False(context.ActivityFeed.HasActivity);
    }

    [Fact]
    public void TheInstanceTabFeedTakesItsRowsFromTheLogSnapshot()
    {
        WpfTestHost.Run(() =>
        {
            using var handler = new CountingHandler();
            using var api = new VrcApiClient(null, handler);
            var instance = new InstanceViewModel(api, ImageLoader.Shared);

            instance.ApplyLogActivity(Snapshot(
                4,
                Entry(VrChatLogActivityKind.Joined, "A", 1),
                Entry(VrChatLogActivityKind.Left, "B", 2)));

            Assert.Equal(0, handler.Requests);
            Assert.Equal(2, instance.ActivityFeed.Activity.Count);
            Assert.True(instance.ActivityFeed.HasActivity);
        });
    }

    [Fact]
    public void TheWorldDialogPlayersPanelUsesTheInstanceTabsFeed()
    {
        WpfTestHost.Run(() =>
        {
            using var handler = new CountingHandler();
            using var api = new VrcApiClient(null, handler);
            var instance = new InstanceViewModel(api, ImageLoader.Shared);
            instance.ApplyLogActivity(Snapshot(2, Entry(VrChatLogActivityKind.Joined, "A", 1)));

            // The dialog's Players panel shows the Instance tab's own feed, so all three
            // surfaces read one list and one filter.
            var dialog = new WorldDialogViewModel(
                new WorldItem(new VrcWorld { Id = WorldId, Name = "Popcorn Palace" }),
                api,
                ImageLoader.Shared,
                activityFeed: instance.ActivityFeed);

            Assert.Same(instance.ActivityFeed, dialog.ActivityFeed);
            Assert.Single(dialog.ActivityFeed!.Activity);

            dialog.ActivityFeed.SelectedActivityFilter =
                dialog.ActivityFeed.ActivityFilters.Single(filter => filter.Key == "udon");
            Assert.Empty(dialog.ActivityFeed.Activity);
            Assert.Same(instance.ActivityFeed, dialog.ActivityFeed);
        });
    }

    [Fact]
    public void TheActivityViewDrawsItsRowsAndFollowsItsFilter()
    {
        WpfTestHost.Run(() =>
        {
            var feed = new InstanceActivityFeed();
            feed.Apply(new[]
            {
                Entry(VrChatLogActivityKind.Joined, "Someone", 1),
                Entry(VrChatLogActivityKind.Udon, string.Empty, 2)
            });

            var window = new Window
            {
                Width = 520,
                Height = 640,
                Content = new InstanceActivityView { DataContext = feed }
            };
            window.Show();
            try
            {
                Pump(window);

                Assert.True(
                    FindVisualChildren<TextBlock>(window).Any(text => text.Text == "Someone" && text.IsVisible),
                    "The joined row never reached the window.");
                Assert.True(
                    FindVisualChildren<TextBlock>(window).Any(text => text.Text == "Udon event" && text.IsVisible),
                    "The Udon row never reached the window.");

                // The filter is the feed's own selected pill, and the list follows it.
                feed.SelectedActivityFilter =
                    feed.ActivityFilters.Single(filter => filter.Key == "joined");
                Pump(window);

                Assert.Contains(
                    FindVisualChildren<TextBlock>(window),
                    text => text.Text == "Someone" && text.IsVisible);
                Assert.DoesNotContain(
                    FindVisualChildren<TextBlock>(window),
                    text => text.Text == "Udon event" && text.IsVisible);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void AnAvatarSwitchIsRecordedWithThePlayerTheAvatarAndItsAuthor()
    {
        using var log = new LogFile(
            $"2026.11.27 12:00:00 Log        -  [Behaviour] Joining {Location}",
            $"2026.11.27 12:00:05 Log        -  [Behaviour] OnPlayerJoined Someone ({SomeoneId})",
            "2026.11.27 12:00:07 Log        -  [AssetBundleDownloadManager] [1] Unpacking Avatar (Kitten by Maker)",
            "2026.11.27 12:00:09 Log        -  [Behaviour] Switching Someone to avatar Kitten");

        var service = new VrChatLogPlayerService(() => log.Path);
        var activity = service.Poll()!.Activity!;

        var row = Assert.Single(activity, entry => entry.Kind == VrChatLogActivityKind.AvatarChanged);
        Assert.Equal("Someone", row.DisplayName);
        // The switch line names the avatar only; the author comes from the unpack line.
        Assert.Equal(SomeoneId, row.UserId);
        Assert.Equal("Kitten", row.AvatarName);
        Assert.Equal("Maker", row.AvatarAuthor);
        // Joins are still recorded beside it.
        Assert.Contains(activity, entry => entry.Kind == VrChatLogActivityKind.Joined);
    }

    [Fact]
    public void AnUnpackLineThatArrivesAfterASlowDownloadStillNamesTheSwitch()
    {
        using var log = new LogFile(
            $"2026.11.27 12:00:00 Log        -  [Behaviour] Joining {Location}",
            $"2026.11.27 12:00:05 Log        -  [Behaviour] OnPlayerJoined Someone ({SomeoneId})",
            // VRChat writes the switch when the download starts and the unpack line when it
            // finishes - five seconds later here, and longer for a big avatar. The switch row
            // is already recorded by then, so the creator has to be attached to it.
            "2026.11.27 12:00:07 Log        -  [Behaviour] Switching Someone to avatar Miruu",
            "2026.11.27 12:00:12 Log        -  [AssetBundleDownloadManager] [1] Unpacking Avatar (Miruu by Twilight)");

        var service = new VrChatLogPlayerService(() => log.Path);
        var activity = service.Poll()!.Activity!;

        var row = Assert.Single(activity, entry => entry.Kind == VrChatLogActivityKind.AvatarChanged);
        Assert.Equal("Someone", row.DisplayName);
        Assert.Equal("Miruu", row.AvatarName);
        Assert.Equal("Twilight", row.AvatarAuthor);
    }

    [Fact]
    public void SwitchingBackToAnAvatarThisPlayerAlreadyLoadedKeepsItsCreator()
    {
        using var log = new LogFile(
            $"2026.11.27 12:00:00 Log        -  [Behaviour] Joining {Location}",
            $"2026.11.27 12:00:05 Log        -  [Behaviour] OnPlayerJoined Someone ({SomeoneId})",
            "2026.11.27 12:00:07 Log        -  [Behaviour] Switching Someone to avatar Miruu",
            "2026.11.27 12:00:12 Log        -  [AssetBundleDownloadManager] [1] Unpacking Avatar (Miruu by Twilight)",
            "2026.11.27 12:00:30 Log        -  [Behaviour] Switching Someone to avatar Vesta",
            "2026.11.27 12:00:32 Log        -  [AssetBundleDownloadManager] [1] Unpacking Avatar (Vesta by Siniiq)",
            // Back to an avatar VRChat still has loaded, so there is no unpack line for it.
            "2026.11.27 12:01:00 Log        -  [Behaviour] Switching Someone to avatar Miruu");

        var service = new VrChatLogPlayerService(() => log.Path);
        var rows = service.Poll()!
            .Activity!
            .Where(entry => entry.Kind == VrChatLogActivityKind.AvatarChanged)
            .ToList();

        Assert.Equal(3, rows.Count);
        Assert.Equal("Twilight", rows[0].AvatarAuthor);
        Assert.Equal("Siniiq", rows[1].AvatarAuthor);
        // The creator came from this player's own earlier load of this avatar.
        Assert.Equal("Twilight", rows[2].AvatarAuthor);
    }

    [Fact]
    public void AnAuthorFromAnotherPlayersAvatarLoadIsNotAttachedToASharedName()
    {
        using var log = new LogFile(
            $"2026.11.27 12:00:00 Log        -  [Behaviour] Joining {Location}",
            $"2026.11.27 12:00:05 Log        -  [Behaviour] OnPlayerJoined Someone ({SomeoneId})",
            $"2026.11.27 12:00:05 Log        -  [Behaviour] OnPlayerJoined Other ({OtherId})",
            "2026.11.27 12:00:07 Log        -  [AssetBundleDownloadManager] [1] Unpacking Avatar (:3 by gavial)",
            "2026.11.27 12:00:08 Log        -  [Behaviour] Switching Other to avatar :3",
            // Another player wears a different avatar with the same name; VRChat already
            // has that bundle loaded, so this switch has no unpack line of its own.
            "2026.11.27 12:00:20 Log        -  [Behaviour] Switching Someone to avatar :3");

        var service = new VrChatLogPlayerService(() => log.Path);
        var activity = service.Poll()!.Activity!;

        var other = Assert.Single(activity, row =>
            row.Kind == VrChatLogActivityKind.AvatarChanged && row.DisplayName == "Other");
        Assert.Equal("gavial", other.AvatarAuthor);

        var someone = Assert.Single(activity, row =>
            row.Kind == VrChatLogActivityKind.AvatarChanged && row.DisplayName == "Someone");
        // The author belonged to Other's load, not to every avatar that shares the name.
        Assert.Equal(string.Empty, someone.AvatarAuthor);
    }

    [Fact]
    public void AnAvatarCreatorThatArrivesLaterRebuildsTheInstanceRow()
    {
        var feed = new InstanceActivityFeed();
        feed.SelectedActivityFilter = feed.ActivityFilters.Single(option => option.Key == "avatar");
        feed.Apply(new[] { AvatarRow("Someone", "Miruu", string.Empty, 2) });

        var before = Assert.Single(feed.Activity);
        Assert.Equal(string.Empty, before.AvatarAuthor);

        // VRChat's unpack line names the creator after the switch row was already recorded.
        // The row has to be rebuilt, not reused as unchanged, or the avatar filter keeps the
        // switch's empty creator and can never look the avatar up.
        feed.Apply(new[] { AvatarRow("Someone", "Miruu", "Twilight", 2) });

        var after = Assert.Single(feed.Activity);
        Assert.NotSame(before, after);
        Assert.Equal("Twilight", after.AvatarAuthor);
        Assert.Equal("Twilight", after.AvatarEntry!.AvatarAuthor);
    }

    [Fact]
    public void TheAvatarFilterKeepsOnlyAvatarChanges()
    {
        var feed = new InstanceActivityFeed();
        feed.Apply(new[]
        {
            Entry(VrChatLogActivityKind.Joined, "A", 1),
            AvatarRow("Someone", "Kitten", "Maker", 2),
            Entry(VrChatLogActivityKind.Udon, string.Empty, 3)
        });

        var avatarFilter = feed.ActivityFilters.Single(filter => filter.Key == "avatar");
        Assert.Equal("Avatar", avatarFilter.Label);
        feed.SelectedActivityFilter = avatarFilter;

        var row = Assert.Single(feed.Activity);
        Assert.Equal("AVATAR", row.KindLabel);
        Assert.Equal("Someone", row.Title);
        Assert.Equal("now wearing Kitten by Maker", row.DetailText);
    }

    [Fact]
    public void AnAvatarRowOpensTheAvatarAndTheProfileLikeTheActivityPage()
    {
        WpfTestHost.Run(() =>
        {
            using var handler = new CountingHandler();
            using var api = new VrcApiClient(null, handler);
            using var shell = new MainViewModel(api);
            var avatars = new AvatarViewModel(api);
            TestHooks.AttachAvatarViewModel(shell, avatars);

            var feed = new InstanceActivityFeed();
            feed.Apply(new[] { AvatarRow("Someone", "Kitten", "Maker", 2) });
            var row = Assert.Single(feed.Activity);

            // The box hands the Activity page the same row model that page's avatar rows
            // use, so a name-only switch resolves to the public avatar there too.
            var entry = Assert.IsType<ActivityEntry>(row.AvatarEntry);
            Assert.Equal(ActivityType.AvatarChanged, entry.Type);
            Assert.Equal("Kitten", entry.EffectiveAvatarName);
            Assert.Equal("Maker", entry.AvatarAuthor);
            Assert.Equal(SomeoneId, entry.UserId);
            Assert.True(row.CanOpenAvatar);
            Assert.True(row.CanOpenProfile);

            Assert.True(shell.OpenActivityAvatarCommand.CanExecute(entry));
            shell.OpenActivityAvatarCommand.Execute(entry);

            // The popup opens on the name alone, before any lookup answers.
            Assert.True(avatars.IsAvatarDetailsOpen);
            Assert.Contains("Kitten", avatars.SelectedAvatar!.Name, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void AnAvatarRowOffersItsTwoActionsInTheBox()
    {
        WpfTestHost.Run(() =>
        {
            var feed = new InstanceActivityFeed();
            feed.Apply(new[]
            {
                AvatarRow("Someone", "Kitten", "Maker", 1),
                Entry(VrChatLogActivityKind.Joined, "Another", 2)
            });

            var window = new Window
            {
                Width = 520,
                Height = 640,
                Content = new InstanceActivityView { DataContext = feed }
            };
            window.Show();
            try
            {
                Pump(window);

                var buttons = FindVisualChildren<Button>(window).ToList();
                var avatarActions = buttons.Where(button => Equals(button.Content, "View avatar")).ToList();
                var profileActions = buttons.Where(button => Equals(button.Content, "Profile")).ToList();
                // The list can keep a container from the publish before it, so the check is
                // that the row the reader sees carries both actions, not that only one exists.
                Assert.Contains(avatarActions, button => button.IsVisible);
                Assert.Contains(profileActions, button => button.IsVisible);
                Assert.Equal("now wearing Kitten by Maker", feed.Activity.Single(
                    item => item.IsAvatarChange).DetailText);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void TheSignedInAccountsOwnRowsSayYou()
    {
        var feed = new InstanceActivityFeed();
        feed.SetSelf(SomeoneId, "RichyTu");
        feed.Apply(new[]
        {
            Entry(VrChatLogActivityKind.Joined, "RichyTu", 1),
            Entry(VrChatLogActivityKind.Joined, "Other", 2, OtherId)
        });

        var mine = feed.Activity.Single(row => row.Title == "RichyTu");
        var other = feed.Activity.Single(row => row.Title == "Other");
        // The box tags this account the way the Activity page tags it: YOU on mine only.
        Assert.True(mine.IsSelf);
        Assert.False(other.IsSelf);
        Assert.Contains("(you)", mine.ToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAvatarSwitchWithoutAUserIdIsStillYouByName()
    {
        var feed = new InstanceActivityFeed();
        feed.SetSelf(SomeoneId, "RichyTu");
        feed.Apply(new[]
        {
            // VRChat's switch line often omits the id, so the name has to decide.
            AvatarRow("RichyTu", "Kitten", "Maker", 1) with { UserId = string.Empty },
            // When both ids are known a shared name never makes someone else you.
            AvatarRow("RichyTu", "Puppy", "Maker", 2) with { UserId = OtherId }
        });

        Assert.True(feed.Activity.Single(row => row.AvatarName == "Kitten").IsSelf);
        Assert.False(feed.Activity.Single(row => row.AvatarName == "Puppy").IsSelf);
    }

    [Fact]
    public void TheYouTagAppearsWhenTheAccountIsKnownAfterTheRows()
    {
        var feed = new InstanceActivityFeed();
        feed.Apply(new[] { Entry(VrChatLogActivityKind.Joined, "RichyTu", 1) });
        Assert.False(feed.Activity.Single().IsSelf);

        // The account arrives after the log read; the cached row must pick it up.
        feed.SetSelf(SomeoneId, "RichyTu");
        Assert.True(feed.Activity.Single().IsSelf);
    }

    [Fact]
    public void TheInstanceFeedTagsTheSignedInAccountItself()
    {
        WpfTestHost.Run(() =>
        {
            using var handler = new CountingHandler();
            using var api = new VrcApiClient(null, handler);
            TestHooks.SetCurrentUser(api, new VrcUser { Id = SomeoneId, DisplayName = "RichyTu" });
            var instance = new InstanceViewModel(api, ImageLoader.Shared);

            instance.ApplyLogActivity(Snapshot(
                4,
                Entry(VrChatLogActivityKind.Joined, "RichyTu", 1),
                Entry(VrChatLogActivityKind.Left, "Other", 2, OtherId)));

            Assert.True(instance.ActivityFeed.Activity.Single(row => row.Title == "RichyTu").IsSelf);
            Assert.False(instance.ActivityFeed.Activity.Single(row => row.Title == "Other").IsSelf);
        });
    }

    [Fact]
    public void TheContextFeedTagsTheSignedInAccountItself()
    {
        using var handler = new CountingHandler();
        using var api = new VrcApiClient(null, handler);
        using var shell = new MainViewModel(api);
        var context = new ContextViewModel();
        TestHooks.AttachContextViewModel(shell, context);
        context.SetAccount(new VrcUser { Id = SomeoneId, DisplayName = "RichyTu" });

        Assert.True(shell.UpdateContextActivity(Snapshot(
            3,
            Entry(VrChatLogActivityKind.Joined, "RichyTu", 1))));
        Assert.True(context.ActivityFeed.Activity.Single().IsSelf);
    }

    [Fact]
    public void TheBoxShowsYouOnTheSignedInAccountsRow()
    {
        WpfTestHost.Run(() =>
        {
            var feed = new InstanceActivityFeed();
            feed.SetSelf(SomeoneId, "RichyTu");
            feed.Apply(new[]
            {
                Entry(VrChatLogActivityKind.Joined, "RichyTu", 1),
                Entry(VrChatLogActivityKind.Joined, "Other", 2, OtherId)
            });

            var window = new Window
            {
                Width = 520,
                Height = 640,
                Content = new InstanceActivityView { DataContext = feed }
            };
            window.Show();
            try
            {
                Pump(window);

                // One badge, on my row, in the box all three surfaces draw.
                var you = FindVisualChildren<TextBlock>(window)
                    .Where(text => text.Text == "YOU" && text.IsVisible)
                    .ToList();
                Assert.Single(you);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void AnAvatarRowShowsTheAvatarInsteadOfTheChip()
    {
        const string picture = "https://files.vrchat.cloud/kitten.png";
        var feed = new InstanceActivityFeed();
        feed.SetAvatarImageResolver((name, _) => Task.FromResult<string?>(
            string.Equals(name, "Kitten", StringComparison.Ordinal) ? picture : null));

        feed.Apply(new[]
        {
            AvatarRow("Someone", "Kitten", "Maker", 1),
            Entry(VrChatLogActivityKind.Joined, "Other", 2)
        });

        // The badge column is the avatar slot, the way the Activity page draws a switch.
        var avatar = feed.Activity.Single(row => row.IsAvatarChange);
        Assert.True(avatar.ShowAvatarIcon);
        Assert.False(avatar.ShowKindPill);
        Assert.Equal(picture, avatar.AvatarImageUrl);

        // A join keeps its own chip: only avatar rows lose it.
        var joined = feed.Activity.Single(row => !row.IsAvatarChange);
        Assert.False(joined.ShowAvatarIcon);
        Assert.True(joined.ShowKindPill);
    }

    [Fact]
    public void OneAvatarPictureIsLookedUpOnceForAllItsRows()
    {
        var calls = 0;
        var feed = new InstanceActivityFeed();
        feed.SetAvatarImageResolver((_, _) =>
        {
            calls++;
            return Task.FromResult<string?>("https://files.vrchat.cloud/kitten.png");
        });

        feed.Apply(new[]
        {
            AvatarRow("A", "Kitten", "Maker", 1),
            AvatarRow("B", "Kitten", "Maker", 2)
        });

        Assert.Equal(1, calls);
        Assert.All(feed.Activity, row => Assert.True(row.HasAvatarImage));
    }

    [Fact]
    public void AnAvatarWithoutAPublicPictureStillShowsTheAvatarSlot()
    {
        var feed = new InstanceActivityFeed();
        feed.SetAvatarImageResolver((_, _) => Task.FromResult<string?>(null));
        feed.Apply(new[] { AvatarRow("Lapit", "Private Avatar", "Maker", 1) });

        var row = Assert.Single(feed.Activity);
        Assert.False(row.HasAvatarImage);
        // A private avatar has no picture, but the row still keeps the Activity page's
        // round slot instead of falling back to a text chip or inventing a letter.
        Assert.True(row.ShowAvatarIcon);
        Assert.False(row.ShowKindPill);
    }

    [Fact]
    public void TheChangedAvatarsPictureWinsOverThePerson()
    {
        const string person = "https://files.vrchat.cloud/person.png";
        var avatarLookups = 0;
        var feed = new InstanceActivityFeed();
        feed.SetPersonImageResolver((_, name) =>
            string.Equals(name, "Someone", StringComparison.Ordinal) ? person : null);
        feed.SetAvatarImageResolver((_, _) =>
        {
            avatarLookups++;
            return Task.FromResult<string?>("https://files.vrchat.cloud/avatar.png");
        });

        feed.Apply(new[] { AvatarRow("Someone", "Kitten", "Maker", 1) });

        // The row says "now wearing Kitten", so it draws Kitten. A person icon must
        // never be presented as the avatar the log named.
        var row = Assert.Single(feed.Activity);
        Assert.Equal("https://files.vrchat.cloud/avatar.png", row.AvatarImageUrl);
        Assert.Equal(1, avatarLookups);
    }

    [Fact]
    public void TheAvatarsPictureReplacesThePersonPictureWhenItArrivesLater()
    {
        const string person = "https://files.vrchat.cloud/person.png";
        var feed = new InstanceActivityFeed();
        feed.SetPersonImageResolver((_, _) => person);
        feed.Apply(new[] { AvatarRow("Someone", "Kitten", "Maker", 1) });

        var row = Assert.Single(feed.Activity);
        Assert.Equal(person, row.AvatarImageUrl);

        feed.SetAvatarImageResolver((_, _) =>
            Task.FromResult<string?>("https://files.vrchat.cloud/avatar.png"));

        // The fallback fills the slot only until the avatar's own picture answers.
        Assert.Equal("https://files.vrchat.cloud/avatar.png", row.AvatarImageUrl);
    }

    [Fact]
    public void TheAvatarPopupGetsTheAvatarsOwnPicture()
    {
        var feed = new InstanceActivityFeed();
        feed.SetAvatarImageResolver((_, _) =>
            Task.FromResult<string?>("https://files.vrchat.cloud/avatar.png"));
        feed.Apply(new[] { AvatarRow("Someone", "Kitten", "Maker", 1) });

        var row = Assert.Single(feed.Activity);
        Assert.Equal("https://files.vrchat.cloud/avatar.png", row.AvatarEntry!.AvatarUrl);
    }

    [Fact]
    public void ANameOnlyRowFallsBackToThePersonsPictureWhenTheAvatarHasNone()
    {
        const string person = "https://files.vrchat.cloud/person.png";
        var askedId = "not asked";
        var askedName = string.Empty;
        var feed = new InstanceActivityFeed();
        feed.SetPersonLookup((userId, displayName) =>
        {
            askedId = userId;
            askedName = displayName;
            return Task.FromResult<InstanceActivityFeed.PersonLookup?>(
                new InstanceActivityFeed.PersonLookup(null, person));
        });
        feed.SetAvatarImageResolver((_, _) => Task.FromResult<string?>(null));

        // VRChat's switch line carried no user id, so the roster cannot supply a face.
        feed.Apply(new[] { AvatarRow("ISHIKAWA", "Private Avatar", "Maker", 1, userId: string.Empty) });

        var row = Assert.Single(feed.Activity);
        Assert.Equal(person, row.AvatarImageUrl);
        Assert.Equal(string.Empty, askedId);
        Assert.Equal("ISHIKAWA", askedName);
    }

    [Fact]
    public void WhenThePeopleLookupFindsNobodyTheAvatarPictureStillFillsTheSlot()
    {
        var feed = new InstanceActivityFeed();
        feed.SetPersonLookup((_, _) =>
            Task.FromResult<InstanceActivityFeed.PersonLookup?>(null));
        feed.SetAvatarImageResolver((_, _) =>
            Task.FromResult<string?>("https://files.vrchat.cloud/avatar.png"));

        feed.Apply(new[] { AvatarRow("ISHIKAWA", "Private Avatar", "Maker", 1, userId: string.Empty) });

        Assert.Equal("https://files.vrchat.cloud/avatar.png", feed.Activity.Single().AvatarImageUrl);
    }

    [Fact]
    public void ANameOnlyRowGetsTheProfileActionActivityRowsCarry()
    {
        var feed = new InstanceActivityFeed();
        feed.SetPersonLookup((_, _) => Task.FromResult<InstanceActivityFeed.PersonLookup?>(
            new InstanceActivityFeed.PersonLookup(
                SomeoneId,
                "https://files.vrchat.cloud/person.png")));
        feed.SetAvatarImageResolver((_, _) => Task.FromResult<string?>(null));

        feed.Apply(new[] { AvatarRow("ISHIKAWA", "Private Avatar", "Maker", 1, userId: string.Empty) });

        // The log had no id, but the lookup found the player, so Profile opens the same
        // VRChat profile the Activity page opens.
        var row = Assert.Single(feed.Activity);
        Assert.True(row.CanOpenProfile);
        Assert.Equal(SomeoneId, row.UserId);
        Assert.Equal(SomeoneId, row.AvatarEntry!.UserId);
    }

    [Fact]
    public void ANameOnlyRowKeepsTheProfileActionHiddenWhenNobodyMatches()
    {
        var feed = new InstanceActivityFeed();
        feed.SetPersonLookup((_, _) =>
            Task.FromResult<InstanceActivityFeed.PersonLookup?>(null));
        feed.SetAvatarImageResolver((_, _) => Task.FromResult<string?>(null));

        feed.Apply(new[] { AvatarRow("ISHIKAWA", "Private Avatar", "Maker", 1, userId: string.Empty) });

        Assert.False(Assert.Single(feed.Activity).CanOpenProfile);
    }

    [Fact]
    public void AProfileThatNamesTheAvatarBeatsASameNamedAvatarFromTheSearch()
    {
        const string own = "https://files.vrchat.cloud/chloe-davina.png";
        var searches = 0;
        var feed = new InstanceActivityFeed();
        feed.SetAvatarImageResolver((_, _) =>
        {
            searches++;
            return Task.FromResult<string?>("https://files.vrchat.cloud/someone-elses-davina.png");
        });
        feed.SetPersonLookup((_, _) => Task.FromResult<InstanceActivityFeed.PersonLookup?>(
            new InstanceActivityFeed.PersonLookup(
                SomeoneId,
                null,
                own,
                "avtr_own_davina",
                "DAVINA",
                "Jamuu")));

        feed.Apply(new[] { AvatarRow("chloe", "DAVINA", "Jamuu", 1) });

        // The profile names the same DAVINA the log did, so the ambiguous name search is
        // not even asked - it used to hand back a different avatar that shares the name.
        var row = Assert.Single(feed.Activity);
        Assert.Equal(own, row.AvatarImageUrl);
        Assert.Equal(own, row.AvatarEntry!.AvatarUrl);
        Assert.Equal(0, searches);
        Assert.DoesNotContain("profile picture", row.AvatarImageTooltip);
    }

    [Fact]
    public void AProfileThatNamesNoAvatarCannotSupplyTheRowsPicture()
    {
        // Right after a switch the profile still describes the avatar worn before it, so an
        // unnamed profile picture is exactly the borrowed one.
        var feed = new InstanceActivityFeed();
        feed.SetAvatarImageResolver((_, _) =>
            Task.FromResult<string?>("https://files.vrchat.cloud/searched-davina.png"));
        feed.SetPersonLookup((_, _) => Task.FromResult<InstanceActivityFeed.PersonLookup?>(
            new InstanceActivityFeed.PersonLookup(
                SomeoneId,
                null,
                "https://files.vrchat.cloud/previous-avatar.png",
                "avtr_previous")));

        feed.Apply(new[] { AvatarRow("chloe", "DAVINA", "Jamuu", 1) });

        var row = Assert.Single(feed.Activity);
        Assert.Equal("https://files.vrchat.cloud/searched-davina.png", row.AvatarImageUrl);
        // The id is still kept, so View avatar opens the record and a private avatar stays private.
        Assert.Equal("avtr_previous", row.AvatarEntry!.AvatarId);
    }

    [Fact]
    public void ARowsOwnIdSuppliesItsPictureWhenTheProfileNamesNothing()
    {
        const string own = "https://files.vrchat.cloud/own-davina.png";
        var feed = new InstanceActivityFeed();
        feed.SetAvatarIdImageResolver((id, name) =>
            Task.FromResult<string?>(
                string.Equals(id, "avtr_own_davina", StringComparison.Ordinal) &&
                string.Equals(name, "DAVINA", StringComparison.OrdinalIgnoreCase)
                    ? own
                    : null));
        feed.SetPersonLookup((_, _) => Task.FromResult<InstanceActivityFeed.PersonLookup?>(
            new InstanceActivityFeed.PersonLookup(
                SomeoneId,
                null,
                "https://files.vrchat.cloud/previous-avatar.png",
                "avtr_own_davina",
                null)));

        feed.Apply(new[] { AvatarRow("chloe", "DAVINA", "Jamuu", 1) });

        // The profile named no avatar, so its picture is not drawn; the id it gave is exact,
        // and the record for it names DAVINA, which is what supplies the picture.
        Settle.Until(() => feed.Activity.Single().AvatarImageUrl == own);
        var row = Assert.Single(feed.Activity);
        Assert.Equal("VRChat's record for this avatar's id", row.AvatarEntry!.AvatarPictureSource);
    }

    [Fact]
    public void ViewAvatarOpensThePlayersOwnAvatarInsteadOfSearchingTheName()
    {
        const string own = "https://files.vrchat.cloud/chloe-davina.png";
        var feed = new InstanceActivityFeed();
        feed.SetPersonLookup((_, _) => Task.FromResult<InstanceActivityFeed.PersonLookup?>(
            new InstanceActivityFeed.PersonLookup(
                SomeoneId,
                null,
                own,
                "avtr_her_davina",
                "DAVINA")));

        feed.Apply(new[] { AvatarRow("chloe", "DAVINA", "Jamuu", 1) });

        // The popup must open the record the row picture came from, so it gets the
        // profile's own avatar id and name rather than the log's name alone.
        var entry = Assert.Single(feed.Activity).AvatarEntry!;
        Assert.Equal("avtr_her_davina", entry.AvatarId);
        Assert.True(entry.AvatarIdIsAuthoritative);
        Assert.Equal("DAVINA", entry.AvatarName);
    }

    [Fact]
    public void TheProfilesAvatarAuthorReachesThePopupForALogRowWithoutOne()
    {
        var feed = new InstanceActivityFeed();
        feed.SetPersonLookup((_, _) => Task.FromResult<InstanceActivityFeed.PersonLookup?>(
            new InstanceActivityFeed.PersonLookup(
                SomeoneId,
                null,
                null,
                null,
                "Hays 2.0 (mixed)",
                "Hays Maker")));

        // The log printed the avatar's name and no author. VRChat's user record knows
        // the author, and that is what lets the popup open the public avatar by
        // name-and-author instead of locking it as "no author".
        feed.Apply(new[] { AvatarRow("SONETTO", "Hays 2.0 (mixed)", string.Empty, 1) });

        var entry = Assert.Single(feed.Activity).AvatarEntry!;
        Assert.False(entry.HasAvatar);
        Assert.Equal("Hays 2.0 (mixed)", entry.AvatarName);
        Assert.Equal("Hays Maker", entry.AvatarAuthor);
    }

    [Fact]
    public void AskingAgainReplacesANameSearchGuessWithThePlayersOwnAvatar()
    {
        const string stranger = "https://files.vrchat.cloud/someone-elses-davina.png";
        const string own = "https://files.vrchat.cloud/chloe-davina.png";
        var answer = new InstanceActivityFeed.PersonLookup(SomeoneId, null);
        var feed = new InstanceActivityFeed();
        feed.SetAvatarImageResolver((_, _) => Task.FromResult<string?>(stranger));
        feed.SetPersonLookup((_, _) => Task.FromResult<InstanceActivityFeed.PersonLookup?>(answer));

        // The log sees her switch before /auth/user names the avatar she wears, so the
        // profile has no avatar yet and the name search fills the slot.
        feed.Apply(new[] { AvatarRow("chloe", "DAVINA", "Jamuu", 1) });
        var row = Assert.Single(feed.Activity);
        Assert.Equal(stranger, row.AvatarImageUrl);

        // /auth/user catches up; the row has to ask the profile again or it keeps the guess.
        answer = new InstanceActivityFeed.PersonLookup(
            SomeoneId,
            null,
            own,
            "avtr_her_davina",
            "DAVINA");
        feed.RefreshPerson(SomeoneId, "chloe");

        Assert.Equal(own, row.AvatarImageUrl);
        Assert.Equal("avtr_her_davina", row.AvatarEntry!.AvatarId);
        Assert.True(row.AvatarEntry!.AvatarIdIsAuthoritative);
        Assert.Equal("DAVINA", row.AvatarEntry!.AvatarName);
    }

    [Fact]
    public void AnUnnamedProfileAvatarCannotReplaceTheNameSearchedAvatar()
    {
        var row = new InstanceActivityItem(AvatarRow("chloe", "DAVINA", "Jamuu", 1));

        row.SetPersonAvatarImage("https://files.vrchat.cloud/previous-avatar.png");
        row.SetAvatarImage("https://files.vrchat.cloud/other-davina.png");

        // A profile that does not name the avatar may describe the one worn before the
        // switch, so the row draws the avatar the log named instead.
        Assert.Equal("https://files.vrchat.cloud/other-davina.png", row.AvatarImageUrl);
    }

    [Fact]
    public void AProfileThatNamesTheAvatarStillBeatsTheNameSearch()
    {
        const string own = "https://files.vrchat.cloud/own.png";
        var row = new InstanceActivityItem(AvatarRow("chloe", "DAVINA", "Jamuu", 1));

        row.SetPersonAvatarImage(own, "avtr_own", "DAVINA", "Jamuu");
        row.SetAvatarImage("https://files.vrchat.cloud/other-davina.png");

        Assert.Equal(own, row.AvatarImageUrl);
    }

    [Fact]
    public void AProfileAvatarByAnotherCreatorDoesNotClaimTheSwitch()
    {
        var row = new InstanceActivityItem(AvatarRow("chloe", ":3", "gavial", 1));

        // Her profile also wears an avatar called ":3", but it is her own private one. The
        // log named gavial for this switch, so the profile's avatar is a different avatar.
        row.SetPersonAvatarImage(
            "https://files.vrchat.cloud/sykari-cat.png",
            "avtr_sykari_private",
            ":3",
            "SyKari");

        Assert.Equal(string.Empty, row.AvatarEntry!.AvatarId);
        Assert.False(row.AvatarEntry.AvatarIdIsAuthoritative);
        Assert.False(row.AvatarEntry.AvatarIdIsCurrentAvatar);
        Assert.False(row.HasAvatarImage);
    }

    [Fact]
    public void AProfileNamingAnotherAvatarDoesNotClaimTheSwitch()
    {
        var row = new InstanceActivityItem(AvatarRow("chloe", "New Look", "Jamuu", 1));

        // Her profile has moved on to another avatar. That record is about a later switch,
        // so its id, picture and name must not be stamped over the log's avatar.
        row.SetPersonAvatarImage(
            "https://files.vrchat.cloud/old-look.png",
            "avtr_old_look",
            "Old Look",
            "Maker");

        Assert.Equal(string.Empty, row.AvatarEntry!.AvatarId);
        Assert.False(row.AvatarEntry.AvatarIdIsAuthoritative);
        Assert.Equal("New Look", row.AvatarEntry.AvatarName);
        Assert.False(row.HasAvatarImage);
    }

    [Fact]
    public void WithoutAnAvatarOnTheProfileTheNameSearchStillPaintsTheRow()
    {
        var feed = new InstanceActivityFeed();
        feed.SetPersonLookup((_, _) => Task.FromResult<InstanceActivityFeed.PersonLookup?>(
            new InstanceActivityFeed.PersonLookup(
                SomeoneId,
                "https://files.vrchat.cloud/person.png",
                null)));
        feed.SetAvatarImageResolver((_, _) =>
            Task.FromResult<string?>("https://files.vrchat.cloud/avatar.png"));

        feed.Apply(new[] { AvatarRow("Someone", "Kitten", "Maker", 1) });

        // A private avatar leaves the profile without a picture, so the search is the only
        // source left and its answer is still better than a face.
        Assert.Equal("https://files.vrchat.cloud/avatar.png", feed.Activity.Single().AvatarImageUrl);
    }

    [Fact]
    public void ARosterPictureIsTheSamePictureTheActivityPageDraws()
    {
        var user = new VrcUser
        {
            Id = SomeoneId,
            DisplayName = "Someone",
            UserIcon = "https://files.vrchat.cloud/api/1/file/file_icon/1/file"
        };
        var player = new InstancePlayerItem(user, isFriend: false, isSelf: false);

        var image = InstanceActivityFeed.PlayerThumbnail(new[] { player }, SomeoneId, "Someone");
        Assert.False(string.IsNullOrWhiteSpace(image));

        // A row VRChat's log gave no id still finds the roster row by its name.
        Assert.Equal(image, InstanceActivityFeed.PlayerThumbnail(new[] { player }, string.Empty, "Someone"));
        Assert.Null(InstanceActivityFeed.PlayerThumbnail(new[] { player }, OtherId, "Other"));
    }

    [Fact]
    public void ARosterPictureThatArrivesLaterReachesTheCachedRow()
    {
        var feed = new InstanceActivityFeed();
        feed.Apply(new[] { AvatarRow("Someone", "Kitten", "Maker", 1) });
        Assert.False(feed.Activity.Single().HasAvatarImage);

        feed.SetPersonImageResolver((_, _) => "https://files.vrchat.cloud/person.png");

        Assert.Equal("https://files.vrchat.cloud/person.png", feed.Activity.Single().AvatarImageUrl);
    }

    [Fact]
    public async Task TheSharedLookupTurnsAnAvatarNameIntoItsPictureWithoutAskVrChat()
    {
        // The instance feed is handed this exact method, so a name the Activity page
        // already resolved must come back with a picture and zero requests.
        var avatarName = "ActivityIcon " + Guid.NewGuid().ToString("N");
        AvatarLookupCache.Remember(new Avatar
        {
            Id = "avtr_55555555-5555-5555-5555-555555555555",
            Name = avatarName,
            AuthorName = "Maker",
            ThumbnailImageUrl = "https://files.vrchat.cloud/api/1/file/file_icon/1/file"
        });

        using var handler = new CountingHandler();
        using var api = new VrcApiClient(null, handler);
        var activity = new ActivityFeedViewModel(api, ActivityStore.Shared);

        var image = await activity.ResolveLoggedAvatarImageAsync(avatarName, "Maker");

        Assert.False(string.IsNullOrWhiteSpace(image));
        Assert.Equal(0, handler.Requests);
    }

    private static VrChatLogActivity AvatarRow(
        string name,
        string avatar,
        string author,
        int minute,
        string userId = SomeoneId)
        => new(
            VrChatLogActivityKind.AvatarChanged,
            name,
            userId,
            avatar,
            new DateTimeOffset(2026, 11, 27, 12, minute, 0, TimeSpan.Zero),
            RepeatCount: 1,
            AvatarName: avatar,
            AvatarAuthor: author);

    private static VrChatLogSnapshot Snapshot(int revision, params VrChatLogActivity[] activity)
        => new(
            Location,
            Array.Empty<VrChatLogPlayer>(),
            Activity: activity,
            ActivityRevision: revision);

    private static VrChatLogActivity Entry(
        VrChatLogActivityKind kind,
        string name,
        int minute,
        string userId = SomeoneId)
        => new(
            kind,
            name,
            kind == VrChatLogActivityKind.Udon ? string.Empty : userId,
            kind switch
            {
                VrChatLogActivityKind.Joined => "Joined the instance",
                VrChatLogActivityKind.Left => "Left the instance",
                _ => "Udon configured for this world"
            },
            new DateTimeOffset(2026, 11, 27, 12, minute, 0, TimeSpan.Zero));

    private static void Pump(Window window)
    {
        window.UpdateLayout();
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root)
        where T : DependencyObject
    {
        if (root is T match)
        {
            yield return match;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            foreach (var nested in FindVisualChildren<T>(VisualTreeHelper.GetChild(root, index)))
            {
                yield return nested;
            }
        }
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    /// <summary>A real log file the parser reads from the start, removed with the test.</summary>
    private sealed class LogFile : IDisposable
    {
        public LogFile(params string[] lines)
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "vrccompanion-activity-" + Guid.NewGuid().ToString("N") + ".log");
            File.WriteAllText(Path, string.Join('\n', lines));
        }

        public string Path { get; }

        public void Append(params string[] lines)
            => File.AppendAllText(Path, "\n" + string.Join('\n', lines));

        public void Dispose()
        {
            try
            {
                File.Delete(Path);
            }
            catch (IOException)
            {
                // A leftover temp file is the harness's to sweep, not the test's to fail on.
            }
        }
    }
}

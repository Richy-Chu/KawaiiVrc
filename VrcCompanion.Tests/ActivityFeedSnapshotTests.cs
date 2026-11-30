using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VrcCompanion.Models;
using VrcCompanion.Services;
using VrcCompanion.ViewModels;
using Xunit;

namespace VrcCompanion.Tests;

public class ActivityFeedSnapshotTests
{
    [Fact]
    public async Task LoadUsesTheSharedFriendLoader()
    {
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);
        var calls = 0;
        feed.RefreshRequested = () =>
        {
            calls++;
            feed.ApplyFriends(new[]
            {
                new VrcUser
                {
                    Id = "usr_1",
                    DisplayName = "One",
                    Username = "one",
                    Location = "wrld_test:12345",
                    Status = "active"
                }
            });
            return Task.CompletedTask;
        };

        await feed.LoadAsync();

        Assert.Equal(1, calls);
        Assert.True(feed.HasLoaded);
        Assert.Single(feed.Entries);
    }

    [Fact]
    public void ARebuiltSnapshotDoesNotAddTheSameTransitionTwice()
    {
        // A friend whose record flaps between online and offline is rebuilt from
        // the same stored transition, but with a fresh row id. Adding it again
        // grew the timeline and rewrote the whole feed file every few seconds.
        var timestamp = new DateTimeOffset(2026, 11, 21, 23, 44, 44, TimeSpan.Zero);
        var original = new ActivityEntry
        {
            Id = "offline-usr_1-aaa",
            Type = ActivityType.FriendOffline,
            UserId = "usr_1",
            Details = "went offline",
            Timestamp = timestamp
        };
        var rebuilt = new ActivityEntry
        {
            Id = "offline-usr_1-bbb",
            Type = ActivityType.FriendOffline,
            UserId = "usr_1",
            Details = "went offline",
            Timestamp = timestamp
        };

        Assert.Single(ActivityFeedViewModel.MergeEntries(new[] { original }, new[] { rebuilt }));

        // A real second transition carries its own time and is kept.
        var later = new ActivityEntry
        {
            Id = "offline-usr_1-ccc",
            Type = ActivityType.FriendOffline,
            UserId = "usr_1",
            Details = "went offline",
            Timestamp = timestamp.AddSeconds(45)
        };
        Assert.Equal(2, ActivityFeedViewModel.MergeEntries(new[] { original }, new[] { rebuilt, later }).Count);
    }

    [Fact]
    public void SelfLogSwitchIsRecordedOnceWhenTheApiCatchesUp()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "VrcCompanionTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var api = new VrcApiClient();
            var feed = new ActivityFeedViewModel(
                api,
                new ActivityStore(Path.Combine(directory, "activity.json")),
                new FriendAvatarStore(Path.Combine(directory, "avatars.json")));
            feed.SetAccount("usr_self");
            var me = new VrcUser
            {
                Id = "usr_self",
                DisplayName = "Me",
                Username = "me",
                CurrentAvatar = "avtr_old",
                CurrentAvatarName = "Old Look",
                CurrentAvatarThumbnailImageUrl = "https://example.test/old.png",
                Location = "wrld_test:1"
            };
            feed.ApplyCurrentUser(me);

            me.CurrentAvatar = "avtr_new";
            me.CurrentAvatarName = "New Look";
            me.CurrentAvatarThumbnailImageUrl = "https://example.test/new.png";
            feed.ApplySelfLoggedAvatarChange(
                me,
                "New Look",
                "avtr_new",
                "https://example.test/new.png",
                "Me");

            // The account endpoint catching up must not duplicate the row.
            feed.ApplyCurrentUser(me);

            var avatarRows = feed.Entries
                .Where(entry =>
                    entry.Type == ActivityType.AvatarChanged &&
                    entry.UserId == me.Id)
                .ToList();
            Assert.Single(avatarRows);
            Assert.Equal("avtr_new", avatarRows[0].AvatarId);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void SnapshotDiffsDoNotInventFriendChanges()
    {
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);

        var kept = new VrcUser { Id = "usr_kept", DisplayName = "Kept", Username = "kept" };
        var removed = new VrcUser { Id = "usr_removed", DisplayName = "Removed", Username = "removed" };
        var added = new VrcUser { Id = "usr_added", DisplayName = "Added", Username = "added" };

        feed.ApplyFriends(new[] { kept, removed });
        Assert.DoesNotContain(feed.Entries, entry => entry.Type == ActivityType.FriendAdded);

        // The online-only refresh renders immediately but must not become the
        // snapshot, or the offline friend would look unfriended.
        feed.ShowOnlineFriends(new[] { kept });
        Assert.DoesNotContain(feed.Entries, entry => entry.Type == ActivityType.FriendRemoved);

        feed.ApplyFriends(new[] { kept, added });

        Assert.DoesNotContain(feed.Entries, entry => entry.Type == ActivityType.FriendAdded);
        Assert.DoesNotContain(feed.Entries, entry => entry.Type == ActivityType.FriendRemoved);

        // Only a verified relationship change may add these activity rows.
        feed.ReportFriendChange(added, added: true);
        feed.ReportFriendChange(removed, added: false);
        Assert.Contains(feed.Entries, entry =>
            entry.Type == ActivityType.FriendAdded && entry.UserId == added.Id);
        Assert.Contains(feed.Entries, entry =>
            entry.Type == ActivityType.FriendRemoved && entry.UserId == removed.Id);
    }

    private static List<VrcUser> FriendsForTheRefreshProbe() => Enumerable.Range(0, 500)
        .Select(index => new VrcUser
        {
            Id = $"usr_{index:00000000}",
            DisplayName = $"Friend {index}",
            Username = $"friend{index}",
            Status = index % 2 == 0 ? "active" : "join me",
            StatusDescription = "here",
            Bio = "bio",
            Location = $"wrld_{index:00000000}:12345~region(eu)",
            CurrentAvatarImageUrl = $"https://example.test/a{index}.png"
        })
        .ToList();

    [Fact]
    public void AnUnchangedFriendListKeepsTheRenderedRows()
    {
        // Every presence refresh hands over the full list, and it usually says
        // what the last one said. Building a feed row per friend for that cost
        // about 1.4 MB a poll on a 2,000-friend account and rebuilt the page.
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);
        feed.ApplyFriends(FriendsForTheRefreshProbe());
        var rendered = feed.Entries;
        Assert.NotEmpty(rendered);

        // Build the second snapshot before the measurement: a 500-friend list
        // is ~486 KB of objects on its own.
        var repeated = FriendsForTheRefreshProbe();
        var before = GC.GetAllocatedBytesForCurrentThread();
        feed.ApplyFriends(repeated);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Same(rendered, feed.Entries);
        Assert.True(
            allocated < 128 * 1024,
            $"An unchanged friend list allocated {allocated:N0} B and should only refresh its bookkeeping.");
    }

    [Fact]
    public void AChangedFriendListStillRebuildsTheFeed()
    {
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);
        feed.ApplyFriends(FriendsForTheRefreshProbe());
        var rendered = feed.Entries;

        var moved = FriendsForTheRefreshProbe();
        moved[10].Location = "wrld_moved:99999~region(us)";
        feed.ApplyFriends(moved);

        Assert.NotSame(rendered, feed.Entries);
        Assert.Contains(feed.Entries, entry =>
            entry.Type == ActivityType.FriendJoinedWorld && entry.UserId == moved[10].Id);
    }

    [Fact]
    public void ActivityFiltersIncludeAllAndApplyTheOfflineSetting()
    {
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);
        var friend = new VrcUser
        {
            Id = "usr_1",
            DisplayName = "Friend",
            Username = "friend",
            Location = "wrld_test:12345",
            Status = "active"
        };

        feed.ApplyFriends(new[] { friend });
        feed.ApplyFriends(new[]
        {
            new VrcUser
            {
                Id = friend.Id,
                DisplayName = friend.DisplayName,
                Username = friend.Username,
                Location = "offline",
                Status = "offline"
            }
        });

        var offline = feed.Filters.Single(option => option.Type == ActivityType.FriendOffline);
        feed.SelectedFilterOption = offline;
        Assert.All(feed.Entries, entry => Assert.Equal(ActivityType.FriendOffline, entry.Type));

        feed.SelectedFilterOption = feed.Filters[0];
        Assert.NotEmpty(feed.Entries);

        feed.ShowOfflineFriends = false;
        Assert.DoesNotContain(feed.Entries, entry => entry.Type == ActivityType.FriendOffline);
    }

    [Fact]
    public void AvatarChangeIsShownAndRetainedAcrossRefreshes()
    {
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);
        var friend = new VrcUser
        {
            Id = "usr_avatar",
            DisplayName = "Avatar Friend",
            Username = "avatarfriend",
            CurrentAvatar = "avtr_old",
            Location = "wrld_test:12345",
            Status = "active"
        };

        feed.ApplyFriends(new[] { friend });
        feed.ApplyFriends(new[]
        {
            new VrcUser
            {
                Id = friend.Id,
                DisplayName = friend.DisplayName,
                Username = friend.Username,
                CurrentAvatar = "avtr_new",
                Location = friend.Location,
                Status = friend.Status
            }
        });

        var avatar = Assert.Single(feed.Entries, entry => entry.Type == ActivityType.AvatarChanged);
        Assert.Equal("avtr_new", avatar.AvatarId);

        // The fast online refresh must also see the change without treating
        // offline friends as removed from the complete snapshot.
        feed.ApplyFriends(new[]
        {
            new VrcUser
            {
                Id = friend.Id,
                DisplayName = friend.DisplayName,
                Username = friend.Username,
                CurrentAvatar = "avtr_new",
                Location = friend.Location,
                Status = friend.Status
            }
        });
        feed.ApplyOnlineFriends(new[]
        {
            new VrcUser
            {
                Id = friend.Id,
                DisplayName = friend.DisplayName,
                Username = friend.Username,
                CurrentAvatar = "avtr_newer",
                Location = friend.Location,
                Status = friend.Status
            }
        });
        Assert.Contains(feed.Entries, entry =>
            entry.Type == ActivityType.AvatarChanged && entry.AvatarId == "avtr_newer");

        // A later snapshot with the same avatar must not make the event vanish.
        feed.ApplyFriends(new[]
        {
            new VrcUser
            {
                Id = friend.Id,
                DisplayName = friend.DisplayName,
                Username = friend.Username,
                CurrentAvatar = "avtr_newer",
                Location = friend.Location,
                Status = friend.Status
            }
        });
        Assert.Contains(feed.Entries, entry =>
            entry.Type == ActivityType.AvatarChanged && entry.AvatarId == "avtr_newer");

        feed.SelectedFilterOption = feed.Filters.Single(option => option.Type == ActivityType.AvatarChanged);
        Assert.All(feed.Entries, entry => Assert.Equal(ActivityType.AvatarChanged, entry.Type));
    }

    [Fact]
    public void ProfileAvatarImageChangeIsDetectedWhenCurrentAvatarDidNotChange()
    {
        var before = new VrcUser
        {
            Id = "usr_one",
            IconUrl = "https://api.vrchat.cloud/api/1/image/file_old/1/256",
            CurrentAvatar = "avtr_old"
        };
        var after = new VrcUser
        {
            Id = "usr_one",
            IconUrl = "https://api.vrchat.cloud/api/1/image/file_new/1/256",
            CurrentAvatar = "avtr_old"
        };

        var image = ActivityFeedViewModel.DetectProfileAvatarChange(after, before);

        Assert.Equal(after.IconUrl, image);
    }

    [Fact]
    public void ProfileAvatarImageChangeIsIgnoredWhenCurrentAvatarChanged()
    {
        var before = new VrcUser
        {
            Id = "usr_one",
            IconUrl = "https://api.vrchat.cloud/api/1/image/file_old/1/256",
            CurrentAvatar = "avtr_old"
        };
        var after = new VrcUser
        {
            Id = "usr_one",
            IconUrl = "https://api.vrchat.cloud/api/1/image/file_new/1/256",
            CurrentAvatar = "avtr_new"
        };

        Assert.Null(ActivityFeedViewModel.DetectProfileAvatarChange(after, before));
    }

    [Fact]
    public void RepeatedWorldAndPresenceChangesAreNotSwallowedByStableIds()
    {
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);

        static VrcUser Friend(string location) => new()
        {
            Id = "usr_repeat",
            DisplayName = "Repeat Friend",
            Username = "repeat",
            Location = location,
            Status = "active"
        };

        feed.ApplyFriends(new[] { Friend("wrld_one:1") });
        feed.ApplyFriends(new[] { Friend("wrld_two:2") });
        feed.ApplyFriends(new[] { Friend("wrld_three:3") });

        Assert.Equal(2, feed.Entries.Count(entry => entry.Type == ActivityType.FriendJoinedWorld));

        feed.ApplyFriends(new[] { Friend("offline") });
        feed.ApplyFriends(new[] { Friend("wrld_four:4") });

        Assert.Single(feed.Entries, entry => entry.Type == ActivityType.FriendOffline);
        Assert.Equal(2, feed.Entries.Count(entry => entry.Type == ActivityType.FriendOnline));
    }

    [Fact]
    public void ChangingBackToThePreviousAvatarCreatesAnotherEvent()
    {
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);

        static VrcUser Friend(string avatar) => new()
        {
            Id = "usr_avatar_cycle",
            DisplayName = "Avatar Cycle",
            Username = "avatarcycle",
            CurrentAvatar = avatar,
            Location = "wrld_test:12345",
            Status = "active"
        };

        feed.ApplyFriends(new[] { Friend("avtr_a") });
        feed.ApplyFriends(new[] { Friend("avtr_b") });
        feed.ApplyFriends(new[] { Friend("avtr_a") });

        Assert.Equal(2, feed.Entries.Count(entry => entry.Type == ActivityType.AvatarChanged));
    }

    [Fact]
    public void TravelingIsNotReportedAsGoingOffline()
    {
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);

        static VrcUser Friend(string location) => new()
        {
            Id = "usr_travel",
            DisplayName = "Traveler",
            Username = "traveler",
            Location = location,
            Status = "active"
        };

        feed.ApplyFriends(new[] { Friend("wrld_one:1") });
        feed.ApplyFriends(new[] { Friend("traveling") });

        Assert.DoesNotContain(feed.Entries, entry => entry.Type == ActivityType.FriendOffline);

        feed.ApplyFriends(new[] { Friend("wrld_two:2") });
        Assert.Contains(feed.Entries, entry => entry.Type == ActivityType.FriendJoinedWorld);
    }

    [Fact]
    public void JoinMeAndBusyFriendsStillCountAsOnline()
    {
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);
        feed.ApplyFriends(new[]
        {
            new VrcUser
            {
                Id = "usr_joinme",
                DisplayName = "Join Me",
                Username = "joinme",
                Location = "wrld_test:12345",
                Status = "join me"
            },
            new VrcUser
            {
                Id = "usr_busy",
                DisplayName = "Busy",
                Username = "busy",
                Location = "wrld_test:12345",
                Status = "busy"
            },
            new VrcUser
            {
                Id = "usr_stale",
                DisplayName = "Stale Location",
                Username = "stale",
                Location = "wrld_test:12345",
                Status = "offline"
            }
        });

        Assert.Equal(2, feed.Entries.Count(entry => entry.Type == ActivityType.FriendOnline));
    }

    [Fact]
    public void InitialOnlineLoadSeedsTheBaselineForTheFullLoad()
    {
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);
        var friend = new VrcUser
        {
            Id = "usr_baseline",
            DisplayName = "Baseline",
            Username = "baseline",
            Location = "wrld_test:12345",
            Status = "active"
        };

        feed.ApplyOnlineFriends(new[] { friend });
        feed.ApplyFriends(new[] { friend });

        Assert.Single(feed.Entries, entry => entry.Type == ActivityType.FriendOnline);
    }

    [Fact]
    public void FullFriendSnapshotReportsEveryFriendChecked()
    {
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);
        feed.ApplyFriends(new[]
        {
            new VrcUser { Id = "usr_one", DisplayName = "One", Username = "one" },
            new VrcUser { Id = "usr_two", DisplayName = "Two", Username = "two" }
        });

        Assert.Equal(2, feed.CheckedFriendCount);
        Assert.Contains("2 friends", feed.CheckedFriendsText);
    }

    [Fact]
    public void LoggedAvatarSwitchAddsAnAvatarChangeWithoutAnApiUpdate()
    {
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);
        var friend = new VrcUser
        {
            Id = "usr_one",
            DisplayName = "One",
            Username = "one",
            Location = "wrld_test:12345~region(us)"
        };

        feed.ApplyLoggedAvatarChange(friend, "AC-Moe-Green");

        var entry = Assert.Single(feed.Entries);
        Assert.Equal(ActivityType.AvatarChanged, entry.Type);
        Assert.Equal("usr_one", entry.UserId);
        Assert.Contains("AC-Moe-Green", entry.Details);
    }

    [Fact]
    public void ALoggedSwitchKeepsItsRecordsIdButNeverItsUnnamedPicture()
    {
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);

        // VRChat's user payload carries the avatar id and a picture but not the avatar's
        // name. Right after a switch that payload still describes the avatar the player
        // wore before, so its picture belongs to the previous avatar and not this row.
        var friend = new VrcUser
        {
            Id = "usr_one",
            DisplayName = "One",
            Username = "one",
            CurrentAvatar = "avtr_her_davina",
            CurrentAvatarThumbnailImageUrl =
                "https://api.vrchat.cloud/api/1/image/file_previous_avatar/1/256",
            Location = "wrld_test:12345~region(us)"
        };

        feed.ApplyLoggedAvatarChange(friend, "DAVINA", "Jamuu");

        var entry = Assert.Single(feed.Entries);
        Assert.Equal("avtr_her_davina", entry.AvatarId);
        Assert.True(entry.AvatarIdIsAuthoritative);
        Assert.Equal(string.Empty, entry.AvatarUrl);
        Assert.Equal(string.Empty, entry.AvatarPictureSource);
        Assert.Equal("DAVINA", entry.EffectiveAvatarName);
    }

    [Fact]
    public async Task ALoggedSwitchesPictureComesFromTheRecordThatNamesIt()
    {
        TestHooks.UseCommunityHandler(new MisuRecordHandler());
        try
        {
            using var api = new VrcApiClient(null, new MisuRecordHandler());
            var feed = new ActivityFeedViewModel(api);
            feed.SetAccount("acct_misu");
            var friend = new VrcUser
            {
                Id = "usr_misu",
                DisplayName = "Misu Fan",
                Username = "misu_fan",
                CurrentAvatar = "avtr_misu",
                CurrentAvatarThumbnailImageUrl =
                    "https://api.vrchat.cloud/api/1/image/file_previous_avatar/1/256",
                Location = "wrld_test:1"
            };

            feed.ApplyLoggedAvatarChange(friend, "Misu", "Misu Maker");

            var entry = Assert.Single(feed.Entries);
            Assert.Equal("avtr_misu", entry.AvatarId);
            Assert.DoesNotContain("file_previous_avatar", entry.AvatarUrl);

            // Reading the kept id answers with "Misu" itself, so only now does the row get
            // a picture - the one that record belongs to.
            Settle.Until(() => entry.AvatarUrl.Length > 0);
            Assert.Contains("file_misu_record", entry.AvatarUrl);
            Assert.Equal("VRChat's record for this row's saved id", entry.AvatarPictureSource);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public void ALateCreatorNamesTheRowThatWasSavedWithoutIt()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "VrcCompanionTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            TestHooks.UseCommunityHandler(new LateAuthorRecordHandler());
            using var api = new VrcApiClient(null, new LateAuthorRecordHandler());
            var feed = new ActivityFeedViewModel(
                api,
                new ActivityStore(Path.Combine(directory, "activity.json")),
                new FriendAvatarStore(Path.Combine(directory, "avatars.json")));
            feed.SetAccount("acct_late_author");
            var friend = new VrcUser
            {
                Id = "usr_late",
                DisplayName = "Late",
                Username = "late",
                Location = "wrld_test:1"
            };

            // VRChat wrote the switch before the download finished, so the row was saved
            // without its creator and had nothing to search by.
            feed.ApplyLoggedAvatarChange(friend, "Vesta", null);
            var entry = Assert.Single(feed.Entries);
            Assert.True(string.IsNullOrWhiteSpace(entry.AvatarAuthor));

            // The unpack line lands afterwards and names the creator.
            feed.ApplyLoggedAvatarAuthor("usr_late", "Vesta", "Siniiq");

            Assert.Equal("Siniiq", entry.AvatarAuthor);
            Settle.Until(() => entry.AvatarUrl.Length > 0);
            Assert.Equal("avtr_vesta", entry.AvatarId);
            Assert.Contains("file_vesta", entry.AvatarUrl);
            Assert.Equal("A public avatar index (by name and creator)", entry.AvatarPictureSource);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void APunctuationOnlySpellingDifferenceStillNamesTheRowsAvatar()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "VrcCompanionTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var api = new VrcApiClient(null, new CassidyRecordHandler());
            var feed = new ActivityFeedViewModel(
                api,
                new ActivityStore(Path.Combine(directory, "activity.json")),
                new FriendAvatarStore(Path.Combine(directory, "avatars.json")));
            feed.SetAccount("acct_cassidy");
            var friend = new VrcUser
            {
                Id = "usr_cassidy",
                DisplayName = "Cassidy",
                Username = "cassidy",
                CurrentAvatar = "avtr_cassidy",
                CurrentAvatarThumbnailImageUrl =
                    "https://api.vrchat.cloud/api/1/image/file_previous/1/256",
                Location = "wrld_test:1"
            };

            // The log spells it "!~Cassidy~!" and the record "ǃ~Cassidy~ǃ". The id came from
            // the player's own record, so only the punctuation differs - and an exact name
            // comparison refused that record and left the row without its picture.
            feed.ApplyLoggedAvatarChange(friend, "!~Cassidy~!", null);

            var entry = Assert.Single(feed.Entries);
            Settle.Until(() => entry.AvatarUrl.Length > 0);
            Assert.Equal("avtr_cassidy", entry.AvatarId);
            Assert.Contains("file_cassidy", entry.AvatarUrl);
            Assert.Equal("VRChat's record for this row's saved id", entry.AvatarPictureSource);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void StoredRowsTakeTheCreatorTheCurrentLogKnowsForThatAvatar()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "VrcCompanionTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var activityPath = Path.Combine(directory, "activity.json");
            var store = new ActivityStore(activityPath);
            store.Save(
                "acct_heal_authors",
                new[]
                {
                    new ActivityEntry
                    {
                        Id = "avatar-usr_heal-log-vesta",
                        Type = ActivityType.AvatarChanged,
                        UserId = "usr_heal",
                        DisplayName = "Heal",
                        AvatarName = "Vesta",
                        Details = "changed avatar · Vesta",
                        Timestamp = DateTimeOffset.UtcNow.AddHours(-2),
                        Location = "wrld_test:1"
                    },
                    new ActivityEntry
                    {
                        Id = "avatar-usr_summer-log-v1",
                        Type = ActivityType.AvatarChanged,
                        UserId = "usr_summer",
                        DisplayName = "Summer",
                        AvatarName = "Summer V1",
                        Details = "changed avatar · Summer V1",
                        Timestamp = DateTimeOffset.UtcNow.AddHours(-3),
                        Location = "wrld_test:1"
                    },
                    new ActivityEntry
                    {
                        Id = "avatar-usr_old-log-mako",
                        Type = ActivityType.AvatarChanged,
                        UserId = "usr_old",
                        DisplayName = "Old",
                        AvatarName = "Mako",
                        Details = "changed avatar · Mako",
                        // Long before the log this app is reading; its avatar may be a
                        // different one that only shares the name.
                        Timestamp = DateTimeOffset.UtcNow.AddDays(-3),
                        Location = "wrld_test:1"
                    }
                });

            var handler = new NoAvatarRecordsHandler();
            TestHooks.UseCommunityHandler(handler);
            using var api = new VrcApiClient(null, handler);
            var feed = new ActivityFeedViewModel(
                api,
                store,
                new FriendAvatarStore(Path.Combine(directory, "avatars.json")));
            feed.SetAccount("acct_heal_authors");
            Assert.True(feed.HasLoaded);

            // The current log knows what each player is wearing now. Vesta's creator fills the
            // stored row that was saved before the unpack line arrived. The same player has
            // since moved to "Summer V2", and that must not name their older "Summer V1" row.
            feed.ApplyLoggedAvatarAuthors(
                new Dictionary<string, (string AvatarName, string Author)>(StringComparer.Ordinal)
                {
                    ["usr_heal"] = ("Vesta", "Siniiq"),
                    ["usr_summer"] = ("Summer V2", "Maker"),
                    ["usr_old"] = ("Mako", "Maker")
                });

            Assert.Equal(
                "Siniiq",
                Assert.Single(feed.Entries, entry => entry.Id == "avatar-usr_heal-log-vesta").AvatarAuthor);
            Assert.True(string.IsNullOrWhiteSpace(
                Assert.Single(feed.Entries, entry => entry.Id == "avatar-usr_summer-log-v1").AvatarAuthor));
            Assert.True(string.IsNullOrWhiteSpace(
                Assert.Single(feed.Entries, entry => entry.Id == "avatar-usr_old-log-mako").AvatarAuthor));

            // It is saved with the row, so the next launch does not have to heal it again.
            var reloaded = store.Load("acct_heal_authors");
            Assert.Equal(
                "Siniiq",
                Assert.Single(reloaded, entry => entry.Id == "avatar-usr_heal-log-vesta").AvatarAuthor);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ARecordNamingADifferentAvatarDoesNotClaimTheSwitch()
    {
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);
        var friend = new VrcUser
        {
            Id = "usr_one",
            DisplayName = "One",
            Username = "one",
            CurrentAvatar = "avtr_old",
            CurrentAvatarName = "Old Look",
            CurrentAvatarThumbnailImageUrl = "https://example.test/old.png",
            Location = "wrld_test:12345~region(us)"
        };

        feed.ApplyLoggedAvatarChange(friend, "New Look", "Maker");

        // The profile is about another switch, so this row keeps its own name and the
        // existing lookup path instead of pretending to be the avatar they wear now.
        var entry = Assert.Single(feed.Entries);
        Assert.Equal(string.Empty, entry.AvatarId);
        Assert.False(entry.AvatarIdIsAuthoritative);
        Assert.Equal("New Look", entry.EffectiveAvatarName);
    }

    [Fact]
    public async Task ALoggedSwitchDoesNotBorrowAnAvatarByAnotherAuthor()
    {
        TestHooks.UseCommunityHandler(new AuthorCheckAvatarHandler());
        try
        {
            using var api = new VrcApiClient(null, new AuthorCheckAvatarHandler());
            var feed = new ActivityFeedViewModel(api);

            // VRChat's log says the avatar is by Creator One; the only public record
            // with that name is by Creator Two, which is a different avatar.
            Assert.Null(await feed.ResolveLoggedAvatarImageAsync("Author Check", "Creator One"));

            // The same name with the author the log wrote resolves as before.
            Assert.False(string.IsNullOrWhiteSpace(
                await feed.ResolveLoggedAvatarImageAsync("Author Check", "Creator Two")));
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task AnAuthorlessSwitchDoesNotTakeAnotherAvatarsCachedPicture()
    {
        TestHooks.UseCommunityHandler(new AuthorCheckAvatarHandler());
        try
        {
            using var api = new VrcApiClient(null, new AuthorCheckAvatarHandler());
            var feed = new ActivityFeedViewModel(api);

            // One switch named the creator, so that avatar is in the session cache.
            Assert.False(string.IsNullOrWhiteSpace(
                await feed.ResolveLoggedAvatarImageAsync("Author Check", "Creator Two")));

            // A second row with the same avatar name named no creator. It cannot tell that
            // record from any other avatar that shares the name, so the cached picture must
            // not stand in for it - that is how a row drew somebody else's avatar.
            Assert.Null(await feed.ResolveLoggedAvatarImageAsync("Author Check", null));
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public void AReloadedRowDropsAPictureNoRecordEverConfirmed()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "VrcCompanionTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new ActivityStore(Path.Combine(directory, "activity.json"));
            // One row saved by 1.0.167 with the picture of a friend record that never named
            // the avatar, one confirmed by the record that did.
            store.Save(
                "acct_old",
                new[]
                {
                    new ActivityEntry
                    {
                        Id = "avatar-usr_old-log-previous",
                        Type = ActivityType.AvatarChanged,
                        UserId = "usr_old",
                        DisplayName = "Old",
                        AvatarName = "Misu",
                        AvatarId = "avtr_previous",
                        AvatarIdIsAuthoritative = true,
                        AvatarIdIsCurrentAvatar = true,
                        AvatarUrl = "https://api.vrchat.cloud/api/1/image/file_previous/1/256",
                        Details = "changed avatar · Misu",
                        Timestamp = DateTimeOffset.UtcNow.AddMinutes(-5),
                        Location = "wrld_test:1"
                    },
                    new ActivityEntry
                    {
                        Id = "avatar-usr_old-log-confirmed",
                        Type = ActivityType.AvatarChanged,
                        UserId = "usr_old",
                        DisplayName = "Old",
                        AvatarName = "Misu",
                        AvatarId = "avtr_confirmed",
                        AvatarIdIsAuthoritative = true,
                        AvatarIdIsCurrentAvatar = true,
                        AvatarUrl = "https://api.vrchat.cloud/api/1/image/file_confirmed/1/256",
                        AvatarPictureSource = "VRChat's record for this row's saved id",
                        Details = "changed avatar · Misu",
                        Timestamp = DateTimeOffset.UtcNow.AddMinutes(-4),
                        Location = "wrld_test:1"
                    }
                });

            using var api = new VrcApiClient();
            var feed = new ActivityFeedViewModel(
                api,
                store,
                new FriendAvatarStore(Path.Combine(directory, "avatars.json")));

            feed.SetAccount("acct_old");

            var borrowed = feed.Entries.First(entry => entry.AvatarId == "avtr_previous");
            Assert.Equal(string.Empty, borrowed.AvatarUrl);
            // The id is kept, so the row still opens the avatar and its own record.
            Assert.Equal("avtr_previous", borrowed.AvatarId);
            Assert.True(borrowed.CanOpenAvatar);
            var confirmed = feed.Entries.First(entry => entry.AvatarId == "avtr_confirmed");
            Assert.Contains("file_confirmed", confirmed.AvatarUrl);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task AnOlderPageResolvesItsRowsFromTheirOwnId()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "VrcCompanionTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new ActivityStore(Path.Combine(directory, "activity.json"));
            // More than one page of switch rows that kept an id but no picture or name, the
            // shape a row saved by an older build has. The startup backfill only reaches the
            // newest rows, so page 2 used to keep its empty slots for good.
            var timestamp = DateTimeOffset.UtcNow;
            store.Save(
                "acct_pages",
                Enumerable.Range(0, ActivityFeedViewModel.PageSize + 3)
                    .Select(index => new ActivityEntry
                    {
                        Id = $"avatar-usr_pages-log-{index}",
                        Type = ActivityType.AvatarChanged,
                        UserId = "usr_pages",
                        DisplayName = "Pages",
                        AvatarId = "avtr_misu",
                        Details = "changed avatar",
                        Timestamp = timestamp.AddMinutes(-index),
                        Location = "wrld_test:1"
                    }));

            TestHooks.UseCommunityHandler(new MisuRecordHandler());
            using var api = new VrcApiClient(null, new MisuRecordHandler());
            var feed = new ActivityFeedViewModel(api, store, new FriendAvatarStore(Path.Combine(directory, "avatars.json")));

            feed.SetAccount("acct_pages");
            Settle.Until(() => feed.Entries.Count > 0 &&
                               feed.Entries.All(entry => entry.AvatarUrl.Length > 0));

            feed.NextPageCommand.Execute(null);

            var rest = feed.Entries.Where(entry => entry.AvatarUrl.Length == 0).ToList();
            Settle.Until(() => rest.All(entry => entry.AvatarUrl.Length > 0));
            Assert.All(rest, entry =>
            {
                Assert.Contains("file_misu_record", entry.AvatarUrl);
                Assert.Equal("Misu", entry.EffectiveAvatarName);
            });
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void EveryAvatarRowOpensACardInsteadOfADeadButton()
    {
        // VRChat's log sometimes names no avatar at all, and the friend record gave no id, so
        // there is nothing to look up - but the row still opens its card and says so.
        var entry = new ActivityEntry
        {
            Type = ActivityType.AvatarChanged,
            Details = "changed avatar",
            Timestamp = DateTimeOffset.UtcNow
        };

        Assert.True(entry.CanOpenAvatar);
        Assert.False(entry.HasAvatarImage);
        Assert.Contains("did not name", entry.AvatarActionTooltip);
    }

    [Fact]
    public void ASavedSwitchRowNeverBorrowsAnotherRowsPicture()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "VrcCompanionTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new ActivityStore(Path.Combine(directory, "activity.json"));
            // Two switch rows for one person. The store used to share a picture between a
            // person's rows by user id, so the older row without a name drew the newer row's
            // avatar - the borrowed picture, re-created on every load.
            store.Save(
                "acct_borrow",
                new[]
                {
                    new ActivityEntry
                    {
                        Id = "avatar-usr_borrow-new",
                        Type = ActivityType.AvatarChanged,
                        UserId = "usr_borrow",
                        DisplayName = "Borrow",
                        AvatarName = "New Look",
                        AvatarId = "avtr_new",
                        AvatarUrl = "https://api.vrchat.cloud/api/1/image/file_new/1/256",
                        AvatarPictureSource = "The picture VRChat reported for this avatar",
                        Details = "changed avatar · New Look",
                        Timestamp = DateTimeOffset.UtcNow.AddMinutes(-5),
                        Location = "wrld_test:1"
                    },
                    new ActivityEntry
                    {
                        Id = "avatar-usr_borrow-old",
                        Type = ActivityType.AvatarChanged,
                        UserId = "usr_borrow",
                        DisplayName = "Borrow",
                        AvatarName = "Misu",
                        Details = "changed avatar · Misu",
                        Timestamp = DateTimeOffset.UtcNow.AddMinutes(-10),
                        Location = "wrld_test:1"
                    }
                });

            var loaded = store.Load("acct_borrow");

            var older = loaded.Single(entry => entry.AvatarName == "Misu");
            Assert.Equal(string.Empty, older.AvatarUrl);
            var newer = loaded.Single(entry => entry.AvatarName == "New Look");
            Assert.Contains("file_new", newer.AvatarUrl);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void AReloadedRowTakesItsPictureBackOnlyFromItsOwnAvatar()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "VrcCompanionTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var activityPath = Path.Combine(directory, "activity.json");
            var store = new ActivityStore(activityPath);
            store.Save(
                "acct_heal",
                new[]
                {
                    new ActivityEntry
                    {
                        Id = "avatar-usr_heal-log-misu",
                        Type = ActivityType.AvatarChanged,
                        UserId = "usr_heal",
                        DisplayName = "Heal",
                        AvatarName = "Misu",
                        AvatarId = "avtr_misu",
                        Details = "changed avatar · Misu",
                        Timestamp = DateTimeOffset.UtcNow.AddMinutes(-5),
                        Location = "wrld_test:1"
                    },
                    new ActivityEntry
                    {
                        Id = "avatar-usr_heal-log-stale",
                        Type = ActivityType.AvatarChanged,
                        UserId = "usr_heal",
                        DisplayName = "Heal",
                        AvatarName = "Other",
                        AvatarId = "avtr_misu",
                        Details = "changed avatar · Other",
                        Timestamp = DateTimeOffset.UtcNow.AddMinutes(-6),
                        Location = "wrld_test:1"
                    }
                });

            // This player's confirmed history knows "Misu" by that exact id, and nothing
            // by the name "Other".
            var avatars = new FriendAvatarStore(Path.Combine(directory, "avatars.json"));
            avatars.Observe(
                "acct_heal",
                "usr_heal",
                "avtr_misu",
                "Misu",
                "https://api.vrchat.cloud/api/1/file/file_misu/1/file",
                "https://api.vrchat.cloud/api/1/image/file_misu/1/256",
                "Misu Maker");

            using var api = new VrcApiClient();
            var feed = new ActivityFeedViewModel(api, store, avatars);

            feed.SetAccount("acct_heal");

            Settle.Until(() => feed.Entries
                .First(entry => entry.AvatarName == "Misu").AvatarUrl.Length > 0);
            var misu = feed.Entries.First(entry => entry.AvatarName == "Misu");
            Assert.Contains("file_misu", misu.AvatarUrl);
            Assert.Equal("Saved avatar history - the same avatar id and name", misu.AvatarPictureSource);

            // The id is that same avatar, but this row's log names another one, so the
            // picture it belongs to is not this row's picture.
            var other = feed.Entries.First(entry => entry.AvatarName == "Other");
            Assert.Equal(string.Empty, other.AvatarUrl);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ARecordNamingAnotherAvatarNeverRenamesTheSwitch()
    {
        TestHooks.UseCommunityHandler(new AuthorCheckAvatarHandler());
        try
        {
            var directory = Path.Combine(
                Path.GetTempPath(),
                "VrcCompanionTests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var handler = new StaleIdAvatarHandler();
                using var api = new VrcApiClient(null, handler);
                var store = new ActivityStore(Path.Combine(directory, "activity.json"));
                // A saved log row: the switch was "Misu", and the id it captured still opens
                // the avatar the player wore before the switch.
                store.Save(
                    "acct_stale",
                    new[]
                    {
                        new ActivityEntry
                        {
                            Id = "avatar-usr_stale-log-misu",
                            Type = ActivityType.AvatarChanged,
                            UserId = "usr_stale",
                            DisplayName = "Stale",
                            UserName = "stale",
                            AvatarName = "Misu",
                            AvatarId = "avtr_stale",
                            Details = "changed avatar · Misu",
                            Timestamp = DateTimeOffset.UtcNow,
                            Location = "wrld_test:1",
                            IsOnline = true
                        }
                    });

                var feed = new ActivityFeedViewModel(
                    api,
                    store,
                    new FriendAvatarStore(Path.Combine(directory, "avatars.json")));
                feed.SetAccount("acct_stale");

                Settle.Until(() => handler.AvatarGets > 0);
                await Task.Delay(200);

                var entry = Assert.Single(feed.Entries);
                Assert.Equal("Misu", entry.EffectiveAvatarName);
                Assert.DoesNotContain("Old Avatar", entry.Details);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public void EachAvatarRowDrawsThatPlayersOwnCurrentAvatarPicture()
    {
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);

        static VrcUser Friend(string id, string avatar, string file) => new()
        {
            Id = id,
            DisplayName = id,
            Username = id,
            CurrentAvatar = avatar,
            CurrentAvatarName = avatar,
            CurrentAvatarThumbnailImageUrl =
                $"https://api.vrchat.cloud/api/1/image/{file}/1/256",
            Location = "wrld_test:1",
            Status = "active"
        };

        feed.ApplyFriends(new[]
        {
            Friend("usr_row_a", "avtr_a_one", "file_a_one"),
            Friend("usr_row_b", "avtr_b_one", "file_b_one")
        });
        feed.ApplyFriends(new[]
        {
            Friend("usr_row_a", "avtr_a_two", "file_a_two"),
            Friend("usr_row_b", "avtr_b_two", "file_b_two")
        });

        var rows = feed.Entries
            .Where(entry => entry.Type == ActivityType.AvatarChanged)
            .ToList();
        var rowA = Assert.Single(rows, entry => entry.UserId == "usr_row_a");
        var rowB = Assert.Single(rows, entry => entry.UserId == "usr_row_b");
        Assert.Contains("file_a_two", rowA.AvatarUrl);
        Assert.Contains("file_b_two", rowB.AvatarUrl);
        Assert.DoesNotContain("file_b_two", rowA.AvatarUrl);
        Assert.DoesNotContain("file_a_two", rowB.AvatarUrl);
    }

    [Fact]
    public void AnAvatarRememberedBeforeRowsWereConfirmedDoesNotNameASwitch()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "VrcCompanionTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "avatars.json");
            // A history row as the old name search wrote it: an id and a picture, no creator
            // and no confirmation, because the guess was never checked against a record.
            File.WriteAllText(
                path,
                """
                {"accounts":{"acct_guess":{"users":{"usr_guess":[{
                  "avatarId":"avtr_guess",
                  "name":"Same Name",
                  "imageUrl":"https://api.vrchat.cloud/api/1/file/file_guess/1/file",
                  "thumbnailUrl":"https://api.vrchat.cloud/api/1/image/file_guess/1/256",
                  "seenAt":"2026-01-01T00:00:00+00:00"
                }]}}}}
                """);

            TestHooks.UseCommunityHandler(new AuthorCheckAvatarHandler());
            using var api = new VrcApiClient(null, new AuthorCheckAvatarHandler());
            var store = new FriendAvatarStore(path);
            var feed = new ActivityFeedViewModel(
                api,
                new ActivityStore(Path.Combine(directory, "activity.json")),
                store);
            feed.SetAccount("acct_guess");
            var friend = new VrcUser
            {
                Id = "usr_guess",
                DisplayName = "Guesser",
                Username = "guesser",
                Location = "wrld_test:1"
            };

            feed.ApplyLoggedAvatarChange(friend, "Same Name");

            var guessed = Assert.Single(feed.Entries);
            Assert.Equal(string.Empty, guessed.AvatarId);
            Assert.False(guessed.AvatarIdIsAuthoritative);

            // A row the player's own record confirmed still names the switch.
            store.Observe(
                "acct_guess",
                "usr_guess",
                "avtr_real",
                "Same Name",
                "https://api.vrchat.cloud/api/1/file/file_real/1/file",
                "https://api.vrchat.cloud/api/1/image/file_real/1/256",
                "Real Maker");
            feed.ApplyLoggedAvatarChange(friend, "Same Name");

            Assert.Contains(
                feed.Entries,
                row => string.Equals(row.AvatarId, "avtr_real", StringComparison.Ordinal));
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void TheAccountCatchingUpGivesTheSelfLogRowItsOwnAvatar()
    {
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);
        var self = new VrcUser
        {
            Id = "usr_self",
            DisplayName = "Me",
            Username = "me",
            CurrentAvatarName = "Old Look"
        };
        feed.ApplyCurrentUser(self);

        // The log sees the switch first: a name, no id and no picture.
        feed.ApplySelfLoggedAvatarChange(self, "New Look", string.Empty, string.Empty, null);
        var row = Assert.Single(feed.Entries);
        Assert.Equal(string.Empty, row.AvatarId);

        // /auth/user then reports the avatar this account actually wears.
        var caughtUp = new VrcUser
        {
            Id = "usr_self",
            DisplayName = "Me",
            Username = "me",
            CurrentAvatar = "avtr_self_new",
            CurrentAvatarName = "New Look",
            CurrentAvatarThumbnailImageUrl =
                "https://api.vrchat.cloud/api/1/image/file_self_new/1/256"
        };
        feed.ApplyCurrentUser(caughtUp);

        // The same row, not a second one, and now it opens the record itself.
        Assert.Single(feed.Entries);
        Assert.Equal("avtr_self_new", row.AvatarId);
        Assert.True(row.AvatarIdIsAuthoritative);
        Assert.Contains("file_self_new", row.AvatarUrl);
        Assert.Equal("New Look", row.EffectiveAvatarName);
    }

    [Fact]
    public void RealtimeFriendUpdateAddsAnAvatarChangeImmediately()
    {
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);
        var friend = new VrcUser
        {
            Id = "usr_realtime",
            DisplayName = "Realtime Friend",
            Username = "realtime",
            CurrentAvatar = "avtr_before",
            Location = "wrld_test:12345",
            Status = "active"
        };
        feed.ApplyFriends(new[] { friend });

        feed.ApplyFriendUpdate(new VrcUser
        {
            Id = friend.Id,
            DisplayName = friend.DisplayName,
            Username = friend.Username,
            CurrentAvatar = "avtr_after",
            Location = friend.Location,
            Status = friend.Status
        });

        Assert.Contains(feed.Entries, entry =>
            entry.Type == ActivityType.AvatarChanged &&
            entry.UserId == friend.Id &&
            entry.AvatarId == "avtr_after");
    }

    [Fact]
    public void RealtimeUpdateCanDiffAgainstTheLiveFriendBeforeItIsUpdated()
    {
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);
        var before = new VrcUser
        {
            Id = "usr_realtime_first",
            DisplayName = "First Realtime",
            Username = "firstrealtime",
            CurrentAvatar = "avtr_before",
            Location = "wrld_test:12345",
            Status = "active"
        };
        var after = new VrcUser
        {
            Id = before.Id,
            DisplayName = before.DisplayName,
            Username = before.Username,
            CurrentAvatar = "avtr_after",
            Location = before.Location,
            Status = before.Status
        };

        feed.ApplyFriendUpdate(after, before);

        Assert.Contains(feed.Entries, entry =>
            entry.Type == ActivityType.AvatarChanged &&
            entry.UserId == before.Id &&
            entry.AvatarId == "avtr_after");
    }

    [Fact]
    public void EveryActivityFilterReturnsOnlyItsActivityType()
    {
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);

        static VrcUser Friend(
            string id,
            string location,
            string status,
            string avatar = "avtr_old",
            string bio = "old bio") => new()
        {
            Id = id,
            DisplayName = id,
            Username = id,
            Location = location,
            Status = status,
            CurrentAvatar = avatar,
            Bio = bio
        };

        feed.ApplyFriends(new[]
        {
            Friend("usr_a", "wrld_one:1", "active"),
            Friend("usr_b", "wrld_one:1", "active"),
            Friend("usr_d", "wrld_one:1", "active"),
            Friend("usr_e", "offline", "offline")
        });
        feed.ApplyFriends(new[]
        {
            Friend("usr_a", "wrld_two:2", "active", "avtr_new", "new bio"),
            Friend("usr_c", "wrld_one:1", "active"),
            Friend("usr_d", "offline", "offline"),
            Friend("usr_e", "wrld_one:1", "active")
        });
        feed.ReportFriendChange(Friend("usr_c", "wrld_one:1", "active"), added: true);
        feed.ReportFriendChange(Friend("usr_b", "wrld_one:1", "active"), added: false);

        var expected = new[]
        {
            ActivityType.FriendOnline,
            ActivityType.FriendJoinedWorld,
            ActivityType.FriendOffline,
            ActivityType.BioChanged,
            ActivityType.AvatarChanged,
            ActivityType.FriendAdded,
            ActivityType.FriendRemoved
        };

        feed.SelectedFilterOption = feed.Filters[0];
        var available = string.Join(", ", feed.Entries.Select(entry => entry.Type).Distinct());
        foreach (var type in expected)
        {
            feed.SelectedFilterOption = feed.Filters.Single(option => option.Type == type);
            Assert.True(feed.Entries.Count > 0, $"{type} returned no entries. Available: {available}");
            Assert.All(feed.Entries, entry => Assert.Equal(type, entry.Type));
        }

        feed.SelectedFilterOption = feed.Filters[0];
        Assert.True(feed.Entries.Count > expected.Length);
    }

    [Fact]
    public void SignedInAccountAppearsInActivityAndItsBioChangesAreRecorded()
    {
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);
        var self = new VrcUser
        {
            Id = "usr_self",
            DisplayName = "Me",
            Username = "me",
            Location = "wrld_self:1",
            Status = "active",
            State = "online",
            Bio = "old bio"
        };

        feed.ApplyCurrentUser(self);
        Assert.Contains(feed.Entries, entry =>
            entry.Type == ActivityType.FriendOnline && entry.UserId == self.Id);

        feed.ApplyCurrentUser(new VrcUser
        {
            Id = self.Id,
            DisplayName = self.DisplayName,
            Username = self.Username,
            Location = self.Location,
            Status = self.Status,
            State = self.State,
            Bio = "new bio"
        });

        Assert.Contains(feed.Entries, entry =>
            entry.Type == ActivityType.BioChanged && entry.UserId == self.Id);
    }

    [Fact]
    public void OnlinePollMarksAFriendOfflineWhenTheBucketConfirmsIt()
    {
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);
        var friend = new VrcUser
        {
            Id = "usr_leave",
            DisplayName = "Leaver",
            Username = "leaver",
            Location = "wrld_test:12345",
            Status = "active",
            State = "online"
        };

        feed.ApplyOnlineFriends(new[] { friend });
        feed.ApplyOnlineFriends(
            Array.Empty<VrcUser>(),
            new HashSet<string>(StringComparer.Ordinal) { friend.Id });

        Assert.Single(feed.Entries, entry => entry.Type == ActivityType.FriendOffline);

        feed.ApplyOnlineFriends(new[] { friend });
        Assert.Equal(2, feed.Entries.Count(entry => entry.Type == ActivityType.FriendOnline));
    }

    [Fact]
    public void OwnBioChangeIsMarkedAsSelfAndSaysYourBio()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "VrcCompanionTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var api = new VrcApiClient();
            var feed = new ActivityFeedViewModel(
                api,
                new ActivityStore(Path.Combine(directory, "activity.json")),
                new FriendAvatarStore(Path.Combine(directory, "avatars.json")));
            feed.SetAccount("usr_self_bio");
            var me = new VrcUser
            {
                Id = "usr_self_bio",
                DisplayName = "Me",
                Username = "me",
                Bio = "old bio",
                Location = "wrld_test:1",
                Status = "active"
            };
            feed.ApplyCurrentUser(me);

            me.Bio = "new bio";
            feed.ApplyCurrentUser(me);

            var change = Assert.Single(
                feed.Entries,
                entry => entry.Type == ActivityType.BioChanged);
            Assert.True(change.IsSelf);
            Assert.Equal("changed your bio · new bio", change.Details);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void FriendBioChangeIsNotMarkedAsSelf()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "VrcCompanionTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var api = new VrcApiClient();
            var feed = new ActivityFeedViewModel(
                api,
                new ActivityStore(Path.Combine(directory, "activity.json")),
                new FriendAvatarStore(Path.Combine(directory, "avatars.json")));
            feed.SetAccount("usr_self_bio");
            var friend = new VrcUser
            {
                Id = "usr_friend_bio",
                DisplayName = "Friend",
                Username = "friend",
                Bio = "old bio",
                Location = "wrld_test:2",
                Status = "active"
            };
            feed.ApplyFriends(new[] { friend });

            friend.Bio = "new bio";
            feed.ApplyFriends(new[] { friend });

            var change = Assert.Single(
                feed.Entries,
                entry => entry.Type == ActivityType.BioChanged);
            Assert.False(change.IsSelf);
            Assert.Equal("changed their bio · new bio", change.Details);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void BioChecksBecomeDueForSelfAndFriendsOnTheProfileScanWindow()
    {
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);
        var now = DateTimeOffset.UtcNow;
        var self = new VrcUser
        {
            Id = "usr_self_bio",
            DisplayName = "Me",
            Username = "me",
            Bio = "mine",
            Location = "wrld_test:1",
            Status = "active"
        };
        var friend = new VrcUser
        {
            Id = "usr_friend_bio",
            DisplayName = "Friend",
            Username = "friend",
            Bio = "theirs",
            Location = "wrld_test:2",
            Status = "active"
        };

        feed.ApplyCurrentUser(self);
        feed.ApplyFriends(new[] { friend });

        Assert.False(feed.IsBioCheckDue(self.Id, now, TimeSpan.FromMinutes(1)));
        Assert.True(feed.IsBioCheckDue(self.Id, now.AddMinutes(2), TimeSpan.FromMinutes(1)));
        Assert.False(feed.IsBioCheckDue(friend.Id, now, TimeSpan.FromMinutes(5)));
        Assert.True(feed.IsBioCheckDue(friend.Id, now.AddMinutes(6), TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public void OmittedBioIsUnknownButAnExplicitEmptyBioIsAClear()
    {
        using var api = new VrcApiClient();
        var feed = new ActivityFeedViewModel(api);

        static VrcUser Friend(string? bio) => new()
        {
            Id = "usr_bio",
            DisplayName = "Bio Friend",
            Username = "bio",
            Location = "wrld_test:12345",
            Status = "active",
            Bio = bio
        };

        feed.ApplyFriends(new[] { Friend("old bio") });
        feed.ApplyFriends(new[] { Friend(null) });
        Assert.DoesNotContain(feed.Entries, entry => entry.Type == ActivityType.BioChanged);

        feed.ApplyFriends(new[] { Friend(string.Empty) });
        var change = Assert.Single(feed.Entries, entry => entry.Type == ActivityType.BioChanged);
        Assert.Contains("cleared", change.Details);
    }

    [Fact]
    public void SearchFindsAPersonByIdAndByTheirNewName()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "VrcCompanionTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var api = new VrcApiClient();
            var feed = new ActivityFeedViewModel(
                api,
                new ActivityStore(Path.Combine(directory, "activity.json")),
                new FriendAvatarStore(Path.Combine(directory, "avatars.json")));
            feed.SetAccount("usr_self_search");
            var friend = new VrcUser
            {
                Id = "usr_search_friend",
                DisplayName = "Old Name",
                Username = "oldname",
                Location = "wrld_test:7",
                Status = "active"
            };
            feed.ApplyFriends(new[] { friend });
            Assert.NotEmpty(feed.Entries);

            feed.SearchQuery = "usr_search_friend";
            Assert.NotEmpty(feed.Entries);
            Assert.All(feed.Entries, entry => Assert.Equal("usr_search_friend", entry.UserId));
            Assert.NotNull(feed.SearchPerson);
            Assert.Equal("Old Name", feed.SearchPerson!.DisplayName);

            // The same account under a new display name keeps the old rows
            // reachable from the new name, because the id is the identity.
            var renamed = new VrcUser
            {
                Id = "usr_search_friend",
                DisplayName = "New Name",
                Username = "newname",
                Location = "wrld_test:7",
                Status = "active"
            };
            feed.ApplyFriendUpdate(renamed, friend);

            feed.SearchQuery = "new name";
            Assert.NotEmpty(feed.Entries);
            Assert.All(feed.Entries, entry => Assert.Equal("usr_search_friend", entry.UserId));
            Assert.Equal("New Name", feed.SearchPerson!.DisplayName);

            feed.SearchQuery = "old name";
            Assert.NotEmpty(feed.Entries);

            feed.SearchQuery = "nobody here";
            Assert.Empty(feed.Entries);
            Assert.Null(feed.SearchPerson);
            Assert.Contains("No activity matches", feed.NoEntriesText);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ActivityIsPagedInsteadOfOneEndlessScroll()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "VrcCompanionTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var api = new VrcApiClient();
            var feed = new ActivityFeedViewModel(
                api,
                new ActivityStore(Path.Combine(directory, "activity.json")),
                new FriendAvatarStore(Path.Combine(directory, "avatars.json")));
            feed.SetAccount("usr_paging");
            var friends = Enumerable.Range(0, 60)
                .Select(index => new VrcUser
                {
                    Id = $"usr_page_{index}",
                    DisplayName = $"Friend {index}",
                    Username = $"friend{index}",
                    Location = "wrld_test:1",
                    Status = "active"
                })
                .ToList();
            feed.ApplyFriends(friends);

            Assert.Equal(3, feed.PageCount);
            Assert.Equal(1, feed.CurrentPage);
            Assert.Equal(ActivityFeedViewModel.PageSize, feed.Entries.Count);
            Assert.False(feed.HasPreviousPage);
            Assert.True(feed.HasNextPage);
            Assert.True(feed.HasPages);

            var firstPageToken = feed.PageToken;
            feed.NextPageCommand.Execute(null);
            Assert.Equal(2, feed.CurrentPage);
            Assert.Equal(25, feed.Entries.Count);
            Assert.True(feed.HasPreviousPage);
            Assert.True(feed.HasNextPage);
            Assert.NotEqual(firstPageToken, feed.PageToken);

            feed.NextPageCommand.Execute(null);
            Assert.Equal(3, feed.CurrentPage);
            Assert.Equal(10, feed.Entries.Count);
            Assert.False(feed.HasNextPage);

            feed.PreviousPageCommand.Execute(null);
            Assert.Equal(2, feed.CurrentPage);
            Assert.Equal(25, feed.Entries.Count);

            // A new search always starts from its own first page.
            feed.SearchQuery = "Friend 1";
            Assert.Equal(1, feed.CurrentPage);

            feed.SearchQuery = string.Empty;
            Assert.Equal(1, feed.CurrentPage);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// Answers every avatar read with a record called "Old Avatar", whatever id is asked
    /// for. It is the avatar a player wore before a switch whose friend record has not caught
    /// up yet, which is what used to be drawn on the new row.
    /// </summary>
    private sealed class StaleIdAvatarHandler : System.Net.Http.HttpMessageHandler
    {
        public int AvatarGets { get; private set; }

        protected override System.Threading.Tasks.Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request,
            System.Threading.CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath.Contains("/avatars/", StringComparison.Ordinal) == true)
            {
                AvatarGets++;
                return System.Threading.Tasks.Task.FromResult(
                    new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new System.Net.Http.StringContent(
                            """
                            {
                              "id": "avtr_stale",
                              "name": "Old Avatar",
                              "releaseStatus": "public",
                              "thumbnailImageUrl": "https://api.vrchat.cloud/api/1/image/file_old_avatar/1/256"
                            }
                            """,
                            System.Text.Encoding.UTF8,
                            "application/json")
                    });
            }

            return System.Threading.Tasks.Task.FromResult(
                new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.StringContent("[]", System.Text.Encoding.UTF8, "application/json")
                });
        }
    }

    /// <summary>
    /// Answers the avatar read for avtr_misu with the record of the avatar actually called
    /// "Misu", which is what confirms a logged switch's picture.
    /// </summary>
    [Fact]
    public async Task ARowThatCanNeverBeIdentifiedIsNotReadAgainOnTheNextPass()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "VrcCompanionTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new ActivityStore(Path.Combine(directory, "activity.json"));
            // The shape the request log was full of: a saved id whose record belongs to a
            // different avatar, and a name no index lists. Every refresh re-read the record
            // and asked every index again for this exact row.
            store.Save(
                "acct_stuck",
                new[]
                {
                    new ActivityEntry
                    {
                        Id = "avatar-usr_stuck-a",
                        Type = ActivityType.AvatarChanged,
                        UserId = "usr_stuck",
                        DisplayName = "Stuck",
                        AvatarId = "avtr_stale",
                        AvatarName = "Neko",
                        Details = "changed avatar",
                        Timestamp = DateTimeOffset.UtcNow
                    }
                });

            var records = new StaleAvatarRecordHandler();
            var indexes = new EmptyIndexHandler();
            TestHooks.UseCommunityHandler(indexes);
            try
            {
                using var api = new VrcApiClient(null, records);
                var feed = new ActivityFeedViewModel(
                    api,
                    store,
                    new FriendAvatarStore(Path.Combine(directory, "avatars.json")));

                feed.SetAccount("acct_stuck");
                var entry = Assert.Single(feed.Entries);

                await feed.HydrateAvatarNamesForTestsAsync();
                Settle.Until(() => feed.IsAvatarRowSettledForTests(entry));
                var recordReads = records.Requests;
                var indexReads = indexes.Requests;
                Assert.True(recordReads >= 1);
                Assert.True(indexReads >= 1);
                Assert.Equal(string.Empty, entry.AvatarUrl);
                var resolutions = feed.AvatarRowResolutionsStarted;
                Assert.Equal(1, resolutions);

                // The next refresh publishes the same row again. It already answered, so it
                // must not read VRChat's record or ask a single index a second time.
                await feed.HydrateAvatarNamesForTestsAsync();
                await Task.Delay(200);

                // Not even a resolution starts: the cached record or the remembered index
                // answer could hide the traffic, so the attempt itself is what is counted.
                Assert.Equal(resolutions, feed.AvatarRowResolutionsStarted);
                Assert.Equal(recordReads, records.Requests);
                Assert.Equal(indexReads, indexes.Requests);
            }
            finally
            {
                TestHooks.UseCommunityHandler(null);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Answers every avatar record with somebody else's avatar, and every search empty.</summary>
    private sealed class StaleAvatarRecordHandler : System.Net.Http.HttpMessageHandler
    {
        private int _requests;

        public int Requests => System.Threading.Volatile.Read(ref _requests);

        protected override System.Threading.Tasks.Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request,
            System.Threading.CancellationToken cancellationToken)
        {
            System.Threading.Interlocked.Increment(ref _requests);
            var body = string.IsNullOrEmpty(request.RequestUri?.Query)
                ? """
                  {
                    "id": "avtr_stale",
                    "name": "Somebody Else",
                    "authorName": "Other",
                    "releaseStatus": "public"
                  }
                  """
                : "[]";
            return System.Threading.Tasks.Task.FromResult(
                new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json")
                });
        }
    }

    /// <summary>Every community index answers with no rows.</summary>
    private sealed class EmptyIndexHandler : System.Net.Http.HttpMessageHandler
    {
        private int _requests;

        public int Requests => System.Threading.Volatile.Read(ref _requests);

        protected override System.Threading.Tasks.Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request,
            System.Threading.CancellationToken cancellationToken)
        {
            System.Threading.Interlocked.Increment(ref _requests);
            var body = request.RequestUri?.Host.Contains("vrcnext", StringComparison.OrdinalIgnoreCase) == true
                ? "{\"results\":[]}"
                : "[]";
            return System.Threading.Tasks.Task.FromResult(
                new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.StringContent(body, System.Text.Encoding.UTF8, "application/json")
                });
        }
    }

    private sealed class MisuRecordHandler : System.Net.Http.HttpMessageHandler
    {
        protected override System.Threading.Tasks.Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request,
            System.Threading.CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            var body = path.EndsWith("/avatars/avtr_misu", StringComparison.Ordinal)
                ? """
                  {
                    "id": "avtr_misu",
                    "name": "Misu",
                    "authorName": "Misu Maker",
                    "releaseStatus": "public",
                    "thumbnailImageUrl": "https://api.vrchat.cloud/api/1/image/file_misu_record/1/256"
                  }
                  """
                : path.Contains("/avatars/avtr_misu/", StringComparison.Ordinal)
                    ? """
                      {
                        "name": "Misu",
                        "authorName": "Misu Maker",
                        "thumbnailImageUrl": "https://api.vrchat.cloud/api/1/image/file_misu_record/1/256"
                      }
                      """
                    : "[]";

            return System.Threading.Tasks.Task.FromResult(
                new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.StringContent(
                        body,
                        System.Text.Encoding.UTF8,
                        "application/json")
                });
        }
    }

    /// <summary>
    /// Answers the name search for "Vesta" with a public record by the creator the log wrote,
    /// which is what a row's late creator lets it find.
    /// </summary>
    private sealed class LateAuthorRecordHandler : System.Net.Http.HttpMessageHandler
    {
        private const string Record = """
            {
              "id": "avtr_vesta",
              "name": "Vesta",
              "authorName": "Siniiq",
              "releaseStatus": "public",
              "thumbnailImageUrl": "https://api.vrchat.cloud/api/1/image/file_vesta/1/256"
            }
            """;

        protected override System.Threading.Tasks.Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request,
            System.Threading.CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            var body = path.EndsWith("/avatars", StringComparison.Ordinal) &&
                       request.RequestUri?.Query.Contains("search=Vesta", StringComparison.Ordinal) == true
                ? $"[{Record}]"
                : "[]";

            return System.Threading.Tasks.Task.FromResult(
                new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.StringContent(
                        body,
                        System.Text.Encoding.UTF8,
                        "application/json")
                });
        }
    }

    /// <summary>
    /// The record for avtr_cassidy, whose name differs from the log's only in its punctuation.
    /// </summary>
    private sealed class CassidyRecordHandler : System.Net.Http.HttpMessageHandler
    {
        protected override System.Threading.Tasks.Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request,
            System.Threading.CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            var body = path.EndsWith("/avatars/avtr_cassidy", StringComparison.Ordinal)
                ? """
                  {
                    "id": "avtr_cassidy",
                    "name": "ǃ~Cassidy~ǃ",
                    "authorName": "Maker",
                    "releaseStatus": "public",
                    "thumbnailImageUrl": "https://api.vrchat.cloud/api/1/image/file_cassidy/1/256"
                  }
                  """
                : "[]";

            return System.Threading.Tasks.Task.FromResult(
                new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.StringContent(
                        body,
                        System.Text.Encoding.UTF8,
                        "application/json")
                });
        }
    }

    /// <summary>Answers every avatar request with nothing, so a test talks to no network.</summary>
    private sealed class NoAvatarRecordsHandler : System.Net.Http.HttpMessageHandler
    {
        protected override System.Threading.Tasks.Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request,
            System.Threading.CancellationToken cancellationToken)
            => System.Threading.Tasks.Task.FromResult(
                new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.StringContent(
                        "[]",
                        System.Text.Encoding.UTF8,
                        "application/json")
                });
    }

    private sealed class AuthorCheckAvatarHandler : System.Net.Http.HttpMessageHandler
    {
        protected override System.Threading.Tasks.Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request,
            System.Threading.CancellationToken cancellationToken)
            => System.Threading.Tasks.Task.FromResult(
                new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.StringContent(
                        """
                        [
                          {
                            "id": "avtr_author_check",
                            "name": "Author Check",
                            "authorName": "Creator Two",
                            "releaseStatus": "public",
                            "thumbnailImageUrl": "https://api.vrchat.cloud/api/1/image/file_author_check/1/256"
                          }
                        ]
                        """,
                        System.Text.Encoding.UTF8,
                        "application/json")
                });
    }
}

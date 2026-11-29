using VrcCompanion.Models;

namespace VrcCompanion.Services;

public sealed record SocialPerson(
    string UserId,
    string DisplayName,
    string AvatarUrl,
    TimeSpan Duration,
    int Sessions,
    DateTimeOffset LastSeen,
    bool IsSelf = false);

/// <summary>Somebody who was in the instance during one visit.</summary>
public sealed record SocialSessionPerson(
    string UserId,
    string DisplayName,
    string AvatarUrl,
    TimeSpan Duration,
    bool IsSelf = false);

/// <summary>One visit with somebody: where, when, for how long, and who else was there.</summary>
public sealed record SocialSession(
    string WorldId,
    string WorldName,
    string WorldThumbnailUrl,
    string Location,
    DateTimeOffset JoinedAt,
    TimeSpan Duration,
    int People,
    IReadOnlyList<SocialSessionPerson> Participants);

public sealed record SocialWorld(
    string WorldId,
    string WorldName,
    string ThumbnailUrl,
    TimeSpan Duration,
    int Visits);

public sealed record SocialDay(DateOnly Day, TimeSpan Duration);

/// <summary>
/// The Social page's numbers, computed from the local instance history only:
/// no requests, no AI, nothing leaves the machine. One pass over the sessions
/// the history store has already built.
/// </summary>
public sealed class SocialSummary
{
    public static SocialSummary Empty { get; } = new();

    public TimeSpan TotalDuration { get; private init; }

    public int SessionCount { get; private init; }

    public int WorldCount { get; private init; }

    public int PeopleCount { get; private init; }

    public IReadOnlyList<SocialPerson> People { get; private init; } = Array.Empty<SocialPerson>();

    public IReadOnlyList<SocialWorld> Worlds { get; private init; } = Array.Empty<SocialWorld>();

    public IReadOnlyList<SocialDay> Days { get; private init; } = Array.Empty<SocialDay>();

    public string RangeLabel { get; private init; } = "All time";

    public bool IsEmpty => SessionCount == 0;

    public static SocialSummary Build(
        IEnumerable<InstanceHistoryEntry>? entries,
        int rangeDays,
        DateTimeOffset now,
        string? selfUserId = null)
    {
        if (entries is null)
        {
            return Empty;
        }

        var since = rangeDays > 0 ? now.AddDays(-rangeDays) : DateTimeOffset.MinValue;
        var people = new Dictionary<string, PersonAccumulator>(StringComparer.Ordinal);
        var worlds = new Dictionary<string, WorldAccumulator>(StringComparer.Ordinal);
        var days = new Dictionary<DateOnly, TimeSpan>();
        var total = TimeSpan.Zero;
        var sessions = 0;

        foreach (var entry in entries)
        {
            if (entry is null || entry.IsPhotoSnapshot)
            {
                continue;
            }

            var end = entry.LeftAt ?? entry.LastSeenAt;
            if (end < since)
            {
                continue;
            }

            var duration = end > entry.JoinedAt ? end - entry.JoinedAt : TimeSpan.Zero;
            total += duration;
            sessions++;

            var day = DateOnly.FromDateTime(entry.JoinedAt.LocalDateTime);
            days.TryGetValue(day, out var dayTotal);
            days[day] = dayTotal + duration;

            var worldKey = string.IsNullOrWhiteSpace(entry.WorldId) ? "name:" + entry.WorldName : entry.WorldId;
            if (!worlds.TryGetValue(worldKey, out var world))
            {
                world = new WorldAccumulator(entry.WorldId, entry.WorldName, entry.WorldThumbnailUrl);
                worlds[worldKey] = world;
            }
            world.Duration += duration;
            world.Visits++;

            foreach (var player in entry.Players ?? new List<InstanceHistoryPlayer>())
            {
                var key = string.IsNullOrWhiteSpace(player.UserId) ? "name:" + player.DisplayName : player.UserId;
                if (!people.TryGetValue(key, out var person))
                {
                    person = new PersonAccumulator(player.UserId, player.DisplayName, player.AvatarUrl);
                    people[key] = person;
                }
                if (!string.IsNullOrWhiteSpace(player.DisplayName))
                {
                    person.DisplayName = player.DisplayName;
                }
                if (!string.IsNullOrWhiteSpace(player.AvatarUrl))
                {
                    person.AvatarUrl = player.AvatarUrl;
                }
                person.Duration += player.TotalTime;
                person.Sessions++;
                person.LastSeen = player.LastLeftAt ?? person.LastSeen;
            }
        }

        var topPeople = people.Values
            .OrderByDescending(person => person.Duration)
            .ThenBy(person => person.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Take(12)
            .Select(person => new SocialPerson(
                person.UserId,
                person.DisplayName,
                person.AvatarUrl,
                person.Duration,
                person.Sessions,
                person.LastSeen,
                // The account's own row is the loudest one on the page; saying so
                // stops it reading as somebody else you happen to know.
                !string.IsNullOrWhiteSpace(selfUserId) &&
                string.Equals(person.UserId, selfUserId, StringComparison.Ordinal)))
            .ToList();

        var topWorlds = worlds.Values
            .OrderByDescending(world => world.Duration)
            .ThenBy(world => world.Name, StringComparer.OrdinalIgnoreCase)
            .Take(12)
            .Select(world => new SocialWorld(
                world.WorldId,
                string.IsNullOrWhiteSpace(world.Name) ? "Unknown world" : world.Name,
                world.ThumbnailUrl,
                world.Duration,
                world.Visits))
            .ToList();

        var lastWeek = new List<SocialDay>(7);
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        for (var offset = 6; offset >= 0; offset--)
        {
            var day = today.AddDays(-offset);
            days.TryGetValue(day, out var duration);
            lastWeek.Add(new SocialDay(day, duration));
        }

        return new SocialSummary
        {
            TotalDuration = total,
            SessionCount = sessions,
            WorldCount = worlds.Count,
            PeopleCount = people.Count,
            People = topPeople,
            Worlds = topWorlds,
            Days = lastWeek,
            RangeLabel = rangeDays > 0 ? $"Last {rangeDays} days" : "All time"
        };
    }

    /// <summary>
    /// Every visit a person was in, newest first, from the same local history the
    /// totals come from. Matching is by user id when the log recorded one, and by
    /// the name it printed otherwise.
    /// </summary>
    public static IReadOnlyList<SocialSession> SessionsFor(
        IEnumerable<InstanceHistoryEntry>? entries,
        string? userId,
        string? displayName,
        string? selfUserId = null)
    {
        if (entries is null)
        {
            return Array.Empty<SocialSession>();
        }

        var id = userId ?? string.Empty;
        var name = (displayName ?? string.Empty).Trim();
        var sessions = new List<SocialSession>();

        foreach (var entry in entries)
        {
            if (entry is null || entry.IsPhotoSnapshot || entry.Players is null)
            {
                continue;
            }

            foreach (var player in entry.Players)
            {
                var matches = id.Length > 0
                    ? string.Equals(player.UserId, id, StringComparison.Ordinal)
                    : string.Equals(player.DisplayName?.Trim(), name, StringComparison.OrdinalIgnoreCase);
                if (!matches)
                {
                    continue;
                }

                // Who else was in the instance, with their own time there. The popup
                // behind a session row is read for exactly this, so it is materialised
                // once here instead of rescanning the history per open.
                var participants = entry.Players
                    .Where(other => !string.IsNullOrWhiteSpace(other.DisplayName) ||
                                    !string.IsNullOrWhiteSpace(other.UserId))
                    .Select(other => new SocialSessionPerson(
                        other.UserId,
                        other.DisplayName,
                        other.AvatarUrl,
                        other.TotalTime,
                        !string.IsNullOrWhiteSpace(selfUserId) &&
                        string.Equals(other.UserId, selfUserId, StringComparison.Ordinal)))
                    .OrderByDescending(other => other.Duration)
                    .ThenBy(other => other.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                // A player can leave and come back inside one session, so each visit
                // is its own row rather than one averaged block per instance.
                foreach (var visit in player.Visits)
                {
                    var end = visit.LeftAt ?? visit.LastSeenAt;
                    sessions.Add(new SocialSession(
                        entry.WorldId,
                        string.IsNullOrWhiteSpace(entry.WorldName) ? "Unknown world" : entry.WorldName,
                        entry.WorldThumbnailUrl ?? string.Empty,
                        entry.Location ?? string.Empty,
                        visit.JoinedAt,
                        end > visit.JoinedAt ? end - visit.JoinedAt : TimeSpan.Zero,
                        participants.Count,
                        participants));
                }
            }
        }

        return sessions
            .OrderByDescending(session => session.JoinedAt)
            .ToList();
    }

    private sealed class PersonAccumulator
    {
        public PersonAccumulator(string userId, string displayName, string avatarUrl)
        {
            UserId = userId;
            DisplayName = displayName;
            AvatarUrl = avatarUrl;
            LastSeen = DateTimeOffset.MinValue;
        }

        public string UserId { get; }

        public string DisplayName { get; set; }

        public string AvatarUrl { get; set; }

        public TimeSpan Duration { get; set; }

        public int Sessions { get; set; }

        public DateTimeOffset LastSeen { get; set; }
    }

    private sealed class WorldAccumulator
    {
        public WorldAccumulator(string worldId, string name, string thumbnail)
        {
            WorldId = worldId;
            Name = name;
            ThumbnailUrl = thumbnail;
        }

        public string WorldId { get; }

        public string Name { get; }

        public string ThumbnailUrl { get; }

        public TimeSpan Duration { get; set; }

        public int Visits { get; set; }
    }
}

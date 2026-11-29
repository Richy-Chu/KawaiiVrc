using VrcCompanion.Models;

namespace VrcCompanion.Services;

/// <summary>The events the app can announce. Each one is a checkbox in Settings → Alerts.</summary>
public enum NotificationKind
{
    FriendOnline,
    FriendOffline,
    FriendJoinedWorld,
    Invite,
    InviteRequest,
    FriendRequest,
    GroupInvite,
    Notification
}

/// <summary>One thing worth telling the reader about, already worded.</summary>
public sealed record AlertMessage(
    NotificationKind Kind,
    string Title,
    string Body,
    string? UserId = null,
    string? ImageUrl = null,
    string? Location = null,
    bool CanOpen = false);

/// <summary>
/// The routing rules for alerts, kept pure so a test can pin them: which event
/// kinds the reader enabled, Do Not Disturb, and quiet hours that may cross midnight.
/// </summary>
public static class NotificationPolicy
{
    public static bool IsKindEnabled(NotificationKind kind, CompanionSettings settings) => kind switch
    {
        NotificationKind.FriendOnline => settings.AlertsFriendOnline,
        NotificationKind.FriendOffline => settings.AlertsFriendOffline,
        NotificationKind.FriendJoinedWorld => settings.AlertsFriendJoinedWorld,
        NotificationKind.Invite => settings.AlertsInvite,
        NotificationKind.InviteRequest => settings.AlertsInviteRequest,
        NotificationKind.FriendRequest => settings.AlertsFriendRequest,
        NotificationKind.GroupInvite => settings.AlertsGroupInvite,
        NotificationKind.Notification => settings.AlertsNotification,
        _ => false
    };

    /// <summary>
    /// Inside a quiet window. A window that starts at 23:00 and ends at 08:00
    /// covers both sides of midnight; equal ends mean no quiet time.
    /// </summary>
    public static bool IsQuiet(TimeSpan now, TimeSpan start, TimeSpan end)
    {
        if (start == end)
        {
            return false;
        }

        return start < end
            ? now >= start && now < end
            : now >= start || now < end;
    }

    public static bool IsQuietNow(CompanionSettings settings, DateTimeOffset now)
    {
        if (!settings.AlertsQuietHours)
        {
            return false;
        }

        return IsQuiet(
            now.LocalDateTime.TimeOfDay,
            ParseTime(settings.AlertsQuietStart, new TimeSpan(23, 0, 0)),
            ParseTime(settings.AlertsQuietEnd, new TimeSpan(8, 0, 0)));
    }

    /// <summary>True when this event may produce a toast, a sound, speech or a webhook line.</summary>
    public static bool ShouldAnnounce(NotificationKind kind, CompanionSettings settings, DateTimeOffset now)
        => IsKindEnabled(kind, settings) &&
           !settings.AlertsDoNotDisturb &&
           !IsQuietNow(settings, now);

    public static bool AnyChannelEnabled(CompanionSettings settings)
        => settings.AlertsToast ||
           settings.AlertsSound ||
           settings.AlertsSpeech ||
           !string.IsNullOrWhiteSpace(settings.AlertsWebhookUrl);

    public static TimeSpan ParseTime(string? text, TimeSpan fallback)
        => TimeSpan.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var value) &&
           value >= TimeSpan.Zero &&
           value < TimeSpan.FromDays(1)
            ? value
            : fallback;

    /// <summary>What the speech channel reads out. Short on purpose.</summary>
    public static string SpeechText(AlertMessage message) => $"{message.Title}. {message.Body}".Trim();

    public static string KindsInWords(NotificationKind kind) => kind switch
    {
        NotificationKind.FriendOnline => "friend online",
        NotificationKind.FriendOffline => "friend offline",
        NotificationKind.FriendJoinedWorld => "friend joined your world",
        NotificationKind.Invite => "invite",
        NotificationKind.InviteRequest => "invite request",
        NotificationKind.FriendRequest => "friend request",
        NotificationKind.GroupInvite => "group invite",
        _ => "notification"
    };
}

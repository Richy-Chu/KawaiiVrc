using VrcCompanion.Models;

namespace VrcCompanion.Services;

/// <summary>What the app can see about the current session, for rule evaluation.</summary>
public sealed record StatusContext(
    bool InWorld,
    int FriendsInInstance,
    int FriendsOnline,
    DateTimeOffset Now);

public sealed record StatusDecision(StatusRule Rule, string Status, string Description);

/// <summary>
/// Evaluates status rules in list order. Pure: the caller applies the answer and
/// owns the "put the previous status back" memory, so a rule can never fight a
/// status the reader picked by hand.
/// </summary>
public static class StatusAutomation
{
    public static StatusDecision? Decide(IReadOnlyList<StatusRule>? rules, StatusContext context)
    {
        if (rules is null || rules.Count == 0)
        {
            return null;
        }

        foreach (var rule in rules)
        {
            if (rule is null || !rule.Enabled || string.IsNullOrWhiteSpace(rule.Status))
            {
                continue;
            }

            if (!Matches(rule, context))
            {
                continue;
            }

            return new StatusDecision(rule, NormalizeStatus(rule.Status), rule.Description ?? string.Empty);
        }

        return null;
    }

    public static bool Matches(StatusRule rule, StatusContext context)
    {
        if (!context.InWorld && rule.When is not "schedule")
        {
            // "alone" with nobody in the instance is also true outside a world,
            // but saying so while the reader is in a menu would flip their status
            // on the desktop. Only a schedule applies outside a world.
            return false;
        }

        return rule.When switch
        {
            "alone" => context.FriendsInInstance == 0,
            "with-friends" => context.FriendsInInstance >= Math.Max(1, rule.MinFriends),
            "in-world" => true,
            "schedule" => InWindow(context.Now.LocalDateTime.TimeOfDay, rule.StartTime, rule.EndTime),
            _ => false
        };
    }

    public static bool InWindow(TimeSpan now, string? start, string? end)
    {
        var from = NotificationPolicy.ParseTime(start, new TimeSpan(22, 0, 0));
        var to = NotificationPolicy.ParseTime(end, new TimeSpan(8, 0, 0));
        return NotificationPolicy.IsQuiet(now, from, to);
    }

    public static string NormalizeStatus(string status) => status.Trim().ToLowerInvariant() switch
    {
        "online" or "active" => "active",
        "join me" or "joinme" => "join me",
        "ask me" or "askme" => "ask me",
        "busy" => "busy",
        "offline" => "offline",
        var other => other
    };
}

namespace VrcCompanion.Services;

/// <summary>
/// Turns VRChat's own performance rating into something a reader can act on.
/// VRChat does not report raw triangle or texture counts to the API - only the
/// rank it computed when the avatar was uploaded - so this explains that rank
/// and what it costs the people around you instead of inventing numbers.
/// </summary>
public static class AvatarPlatformLimits
{
    public const string LimitsNote =
        "VRChat computes this rank on upload and does not report the raw triangle, " +
        "material or texture counts to the API. The rank is the number VRChat " +
        "uses for everyone else's safety settings.";

    public static string Describe(string? rating) => Normalize(rating) switch
    {
        "excellent" => "Excellent - loads fast and shows for every safety setting.",
        "good" => "Good - fine for almost everyone; a few players hide Good avatars.",
        "medium" => "Medium - shown to most players, hidden by stricter safety settings.",
        "poor" => "Poor - hidden by many players' safety settings and slow to load.",
        "very poor" => "Very Poor - hidden by most safety settings; expect to be shown as a fallback.",
        "unavailable" => "VRChat did not report a rank for this avatar.",
        "" => "No performance rank reported.",
        var other => other
    };

    /// <summary>0 (unknown) to 5 (excellent), used to colour the label.</summary>
    public static int Severity(string? rating) => Normalize(rating) switch
    {
        "excellent" => 5,
        "good" => 4,
        "medium" => 3,
        "poor" => 2,
        "very poor" => 1,
        _ => 0
    };

    /// <summary>The platforms the record says can wear it, in VRChat's own words.</summary>
    public static string Platforms(IEnumerable<string>? platforms)
    {
        var names = (platforms ?? Array.Empty<string>())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim().ToLowerInvariant() switch
            {
                "standalonewindows" => "PC",
                "android" => "Quest",
                "ios" => "iOS",
                var other => other
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return names.Count == 0
            ? "No platform build reported."
            : "Wearable on: " + string.Join(", ", names) + ".";
    }

    private static string Normalize(string? rating)
    {
        if (string.IsNullOrWhiteSpace(rating))
        {
            return string.Empty;
        }

        var value = rating.Trim();
        // VRChat's API spells the lowest rank "VeryPoor", its own UI "Very Poor".
        return value.Equals("VeryPoor", StringComparison.OrdinalIgnoreCase)
            ? "very poor"
            : value.ToLowerInvariant();
    }
}

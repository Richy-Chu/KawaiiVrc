using System.Text.Json.Serialization;

namespace VrcCompanion.Models;

/// <summary>
/// One status automation rule. Rules are evaluated in list order (highest priority
/// first) and the first match wins, so a "schedule" rule below an "alone" rule only
/// applies when the player is not alone.
/// </summary>
public sealed class StatusRule
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    [JsonPropertyName("name")]
    public string Name { get; set; } = "Rule";

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// "alone" - in an instance with nobody else; "with-friends" - at least
    /// <see cref="MinFriends"/> friends in the instance; "in-world" - in any world;
    /// "schedule" - inside the local time window.
    /// </summary>
    [JsonPropertyName("when")]
    public string When { get; set; } = "alone";

    [JsonPropertyName("minFriends")]
    public int MinFriends { get; set; } = 1;

    /// <summary>"active", "join me", "ask me", "busy" or "offline".</summary>
    [JsonPropertyName("status")]
    public string Status { get; set; } = "busy";

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    /// <summary>"HH:mm" local start of a schedule window.</summary>
    [JsonPropertyName("startTime")]
    public string StartTime { get; set; } = "22:00";

    /// <summary>"HH:mm" local end of a schedule window.</summary>
    [JsonPropertyName("endTime")]
    public string EndTime { get; set; } = "08:00";

    [JsonIgnore]
    public string Summary => When switch
    {
        "alone" => $"When alone → {Status}",
        "with-friends" => $"With {MinFriends}+ friends → {Status}",
        "in-world" => $"In any world → {Status}",
        "schedule" => $"{StartTime}–{EndTime} → {Status}",
        _ => Status
    };
}

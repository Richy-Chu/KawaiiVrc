using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using VrcCompanion.Models;

namespace VrcCompanion.Services;

/// <summary>
/// The account's uploaded avatar list, kept on disk so opening the tab is instant and a
/// throttle does not replace a library that was already read with an error line.
///
/// VRChat rate-limits the avatar list hard: a 500-avatar library is six requests, and
/// opening the tab again used to ask for all of them. The saved copy is shown first and
/// the live read updates it; nothing here is ever treated as newer than VRChat's answer.
/// </summary>
public static class AvatarLibraryCache
{
    private const string FolderName = "avatar-library";

    private sealed class Payload
    {
        [JsonPropertyName("accountId")]
        public string AccountId { get; set; } = string.Empty;

        [JsonPropertyName("savedAt")]
        public DateTimeOffset SavedAt { get; set; }

        [JsonPropertyName("avatars")]
        public List<Avatar> Avatars { get; set; } = new();
    }

    public static string Folder => Path.Combine(UserDataPaths.Directory, FolderName);

    public static string PathFor(string accountId)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = new string((accountId ?? string.Empty)
            .Select(ch => invalid.Contains(ch) ? '_' : ch)
            .ToArray());
        return Path.Combine(Folder, (string.IsNullOrWhiteSpace(name) ? "account" : name) + ".json");
    }

    /// <summary>The list saved for this account, and when it was read.</summary>
    public static IReadOnlyList<Avatar> Load(string accountId, out DateTimeOffset savedAt)
    {
        savedAt = default;
        try
        {
            var file = PathFor(accountId);
            if (!File.Exists(file))
            {
                return Array.Empty<Avatar>();
            }

            var payload = JsonSerializer.Deserialize<Payload>(File.ReadAllText(file));
            if (payload is null || payload.Avatars.Count == 0)
            {
                return Array.Empty<Avatar>();
            }

            savedAt = payload.SavedAt;
            return payload.Avatars;
        }
        catch (Exception ex)
        {
            // A cache is never worth breaking the avatar tab for.
            Debug.WriteLine($"avatar library cache load: {ex.Message}");
            return Array.Empty<Avatar>();
        }
    }

    /// <summary>Replaces the saved list. A failure to write is not worth interrupting a read.</summary>
    public static void Save(string accountId, IReadOnlyList<Avatar> avatars)
    {
        if (string.IsNullOrWhiteSpace(accountId) || avatars.Count == 0)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Folder);
            var payload = new Payload
            {
                AccountId = accountId,
                SavedAt = DateTimeOffset.Now,
                Avatars = avatars.ToList()
            };
            AtomicFile.WriteAllText(
                PathFor(accountId),
                JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = false }));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"avatar library cache save: {ex.Message}");
        }
    }

    public static void Forget(string accountId)
    {
        try
        {
            var file = PathFor(accountId);
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"avatar library cache delete: {ex.Message}");
        }
    }
}

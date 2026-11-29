using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using VrcCompanion.Models;

namespace VrcCompanion.Services;

/// <summary>One uploaded avatar kept on disk: what it was called, who made it, and its picture.</summary>
public sealed class UploadedAvatarSnapshot
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("authorName")]
    public string AuthorName { get; set; } = string.Empty;

    [JsonPropertyName("releaseStatus")]
    public string ReleaseStatus { get; set; } = string.Empty;

    [JsonPropertyName("imageFile")]
    public string ImageFile { get; set; } = string.Empty;

    /// <summary>Set from the re-upload checklist; local bookkeeping, not VRChat state.</summary>
    [JsonPropertyName("reuploaded")]
    public bool Reuploaded { get; set; }

    /// <summary>
    /// The avatar's own bundle, saved beside the picture. With this on disk a restore
    /// needs nothing else: it is what VRChat's upload creates an avatar from.
    /// </summary>
    [JsonPropertyName("bundleFile")]
    public string BundleFile { get; set; } = string.Empty;

    [JsonPropertyName("bundleBytes")]
    public long BundleBytes { get; set; }

    [JsonPropertyName("bundlePlatform")]
    public string BundlePlatform { get; set; } = string.Empty;

    [JsonPropertyName("unityVersion")]
    public string UnityVersion { get; set; } = string.Empty;

    /// <summary>The absolute path of <see cref="BundleFile"/>; filled on load, never saved.</summary>
    [JsonIgnore]
    public string BundlePath { get; set; } = string.Empty;

    [JsonIgnore]
    public bool HasBundle => !string.IsNullOrWhiteSpace(BundlePath) && File.Exists(BundlePath);

    [JsonIgnore]
    public string BundleText => HasBundle
        ? $"{(string.IsNullOrWhiteSpace(BundlePlatform) ? "PC" : BundlePlatform)} bundle · {BundleBytes / (1024d * 1024d):N1} MB"
        : "No bundle saved";

    [JsonIgnore]
    public string Title => string.IsNullOrWhiteSpace(Name) ? Id : Name;

    [JsonIgnore]
    public string Subtitle => string.IsNullOrWhiteSpace(AuthorName)
        ? "Creator not reported"
        : "by " + AuthorName;
}

/// <summary>The saved library of one account's uploads.</summary>
public sealed class UploadedAvatarBackup
{
    [JsonPropertyName("accountId")]
    public string AccountId { get; set; } = string.Empty;

    [JsonPropertyName("savedAt")]
    public DateTimeOffset SavedAt { get; set; }

    [JsonPropertyName("avatars")]
    public List<UploadedAvatarSnapshot> Avatars { get; set; } = new();
}

/// <summary>
/// Keeps a local copy of the account's uploaded avatars: their name and their picture,
/// one file each, under %LOCALAPPDATA%\VrcCompanion\avatar-backups\&lt;account&gt;.
///
/// VRChat only accepts the 3D avatar from the Unity SDK, but the picture and the
/// name can be put back through the web API. This store keeps the part a restore
/// needs (the name and the PNG) and tracks, one avatar at a time, which ones have
/// been put back; the checklist window uploads the PNG to an avatar the signed-in
/// account owns.
/// </summary>
public static class AvatarBackupService
{
    private const string IndexName = "index.json";
    private const int MaxParallelDownloads = 3;

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    public static string RootFolder => Path.Combine(UserDataPaths.Directory, "avatar-backups");

    public static string FolderFor(string accountId)
        => Path.Combine(RootFolder, SafeFolderName(accountId));

    /// <summary>The folder shown to the reader; the account id is not a path.</summary>
    private static string SafeFolderName(string accountId)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var text = new string((accountId ?? string.Empty)
            .Select(ch => invalid.Contains(ch) ? '_' : ch)
            .ToArray());
        return string.IsNullOrWhiteSpace(text) ? "account" : text;
    }

    public static UploadedAvatarBackup? Load(string accountId)
    {
        var file = Path.Combine(FolderFor(accountId), IndexName);
        try
        {
            if (!File.Exists(file))
            {
                return null;
            }

            var backup = JsonSerializer.Deserialize<UploadedAvatarBackup>(File.ReadAllText(file));
            if (backup is not null)
            {
                var folder = FolderFor(backup.AccountId);
                foreach (var entry in backup.Avatars)
                {
                    entry.BundlePath = string.IsNullOrWhiteSpace(entry.BundleFile)
                        ? string.Empty
                        : Path.Combine(folder, entry.BundleFile);
                }
            }

            return backup;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Debug.WriteLine($"avatar backup load: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Saves every avatar's name and picture. Existing "reuploaded" marks are kept, so
    /// saving again after new uploads does not reset the checklist.
    /// </summary>
    public static async Task<UploadedAvatarBackup> SaveAsync(
        string accountId,
        IReadOnlyList<Avatar> avatars,
        Action<int, int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var folder = FolderFor(accountId);
        Directory.CreateDirectory(folder);

        var previous = Load(accountId)?.Avatars
            .ToDictionary(item => item.Id, StringComparer.Ordinal)
            ?? new Dictionary<string, UploadedAvatarSnapshot>(StringComparer.Ordinal);

        var backup = new UploadedAvatarBackup
        {
            AccountId = accountId,
            SavedAt = DateTimeOffset.Now
        };

        var done = 0;
        foreach (var avatar in avatars)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Invoke(done, avatars.Count);

            var entry = new UploadedAvatarSnapshot
            {
                Id = avatar.Id,
                Name = avatar.DisplayName,
                AuthorName = avatar.AuthorName,
                ReleaseStatus = avatar.ReleaseStatus,
                Reuploaded = previous.TryGetValue(avatar.Id, out var old) && old.Reuploaded,
                // A bundle already saved stays saved: re-downloading it would cost the
                // whole file for nothing.
                BundleFile = old?.BundleFile ?? string.Empty,
                BundleBytes = old?.BundleBytes ?? 0,
                BundlePlatform = old?.BundlePlatform ?? string.Empty,
                UnityVersion = old?.UnityVersion ?? string.Empty
            };
            entry.BundlePath = string.IsNullOrWhiteSpace(entry.BundleFile)
                ? string.Empty
                : Path.Combine(folder, entry.BundleFile);

            var url = string.IsNullOrWhiteSpace(avatar.DisplayImageUrl)
                ? avatar.ThumbnailImageUrl
                : avatar.DisplayImageUrl;
            entry.ImageFile = await DownloadImageAsync(url, folder, avatar.Id, cancellationToken)
                .ConfigureAwait(false);

            backup.Avatars.Add(entry);
            done++;
        }

        progress?.Invoke(avatars.Count, avatars.Count);
        WriteIndex(backup);
        return backup;
    }

    /// <summary>Where one avatar's bundle is kept: a name that sorts beside its picture.</summary>
    public static string BundlePathFor(string accountId, string avatarId, string platform = "standalonewindows")
    {
        var safePlatform = string.IsNullOrWhiteSpace(platform) ? "standalonewindows" : platform.Trim().ToLowerInvariant();
        return Path.Combine(FolderFor(accountId), $"{SafeFolderName(avatarId)}-{safePlatform}.vrca");
    }

    /// <summary>Records a bundle that was just downloaded (or imported) for one avatar.</summary>
    public static bool SetBundle(
        UploadedAvatarBackup backup,
        string avatarId,
        string bundlePath,
        string platform,
        string unityVersion)
    {
        var entry = backup.Avatars.FirstOrDefault(item =>
            string.Equals(item.Id, avatarId, StringComparison.Ordinal));
        if (entry is null)
        {
            return false;
        }

        entry.BundleFile = Path.GetFileName(bundlePath);
        entry.BundlePath = bundlePath;
        entry.BundleBytes = File.Exists(bundlePath) ? new FileInfo(bundlePath).Length : 0;
        entry.BundlePlatform = platform;
        entry.UnityVersion = unityVersion;
        WriteIndex(backup);
        return true;
    }

    public static bool SetReuploaded(UploadedAvatarBackup backup, string avatarId, bool reuploaded)
    {
        var entry = backup.Avatars.FirstOrDefault(item =>
            string.Equals(item.Id, avatarId, StringComparison.Ordinal));
        if (entry is null)
        {
            return false;
        }

        entry.Reuploaded = reuploaded;
        WriteIndex(backup);
        return true;
    }

    private static void WriteIndex(UploadedAvatarBackup backup)
    {
        try
        {
            var folder = FolderFor(backup.AccountId);
            Directory.CreateDirectory(folder);
            var json = JsonSerializer.Serialize(backup, new JsonSerializerOptions { WriteIndented = true });
            AtomicFile.WriteAllText(Path.Combine(folder, IndexName), json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"avatar backup save: {ex.Message}");
        }
    }

    /// <summary>
    /// Downloads one picture beside the index. The picture is the file a re-upload needs,
    /// so a failed download leaves the name in place and says so by an empty path.
    /// </summary>
    private static async Task<string> DownloadImageAsync(
        string? url,
        string folder,
        string avatarId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        var extension = url.Contains(".png", StringComparison.OrdinalIgnoreCase) ? ".png" : ".jpg";
        var path = Path.Combine(folder, SafeFolderName(avatarId) + extension);
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length > 0)
            {
                return path;
            }

            using var response = await Http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return string.Empty;
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (bytes.Length == 0)
            {
                return string.Empty;
            }

            // A temporary name and a rename, so a half-written PNG is never shown.
            var partial = path + ".partial";
            await File.WriteAllBytesAsync(partial, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(partial, path, overwrite: true);
            return path;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            Debug.WriteLine($"avatar backup image {avatarId}: {ex.Message}");
            return string.Empty;
        }
    }

    /// <summary>Downloads stay small: sequential-ish, and the same file is never fetched twice.</summary>
    public static int DownloadBatchSize => MaxParallelDownloads;
}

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
    /// The accounts this avatar was already created on. A restore stays in the backup, so
    /// the same avatar can still go onto another account, while a second run on an account
    /// that already has it does not make a duplicate.
    /// </summary>
    [JsonPropertyName("reuploadedOn")]
    public List<string> ReuploadedOn { get; set; } = new();

    /// <summary>
    /// The avatar each restore created, per account. The note above only says "restored
    /// there"; this says which avatar it became, so a copy deleted on VRChat's own website
    /// or in the game can be recognised as gone instead of blocking a fresh restore for ever.
    /// </summary>
    [JsonPropertyName("restoredCopies")]
    public Dictionary<string, string> RestoredCopies { get; set; } = new(StringComparer.Ordinal);

    /// <summary>The id of the copy a restore made on that account, when it was recorded.</summary>
    public string? RestoredCopyOn(string? accountId) =>
        !string.IsNullOrWhiteSpace(accountId) &&
        RestoredCopies is { Count: > 0 } &&
        RestoredCopies.TryGetValue(accountId, out var avatarId) &&
        !string.IsNullOrWhiteSpace(avatarId)
            ? avatarId
            : null;

    /// <summary>
    /// Whether this avatar has already been created on that account. Backups written
    /// before accounts were tracked only carry <see cref="Reuploaded"/>, which meant the
    /// backup's own account: such an avatar still restores onto a different account, but
    /// a rerun on the account it came from does not make 500 duplicates again.
    /// </summary>
    public bool WasRestoredOn(string? accountId, string? legacyAccountId = null)
    {
        if (string.IsNullOrWhiteSpace(accountId))
        {
            return false;
        }

        if (ReuploadedOn is { Count: > 0 })
        {
            return ReuploadedOn.Any(id => string.Equals(id, accountId, StringComparison.Ordinal));
        }

        return Reuploaded &&
               !string.IsNullOrWhiteSpace(legacyAccountId) &&
               string.Equals(legacyAccountId, accountId, StringComparison.Ordinal);
    }

    /// <summary>
    /// The avatar's own PC bundle, saved beside the picture. With this on disk a restore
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

    /// <summary>The Quest build of the same avatar, when it had one.</summary>
    [JsonPropertyName("questBundleFile")]
    public string QuestBundleFile { get; set; } = string.Empty;

    [JsonPropertyName("questBundleBytes")]
    public long QuestBundleBytes { get; set; }

    [JsonPropertyName("questUnityVersion")]
    public string QuestUnityVersion { get; set; } = string.Empty;

    /// <summary>The absolute path of <see cref="BundleFile"/>; filled on load, never saved.</summary>
    [JsonIgnore]
    public string BundlePath { get; set; } = string.Empty;

    /// <summary>The absolute path of <see cref="QuestBundleFile"/>; filled on load, never saved.</summary>
    [JsonIgnore]
    public string QuestBundlePath { get; set; } = string.Empty;

    [JsonIgnore]
    public bool HasBundle => !string.IsNullOrWhiteSpace(BundlePath) && File.Exists(BundlePath);

    [JsonIgnore]
    public bool HasQuestBundle => !string.IsNullOrWhiteSpace(QuestBundlePath) && File.Exists(QuestBundlePath);

    [JsonIgnore]
    public bool HasAnyBundle => HasBundle || HasQuestBundle;

    [JsonIgnore]
    public string BundleText
    {
        get
        {
            if (!HasAnyBundle)
            {
                return "No bundle saved";
            }

            var parts = new List<string>();
            if (HasBundle)
            {
                parts.Add($"PC {BundleBytes / (1024d * 1024d):N1} MB");
            }

            if (HasQuestBundle)
            {
                parts.Add($"Quest {QuestBundleBytes / (1024d * 1024d):N1} MB");
            }

            return string.Join(" · ", parts);
        }
    }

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

    /// <summary>The account name as it was when the backup ran, so a folder is recognisable.</summary>
    [JsonPropertyName("accountName")]
    public string AccountName { get; set; } = string.Empty;

    [JsonPropertyName("savedAt")]
    public DateTimeOffset SavedAt { get; set; }

    [JsonPropertyName("avatars")]
    public List<UploadedAvatarSnapshot> Avatars { get; set; } = new();

    /// <summary>
    /// Favourite avatars as they were: an id plus the name and picture. A favourite is
    /// only an id on VRChat, so this list can be put back on any account that is signed in.
    /// </summary>
    [JsonPropertyName("favorites")]
    public List<UploadedAvatarSnapshot> Favorites { get; set; } = new();

    [JsonIgnore]
    public int BundleCount => Avatars.Count(entry =>
        !string.IsNullOrWhiteSpace(entry.BundleFile) || !string.IsNullOrWhiteSpace(entry.QuestBundleFile));

    [JsonIgnore]
    public int BothPlatformCount => Avatars.Count(entry =>
        !string.IsNullOrWhiteSpace(entry.BundleFile) && !string.IsNullOrWhiteSpace(entry.QuestBundleFile));

    [JsonIgnore]
    public string Folder => AvatarBackupService.FolderFor(AccountId);
}

/// <summary>
/// Keeps a local copy of the account's uploaded avatars: their name, their picture and
/// their own bundles, under %LOCALAPPDATA%\VrcCompanion\avatar-backups\&lt;account&gt;.
///
/// VRChat only accepts the 3D avatar from the Unity SDK, but the picture and the name
/// can be put back through the web API; the bundle is what VRChat's file API turns into
/// a new avatar on whichever account is signed in. Bundles are named after the avatar
/// and the account they came from, so the folder can be read without the app.
/// </summary>
public static class AvatarBackupService
{
    private const string IndexName = "index.json";
    private const int MaxNameChars = 70;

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

    /// <summary>A name that can be a file on every Windows install.</summary>
    public static string FileNamePart(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var invalid = Path.GetInvalidFileNameChars();
        var builder = new System.Text.StringBuilder(text.Length);
        foreach (var ch in text.Trim())
        {
            builder.Append(invalid.Contains(ch) || ch is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*'
                ? ' '
                : ch);
        }

        var cleaned = string.Join(' ', builder.ToString()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
        cleaned = cleaned.Trim('.', ' ');
        if (cleaned.Length > MaxNameChars)
        {
            cleaned = cleaned[..MaxNameChars].Trim();
        }

        return cleaned;
    }

    /// <summary>One account's saved backup, as the restore helper lists it.</summary>
    public sealed record SavedAvatarBackup(
        string AccountId,
        string AccountName,
        int AvatarCount,
        int BundleCount,
        DateTimeOffset SavedAt)
    {
        public string DisplayName => string.IsNullOrWhiteSpace(AccountName) ? AccountId : AccountName;
    }

    /// <summary>
    /// Every account backup on this computer, newest first. Only each folder's index is
    /// read - never a picture or a bundle - so listing is one small file per account.
    ///
    /// A backup outlives its session: an account that can no longer be signed in to is
    /// still here, which is exactly what a restore onto a different account needs.
    /// </summary>
    public static IReadOnlyList<SavedAvatarBackup> ListBackups()
    {
        var root = RootFolder;
        if (!Directory.Exists(root))
        {
            return Array.Empty<SavedAvatarBackup>();
        }

        var found = new List<SavedAvatarBackup>();
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(root))
            {
                var file = Path.Combine(folder, IndexName);
                if (!File.Exists(file))
                {
                    continue;
                }

                try
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(file));
                    var index = document.RootElement;
                    if (index.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var accountId = index.TryGetProperty("accountId", out var id) ? id.GetString() : null;
                    if (string.IsNullOrWhiteSpace(accountId))
                    {
                        // A hand-copied folder still restores: its name is the account id.
                        accountId = Path.GetFileName(folder);
                    }

                    var accountName = index.TryGetProperty("accountName", out var name) ? name.GetString() : null;
                    var savedAt = index.TryGetProperty("savedAt", out var saved) && saved.TryGetDateTimeOffset(out var when)
                        ? when
                        : DateTimeOffset.MinValue;

                    var avatars = 0;
                    var bundles = 0;
                    if (index.TryGetProperty("avatars", out var array) && array.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var avatar in array.EnumerateArray())
                        {
                            avatars++;
                            if (avatar.ValueKind == JsonValueKind.Object &&
                                ((avatar.TryGetProperty("bundleFile", out var pc) && !string.IsNullOrWhiteSpace(pc.GetString())) ||
                                 (avatar.TryGetProperty("questBundleFile", out var quest) && !string.IsNullOrWhiteSpace(quest.GetString()))))
                            {
                                bundles++;
                            }
                        }
                    }

                    found.Add(new SavedAvatarBackup(accountId!, accountName ?? string.Empty, avatars, bundles, savedAt));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    // One unreadable folder must not hide the others.
                    Debug.WriteLine($"avatar backup list {folder}: {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"avatar backup list: {ex.Message}");
        }

        return found
            .OrderByDescending(backup => backup.SavedAt)
            .ThenBy(backup => backup.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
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
                foreach (var entry in backup.Avatars.Concat(backup.Favorites))
                {
                    entry.BundlePath = ResolveStoredPath(folder, entry.BundleFile);
                    entry.QuestBundlePath = ResolveStoredPath(folder, entry.QuestBundleFile);
                    if (!string.IsNullOrWhiteSpace(entry.ImageFile) &&
                        !Path.IsPathRooted(entry.ImageFile))
                    {
                        entry.ImageFile = Path.Combine(folder, entry.ImageFile);
                    }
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

    private static string ResolveStoredPath(string folder, string file)
        => string.IsNullOrWhiteSpace(file)
            ? string.Empty
            : Path.IsPathRooted(file)
                ? file
                : Path.Combine(folder, file);

    /// <summary>
    /// Saves every avatar's name and picture. Existing "reuploaded" marks and bundles are
    /// kept, so saving again after new uploads does not reset the checklist or throw away
    /// gigabytes that are already on disk.
    /// </summary>
    public static async Task<UploadedAvatarBackup> SaveAsync(
        string accountId,
        IReadOnlyList<Avatar> avatars,
        Action<int, int>? progress = null,
        CancellationToken cancellationToken = default,
        string accountName = "")
    {
        var folder = FolderFor(accountId);
        Directory.CreateDirectory(folder);

        var previousBackup = Load(accountId);
        var previous = previousBackup?.Avatars
            .ToDictionary(item => item.Id, StringComparer.Ordinal)
            ?? new Dictionary<string, UploadedAvatarSnapshot>(StringComparer.Ordinal);

        var backup = new UploadedAvatarBackup
        {
            AccountId = accountId,
            AccountName = string.IsNullOrWhiteSpace(accountName)
                ? previousBackup?.AccountName ?? string.Empty
                : accountName,
            SavedAt = DateTimeOffset.Now,
            Favorites = previousBackup?.Favorites ?? new List<UploadedAvatarSnapshot>()
        };

        var done = 0;
        foreach (var avatar in avatars)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Invoke(done, avatars.Count);

            previous.TryGetValue(avatar.Id, out var old);
            var entry = new UploadedAvatarSnapshot
            {
                Id = avatar.Id,
                Name = avatar.DisplayName,
                AuthorName = avatar.AuthorName,
                ReleaseStatus = avatar.ReleaseStatus,
                Reuploaded = old?.Reuploaded ?? false,
                // A bundle already saved stays saved: re-downloading it would cost the
                // whole file for nothing.
                BundleFile = old?.BundleFile ?? string.Empty,
                BundleBytes = old?.BundleBytes ?? 0,
                BundlePlatform = old?.BundlePlatform ?? string.Empty,
                UnityVersion = old?.UnityVersion ?? string.Empty,
                QuestBundleFile = old?.QuestBundleFile ?? string.Empty,
                QuestBundleBytes = old?.QuestBundleBytes ?? 0,
                QuestUnityVersion = old?.QuestUnityVersion ?? string.Empty
            };
            entry.BundlePath = ResolveStoredPath(folder, entry.BundleFile);
            entry.QuestBundlePath = ResolveStoredPath(folder, entry.QuestBundleFile);

            var url = string.IsNullOrWhiteSpace(avatar.DisplayImageUrl)
                ? avatar.ThumbnailImageUrl
                : avatar.DisplayImageUrl;
            var image = await DownloadImageAsync(url, folder, avatar.Id, cancellationToken)
                .ConfigureAwait(false);
            entry.ImageFile = string.IsNullOrWhiteSpace(image)
                ? old?.ImageFile ?? string.Empty
                : image;

            backup.Avatars.Add(entry);
            done++;
        }

        progress?.Invoke(avatars.Count, avatars.Count);
        WriteIndex(backup);
        return backup;
    }

    /// <summary>
    /// Saves the favourite avatars (their names and pictures) beside the uploads, so a new
    /// account can get its favourites back without exporting a JSON file first.
    /// </summary>
    public static async Task<int> SaveFavoritesAsync(
        UploadedAvatarBackup backup,
        IReadOnlyList<Avatar> favorites,
        CancellationToken cancellationToken = default)
    {
        var folder = FolderFor(backup.AccountId);
        Directory.CreateDirectory(folder);

        var previous = backup.Favorites
            .Where(item => !string.IsNullOrWhiteSpace(item.Id))
            .ToDictionary(item => item.Id, StringComparer.Ordinal);

        var rows = new List<UploadedAvatarSnapshot>();
        foreach (var avatar in favorites.Where(item => !string.IsNullOrWhiteSpace(item.Id)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            previous.TryGetValue(avatar.Id, out var old);
            var entry = new UploadedAvatarSnapshot
            {
                Id = avatar.Id,
                Name = avatar.DisplayName,
                AuthorName = avatar.AuthorName,
                ReleaseStatus = avatar.ReleaseStatus
            };

            var url = string.IsNullOrWhiteSpace(avatar.DisplayImageUrl)
                ? avatar.ThumbnailImageUrl
                : avatar.DisplayImageUrl;
            var image = await DownloadImageAsync(url, folder, avatar.Id, cancellationToken)
                .ConfigureAwait(false);
            entry.ImageFile = string.IsNullOrWhiteSpace(image)
                ? old?.ImageFile ?? string.Empty
                : image;
            entry.BundlePath = string.Empty;
            entry.QuestBundlePath = string.Empty;
            rows.Add(entry);
        }

        backup.Favorites = rows;
        WriteIndex(backup);
        return rows.Count;
    }

    /// <summary>
    /// The file one avatar's bundle is kept in: "Neko (PC) - Account.vrca". It is chosen
    /// once and then reused, so a second backup does not leave a duplicate behind.
    /// </summary>
    public static string ResolveBundlePath(
        UploadedAvatarBackup backup,
        UploadedAvatarSnapshot entry,
        string platform,
        string accountName)
    {
        var isPc = VrcFileUpload.IsPcPlatform(platform);
        var existing = isPc ? entry.BundlePath : entry.QuestBundlePath;
        if (!string.IsNullOrWhiteSpace(existing))
        {
            return existing;
        }

        var folder = FolderFor(backup.AccountId);
        var label = isPc ? "PC" : "Quest";
        var stem = FileNamePart(entry.Name);
        if (stem.Length == 0)
        {
            stem = FileNamePart(entry.Id);
        }

        var account = FileNamePart(accountName.Length > 0 ? accountName : backup.AccountName);
        var baseName = account.Length == 0
            ? $"{stem} ({label})"
            : $"{stem} ({label}) - {account}";

        var taken = backup.Avatars
            .Where(item => !string.Equals(item.Id, entry.Id, StringComparison.Ordinal))
            .SelectMany(item => new[] { item.BundleFile, item.QuestBundleFile })
            .Where(file => !string.IsNullOrWhiteSpace(file))
            .Select(file => Path.GetFileName(file))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var candidate = Path.Combine(folder, baseName + ".vrca");
        if (taken.Contains(Path.GetFileName(candidate)))
        {
            // Two avatars can share a name; the short id keeps both restorable.
            var suffix = entry.Id.Length > 10 ? entry.Id[^8..] : entry.Id;
            candidate = Path.Combine(folder, $"{baseName} - {suffix}.vrca");
        }

        return candidate;
    }

    /// <summary>Where one avatar's bundle is kept, for callers without a loaded backup.</summary>
    public static string BundlePathFor(
        string accountId,
        string avatarId,
        string platform = VrcFileUpload.PcPlatform,
        string avatarName = "",
        string accountName = "")
    {
        var isPc = VrcFileUpload.IsPcPlatform(platform);
        var label = isPc ? "PC" : "Quest";
        var stem = FileNamePart(avatarName);
        if (stem.Length == 0)
        {
            stem = FileNamePart(avatarId);
        }

        var account = FileNamePart(accountName);
        var name = account.Length == 0
            ? $"{stem} ({label})"
            : $"{stem} ({label}) - {account}";
        return Path.Combine(FolderFor(accountId), name + ".vrca");
    }

    /// <summary>
    /// Records a bundle that was just downloaded (or imported) for one avatar. Passing
    /// <paramref name="writeIndex"/> false lets a whole run write the index once.
    /// </summary>
    public static bool SetBundle(
        UploadedAvatarBackup backup,
        string avatarId,
        string bundlePath,
        string platform,
        string unityVersion,
        bool writeIndex = true)
    {
        var entry = backup.Avatars.FirstOrDefault(item =>
            string.Equals(item.Id, avatarId, StringComparison.Ordinal));
        if (entry is null)
        {
            return false;
        }

        var bytes = File.Exists(bundlePath) ? new FileInfo(bundlePath).Length : 0;
        if (VrcFileUpload.IsPcPlatform(platform))
        {
            entry.BundleFile = Path.GetFileName(bundlePath);
            entry.BundlePath = bundlePath;
            entry.BundleBytes = bytes;
            entry.BundlePlatform = "PC";
            entry.UnityVersion = unityVersion;
        }
        else
        {
            entry.QuestBundleFile = Path.GetFileName(bundlePath);
            entry.QuestBundlePath = bundlePath;
            entry.QuestBundleBytes = bytes;
            entry.QuestUnityVersion = unityVersion;
        }

        if (writeIndex)
        {
            WriteIndex(backup);
        }

        return true;
    }

    /// <summary>
    /// Notes that this avatar now exists on <paramref name="accountId"/>. The entry is not
    /// removed or hidden: the backup is kept so the same avatar can still be restored onto
    /// another account, and a rerun on this one knows not to make a duplicate.
    /// </summary>
    public static bool MarkRestoredOn(
        UploadedAvatarBackup backup,
        string avatarId,
        string accountId,
        string? createdAvatarId = null,
        bool writeIndex = true)
    {
        var entry = backup.Avatars.FirstOrDefault(item =>
            string.Equals(item.Id, avatarId, StringComparison.Ordinal));
        if (entry is null)
        {
            return false;
        }

        entry.ReuploadedOn ??= new List<string>();
        if (!string.IsNullOrWhiteSpace(accountId) &&
            !entry.ReuploadedOn.Any(id => string.Equals(id, accountId, StringComparison.Ordinal)))
        {
            entry.ReuploadedOn.Add(accountId);
        }

        // Which avatar the restore made there, so a later delete can be noticed even when it
        // happened outside this app.
        if (!string.IsNullOrWhiteSpace(accountId) && !string.IsNullOrWhiteSpace(createdAvatarId))
        {
            entry.RestoredCopies ??= new Dictionary<string, string>(StringComparer.Ordinal);
            entry.RestoredCopies[accountId] = createdAvatarId;
        }

        entry.Reuploaded = true;
        if (writeIndex)
        {
            WriteIndex(backup);
        }

        return true;
    }

    /// <summary>
    /// Forgets that an avatar was restored onto an account, because the copy that restore
    /// made has just been deleted. The entry itself stays: the next restore is a fresh copy
    /// instead of being refused as a duplicate.
    /// </summary>
    public static bool ClearRestoredOn(
        UploadedAvatarBackup backup,
        string avatarId,
        string accountId,
        string? avatarName = null,
        bool writeIndex = true)
    {
        // The id passed in is the avatar that was just deleted, which for a restored copy is
        // the one the restore made - not the saved entry's id. Matching only the entry's id
        // meant deleting a copy never cleared the note, and the backup kept saying "already
        // restored" with nothing on the account to show for it.
        var entry = backup.Avatars.FirstOrDefault(item =>
                        string.Equals(item.Id, avatarId, StringComparison.Ordinal))
                    ?? backup.Avatars.FirstOrDefault(item =>
                        string.Equals(item.RestoredCopyOn(accountId), avatarId, StringComparison.Ordinal))
                    ?? (string.IsNullOrWhiteSpace(avatarName)
                        ? null
                        : backup.Avatars.FirstOrDefault(item =>
                            string.Equals(item.Name?.Trim(), avatarName.Trim(), StringComparison.OrdinalIgnoreCase)));
        if (entry is null || string.IsNullOrWhiteSpace(accountId))
        {
            return false;
        }

        var removed = entry.ReuploadedOn?.RemoveAll(id =>
            string.Equals(id, accountId, StringComparison.Ordinal)) > 0;
        var removedCopy = entry.RestoredCopies?.Remove(accountId) == true;

        // The legacy flag only ever meant "restored on the backup's own account".
        var clearedLegacy = false;
        if (!string.IsNullOrWhiteSpace(backup.AccountId) &&
            string.Equals(backup.AccountId, accountId, StringComparison.Ordinal))
        {
            clearedLegacy = entry.Reuploaded;
            entry.Reuploaded = false;
        }

        if (!removed && !clearedLegacy && !removedCopy)
        {
            return false;
        }

        if (writeIndex)
        {
            WriteIndex(backup);
        }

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

    /// <summary>Writes the index after a run that touched many entries.</summary>
    public static void Save(UploadedAvatarBackup backup) => WriteIndex(backup);

    private static void WriteIndex(UploadedAvatarBackup backup)
    {
        var folder = FolderFor(backup.AccountId);
        var entries = backup.Avatars.Concat(backup.Favorites).ToList();

        // Paths are absolute in memory and relative on disk, so a backup folder can be
        // moved or copied to another computer. The in-memory values are put back
        // afterwards: the helper opens the pictures straight from them.
        var original = entries
            .Select(entry => (Entry: entry, entry.BundleFile, entry.QuestBundleFile, entry.ImageFile, entry.BundlePath, entry.QuestBundlePath))
            .ToList();
        try
        {
            Directory.CreateDirectory(folder);
            foreach (var entry in entries)
            {
                entry.BundleFile = RelativeFile(folder, entry.BundlePath, entry.BundleFile);
                entry.QuestBundleFile = RelativeFile(folder, entry.QuestBundlePath, entry.QuestBundleFile);
                entry.ImageFile = RelativeFile(folder, entry.BundlePath, entry.ImageFile);
            }

            var json = JsonSerializer.Serialize(backup, new JsonSerializerOptions { WriteIndented = true });
            AtomicFile.WriteAllText(Path.Combine(folder, IndexName), json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"avatar backup save: {ex.Message}");
        }
        finally
        {
            foreach (var row in original)
            {
                row.Entry.BundleFile = row.BundleFile;
                row.Entry.QuestBundleFile = row.QuestBundleFile;
                row.Entry.ImageFile = row.ImageFile;
                row.Entry.BundlePath = row.BundlePath;
                row.Entry.QuestBundlePath = row.QuestBundlePath;
            }
        }
    }

    private static string RelativeFile(string folder, string path, string fallback)
    {
        var value = string.IsNullOrWhiteSpace(path) ? fallback : path;
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        if (!Path.IsPathRooted(value))
        {
            return value;
        }

        try
        {
            var relative = Path.GetRelativePath(folder, value);
            return relative.StartsWith("..", StringComparison.Ordinal) ? value : relative;
        }
        catch (ArgumentException)
        {
            return value;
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
}

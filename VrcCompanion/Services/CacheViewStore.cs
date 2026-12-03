using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using VrcCompanion.Models;

namespace VrcCompanion.Services;

/// <summary>
/// The folder the cache viewer keeps what it exported in, under this app's own data folder:
///
///     %LOCALAPPDATA%\VrcCompanion\cache view\
///         json\   one .json per exported bundle: the VRChat record and where the file went
///         vrca\   the cached avatar bundles, named "Name (PC) - Author.vrca"
///         vrcw\   the cached world bundles, named "Name.vrcw"
///
/// The names are the ones a restore already reads: the app's own bundle save writes
/// "Name (PC) - Author.vrca" and "Name (Quest) - Author.vrca" side by side, and
/// <see cref="AvatarBundleExport.CompanionBundlePath"/> pairs them, so a cached avatar that has
/// both builds is restored as one avatar on both platforms without being renamed by hand.
/// </summary>
public static class CacheViewStore
{
    public const string FolderName = "cache view";
    public const string JsonFolderName = "json";
    public const string AvatarFolderName = "vrca";
    public const string WorldFolderName = "vrcw";
    public const string SkippedFileName = "skipped.json";
    public const string LockedFileName = "locked.json";

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        // Avatar names are Japanese, Korean and emoji; escaping them would make the file
        // unreadable to the person who opened it.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>Everything a file name cannot carry: the window's invalid characters, mainly.</summary>
    private static readonly Regex WindowsInvalid = new("[<>:\"/\\\\|?*\\x00-\\x1F]", RegexOptions.Compiled);

    /// <summary>
    /// Where the three folders live. A test points this at a scratch folder; nothing else
    /// changes it, and the app never does.
    /// </summary>
    public static string FolderRoot { get; set; } = UserDataPaths.Combine(FolderName);

    public static string Root => FolderRoot;

    public static string JsonFolder => Path.Combine(Root, JsonFolderName);

    public static string AvatarFolder => Path.Combine(Root, AvatarFolderName);

    public static string WorldFolder => Path.Combine(Root, WorldFolderName);

    /// <summary>Makes the three folders up front, so they are where the reader expects them.</summary>
    public static void EnsureFolders()
    {
        foreach (var folder in new[] { JsonFolder, AvatarFolder, WorldFolder })
        {
            Directory.CreateDirectory(folder);
        }
    }

    /// <summary>
    /// The file one exported bundle is written as. An avatar carries its platform in the name
    /// exactly as the app's own bundle save does - "Name (PC) - Author.vrca" - because that is
    /// what makes a PC and a Quest build of one avatar restore together.
    ///
    /// Only an uploadable bundle is named here: an impostor build is skipped by the scan, and a
    /// copy an older scan left behind reads "(impostor, PC)", so it can never pair as the other
    /// platform's build even before it is deleted.
    /// </summary>
    public static string FileNameFor(string kind, string id, string? name, string? authorName, string? platform)
    {
        var stem = Safe(AvatarBackupService.FileNamePart(name));
        if (stem.Length == 0)
        {
            stem = Safe(AvatarBackupService.FileNamePart(id));
        }

        if (string.Equals(kind, "world", StringComparison.Ordinal))
        {
            return stem + ".vrcw";
        }

        var author = Safe(AvatarBackupService.FileNamePart(authorName));
        var label = string.IsNullOrWhiteSpace(platform) ? string.Empty : $" ({platform})";
        var baseName = author.Length == 0 ? stem + label : $"{stem}{label} - {author}";
        return baseName + ".vrca";
    }

    /// <summary>Where one exported bundle's file lives, made unique when another avatar owns the name.</summary>
    public static string FilePathFor(CacheViewEntry entry)
    {
        var folder = entry.IsWorld ? WorldFolder : AvatarFolder;
        var candidate = Path.Combine(folder, entry.FileName);
        if (!File.Exists(candidate) || OwnedBy(candidate, entry.Id, entry.IsWorld))
        {
            return candidate;
        }

        var stem = Path.GetFileNameWithoutExtension(entry.FileName);
        var extension = Path.GetExtension(entry.FileName);
        var suffix = entry.Id.Length > 8 ? entry.Id[^8..] : entry.Id;
        return Path.Combine(folder, $"{stem} - {suffix}{extension}");
    }

    /// <summary>
    /// Where an exported bundle's file is, straight from its record. This is the path a card
    /// shows, so reading the page never opens a bundle: the record already knows the name it
    /// was written under, and resolving a name again would decode every file on every load.
    /// </summary>
    public static string PathOf(CacheViewEntry entry)
        => Path.Combine(entry.IsWorld ? WorldFolder : AvatarFolder, entry.FileName);

    /// <summary>The .json that describes one exported bundle, named after the bundle's own file.</summary>
    public static string JsonPathFor(CacheViewEntry entry)
        => Path.Combine(JsonFolder, Path.GetFileNameWithoutExtension(entry.FileName) + ".json");

    /// <summary>
    /// What a scan has already copied out, as "kind|id|platform" keys. A record whose file is
    /// gone is left out, so a deleted bundle is exported again; nothing here opens a bundle.
    /// </summary>
    public static HashSet<string> ExportedKeys()
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Load())
        {
            try
            {
                if (File.Exists(PathOf(entry)))
                {
                    keys.Add(KeyFor(entry));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // A record pointing at a path this cannot ask about is simply not settled.
            }
        }

        return keys;
    }

    /// <summary>
    /// Deletes the copies an earlier scan made of impostor builds, with their records, so the
    /// folder holds only bundles that can actually be uploaded. Only a path this store itself
    /// wrote is touched, and a file another program holds open is left for the next scan.
    /// </summary>
    public static int RemoveImpostorCopies()
    {
        var removed = 0;
        foreach (var entry in Load())
        {
            if (!entry.IsImpostor)
            {
                continue;
            }

            try
            {
                var file = PathOf(entry);
                var record = JsonPathFor(entry);
                var folder = entry.IsWorld ? WorldFolder : AvatarFolder;
                if (!IsInside(file, folder) || !IsInside(record, JsonFolder))
                {
                    continue;
                }

                if (File.Exists(file))
                {
                    File.Delete(file);
                }

                if (File.Exists(record))
                {
                    File.Delete(record);
                }

                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // A copy VRChat's client has open stays where it is; the next scan tries again.
            }
        }

        return removed;
    }

    /// <summary>Whether a path really is inside one of this store's own folders.</summary>
    private static bool IsInside(string path, string folder)
    {
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) +
                   Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Where the last scan's skipped list is kept, so the page opens with it.</summary>
    public static string SkippedPath => Path.Combine(Root, SkippedFileName);

    /// <summary>Where the last scan's encrypted files are kept, for the same reason.</summary>
    public static string LockedPath => Path.Combine(Root, LockedFileName);

    /// <summary>
    /// Writes what the last scan refused. It is display-only, but keeping it means opening the
    /// cache viewer shows the cache's stand-ins at once instead of reading every bundle again.
    /// </summary>
    public static void SaveSkipped(IReadOnlyList<CacheSkippedBuild> builds, int total)
        => WriteSnapshot(SkippedPath, new CacheSkippedSnapshot
        {
            Total = total,
            ScannedAt = DateTimeOffset.UtcNow,
            Builds = builds.ToList()
        });

    /// <summary>The last scan's skipped list; null when there has not been one, or it cannot be read.</summary>
    public static CacheSkippedSnapshot? LoadSkipped()
        => LoadSnapshot<CacheSkippedSnapshot>(SkippedPath, snapshot => snapshot.Builds.Count > 0);

    /// <summary>The encrypted files the last scan saw: sizes, times and clear header fields.</summary>
    public static void SaveLocked(CacheLockedSnapshot snapshot) => WriteSnapshot(LockedPath, snapshot);

    /// <summary>The last scan's encrypted list; null when there has not been one, or it cannot be read.</summary>
    public static CacheLockedSnapshot? LoadLocked()
        => LoadSnapshot<CacheLockedSnapshot>(LockedPath, snapshot => snapshot.Builds.Count > 0);

    private static void WriteSnapshot<T>(string path, T snapshot)
    {
        EnsureFolders();
        var staging = path + ".tmp";
        File.WriteAllText(staging, JsonSerializer.Serialize(snapshot, WriteOptions));
        File.Move(staging, path, overwrite: true);
    }

    private static T? LoadSnapshot<T>(string path, Func<T, bool> keep)
        where T : class
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var snapshot = JsonSerializer.Deserialize<T>(File.ReadAllText(path), ReadOptions);
            return snapshot is null || !keep(snapshot) ? null : snapshot;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                       or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>One exported build: the same avatar may be here twice, once per platform.</summary>
    public static string KeyFor(string kind, string id, string? platform)
        => $"{kind}|{id}|{platform}";

    public static string KeyFor(CacheViewEntry entry)
        => KeyFor(entry.Kind, entry.Id, entry.Platform);

    public static void Save(CacheViewEntry entry)
    {
        EnsureFolders();
        var path = JsonPathFor(entry);
        var staging = path + ".tmp";
        File.WriteAllText(staging, JsonSerializer.Serialize(entry, WriteOptions));
        File.Move(staging, path, overwrite: true);
    }

    /// <summary>Every export the json folder describes, newest first. A broken file is skipped.</summary>
    public static IReadOnlyList<CacheViewEntry> Load()
    {
        var entries = new List<CacheViewEntry>();
        if (!Directory.Exists(JsonFolder))
        {
            return entries;
        }

        foreach (var path in Directory.EnumerateFiles(JsonFolder, "*.json"))
        {
            try
            {
                var entry = JsonSerializer.Deserialize<CacheViewEntry>(File.ReadAllText(path), ReadOptions);
                if (entry is null || string.IsNullOrWhiteSpace(entry.Id) || string.IsNullOrWhiteSpace(entry.FileName))
                {
                    continue;
                }

                entries.Add(entry);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // One unreadable record must not hide the rest of the page.
            }
        }

        return entries
            .OrderByDescending(entry => entry.SavedAt)
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Drops one export's record; the bundle file itself is left alone.</summary>
    public static void Forget(CacheViewEntry entry)
    {
        try
        {
            var path = JsonPathFor(entry);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing on the page depends on the record being gone.
        }
    }

    /// <summary>
    /// Whether a file already on disk is this id's own bundle. An avatar bundle carries the
    /// avatar id it was built for, so two avatars that share a name keep their own files.
    /// </summary>
    private static bool OwnedBy(string path, string id, bool isWorld)
    {
        if (isWorld)
        {
            return true;   // a world bundle carries no id this reads, so its name is kept
        }

        try
        {
            var found = AvatarBundlePatcher.ReadAvatarId(path);
            return string.IsNullOrWhiteSpace(found) ||
                   string.Equals(found, id, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string Safe(string? value)
        => string.IsNullOrWhiteSpace(value) ? string.Empty : WindowsInvalid.Replace(value, " ").Trim().Trim('.');
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using VrcCompanion.Models;

namespace VrcCompanion.Services;

/// <summary>What one scan of the cache did, in the words the page shows.</summary>
public sealed record CacheExportResult(
    int Bundles,
    int Encrypted,
    int NotAnAsset,
    int Files,
    IReadOnlyList<CacheViewEntry> Entries,
    IReadOnlyList<CacheSkippedBuild> Skipped,
    string Message);

/// <summary>
/// Reads VRChat's bundle cache and copies out what it actually holds: a bundle whose own
/// prefab path names an avatar is that avatar's build, and the same for a world. Each copy is
/// named the way a restore reads it, written beside a .json record, and reported.
///
/// Most of a full cache is GCM-encrypted (525 of 1,148 bundles, 30 GB of 32 GB here). Those are
/// counted and named in the summary but never opened: VRChat's client asks its servers for the
/// key of each file, and there is no offline way to open one. The readable remainder is where a
/// recoverable avatar or world comes from, and it is small - a few thousand megabytes at most.
/// </summary>
public static class CacheViewExporter
{
    /// <summary>A run stops after this many distinct builds, so one click cannot copy a whole cache.</summary>
    public const int MaxExportsPerRun = 80;

    /// <summary>How many skipped builds the page lists: it is there to be read at a glance.</summary>
    public const int MaxSkippedListed = 12;

    /// <summary>How many encrypted files the page lists, newest first.</summary>
    public const int MaxLockedListed = 12;

    /// <summary>VRChat's bundle cache; a test points this at a scratch folder.</summary>
    public static string CacheRoot { get; set; } = DefaultCacheRoot;

    public static string DefaultCacheRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "AppData", "LocalLow", "VRChat", "VRChat", "Cache-WindowsPlayer");

    /// <summary>The cache files themselves: every "__data" under the cache root.</summary>
    public static IEnumerable<string> EnumerateCacheFiles(string root)
        => Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "__data", SearchOption.AllDirectories)
            : Enumerable.Empty<string>();

    /// <summary>Reads every cache file's own header and prefab path. Runs on a pool thread.</summary>
    public static IReadOnlyList<AvatarBundleInspection> Probe(CancellationToken token)
    {
        var found = new List<AvatarBundleInspection>();
        foreach (var path in EnumerateCacheFiles(CacheRoot))
        {
            token.ThrowIfCancellationRequested();
            if (AvatarBundleReader.Inspect(path) is { } info)
            {
                found.Add(info);
            }
        }

        return found;
    }

    /// <summary>
    /// Copies out every readable avatar and world bundle (the newest build of each, once per
    /// platform), asks VRChat for the record of each id, and writes the .json beside the file.
    /// </summary>
    public static async Task<CacheExportResult> RunAsync(
        Func<string, Task<Avatar?>>? avatarLookup,
        Func<string, Task<VrcWorld?>>? worldLookup,
        IProgress<string>? progress = null,
        CancellationToken token = default)
    {
        CacheViewStore.EnsureFolders();
        progress?.Report("Reading the cache's bundle headers…");
        var probes = await Task.Run(() => Probe(token), token).ConfigureAwait(false);

        var encrypted = probes.Count(info => info.IsEncrypted);
        var others = probes.Count(info => !info.IsEncrypted && !info.IsAvatar && !info.IsWorld);

        // An impostor build is VRChat's stand-in for drawing distant players, not the avatar's
        // own upload, so it is never copied out: the folder holds only bundles that can be
        // uploaded. Copies an earlier scan made before this rule are cleared away here.
        var removedImpostors = CacheViewStore.RemoveImpostorCopies();
        var impostorBuilds = probes
            .Where(info => !info.IsEncrypted && info.IsImpostor && (info.IsAvatar || info.IsWorld))
            .GroupBy(info => (Id: info.AvatarId ?? info.WorldId, info.Platform))
            .Select(group => group.OrderByDescending(info => info.WrittenUtc).First())
            .OrderByDescending(info => info.WrittenUtc)
            .ToList();
        var skipped = await SkippedAsync(
            impostorBuilds.Take(MaxSkippedListed), avatarLookup, worldLookup, token).ConfigureAwait(false);

        // The encrypted files cannot be opened, but the file itself still says when VRChat wrote
        // it, how big it is and what produced it, which is what proves a bundle just switched
        // into is in the cache. Nothing of this is ever copied into the export folders.
        var lockedFiles = probes.Where(info => info.IsEncrypted).ToList();
        CacheViewStore.SaveLocked(new CacheLockedSnapshot
        {
            ScannedAt = DateTimeOffset.UtcNow,
            Total = lockedFiles.Count,
            TotalBytes = lockedFiles.Sum(info => info.FileBytes),
            Builds = lockedFiles
                .OrderByDescending(info => info.WrittenUtc)
                .Take(MaxLockedListed)
                .Select(info => new CacheLockedBundle
                {
                    Path = info.Path,
                    Folder = CacheFolderOf(info.Path),
                    FileBytes = info.FileBytes,
                    WrittenUtc = info.WrittenUtc,
                    UnityVersion = info.UnityVersion,
                    Revision = info.Revision,
                    BundleVersion = info.BundleVersion,
                    StatedBytes = info.StatedBytes
                })
                .ToList()
        });

        // A scan picks up where the last one stopped. Without this, every scan took the newest
        // eighty again and the rest of the cache was never reached.
        var exported = CacheViewStore.ExportedKeys();
        var readable = probes
            .Where(info => !info.IsEncrypted && !info.IsImpostor && (info.IsAvatar || info.IsWorld))
            .GroupBy(info => (Id: info.AvatarId ?? info.WorldId, info.Platform))
            .Select(group => group.OrderByDescending(info => info.WrittenUtc).First())
            .OrderByDescending(info => info.WrittenUtc)
            .ToList();
        var alreadyDone = readable.Count(info => exported.Contains(KeyOf(info)));
        var candidates = readable
            .Where(info => !exported.Contains(KeyOf(info)))
            .Take(MaxExportsPerRun)
            .ToList();

        var entries = new List<CacheViewEntry>();
        foreach (var info in candidates)
        {
            token.ThrowIfCancellationRequested();
            var id = info.AvatarId ?? info.WorldId!;
            progress?.Report($"Naming {id}…");

            // A readable bundle that names no prefab path - a world's scene, or any other
            // cached asset - has no id to record, so it is one of the "others" counted above
            // rather than an avatar with no id, which would dereference nothing.
            var entry = info.IsAvatar
                ? await AvatarEntryAsync(info, avatarLookup, token).ConfigureAwait(false)
                : info.IsWorld
                    ? await WorldEntryAsync(info, worldLookup, token).ConfigureAwait(false)
                    : null;
            if (entry is null)
            {
                continue;
            }

            entry.FileName = CacheViewStore.FileNameFor(
                entry.Kind, entry.Id, entry.Name, entry.AuthorName, entry.Platform);
            var target = await Task.Run(() => CacheViewStore.FilePathFor(entry), token).ConfigureAwait(false);
            var copied = await Task.Run(() =>
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    // VRChat may still hold this file open in the middle of a download; that
                    // one is skipped rather than failing the whole run.
                    File.Copy(info.Path, target, overwrite: true);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return false;
                }
            }, token).ConfigureAwait(false);
            if (!copied)
            {
                continue;
            }

            entry.FileName = Path.GetFileName(target);
            await Task.Run(() => CacheViewStore.Save(entry), token).ConfigureAwait(false);
            entries.Add(entry);
        }

        // Only what is really in the folder is called already here: a bundle the cap deferred is
        // not in the folder, and saying so both misled the reader and hid that a next scan had
        // work left to do.
        var alreadyText = alreadyDone == 0
            ? string.Empty
            : $"{alreadyDone} readable bundle(s) were already here. ";
        var skippedText = impostorBuilds.Count == 0
            ? string.Empty
            : $"{impostorBuilds.Count} impostor build(s) were skipped and not copied: they are VRChat's stand-ins, " +
              "not the avatar's own upload. ";
        var removedText = removedImpostors == 0
            ? string.Empty
            : $"{removedImpostors} impostor copy(ies) an earlier scan had left were deleted. ";
        var message = entries.Count > 0
            ? $"Copied {entries.Count} bundle(s) out of {probes.Count}. {alreadyText}{skippedText}{removedText}" +
              $"{encrypted} GCM-encrypted bundle(s) were left alone and {others} cached file(s) hold no avatar or world."
            : readable.Count > 0
                ? $"Everything readable is already copied out ({alreadyDone} bundle(s)). {skippedText}{removedText}" +
                  $"{encrypted} GCM-encrypted bundle(s) cannot be opened offline."
                : $"No uploadable avatar or world bundle is in the cache. {skippedText}{removedText}" +
                  $"{encrypted} bundle(s) are GCM-encrypted and cannot be opened offline, and {others} cached file(s) are not one.";
        // The skipped list is written beside the exports so opening the page shows it without
        // reading the cache again; the folder still holds only uploadable bundles.
        CacheViewStore.SaveSkipped(skipped, impostorBuilds.Count);
        return new CacheExportResult(probes.Count, encrypted, others, entries.Count, entries, skipped, message);
    }

    /// <summary>
    /// The builds a scan refused, named and pictured for the page. Nothing is written here: this
    /// is the cache's contents shown, not copied, and each row costs at most one VRChat read.
    /// </summary>
    private static async Task<IReadOnlyList<CacheSkippedBuild>> SkippedAsync(
        IEnumerable<AvatarBundleInspection> builds,
        Func<string, Task<Avatar?>>? avatarLookup,
        Func<string, Task<VrcWorld?>>? worldLookup,
        CancellationToken token)
    {
        var shown = new List<CacheSkippedBuild>();
        foreach (var info in builds)
        {
            token.ThrowIfCancellationRequested();
            var id = (info.AvatarId ?? info.WorldId)!;
            var name = string.Empty;
            var author = string.Empty;
            var picture = string.Empty;
            try
            {
                if (info.IsAvatar && avatarLookup is not null)
                {
                    var avatar = await avatarLookup(id).ConfigureAwait(false);
                    name = avatar?.DisplayName ?? string.Empty;
                    author = avatar?.AuthorName ?? string.Empty;
                    picture = AvatarPicture(avatar);
                }
                else if (info.IsWorld && worldLookup is not null)
                {
                    var world = await worldLookup(id).ConfigureAwait(false);
                    name = world?.Name ?? string.Empty;
                    author = world?.AuthorName ?? string.Empty;
                    picture = WorldPicture(world);
                }
            }
            catch (Exception ex) when (ex is VrcApiException or HttpRequestException or OperationCanceledException)
            {
                // A row with no record still names its id, build and size.
            }

            shown.Add(new CacheSkippedBuild
            {
                Id = id,
                Kind = info.IsWorld ? "world" : "avatar",
                Name = name,
                AuthorName = author,
                ImageUrl = picture,
                Platform = info.Platform,
                UnityVersion = info.BuildUnityVersion.Length > 0 ? info.BuildUnityVersion : info.UnityVersion,
                FileBytes = info.FileBytes
            });
        }

        return shown;
    }

    /// <summary>The cache's own folder name for a file: the level above its "__data" name.</summary>
    private static string CacheFolderOf(string path)
    {
        var folder = Path.GetDirectoryName(path);
        return folder is null ? string.Empty : Path.GetFileName(Path.GetDirectoryName(folder)) ?? string.Empty;
    }

    private static string KeyOf(AvatarBundleInspection info)
        => CacheViewStore.KeyFor(
            info.IsWorld ? "world" : "avatar", info.AvatarId ?? info.WorldId!, info.Platform);

    private static async Task<CacheViewEntry?> AvatarEntryAsync(
        AvatarBundleInspection info,
        Func<string, Task<Avatar?>>? lookup,
        CancellationToken token)
    {
        var id = info.AvatarId!;
        Avatar? avatar = null;
        if (lookup is not null)
        {
            try
            {
                avatar = await lookup(id).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is VrcApiException or HttpRequestException or OperationCanceledException)
            {
                // A record that cannot be read does not stop the bundle being copied out: the
                // file is the cache's evidence, and the id alone still names it.
            }
        }

        token.ThrowIfCancellationRequested();
        return new CacheViewEntry
        {
            Id = id,
            Kind = "avatar",
            Name = avatar?.DisplayName ?? string.Empty,
            Description = avatar?.Description ?? string.Empty,
            AuthorId = avatar?.AuthorId ?? string.Empty,
            AuthorName = avatar?.AuthorName ?? string.Empty,
            ReleaseStatus = avatar?.ReleaseStatus ?? string.Empty,
            ImageUrl = AvatarPicture(avatar),
            Platform = info.Platform,
            FileBytes = info.FileBytes,
            DecodedBytes = info.DecodedBytes,
            UnityVersion = info.BuildUnityVersion.Length > 0 ? info.BuildUnityVersion : info.UnityVersion,
            SavedAt = DateTimeOffset.UtcNow,
            Source = info.Path,
            Note = notesForCopy(avatar is null)
        };
    }

    /// <summary>
    /// The picture for an avatar. A record carries the full image and its thumbnail; either one
    /// is a picture, so an empty full-size URL still shows the avatar. The card asks for the
    /// size it draws at, the way every other avatar card in the app does.
    /// </summary>
    private static string AvatarPicture(Avatar? avatar) => !string.IsNullOrWhiteSpace(avatar?.ImageUrl)
        ? avatar!.ImageUrl
        : avatar?.ThumbnailImageUrl ?? string.Empty;

    /// <summary>A world's picture, which keeps to its own thumbnail when the record has one.</summary>
    private static string WorldPicture(VrcWorld? world) => !string.IsNullOrWhiteSpace(world?.ThumbnailImageUrl)
        ? world!.ThumbnailImageUrl
        : world?.ImageUrl ?? string.Empty;

    /// <summary>
    /// What this copy is, in one sentence a reader can act on. An impostor build never reaches
    /// this: it is skipped before a copy is made, so the only note left is a missing record.
    /// </summary>
    private static string notesForCopy(bool recordMissing)
        => recordMissing ? "VRChat did not answer for this avatar, so the file is named from its id." : string.Empty;

    private static async Task<CacheViewEntry?> WorldEntryAsync(
        AvatarBundleInspection info,
        Func<string, Task<VrcWorld?>>? lookup,
        CancellationToken token)
    {
        var id = info.WorldId!;
        VrcWorld? world = null;
        if (lookup is not null)
        {
            try
            {
                world = await lookup(id).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is VrcApiException or HttpRequestException or OperationCanceledException)
            {
                // Same as an avatar: the bundle is still copied out.
            }
        }

        token.ThrowIfCancellationRequested();
        return new CacheViewEntry
        {
            Id = id,
            Kind = "world",
            Name = world?.Name ?? string.Empty,
            Description = world?.Description ?? string.Empty,
            AuthorId = world?.AuthorId ?? string.Empty,
            AuthorName = world?.AuthorName ?? string.Empty,
            ReleaseStatus = string.Empty,
            ImageUrl = WorldPicture(world),
            Platform = info.Platform,
            FileBytes = info.FileBytes,
            DecodedBytes = info.DecodedBytes,
            UnityVersion = info.BuildUnityVersion.Length > 0 ? info.BuildUnityVersion : info.UnityVersion,
            SavedAt = DateTimeOffset.UtcNow,
            Source = info.Path,
            Note = world is null
                ? "VRChat did not answer for this world, so the file is named from its id."
                : string.Empty
        };
    }
}

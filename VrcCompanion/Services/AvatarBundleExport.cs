using System;
using System.IO;

namespace VrcCompanion.Services;

/// <summary>Which of the two export folders a bundle is saved in.</summary>
public enum AvatarBundleTarget
{
    Favorites,
    AvatarSearch
}

/// <summary>
/// Saves one avatar's bundle straight from its card, without making a backup entry.
/// Favourites and search results each get their own folder ("Favorites Bundle" and
/// "Avatar Search Bundle") and the readable name the upload backup already uses -
/// "Neko (PC) - Author.vrca" - so the files can be found and restored without the app.
/// </summary>
public static class AvatarBundleExport
{
    public const string FavoritesFolderName = "Favorites Bundle";
    public const string SearchFolderName = "Avatar Search Bundle";

    public static string FolderFor(AvatarBundleTarget target)
        => UserDataPaths.Combine(target == AvatarBundleTarget.Favorites
            ? FavoritesFolderName
            : SearchFolderName);

    /// <summary>The folder's own name, for the status line.</summary>
    public static string TargetName(AvatarBundleTarget target)
        => target == AvatarBundleTarget.Favorites ? FavoritesFolderName : SearchFolderName;

    /// <summary>
    /// Makes both folders up front, so they are where the reader expects them even before the
    /// first card is saved.
    /// </summary>
    public static void EnsureFolders()
    {
        foreach (var target in new[] { AvatarBundleTarget.Favorites, AvatarBundleTarget.AvatarSearch })
        {
            try
            {
                Directory.CreateDirectory(FolderFor(target));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A folder that cannot be made now is reported when a bundle is saved.
            }
        }
    }

    /// <summary>
    /// The file one bundle is saved in. A file already made from this avatar is reused (and
    /// overwritten on a second save); a same-named file made from a different avatar keeps its
    /// own copy, so one click never replaces another avatar's bundle.
    /// </summary>
    public static string PathFor(
        AvatarBundleTarget target,
        string avatarId,
        string avatarName,
        string authorName,
        string platform)
    {
        var folder = FolderFor(target);
        var stem = AvatarBackupService.FileNamePart(avatarName);
        if (stem.Length == 0)
        {
            stem = AvatarBackupService.FileNamePart(avatarId);
        }

        var label = VrcFileUpload.PlatformLabel(platform);
        var author = AvatarBackupService.FileNamePart(authorName);
        var baseName = author.Length == 0
            ? $"{stem} ({label})"
            : $"{stem} ({label}) - {author}";

        var candidate = Path.Combine(folder, baseName + ".vrca");
        if (!File.Exists(candidate) || BelongsTo(candidate, avatarId))
        {
            return candidate;
        }

        var suffix = AvatarBackupService.FileNamePart(ShortId(avatarId));
        return Path.Combine(folder, $"{baseName} - {suffix}.vrca");
    }

    /// <summary>
    /// The other platform's file beside a saved bundle, if there is one. Saving an avatar's
    /// bundles writes "Name (PC) - Author.vrca" and "Name (Quest) - Author.vrca" side by side,
    /// so choosing one of them can send both as one avatar without hunting for the other.
    /// </summary>
    public static string? CompanionBundlePath(string? bundlePath)
    {
        if (string.IsNullOrWhiteSpace(bundlePath))
        {
            return null;
        }

        var folder = Path.GetDirectoryName(bundlePath);
        var name = Path.GetFileName(bundlePath);
        if (string.IsNullOrEmpty(folder) || name.Length == 0)
        {
            return null;
        }

        var alternate = Swap(name, "(PC)", "(Quest)") ?? Swap(name, "(Quest)", "(PC)");
        if (alternate is null)
        {
            return null;
        }

        var path = Path.Combine(folder, alternate);
        return File.Exists(path) &&
               !string.Equals(path, bundlePath, StringComparison.OrdinalIgnoreCase)
            ? path
            : null;
    }

    private static string? Swap(string name, string from, string to)
    {
        var index = name.IndexOf(from, StringComparison.OrdinalIgnoreCase);
        return index < 0
            ? null
            : name[..index] + to + name[(index + from.Length)..];
    }

    private static string ShortId(string avatarId)
        => avatarId.Length > 8 ? avatarId[^8..] : avatarId;

    /// <summary>
    /// Whether a file already on disk is this avatar's own bundle. A saved bundle carries the
    /// avatar id it was built for, so two avatars that share a name stay apart.
    /// </summary>
    private static bool BelongsTo(string path, string avatarId)
    {
        try
        {
            var found = AvatarBundlePatcher.ReadAvatarId(path);
            return !string.IsNullOrWhiteSpace(found) &&
                   string.Equals(found, avatarId, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

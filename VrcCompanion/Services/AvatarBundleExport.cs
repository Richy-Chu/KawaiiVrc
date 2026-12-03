using System;
using System.IO;

namespace VrcCompanion.Services;

/// <summary>Which of the two pages a bundle is saved from.</summary>
public enum AvatarBundleTarget
{
    Favorites,
    AvatarSearch
}

/// <summary>
/// Saves one avatar's bundle straight from its card, without making a backup entry.
///
/// Both pages save into the same place, the way the backup names its files:
/// "uploaded avatar\vrca\&lt;account&gt;\Neko (PC) - Author.vrca", with the record beside it in
/// "uploaded avatar\json\&lt;account&gt;\Neko (PC) - Author.json". The account is the one signed in,
/// so a second account on this PC keeps its own copies.
/// </summary>
public static class AvatarBundleExport
{
    public static string FolderFor(AvatarBundleTarget target, string? accountName = null)
        => UploadedAvatarStore.BundleFolder(accountName);

    /// <summary>The folder's own name, for the status line.</summary>
    public static string TargetName(AvatarBundleTarget target)
        => Path.Combine(UploadedAvatarStore.RootFolderName, UploadedAvatarStore.BundleFolderName);

    /// <summary>
    /// Makes the folders up front, so they are where the reader expects them even before the
    /// first card is saved.
    /// </summary>
    public static void EnsureFolders(string? accountName = null)
        => UploadedAvatarStore.EnsureFolders(accountName);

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
        string platform,
        string? accountName = null)
    {
        var folder = FolderFor(target, accountName);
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

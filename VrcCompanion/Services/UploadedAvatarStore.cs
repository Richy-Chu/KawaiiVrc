using System;
using System.IO;
using System.Text.Json;
using VrcCompanion.Models;

namespace VrcCompanion.Services;

/// <summary>
/// Where this app keeps what it saved out of VRChat: an uploaded avatar's bundle and its
/// record, side by side under
/// <c>%LOCALAPPDATA%\VrcCompanion\uploaded avatar\</c>.
///
/// The bundle goes in <c>vrca\&lt;account&gt;\Neko (PC) - Author.vrca</c> and its record in
/// <c>json\&lt;account&gt;\Neko (PC) - Author.json</c>, so a second account on this PC keeps its
/// own copies instead of sharing one folder with the first. The cache view's own folders are
/// separate and unchanged.
/// </summary>
public static class UploadedAvatarStore
{
    public const string RootFolderName = "uploaded avatar";
    public const string BundleFolderName = "vrca";
    public const string RecordFolderName = "json";

    private static readonly JsonSerializerOptions RecordOptions = new() { WriteIndented = true };

    public static string Root => UserDataPaths.Combine(RootFolderName);

    /// <summary>The folder one account's saved bundles go in, named after the account.</summary>
    public static string BundleFolder(string? accountName)
        => Path.Combine(Root, BundleFolderName, AccountFolder(accountName));

    /// <summary>The folder one account's saved records go in, the same name.</summary>
    public static string RecordFolder(string? accountName)
        => Path.Combine(Root, RecordFolderName, AccountFolder(accountName));

    /// <summary>The account's own folder name; a name that cannot be a file reads as "account".</summary>
    public static string AccountFolder(string? accountName)
    {
        var name = AvatarBackupService.FileNamePart(accountName);
        return name.Length == 0 ? "account" : name;
    }

    /// <summary>The bundle folder as the status line names it: "uploaded avatar\vrca\<account>".</summary>
    public static string FolderText(string? accountName)
        => Path.Combine(RootFolderName, BundleFolderName, AccountFolder(accountName));

    /// <summary>Makes an account's two folders, so they are there before the first save.</summary>
    public static void EnsureFolders(string? accountName)
    {
        foreach (var folder in new[] { BundleFolder(accountName), RecordFolder(accountName) })
        {
            try
            {
                Directory.CreateDirectory(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A folder that cannot be made now is reported when a bundle is saved.
            }
        }
    }

    /// <summary>The record beside a saved bundle: the same name, in the json folder.</summary>
    public static string RecordPathFor(string bundlePath)
    {
        var name = Path.GetFileNameWithoutExtension(bundlePath);
        var account = Path.GetFileName(Path.GetDirectoryName(bundlePath) ?? string.Empty);
        return Path.Combine(RecordFolder(account), name + ".json");
    }

    /// <summary>
    /// Writes the record beside a saved bundle, indented so it reads cleanly: the same fields the
    /// cache view's own record holds, so a reader can find what a file is without the app.
    /// </summary>
    public static void WriteRecord(string bundlePath, Avatar avatar, string platform)
    {
        try
        {
            var path = RecordPathFor(bundlePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var record = new
            {
                id = avatar.Id,
                kind = "avatar",
                name = avatar.DisplayName,
                authorName = avatar.AuthorName,
                releaseStatus = avatar.ReleaseStatus,
                platform = VrcFileUpload.PlatformLabel(platform),
                file = Path.GetFileName(bundlePath)
            };
            File.WriteAllText(path, JsonSerializer.Serialize(record, RecordOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A record that cannot be written is not a failed save: the bundle is what matters.
        }
    }
}

using VrcCompanion.Models;
using VrcCompanion.Services;

namespace VrcCompanion.ViewModels;

/// <summary>
/// One build the scan refused, shown on the page so the cache's contents can be read without
/// any of it landing in the folder: the picture VRChat has, the name, the build and the size.
/// There is no file behind this row, by design.
/// </summary>
public sealed class CacheSkippedItem
{
    public CacheSkippedItem(CacheSkippedBuild build)
    {
        Build = build;
    }

    public CacheSkippedBuild Build { get; }

    public string Title => string.IsNullOrWhiteSpace(Build.Name) ? Build.Id : Build.Name;

    public string AuthorText => string.IsNullOrWhiteSpace(Build.AuthorName)
        ? "Author not reported"
        : $"by {Build.AuthorName}";

    public string PlatformText => string.IsNullOrWhiteSpace(Build.Platform)
        ? "build not stated"
        : Build.Platform;

    public string SizeText => Build.FileBytes <= 0
        ? "size not read"
        : $"{Build.FileBytes / (1024d * 1024d):N1} MB";

    public string ImageUrl => ImageUrlHelper.ToThumbnailUrl(Build.ImageUrl, 256) ?? string.Empty;

    public bool HasPicture => !string.IsNullOrWhiteSpace(ImageUrl);

    public string Initial
    {
        get
        {
            var name = Title;
            return name.Length == 0 ? "?" : name[..1].ToUpperInvariant();
        }
    }

    /// <summary>
    /// Why this row has no file, in a line short enough to fit the card: a stand-in, not the
    /// avatar's own upload. The long explanation is the strip's header, not each card.
    /// </summary>
    public string NoteText => Build.Kind == "world"
        ? "Skipped - a stand-in of this world, not its upload."
        : "Skipped - a stand-in, not the avatar's bundle.";
}

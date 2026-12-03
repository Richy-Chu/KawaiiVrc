using System;
using System.IO;
using System.Text.Json;
using VrcCompanion.Models;
using VrcCompanion.Services;

namespace VrcCompanion.ViewModels;

/// <summary>
/// One card in the cache viewer: the picture VRChat has for the avatar or world, the record as
/// the .json file holds it, and the button that takes the reader to the bundle itself.
/// </summary>
public sealed class CacheViewItem
{
    private static readonly JsonSerializerOptions PreviewOptions = new() { WriteIndented = true };

    public CacheViewItem(CacheViewEntry entry)
    {
        Entry = entry;
        // The record already holds the name the file was written under: reading the page must
        // not decode a bundle (resolving the name again reads every exported file).
        FilePath = CacheViewStore.PathOf(entry);
        JsonPath = CacheViewStore.JsonPathFor(entry);
    }

    public CacheViewEntry Entry { get; }

    public string Id => Entry.Id;

    public string FilePath { get; }

    public string JsonPath { get; }

    public bool FileExists => File.Exists(FilePath);

    public string Title => string.IsNullOrWhiteSpace(Entry.Name) ? Entry.Id : Entry.Name;

    public string AuthorText => string.IsNullOrWhiteSpace(Entry.AuthorName)
        ? "Author not reported"
        : $"by {Entry.AuthorName}";

    public string IdText => Entry.Id;

    /// <summary>Every card is an uploadable bundle: an impostor is listed, never copied.</summary>
    public string KindText => Entry.IsWorld ? "World" : "Avatar";

    public string PlatformText => string.IsNullOrWhiteSpace(Entry.Platform)
        ? "build not stated"
        : Entry.Platform;

    public string SizeText => Entry.FileBytes <= 0
        ? "size not read"
        : $"{Entry.FileBytes / (1024d * 1024d):N1} MB file";

    public string DataText => Entry.DecodedBytes <= 0
        ? string.Empty
        : $"{Entry.DecodedBytes / (1024d * 1024d):N1} MB of data";

    public string FileText => Entry.FileName;

    /// <summary>The button the reader came for: it opens Explorer on this bundle's file.</summary>
    public string OpenLabel => Entry.IsWorld ? "Take me to the .vrcw" : "Take me to the .vrca";

    /// <summary>The picture at a card's size, from the URL the record itself carries.</summary>
    public string ImageUrl => ImageUrlHelper.ToThumbnailUrl(Entry.ImageUrl, 512) ?? string.Empty;

    public bool HasPicture => !string.IsNullOrWhiteSpace(ImageUrl);

    public string Initial
    {
        get
        {
            var name = Title;
            return name.Length == 0 ? "?" : name[..1].ToUpperInvariant();
        }
    }

    public string NoteText => Entry.Note;

    public bool HasNote => !string.IsNullOrWhiteSpace(Entry.Note);

    /// <summary>Tells a reader looking at the card whether the file is still on disk.</summary>
    public string MissingText => FileExists ? string.Empty : "The file is gone from the cache view folder.";

    public bool IsMissing => !FileExists;

    public string SourceText => string.IsNullOrWhiteSpace(Entry.Source)
        ? string.Empty
        : $"Cached at {Entry.Source}";

    /// <summary>
    /// The record as the .json holds it, shown on the card the way the cache viewer's own
    /// screens show it: the id, the name, the author, the release status and the file.
    /// </summary>
    public string JsonPreview => JsonSerializer.Serialize(
        new
        {
            id = Entry.Id,
            kind = Entry.Kind,
            name = Entry.Name,
            authorName = Entry.AuthorName,
            releaseStatus = Entry.ReleaseStatus,
            platform = Entry.Platform,
            file = Entry.FileName
        },
        PreviewOptions);
}

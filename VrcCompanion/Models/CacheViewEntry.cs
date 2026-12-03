using System;
using System.Text.Json.Serialization;

namespace VrcCompanion.Models;

/// <summary>
/// One file the cache viewer exported from VRChat's bundle cache: the bundle as it was
/// cached, the record VRChat answered for the id its own prefab path names, and where the
/// file was written. Every field is what the .json file in the "json" folder holds, so a
/// restart rebuilds the page from disk instead of scanning the cache again.
/// </summary>
public sealed class CacheViewEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary>"avatar" for a bundle whose prefab is named after an avatar, "world" for a world.</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "avatar";

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("authorId")]
    public string AuthorId { get; set; } = string.Empty;

    [JsonPropertyName("authorName")]
    public string AuthorName { get; set; } = string.Empty;

    [JsonPropertyName("releaseStatus")]
    public string ReleaseStatus { get; set; } = string.Empty;

    [JsonPropertyName("imageUrl")]
    public string ImageUrl { get; set; } = string.Empty;

    /// <summary>The build this bundle is: "PC" or "Quest", read from its own target platform, or empty.</summary>
    [JsonPropertyName("platform")]
    public string Platform { get; set; } = string.Empty;

    /// <summary>The file inside the "vrca" or "vrcw" folder, named the way a restore reads it.</summary>
    [JsonPropertyName("fileName")]
    public string FileName { get; set; } = string.Empty;

    [JsonPropertyName("fileBytes")]
    public long FileBytes { get; set; }

    /// <summary>The bundle's decoded data size, which is what a full avatar looks like.</summary>
    [JsonPropertyName("decodedBytes")]
    public long DecodedBytes { get; set; }

    [JsonPropertyName("unityVersion")]
    public string UnityVersion { get; set; } = string.Empty;

    [JsonPropertyName("savedAt")]
    public DateTimeOffset SavedAt { get; set; }

    /// <summary>The cache file this copy came from, kept so a reader can find the original.</summary>
    [JsonPropertyName("source")]
    public string Source { get; set; } = string.Empty;

    /// <summary>Anything the reader must know about this copy, e.g. that VRChat did not answer for its id.</summary>
    [JsonPropertyName("note")]
    public string Note { get; set; } = string.Empty;

    /// <summary>
    /// True when the bundle is VRChat's impostor build of the avatar rather than the avatar's own
    /// upload. The card says so and the file is not named as a restore-ready build.
    /// </summary>
    [JsonPropertyName("impostor")]
    public bool IsImpostor { get; set; }

    [JsonIgnore]
    public bool IsWorld => string.Equals(Kind, "world", StringComparison.Ordinal);
}

/// <summary>
/// One build the scan refused to copy, kept so the page can show what the cache holds without
/// anything of it landing in the folder. Every field is what "skipped.json" holds.
/// </summary>
public sealed class CacheSkippedBuild
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "avatar";

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("authorName")]
    public string AuthorName { get; set; } = string.Empty;

    [JsonPropertyName("imageUrl")]
    public string ImageUrl { get; set; } = string.Empty;

    /// <summary>"PC" or "Quest", read from the bundle's own target platform.</summary>
    [JsonPropertyName("platform")]
    public string Platform { get; set; } = string.Empty;

    /// <summary>The build the bundle was made with, from its SerializedFile header.</summary>
    [JsonPropertyName("unityVersion")]
    public string UnityVersion { get; set; } = string.Empty;

    [JsonPropertyName("fileBytes")]
    public long FileBytes { get; set; }
}

/// <summary>
/// One cache file whose blocks are GCM ciphertext. Nothing inside it can be read, so this is
/// what the file itself still says: its size, when it was written, and the header fields that
/// are in the clear. It is listed, never copied.
/// </summary>
public sealed class CacheLockedBundle
{
    /// <summary>The cache file, so the page can open Explorer on the thing being described.</summary>
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    /// <summary>The cache's own folder name for it, which is all VRChat names an encrypted file.</summary>
    [JsonPropertyName("folder")]
    public string Folder { get; set; } = string.Empty;

    [JsonPropertyName("fileBytes")]
    public long FileBytes { get; set; }

    /// <summary>When VRChat wrote the file: the moment the client downloaded that avatar or world.</summary>
    [JsonPropertyName("writtenUtc")]
    public DateTimeOffset WrittenUtc { get; set; }

    /// <summary>The header's first string, the player version line ("5.x.x" in VRChat's cache).</summary>
    [JsonPropertyName("unityVersion")]
    public string UnityVersion { get; set; } = string.Empty;

    /// <summary>The header's second string, the build that wrote the archive.</summary>
    [JsonPropertyName("revision")]
    public string Revision { get; set; } = string.Empty;

    /// <summary>The UnityFS container version from the header.</summary>
    [JsonPropertyName("bundleVersion")]
    public int BundleVersion { get; set; }

    /// <summary>The size the header claims for the whole archive.</summary>
    [JsonPropertyName("statedBytes")]
    public long StatedBytes { get; set; }
}

/// <summary>
/// The last scan's skipped list, written beside the exports so opening the cache viewer shows
/// the cache's stand-ins without reading a thousand bundle headers again.
/// </summary>
public sealed class CacheSkippedSnapshot
{
    [JsonPropertyName("scannedAt")]
    public DateTimeOffset ScannedAt { get; set; }

    /// <summary>How many distinct impostor builds the scan saw: the list itself is a window on them.</summary>
    [JsonPropertyName("total")]
    public int Total { get; set; }

    [JsonPropertyName("builds")]
    public List<CacheSkippedBuild> Builds { get; set; } = new();
}

/// <summary>
/// The last scan's encrypted files, kept for the same reason: the page shows them without
/// reading the cache again, and nothing of them is ever written to the export folders.
/// </summary>
public sealed class CacheLockedSnapshot
{
    [JsonPropertyName("scannedAt")]
    public DateTimeOffset ScannedAt { get; set; }

    /// <summary>How many encrypted files the scan saw: the list itself is a window on them.</summary>
    [JsonPropertyName("total")]
    public int Total { get; set; }

    /// <summary>Their combined size, which is most of a cache.</summary>
    [JsonPropertyName("totalBytes")]
    public long TotalBytes { get; set; }

    [JsonPropertyName("builds")]
    public List<CacheLockedBundle> Builds { get; set; } = new();
}

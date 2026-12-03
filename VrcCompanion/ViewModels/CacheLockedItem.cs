using System;
using System.Linq;
using VrcCompanion.Models;

namespace VrcCompanion.ViewModels;

/// <summary>
/// One encrypted file in VRChat's cache: the bundle nobody can open offline, described by what
/// the file itself still says - its size, when VRChat wrote it, and the header lines that are in
/// the clear. It has no picture and no name because the avatar's own data is inside the ciphertext.
/// </summary>
public sealed class CacheLockedItem
{
    public CacheLockedItem(CacheLockedBundle bundle)
    {
        Bundle = bundle;
    }

    public CacheLockedBundle Bundle { get; }

    /// <summary>The cache file, so the page can open Explorer on the thing it describes.</summary>
    public string Path => Bundle.Path;

    public string SizeText => Bundle.FileBytes <= 0
        ? "size not read"
        : $"{Bundle.FileBytes / (1024d * 1024d):N1} MB";

    public string WhenText => Bundle.WrittenUtc == default
        ? "time not read"
        : Bundle.WrittenUtc.ToLocalTime().ToString("d MMM HH:mm");

    /// <summary>The container version the header states, which is all that can be trusted from it.</summary>
    public string KindText => Bundle.BundleVersion <= 0 ? "GCM" : $"GCM v{Bundle.BundleVersion}";

    /// <summary>
    /// The header's two strings: the player version VRChat's client reports, then the build that
    /// wrote the archive. Everything past them is ciphertext.
    /// </summary>
    public string HeaderText
    {
        get
        {
            var parts = new[] { Bundle.UnityVersion, Bundle.Revision }
                .Where(part => !string.IsNullOrWhiteSpace(part));
            var text = string.Join(" / ", parts);
            return text.Length == 0 ? "header says nothing" : text;
        }
    }

    /// <summary>Which of the cache's hashed folders holds it, so a reader can find the file.</summary>
    public string FolderText => string.IsNullOrWhiteSpace(Bundle.Folder)
        ? "folder not named"
        : Bundle.Folder;

    /// <summary>The one thing to say about a file like this, in one line.</summary>
    public string NoteText =>
        "Encrypted: VRChat issues this file's key from its servers, so it cannot be opened here.";
}

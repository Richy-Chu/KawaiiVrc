using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using VrcCompanion.Models;
using VrcCompanion.Services;

namespace VrcCompanion.ViewModels;

/// <summary>
/// The cache viewer: what VRChat's bundle cache holds, copied into this app's own
/// "cache view" folder so it can be looked at and taken to a restore.
///
/// It is a paged grid on purpose: one page is nine cards, Previous and Next move a whole page,
/// and the pager puts the page back at its top so Next never opens half way down.
/// </summary>
public sealed class CacheViewerViewModel : ViewModelBase
{
    public const int PageSize = 9;

    private readonly List<CacheViewItem> _all = new();
    private bool _loaded;
    private bool _isBusy;
    private int _skippedInCache;
    private DateTimeOffset _scannedAt;
    private int _lockedInCache;
    private long _lockedBytes;
    private string _statusText = "Press \u201CScan the cache\u201D to read VRChat's bundle cache.";
    private string _summaryText = "Nothing has been copied out yet.";
    private string _decryptKey = string.Empty;
    private string _decryptStatus = string.Empty;

    public CacheViewerViewModel()
    {
        Page = new PagedList<CacheViewItem>(PageSize);
        ScanCommand = new AsyncRelayCommand(ScanAsync, () => !IsBusy);
        ReloadCommand = new AsyncRelayCommand(() => LoadAsync(force: true), () => !IsBusy);
        OpenFolderCommand = new RelayCommand(OpenFolder);
        OpenFileCommand = new RelayCommand<CacheViewItem>(
            item => Open(item.FilePath),
            item => item is not null && item.FileExists);
        OpenJsonCommand = new RelayCommand<CacheViewItem>(
            item => Open(item.JsonPath),
            item => item is not null && File.Exists(item.JsonPath));
        ShowLockedCommand = new RelayCommand<CacheLockedItem>(
            item => Open(item.Path),
            item => item is not null && File.Exists(item.Path));
        DecryptCommand = new RelayCommand<CacheLockedItem>(
            item => _ = DecryptAsync(item),
            item => item is not null && !IsBusy);
    }

    /// <summary>The rows of the page on screen; the grid binds to this.</summary>
    public PagedList<CacheViewItem> Page { get; }

    /// <summary>
    /// The builds the last scan refused, with their picture, so the cache can be seen without
    /// anything of it being written. A scan fills it; nothing else does, and nothing is stored.
    /// </summary>
    public ObservableCollection<CacheSkippedItem> Skipped { get; } = new();

    public bool HasSkipped => Skipped.Count > 0;

    /// <summary>The encrypted files the last scan saw: listed and counted, never copied.</summary>
    public ObservableCollection<CacheLockedItem> Locked { get; } = new();

    public bool HasLocked => Locked.Count > 0;

    public string LockedHeader => Locked.Count == 0
        ? string.Empty
        : $"Encrypted: {Locked.Count} of {_lockedInCache} file(s), " +
          $"{_lockedBytes / (1024d * 1024d * 1024d):N1} GB of the cache. VRChat's client fetches each " +
          "file's key from its servers. A world id derives its own key. An avatar id works for an " +
          "avatar whose bundle VRChat names to your account - your own uploads - because the app asks " +
          "for that file's key with your own session. Paste one below to open a file, or leave it " +
          "empty and nothing here is touched.";

    /// <summary>How much of the cache this list is a window on, said in one line.</summary>
    public string SkippedHeader => Skipped.Count == 0
        ? string.Empty
        : $"Skipped, not copied: {Skipped.Count} of {_skippedInCache} impostor build(s) in the cache" +
          (_scannedAt == default ? string.Empty : $" (scanned {_scannedAt.ToLocalTime():d MMM HH:mm})") +
          ". These are the stand-ins VRChat draws for distant players, so nothing of theirs was written to the folder.";

    public AsyncRelayCommand ScanCommand { get; }

    public AsyncRelayCommand ReloadCommand { get; }

    public RelayCommand OpenFolderCommand { get; }

    public RelayCommand<CacheViewItem> OpenFileCommand { get; }

    public RelayCommand<CacheViewItem> OpenJsonCommand { get; }

    /// <summary>Opens Explorer on an encrypted cache file, which is all that can be done with one.</summary>
    public RelayCommand<CacheLockedItem> ShowLockedCommand { get; }

    /// <summary>A world id that derives its key, an avatar id whose key VRChat issues, or a key.</summary>
    public string DecryptKey
    {
        get => _decryptKey;
        set => SetProperty(ref _decryptKey, value);
    }

    /// <summary>What the last attempt to open an encrypted file did, said in one line.</summary>
    public string DecryptStatus
    {
        get => _decryptStatus;
        private set => SetProperty(ref _decryptStatus, value);
    }

    /// <summary>Opens one encrypted cache file with <see cref="DecryptKey"/> and writes it out.</summary>
    public RelayCommand<CacheLockedItem> DecryptCommand { get; }

    /// <summary>Reads one avatar's record; set by the shell to the VRChat client.</summary>
    public Func<string, Task<Avatar?>>? AvatarLookup { get; set; }

    /// <summary>Reads one world's record; set by the shell to the VRChat client.</summary>
    public Func<string, Task<VrcWorld?>>? WorldLookup { get; set; }

    /// <summary>
    /// The keys VRChat issues for one avatar's bundles, one per platform; set by the shell to the
    /// VRChat client. An avatar bundle's key is not in the file, so this is the only way to open
    /// one without a key being pasted: the same request the client makes, with the account's own
    /// session. A world never needs it - its id derives its key.
    /// </summary>
    public Func<string, bool, Task<IReadOnlyList<BundleKeyCandidate>>>? BundleKeyLookup { get; set; }

    public string RootPath => CacheViewStore.Root;

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string SummaryText
    {
        get => _summaryText;
        private set => SetProperty(ref _summaryText, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                ScanCommand.RaiseCanExecuteChanged();
                ReloadCommand.RaiseCanExecuteChanged();
                DecryptCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public int Count => _all.Count;

    public bool HasEntries => _all.Count > 0;

    /// <summary>The two reasons the page can be short, said plainly rather than left to a blank grid.</summary>
    public string EncryptionNote =>
        "A scan copies out only the bundles VRChat cached in the clear. A bundle whose blocks carry " +
        "VRChat's GCM flag is opened from its card: paste a world id, which derives its key, the id " +
        "of one of your own avatars, for which this app asks VRChat for the file's key with your own " +
        "session, or the key itself. An impostor build - the stand-in the client draws for distant " +
        "players, not an " +
        "avatar's uploaded bundle - is never copied either: it is counted and skipped, so this folder " +
        "only ever holds bundles that can be uploaded.";

    /// <summary>Reads the exported folder once, the first time the section is shown.</summary>
    public async Task EnsureLoadedAsync()
    {
        if (_loaded || IsBusy)
        {
            return;
        }

        await LoadAsync(force: false).ConfigureAwait(true);
    }

    /// <summary>
    /// Opens one encrypted file with the pasted id or key and writes the bundle into the cache view
    /// folder, named the way a restore reads it, so the file stops being a locked row.
    ///
    /// A world id derives its key here. An avatar id does not: VRChat issues an avatar bundle's key
    /// per file version, so the key is asked of VRChat through the account's session and tried
    /// against the file - the tag is what says which of the avatar's platform builds this file is.
    /// </summary>
    internal async Task DecryptAsync(CacheLockedItem? item)
    {
        if (item is null || IsBusy)
        {
            return;
        }

        var typed = DecryptKey.Trim();
        var keys = new List<byte[]>();
        string? knownId = null;
        var lookUpAvatarKey = false;

        if (typed.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase))
        {
            if (typed.Length < 41)
            {
                DecryptStatus = "That world id is cut short; paste the whole wrld_ id.";
                return;
            }

            knownId = typed[..41];
            keys.Add(CacheBundleDecryptor.WorldKey(knownId));
        }
        else if (typed.StartsWith("avtr_", StringComparison.OrdinalIgnoreCase))
        {
            if (typed.Length < 41)
            {
                DecryptStatus = "That avatar id is cut short; paste the whole avtr_ id.";
                return;
            }

            knownId = typed[..41];
            lookUpAvatarKey = true;
        }
        else if (!CacheBundleDecryptor.TryParseKey(typed, out var typedKey))
        {
            DecryptStatus = "Paste a world id, an avatar id, or the file's key in hex or base64.";
            return;
        }
        else
        {
            keys.Add(typedKey);
        }

        IsBusy = true;
        DecryptStatus = lookUpAvatarKey
            ? "Asking VRChat for this avatar's key\u2026"
            : "Opening the bundle\u2026";
        string? scratch = null;
        try
        {
            CacheViewStore.EnsureFolders();
            scratch = Path.Combine(CacheViewStore.Root, "opened-" + Guid.NewGuid().ToString("N") + ".tmp");

            if (lookUpAvatarKey)
            {
                if (BundleKeyLookup is null)
                {
                    DecryptStatus =
                        "Sign in, then paste the avatar id: VRChat issues this file's key to a signed-in client.";
                    return;
                }

                IReadOnlyList<BundleKeyCandidate> issued;
                try
                {
                    issued = await BundleKeyLookup(knownId!, false).ConfigureAwait(true);
                }
                catch (Exception ex) when (ex is VrcApiException or HttpRequestException or OperationCanceledException)
                {
                    DecryptStatus = $"VRChat could not be asked for that avatar's key: {ex.Message}";
                    return;
                }

                keys.AddRange(issued.Select(candidate => candidate.Key));
                if (keys.Count == 0)
                {
                    DecryptStatus =
                        "VRChat did not issue a key for that avatar's bundles. It only names an avatar's " +
                        "bundle to the account that owns it, so this works for your own uploads whose " +
                        "record carries a bundle URL; the file may also still be awaiting analysis.";
                    return;
                }
            }

            // Opening streams the whole cache file, and reading it back to name it decodes up to its
            // scan limit, so both run on the pool: doing either here freezes the window for the
            // length of a several-hundred-megabyte bundle.
            var problem = "The file could not be opened.";
            var opened = false;
            foreach (var key in keys)
            {
                var attempt = await Task.Run(() =>
                {
                    CacheBundleDecryptor.TryDecryptTo(item.Path, scratch, key, out var message);
                    return message;
                }).ConfigureAwait(true);
                if (string.IsNullOrEmpty(attempt))
                {
                    opened = true;
                    break;
                }

                problem = attempt;
                if (!attempt.Contains("authenticate", StringComparison.OrdinalIgnoreCase))
                {
                    // Not a key problem - the file is not encrypted, or its table cannot be read -
                    // so trying another key would only repeat the same answer.
                    DecryptStatus = attempt;
                    return;
                }
            }

            if (!opened)
            {
                DecryptStatus = keys.Count > 1
                    ? $"{problem} None of the {keys.Count} keys VRChat issued for that avatar opens " +
                      "this file, so it belongs to another avatar."
                    : problem;
                return;
            }

            // The opened bundle goes back through the reader every export uses, so the name, the
            // platform and the id are what the file itself says rather than a guess from the key.
            // A world's bundle is a scene, so it carries no prefab path to read the id from: the
            // id the key was derived from is the id it has. An avatar's bundle names itself.
            var info = await Task.Run(() => AvatarBundleReader.Inspect(scratch)).ConfigureAwait(true);
            var id = info?.AvatarId ?? info?.WorldId ?? knownId;
            if (id is null)
            {
                DecryptStatus = "The bundle opened, but nothing in it names the world it is. Paste its world id.";
                return;
            }

            var kind = info?.IsAvatar == true
                ? "avatar"
                : info?.IsWorld == true
                    ? "world"
                    : id.StartsWith("wrld_", StringComparison.OrdinalIgnoreCase) ? "world" : "avatar";
            var entry = await EntryForAsync(info, id, kind, new FileInfo(scratch).Length).ConfigureAwait(true);
            entry.Source = item.Path;
            entry.FileName = CacheViewStore.FileNameFor(
                entry.Kind, entry.Id, entry.Name, entry.AuthorName, entry.Platform);
            var target = CacheViewStore.FilePathFor(entry);
            File.Move(scratch, target, overwrite: true);
            scratch = null;
            entry.FileName = Path.GetFileName(target);
            CacheViewStore.Save(entry);
            await LoadAsync(force: true).ConfigureAwait(true);
            DecryptStatus = $"Wrote {entry.FileName} into the cache view folder.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or ArgumentException)
        {
            DecryptStatus = $"The bundle could not be written: {ex.Message}";
        }
        finally
        {
            if (scratch is not null && File.Exists(scratch))
            {
                try
                {
                    File.Delete(scratch);
                }
                catch (IOException)
                {
                    // A scratch file left behind is harmless; the next scan does not read it.
                }
            }

            IsBusy = false;
        }
    }

    /// <summary>The record an export would write, from the bundle that was just opened.</summary>
    private async Task<CacheViewEntry> EntryForAsync(
        AvatarBundleInspection? info, string id, string kind, long fileBytes)
    {
        var entry = new CacheViewEntry
        {
            Id = id,
            Kind = kind,
            Platform = info?.Platform ?? string.Empty,
            UnityVersion = info is null
                ? string.Empty
                : info.BuildUnityVersion.Length > 0 ? info.BuildUnityVersion : info.UnityVersion,
            FileBytes = fileBytes,
            DecodedBytes = info?.DecodedBytes ?? 0,
            SavedAt = DateTimeOffset.UtcNow
        };

        try
        {
            if (kind == "avatar" && AvatarLookup is not null)
            {
                var avatar = await AvatarLookup(id).ConfigureAwait(true);
                if (avatar is null)
                {
                    entry.Note = MissingRecordNote(kind);
                }

                entry.Name = avatar?.DisplayName ?? string.Empty;
                entry.AuthorName = avatar?.AuthorName ?? string.Empty;
                entry.ReleaseStatus = avatar?.ReleaseStatus ?? string.Empty;
                // A record carries the full image and its thumbnail; either one is a picture,
                // so an empty full-size URL still shows the avatar.
                entry.ImageUrl = !string.IsNullOrWhiteSpace(avatar?.ImageUrl)
                    ? avatar!.ImageUrl
                    : avatar?.ThumbnailImageUrl ?? string.Empty;
            }
            else if (kind == "world" && WorldLookup is not null)
            {
                var world = await WorldLookup(id).ConfigureAwait(true);
                if (world is null)
                {
                    entry.Note = MissingRecordNote(kind);
                }

                entry.Name = world?.Name ?? string.Empty;
                entry.AuthorName = world?.AuthorName ?? string.Empty;
                entry.ImageUrl = !string.IsNullOrWhiteSpace(world?.ThumbnailImageUrl)
                    ? world!.ThumbnailImageUrl
                    : world?.ImageUrl ?? string.Empty;
            }
        }
        catch (Exception ex) when (ex is VrcApiException or HttpRequestException or OperationCanceledException)
        {
            // A record that cannot be read leaves the file named from its id, and the card says
            // why instead of showing an empty picture and an unreported author.
            entry.Note = ex is VrcApiException { StatusCode: 404 }
                ? MissingRecordNote(kind)
                : $"VRChat could not be asked about this {(kind == "world" ? "world" : "avatar")} just " +
                  "now, so its name and picture were not read. Scan again later to fill them in.";
        }

        return entry;
    }

    /// <summary>
    /// What a card says when its record is gone: the file is still here, and only VRChat's own
    /// record could have named it, so the card explains the blank picture instead of hiding it.
    /// </summary>
    private static string MissingRecordNote(string kind) => kind == "world"
        ? "VRChat no longer has this world's record, so its name and picture could not be read. " +
          "The bundle itself is still here."
        : "VRChat no longer has this avatar's record, so its name and picture could not be read. " +
          "The bundle itself is still here.";

    /// <summary>Reads the cache, copies what it holds out, then shows the folder as it is now.</summary>
    public async Task ScanAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        StatusText = "Reading the cache's bundle headers\u2026";
        try
        {
            var progress = new Progress<string>(text => StatusText = text);
            var result = await CacheViewExporter
                .RunAsync(AvatarLookup, WorldLookup, progress, CancellationToken.None)
                .ConfigureAwait(true);
            await LoadAsync(force: true).ConfigureAwait(true);
            StatusText = result.Message;
        }
        catch (OperationCanceledException)
        {
            StatusText = "The scan was stopped.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            StatusText = $"The cache could not be read: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadAsync(bool force)
    {
        if (_loaded && !force)
        {
            return;
        }

        var entries = await Task.Run(CacheViewStore.Load).ConfigureAwait(true);
        var snapshot = await Task.Run(CacheViewStore.LoadSkipped).ConfigureAwait(true);
        var locked = await Task.Run(CacheViewStore.LoadLocked).ConfigureAwait(true);
        _all.Clear();
        foreach (var entry in entries)
        {
            // A record an older build wrote for an impostor is not shown even before the next
            // scan deletes it: this page only ever lists bundles that can be uploaded.
            if (entry.IsImpostor)
            {
                continue;
            }

            _all.Add(new CacheViewItem(entry));
        }

        // The last scan's list is kept on disk, so this page opens with the cache's stand-ins
        // showing rather than with an empty strip until the next scan.
        Skipped.Clear();
        _skippedInCache = 0;
        _scannedAt = default;
        if (snapshot is not null)
        {
            _skippedInCache = snapshot.Total;
            _scannedAt = snapshot.ScannedAt;
            foreach (var build in snapshot.Builds)
            {
                Skipped.Add(new CacheSkippedItem(build));
            }
        }

        Locked.Clear();
        _lockedInCache = 0;
        _lockedBytes = 0;
        if (locked is not null)
        {
            _lockedInCache = locked.Total;
            _lockedBytes = locked.TotalBytes;
            foreach (var bundle in locked.Builds)
            {
                Locked.Add(new CacheLockedItem(bundle));
            }
        }

        OnPropertyChanged(nameof(HasSkipped));
        OnPropertyChanged(nameof(SkippedHeader));
        OnPropertyChanged(nameof(HasLocked));
        OnPropertyChanged(nameof(LockedHeader));
        Page.SetSource(_all, resetPage: true);
        _loaded = true;
        SummaryText = _all.Count == 0
            ? $"Nothing has been copied out yet. It goes into {CacheViewStore.Root}."
            : $"{_all.Count} bundle(s) in {CacheViewStore.Root}.";
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(HasEntries));
    }

    /// <summary>Hands the rows back when the section is left, and reads them again on return.</summary>
    public void ReleaseData()
    {
        _all.Clear();
        Page.Clear();
        Skipped.Clear();
        Locked.Clear();
        _loaded = false;
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(HasEntries));
        OnPropertyChanged(nameof(HasSkipped));
        OnPropertyChanged(nameof(SkippedHeader));
        OnPropertyChanged(nameof(HasLocked));
        OnPropertyChanged(nameof(LockedHeader));
    }

    private static void OpenFolder()
    {
        CacheViewStore.EnsureFolders();
        LaunchService.OpenDirectory(CacheViewStore.Root);
    }

    private static void Open(string path)
    {
        if (Directory.Exists(path))
        {
            LaunchService.OpenDirectory(path);
            return;
        }

        LaunchService.OpenFolder(path);
    }
}

using System.Collections.ObjectModel;
using System.Windows.Input;

namespace VrcCompanion.ViewModels;

/// <summary>One pinned world, with what is happening in it right now.</summary>
public sealed class PinnedWorldItem : ViewModelBase
{
    public PinnedWorldItem(
        string worldId,
        string name,
        string thumbnailUrl,
        int instanceCount,
        int friendsHere,
        string friendsText,
        string joinLocation,
        bool canJoin)
    {
        WorldId = worldId;
        Name = name;
        ThumbnailUrl = thumbnailUrl;
        InstanceCount = instanceCount;
        FriendsHere = friendsHere;
        FriendsText = friendsText;
        JoinLocation = joinLocation;
        CanJoin = canJoin;
    }

    public string WorldId { get; }

    public string Name { get; }

    public string ThumbnailUrl { get; }

    public int InstanceCount { get; }

    public int FriendsHere { get; }

    public string FriendsText { get; }

    public bool HasFriends => FriendsHere > 0;

    public string JoinLocation { get; }

    public bool CanJoin { get; }

    public string InstanceText => InstanceCount switch
    {
        0 => "No public instance right now",
        1 => "1 public instance",
        _ => $"{InstanceCount} public instances"
    };

    public string Initial
    {
        get
        {
            var text = Name.Trim();
            return text.Length == 0 ? "?" : text[..1].ToUpperInvariant();
        }
    }

    public RelayCommand<PinnedWorldItem>? JoinCommand { get; internal set; }

    public RelayCommand<PinnedWorldItem>? OpenCommand { get; internal set; }

    public RelayCommand<PinnedWorldItem>? UnpinCommand { get; internal set; }
}

/// <summary>
/// The pinned-world rail on the Worlds page. The shell does the reading (and
/// owns the request budget); this only holds the rows and forwards the three
/// actions, so the rail can never start a request of its own.
/// </summary>
public sealed class PinnedWorldsViewModel : ViewModelBase
{
    private bool _isLoading;
    private string _statusText = string.Empty;

    public PinnedWorldsViewModel()
    {
        JoinCommand = new RelayCommand<PinnedWorldItem>(
            item =>
            {
                if (item is not null)
                {
                    JoinRequested?.Invoke(item);
                }
            },
            item => item?.CanJoin == true);

        OpenCommand = new RelayCommand<PinnedWorldItem>(
            item =>
            {
                if (item is not null)
                {
                    OpenRequested?.Invoke(item);
                }
            });

        UnpinCommand = new RelayCommand<PinnedWorldItem>(
            item =>
            {
                if (item is not null)
                {
                    UnpinRequested?.Invoke(item);
                }
            });
    }

    public ObservableCollection<PinnedWorldItem> Worlds { get; } = new();

    public RelayCommand<PinnedWorldItem> JoinCommand { get; }

    public RelayCommand<PinnedWorldItem> OpenCommand { get; }

    public RelayCommand<PinnedWorldItem> UnpinCommand { get; }

    public event Action<PinnedWorldItem>? JoinRequested;

    public event Action<PinnedWorldItem>? OpenRequested;

    public event Action<PinnedWorldItem>? UnpinRequested;

    public bool IsLoading
    {
        get => _isLoading;
        set
        {
            if (SetProperty(ref _isLoading, value))
            {
                OnPropertyChanged(nameof(ShowRail));
                RaiseStatus();
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public bool HasWorlds => Worlds.Count > 0;

    private bool _hasPinned;

    /// <summary>
    /// True while the account has pinned ids, even if reading one just failed. The
    /// rail used to vanish on a failed read, which took away the only Unpin button
    /// for a world the reader had pinned.
    /// </summary>
    public bool HasPinned
    {
        get => _hasPinned;
        set
        {
            if (SetProperty(ref _hasPinned, value))
            {
                OnPropertyChanged(nameof(ShowRail));
            }
        }
    }

    /// <summary>The rail takes no space at all until something is pinned.</summary>
    public bool ShowRail => HasPinned || HasWorlds || IsLoading;

    public void Apply(IReadOnlyList<PinnedWorldItem> items)
    {
        Worlds.Clear();
        foreach (var item in items)
        {
            item.JoinCommand = JoinCommand;
            item.OpenCommand = OpenCommand;
            item.UnpinCommand = UnpinCommand;
            Worlds.Add(item);
        }

        OnPropertyChanged(nameof(HasWorlds));
        OnPropertyChanged(nameof(ShowRail));
        RaiseStatus();
    }

    /// <summary>Empty text while something is pinned but nothing could be read.</summary>
    public string EmptyRailText => HasPinned && !HasWorlds && !IsLoading
        ? "Pinned worlds could not be read right now. Refresh, or unpin below."
        : string.Empty;

    public bool ShowEmptyRail => EmptyRailText.Length > 0;

    private void RaiseStatus()
    {
        OnPropertyChanged(nameof(EmptyRailText));
        OnPropertyChanged(nameof(ShowEmptyRail));
    }

    public void Clear()
    {
        Worlds.Clear();
        OnPropertyChanged(nameof(HasWorlds));
        OnPropertyChanged(nameof(ShowRail));
        RaiseStatus();
    }
}

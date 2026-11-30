using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using VrcCompanion.Models;
using VrcCompanion.Services;

namespace VrcCompanion.ViewModels;

/// <summary>
/// View model for the activity feed / timeline. Friend data comes from the
/// signed-in <see cref="VrcApiClient"/>, so the feed shares the session.
/// </summary>
public sealed class ActivityFeedViewModel : ViewModelBase
{
    private readonly ActivityFeedService _feedService;
    private readonly ActivityStore _store;
    private readonly FriendAvatarStore _friendAvatars;
    private readonly VrcApiClient _api;
    private Task _avatarHydration = Task.CompletedTask;
    private string? _accountId;

    private ObservableCollection<ActivityEntry> _entries = new();
    private List<ActivityEntry> _allEntries = new();
    private IReadOnlyList<VrcUser>? _previousFriends;
    private long? _previousFeedSignature;
    private ActivityType? _selectedFilter;
    private ActivityFilterOption? _selectedFilterOption;
    private string _searchQuery = string.Empty;
    private ActivityEntry? _searchPerson;
    private List<ActivityEntry> _filteredEntries = new();
    private int _pageIndex;
    private string _pageKey = string.Empty;
    private int _pageToken;
    private bool _showOfflineFriends = true;
    private bool _isBusy;
    private bool _hasLoaded;
    private bool _suppressFilterChanged;
    private string? _errorMessage;
    private int _checkedFriendCount;
    private int _avatarRowResolutionsStarted;
    // The cache in VrcApiClient can hide a repeated read, so the test that pins "a settled
    // row is not looked up again" counts resolutions that actually started instead.
    internal int AvatarRowResolutionsStarted
        => System.Threading.Volatile.Read(ref _avatarRowResolutionsStarted);
    private readonly HashSet<string> _profileAvatarLookups = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loggedAvatarLookups = new(StringComparer.Ordinal);
    // One lookup per visible avatar row per session: a refused record must not be asked again
    // on every page publish, and a realtime event publishes often.
    private readonly HashSet<string> _avatarRowLookups = new(StringComparer.Ordinal);
    // Avatar ids whose name the API has already answered for this session, and
    // avatar images the community index already failed to match. Both stop a
    // long timeline from asking the same question on every refresh.
    private readonly Dictionary<string, string?> _resolvedAvatarNames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unresolvedAvatarImages = new(StringComparer.Ordinal);
    // Rows whose avatar this feed cannot identify from what the log saved and what the
    // indexes hold. A refresh re-queues the newest rows, so without this the same ids were
    // read from VRChat and every index again on each pass - which is what buried avtr.icu
    // in 429s. A late creator changes the key, so that row gets its one new attempt.
    private readonly HashSet<string> _settledAvatarRows = new(StringComparer.Ordinal);
    private const int MaxSettledAvatarRows = 4_000;
    private const int MaxAvatarNameLookupsPerPass = 24;
    private const int MaxAvatarPictureLookupsPerPass = 24;
    private const int MaxUnresolvedAvatarImages = 4_000;
    private Dictionary<string, BioBaseline> _bioBaselines = new(StringComparer.Ordinal);
    private VrcUser? _previousSelfUser;

    private readonly List<IRelayCommand> _commands = new();

    private sealed record ProfileAvatarCandidate(
        VrcUser Friend,
        string ImageUrl,
        string FileId,
        string? PreviousFileId);

    /// <summary>
    /// The main view model owns the one full friend-list fetch. The feed asks
    /// for that load instead of fetching the same list itself.
    /// </summary>
    public Func<Task>? RefreshRequested { get; set; }

    /// <summary>Raised after persisted history for an account has been loaded.</summary>
    public event Action<IReadOnlyList<ActivityEntry>>? HistoryLoaded;

    /// <summary>Raised when the user chooses a different activity filter.</summary>
    public event Action<string>? FilterChanged;

    public ActivityFeedViewModel(
        VrcApiClient api,
        ActivityStore? store = null,
        FriendAvatarStore? friendAvatars = null)
    {
        _feedService = new ActivityFeedService();
        _store = store ?? ActivityStore.Shared;
        _friendAvatars = friendAvatars ?? FriendAvatarStore.Shared;
        _api = api;

        Filters = new[]
        {
            new ActivityFilterOption("All", null),
            new ActivityFilterOption("Online", ActivityType.FriendOnline),
            new ActivityFilterOption("Joined world", ActivityType.FriendJoinedWorld),
            new ActivityFilterOption("Offline", ActivityType.FriendOffline),
            new ActivityFilterOption("Bio changed", ActivityType.BioChanged),
            new ActivityFilterOption("Avatar changed", ActivityType.AvatarChanged),
            new ActivityFilterOption("Friended", ActivityType.FriendAdded),
            new ActivityFilterOption("Unfriended", ActivityType.FriendRemoved)
        };
        _selectedFilterOption = Filters[0];

        RefreshCommand = Track(new AsyncRelayCommand(RefreshAsync, () => !IsBusy));
        ClearSearchCommand = Track(new RelayCommand(ClearSearch));
        PreviousPageCommand = Track(new RelayCommand(PreviousPage, () => HasPreviousPage));
        NextPageCommand = Track(new RelayCommand(NextPage, () => HasNextPage));
    }

    private T Track<T>(T command) where T : IRelayCommand
    {
        _commands.Add(command);
        return command;
    }

    private void RaiseCommandStates()
    {
        foreach (var command in _commands)
        {
            command.RaiseCanExecuteChanged();
        }
    }

    public ObservableCollection<ActivityEntry> Entries
    {
        get => _entries;
        set
        {
            if (SetProperty(ref _entries, value))
            {
                OnPropertyChanged(nameof(HasNoEntries));
            }
        }
    }

    public bool HasNoEntries => Entries.Count == 0;

    /// <summary>
    /// The one person a search resolved to, so the search can show who is being
    /// looked at and open their profile even when they have no activity yet.
    /// </summary>
    public ActivityEntry? SearchPerson
    {
        get => _searchPerson;
        private set
        {
            if (SetProperty(ref _searchPerson, value))
            {
                OnPropertyChanged(nameof(HasSearchPerson));
                OnPropertyChanged(nameof(SearchPersonMeta));
            }
        }
    }

    public bool HasSearchPerson => SearchPerson is not null;

    public string SearchPersonMeta => SearchPerson is null
        ? string.Empty
        : string.IsNullOrWhiteSpace(SearchPerson.UserName)
            ? SearchPerson.UserId
            : $"@{SearchPerson.UserName} · {SearchPerson.UserId}";

    public string NoEntriesText => string.IsNullOrWhiteSpace(SearchQuery)
        ? "No activity yet. Friend presence and profile changes will show up here."
        : $"No activity matches “{SearchQuery.Trim()}” yet.";

    /// <summary>Rows per page, so the timeline never becomes one endless scroll.</summary>
    public const int PageSize = 25;

    /// <summary>Bumped on every page change; the view scrolls to the top on it.</summary>
    public int PageToken => _pageToken;

    public int PageCount => _filteredEntries.Count == 0
        ? 0
        : (_filteredEntries.Count + PageSize - 1) / PageSize;

    public int CurrentPage => PageCount == 0 ? 0 : _pageIndex + 1;

    public string PageText => PageCount == 0
        ? string.Empty
        : $"Page {CurrentPage} of {PageCount}";

    public string PageSummaryText
    {
        get
        {
            if (_filteredEntries.Count == 0)
            {
                return string.Empty;
            }

            var first = (_pageIndex * PageSize) + 1;
            var last = Math.Min(first + PageSize - 1, _filteredEntries.Count);
            return $"Showing {first:N0}–{last:N0} of {_filteredEntries.Count:N0}";
        }
    }

    public bool HasPreviousPage => _pageIndex > 0;

    public bool HasNextPage => PageCount > 0 && _pageIndex < PageCount - 1;

    public bool HasPages => PageCount > 1;

    public ActivityType? SelectedFilter
    {
        get => _selectedFilter;
        set
        {
            if (SetProperty(ref _selectedFilter, value))
            {
                SyncSelectedFilterOption();
                ApplyFilterAndSearch();
            }
        }
    }

    public IReadOnlyList<ActivityFilterOption> Filters { get; }

    public ActivityFilterOption? SelectedFilterOption
    {
        get => _selectedFilterOption;
        set
        {
            var option = value ?? Filters[0];
            if (SetProperty(ref _selectedFilterOption, option))
            {
                if (_selectedFilter != option.Type)
                {
                    _selectedFilter = option.Type;
                    OnPropertyChanged(nameof(SelectedFilter));
                }

                ApplyFilterAndSearch();
                if (!_suppressFilterChanged)
                {
                    FilterChanged?.Invoke(option.Type?.ToString() ?? "all");
                }
            }
        }
    }

    public bool ShowOfflineFriends
    {
        get => _showOfflineFriends;
        set
        {
            if (SetProperty(ref _showOfflineFriends, value))
            {
                ApplyFilterAndSearch();
            }
        }
    }

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value))
            {
                ApplyFilterAndSearch();
            }
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    /// <summary>True once the feed has loaded, so navigation does not refetch.</summary>
    public bool HasLoaded
    {
        get => _hasLoaded;
        private set => SetProperty(ref _hasLoaded, value);
    }

    public int CheckedFriendCount
    {
        get => _checkedFriendCount;
        private set
        {
            if (SetProperty(ref _checkedFriendCount, value))
            {
                OnPropertyChanged(nameof(CheckedFriendsText));
            }
        }
    }

    public string CheckedFriendsText => CheckedFriendCount == 0
        ? string.Empty
        : $"Checked {CheckedFriendCount:N0} friends · live VRChat log watched";

    /// <summary>
    /// Points the feed at one account's persisted timeline. Loading is
    /// idempotent, so normal refreshes never reset the current entries.
    /// </summary>
    public void SetAccount(string? accountId)
    {
        if (string.Equals(_accountId, accountId, StringComparison.Ordinal))
        {
            return;
        }

        _accountId = string.IsNullOrWhiteSpace(accountId) ? null : accountId;
        if (_accountId is not null)
        {
            // Rows saved before avatars carried a confirmation flag may be old name-search
            // guesses. Say how many there are; they stay on the profile, but a name alone
            // never names a switch any more.
            var (confirmed, unconfirmed) = _friendAvatars.CountByConfirmation(_accountId);
            AvatarPictureDiagnostics.Record(
                "history-load",
                _accountId,
                null,
                null,
                null,
                $"{confirmed} confirmed avatar row(s), {unconfirmed} row(s) from before rows were confirmed");
        }

        CheckedFriendCount = 0;
        _profileAvatarLookups.Clear();
        _loggedAvatarLookups.Clear();
        _avatarRowLookups.Clear();
        _resolvedAvatarNames.Clear();
        _unresolvedAvatarImages.Clear();
        _settledAvatarRows.Clear();
        _previousFriends = null;
        _previousSelfUser = null;
        _bioBaselines = _accountId is null
            ? new Dictionary<string, BioBaseline>(StringComparer.Ordinal)
            : new Dictionary<string, BioBaseline>(
                _store.LoadBioBaselines(_accountId),
                StringComparer.Ordinal);
        _allEntries = _accountId is null
            ? new List<ActivityEntry>()
            : _store.Load(_accountId).ToList();
        if (ForgetUnconfirmedRowPictures(_allEntries))
        {
            SaveHistory();
        }

        MarkSelfEntries(_allEntries);
        ApplyFilterAndSearch();
        HasLoaded = _allEntries.Count > 0;
        ErrorMessage = null;
        HistoryLoaded?.Invoke(_allEntries);
        if (_allEntries.Count > 0)
        {
            QueueAvatarHydration();
        }
    }

    /// <summary>
    /// The picture a 1.0.167-1.0.168 row took from a friend record that never named the avatar
    /// the log wrote. Right after a switch that record still describes the avatar the player
    /// wore before it, so the row drew the previous avatar. Those rows are only read here: the
    /// picture is dropped and the row's kept id is read again, where the avatar's own record
    /// (and its name) either confirms a picture or refuses one.
    /// </summary>
    internal const string UnnamedRecordSource =
        "The player's current VRChat record (VRChat did not report this avatar's name)";

    /// <summary>
    /// Drops pictures on loaded switch rows that no record ever confirmed. Every picture this
    /// version takes records its source, so a saved switch picture with no source was written
    /// by a build that could copy it off a friend record still describing the previous avatar.
    /// The id is kept: it is what opens the avatar, and it is read again by the hydration pass.
    /// Returns true when something changed, so the cleaned history is saved.
    /// </summary>
    private static bool ForgetUnconfirmedRowPictures(IEnumerable<ActivityEntry> entries)
    {
        var changed = false;
        foreach (var entry in entries)
        {
            if (entry.Type != ActivityType.AvatarChanged ||
                string.IsNullOrWhiteSpace(entry.AvatarUrl))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(entry.AvatarPictureSource) &&
                !string.Equals(entry.AvatarPictureSource, UnnamedRecordSource, StringComparison.Ordinal))
            {
                continue;
            }

            entry.AvatarUrl = string.Empty;
            entry.AvatarPictureSource = string.Empty;
            changed = true;
        }

        return changed;
    }

    /// <summary>Clears the feed so a different account builds its own.</summary>
    public void Reset()
    {
        _accountId = null;
        CheckedFriendCount = 0;
        _profileAvatarLookups.Clear();
        _loggedAvatarLookups.Clear();
        _avatarRowLookups.Clear();
        _resolvedAvatarNames.Clear();
        _unresolvedAvatarImages.Clear();
        _settledAvatarRows.Clear();
        _bioBaselines = new Dictionary<string, BioBaseline>(StringComparer.Ordinal);
        _allEntries = new List<ActivityEntry>();
        _previousFriends = null;
        _previousSelfUser = null;
        _searchQuery = string.Empty;
        OnPropertyChanged(nameof(SearchQuery));
        _suppressFilterChanged = true;
        try
        {
            SelectedFilter = null;
            SelectedFilterOption = Filters[0];
        }
        finally
        {
            _suppressFilterChanged = false;
        }
        ShowOfflineFriends = true;
        _filteredEntries = new List<ActivityEntry>();
        _pageIndex = 0;
        _pageKey = string.Empty;
        Entries = new ObservableCollection<ActivityEntry>();
        SearchPerson = null;
        OnPropertyChanged(nameof(PageCount));
        OnPropertyChanged(nameof(CurrentPage));
        OnPropertyChanged(nameof(PageText));
        OnPropertyChanged(nameof(PageSummaryText));
        OnPropertyChanged(nameof(HasPreviousPage));
        OnPropertyChanged(nameof(HasNextPage));
        OnPropertyChanged(nameof(HasPages));
        PreviousPageCommand.RaiseCanExecuteChanged();
        NextPageCommand.RaiseCanExecuteChanged();
        HasLoaded = false;
        ErrorMessage = null;
    }

    public ICommand RefreshCommand { get; }
    public ICommand ClearSearchCommand { get; }
    public RelayCommand PreviousPageCommand { get; }
    public RelayCommand NextPageCommand { get; }

    public async Task LoadAsync()
    {
        if (IsBusy || RefreshRequested is null)
        {
            return;
        }

        IsBusy = true;
        ErrorMessage = null;

        try
        {
            await RefreshRequested();
        }
        catch (VrcApiException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (HttpRequestException)
        {
            ErrorMessage = "Could not reach VRChat. Check your internet connection.";
        }
        catch (TaskCanceledException)
        {
            ErrorMessage = "The activity request timed out. Try again.";
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            ErrorMessage = "Could not load activity.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private Task RefreshAsync() => LoadAsync();

    /// <summary>
    /// Rebuilds the feed from a complete friend list already fetched by the
    /// main view model, so the two views share one snapshot instead of
    /// fetching and diffing the list independently.
    /// </summary>
    public void ApplyFriends(IReadOnlyList<VrcUser> friends)
    {
        // VRChat's current friend API often keeps currentAvatar unchanged while
        // the profile avatar image changes. Capture those image changes before
        // the snapshot advances, then resolve them the way VRCX does.
        var profileChanges = FindProfileAvatarChanges(friends, _previousFriends);
        var bioEntries = ObserveFriendBios(friends, DateTimeOffset.UtcNow);
        CheckedFriendCount = friends.Count;

        // The MainViewModel hands over the full friend list on every presence
        // refresh, and it usually says exactly what the last one said. Building
        // a feed row per friend for that cost about 1.4 MB a poll on a
        // 2,000-friend account, so an unchanged snapshot only updates the
        // bookkeeping - the same shortcut the online poll already takes.
        var signature = FriendSignature.Compute(friends);
        if (bioEntries.Count == 0 && _previousFeedSignature == signature)
        {
            _previousFriends = friends.ToList();
            QueueProfileAvatarChanges(profileChanges);
            return;
        }

        _previousFeedSignature = signature;
        SetFeed(friends);
        if (bioEntries.Count > 0)
        {
            _allEntries = MergeEntries(_allEntries, bioEntries);
            ApplyFilterAndSearch();
            HasLoaded = true;
            SaveHistory();
        }

        QueueProfileAvatarChanges(profileChanges);
    }

    /// <summary>
    /// Applies a single realtime friend update immediately. The websocket path
    /// previously refreshed only the Friends tab, so an avatar change could sit
    /// unseen until the next periodic list refresh.
    /// </summary>
    public void ApplyFriendUpdate(VrcUser friend, VrcUser? knownPrevious = null)
    {
        if (friend is null || string.IsNullOrWhiteSpace(friend.Id))
        {
            return;
        }

        var current = _previousFriends?.ToList() ?? new List<VrcUser>();
        var index = current.FindIndex(candidate =>
            string.Equals(candidate.Id, friend.Id, StringComparison.Ordinal));
        var previous = knownPrevious ?? (index >= 0 ? current[index] : null);
        var profileChanges = previous is null
            ? new List<ProfileAvatarCandidate>()
            : FindProfileAvatarChanges(new[] { friend }, new[] { previous });
        if (index >= 0)
        {
            current[index] = friend;
        }
        else
        {
            current.Add(friend);
        }

        _previousFriends = current;
        if (previous is not null)
        {
            // A realtime event can change only iconUrl/bannerUrl. That produces
            // no normal feed entry, but it still has to start the profile-file
            // lookup before this method returns.
            QueueProfileAvatarChanges(profileChanges);
        }

        var bioEntry = ObserveBioValueCore(
            friend,
            friend.Bio,
            DateTimeOffset.UtcNow,
            addEntry: true,
            updateCheckedAt: true);
        // The scanner runs every ten seconds and the baseline file holds every
        // friend, so rewriting it on the UI thread froze the window on every
        // tick. One background writer at a time is enough.
        QueueBioBaselineSave();

        // A realtime event for a friend who was missing from the local roster is
        // still the first proof that they are online/friended. Build against an
        // empty previous list so the Online row is not lost.
        var freshEntries = previous is null
            ? _feedService.BuildFeedFromFriends(new[] { friend })
            : _feedService.BuildFeedFromFriends(new[] { friend }, new[] { previous });
        if (bioEntry is not null)
        {
            freshEntries.Add(bioEntry);
        }
        if (freshEntries.Count > 0)
        {
            var knownIds = new HashSet<string>(_allEntries.Select(entry => entry.Id), StringComparer.Ordinal);
            var hasNewEntries = freshEntries.Any(entry => knownIds.Add(entry.Id));
            _allEntries = MergeEntries(_allEntries, freshEntries);
            ApplyFilterAndSearch();
            HasLoaded = true;
            if (hasNewEntries)
            {
                SaveHistory();
            }

            QueueAvatarHydration();
        }
    }

    /// <summary>
    /// Records an avatar switch that VRChat wrote to its local log. This is the
    /// source that still changes for friends in the same instance when the
    /// friend-list endpoint keeps serving their old avatar.
    /// </summary>
    public void ApplyLoggedAvatarChange(VrcUser friend, string avatarName)
        => ApplyLoggedAvatarChange(friend, avatarName, null);

    public void ApplyLoggedAvatarChange(
        VrcUser friend,
        string avatarName,
        string? avatarAuthor,
        string? knownAvatarId = null,
        string? knownImageUrl = null)
    {
        if (friend is null ||
            string.IsNullOrWhiteSpace(friend.Id) ||
            string.IsNullOrWhiteSpace(avatarName))
        {
            return;
        }

        // A timestamp keeps a later switch back to the same avatar as a new
        // event instead of being swallowed by the old row's id.
        var entryId = $"avatar-{friend.Id}-log-{avatarName}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";

        var entry = new ActivityEntry
        {
            Id = entryId,
            Type = ActivityType.AvatarChanged,
            UserId = friend.Id,
            UserName = friend.Username,
            DisplayName = friend.DisplayName,
            Tags = friend.Tags,
            DeveloperType = friend.DeveloperType,
            Location = friend.Location ?? string.Empty,
            Timestamp = DateTimeOffset.UtcNow,
            IsOnline = true,
            IsSelf = IsSelfUser(friend.Id),
            AvatarAuthor = avatarAuthor,
            Details = "changed avatar"
        };
        entry.SetAvatarName(avatarName);

        // VRChat's log does not include the avatar id or picture. Reuse local
        // history first, then resolve the public record by name in the
        // background so the row has a real image and a working View avatar
        // button instead of an empty circle.
        ApplyKnownLoggedAvatar(entry, friend, avatarName, requireNameMatch: entry.IsSelf);

        // A switch this account made arrives with the avatar the account is wearing (the caller
        // read it), and VRChat's log never gives the id. Keep it on the row even when the profile
        // object has not caught up, so View avatar and the row picture work immediately.
        if (!entry.HasAvatar && !string.IsNullOrWhiteSpace(knownAvatarId))
        {
            entry.AvatarId = knownAvatarId;
            entry.AvatarIdIsAuthoritative = true;
        }

        if (!entry.HasAvatarImage && !string.IsNullOrWhiteSpace(knownImageUrl))
        {
            entry.AvatarUrl = ImageUrlHelper.ToThumbnailUrl(knownImageUrl, 256) ?? knownImageUrl;
            entry.AvatarPictureSource = "Your own VRChat avatar record";
        }

        _allEntries = MergeEntries(_allEntries, new[] { entry });
        ApplyFilterAndSearch();
        HasLoaded = true;
        SaveHistory();
        if (!entry.HasAvatar || !entry.HasAvatarImage)
        {
            // ApplyKnownLoggedAvatar may have filled the author from the profile; the
            // lookup needs it, or it searches a bare name a namesake can answer.
            QueueLoggedAvatarLookup(entry, avatarName, entry.AvatarAuthor);
        }
    }

    /// <summary>
    /// Gives a row the creator VRChat printed after the switch was already recorded. The
    /// client writes "Unpacking Avatar (name by author)" when a download finishes, which can
    /// be a minute after "Switching ... to avatar ...", so the row was saved without it and
    /// stayed a name-only row: no picture, and a card that cannot identify the avatar. This is
    /// the creator that arrived late, and it starts the same lookup an on-time one would.
    /// </summary>
    public void ApplyLoggedAvatarAuthor(string userId, string avatarName, string avatarAuthor)
    {
        if (_accountId is null ||
            string.IsNullOrWhiteSpace(userId) ||
            string.IsNullOrWhiteSpace(avatarName) ||
            string.IsNullOrWhiteSpace(avatarAuthor))
        {
            return;
        }

        // The newest row still missing its creator is the one this switch wrote.
        var entry = _allEntries
            .Where(candidate => candidate.IsAvatarChange &&
                                string.Equals(candidate.UserId, userId, StringComparison.Ordinal) &&
                                string.Equals(
                                    candidate.EffectiveAvatarName,
                                    avatarName,
                                    StringComparison.OrdinalIgnoreCase) &&
                                string.IsNullOrWhiteSpace(candidate.AvatarAuthor))
            .OrderByDescending(candidate => candidate.Timestamp)
            .FirstOrDefault();
        if (entry is null)
        {
            return;
        }

        entry.AvatarAuthor = avatarAuthor;
        SaveHistory();
        // The authorless attempt could not search a bare name, so this row has not asked yet.
        _loggedAvatarLookups.Remove(entry.Id);
        QueueLoggedAvatarLookup(entry, avatarName, avatarAuthor);
    }

    /// <summary>
    /// Applies a self switch read from VRChat's log and advances the self
    /// baseline, so a later /auth/user refresh for the same switch cannot add a
    /// second avatar row.
    /// </summary>
    public void ApplySelfLoggedAvatarChange(
        VrcUser self,
        string avatarName,
        string? avatarId,
        string? imageUrl,
        string? avatarAuthor)
    {
        ApplyLoggedAvatarChange(self, avatarName, avatarAuthor, avatarId, imageUrl);
        if (_previousSelfUser is null ||
            !string.Equals(_previousSelfUser.Id, self.Id, StringComparison.Ordinal))
        {
            return;
        }

        _previousSelfUser.CurrentAvatarName = avatarName;
        _previousSelfUser.CurrentAvatar = avatarId ?? string.Empty;
        _previousSelfUser.CurrentAvatarThumbnailImageUrl = imageUrl ?? string.Empty;
        _previousSelfUser.CurrentAvatarImageUrl = imageUrl ?? string.Empty;
        _previousSelfUser.Location = self.Location;
    }

    private void ApplyKnownLoggedAvatar(
        ActivityEntry entry,
        VrcUser friend,
        string avatarName,
        bool requireNameMatch = false)
    {
        // The friend's own record is the authority on the avatar they wear, and its id
        // opens that exact record. A name search can hand back a different avatar that
        // shares the name, so it is not asked when the profile carries the record.
        // VRChat often omits the avatar name from a user payload, so an unnamed profile
        // avatar still counts; a profile that names a different avatar is about another
        // switch, and the search below stays the fallback for it.
        var ownAvatarUrl = ImageUrlHelper.PickAvatarThumbnailUrl(
            null,
            null,
            friend.CurrentAvatarThumbnailImageUrl,
            friend.CurrentAvatarImageUrl,
            256);
        // VRChat's record and its log can spell one name with different punctuation or width
        // ("!~Cassidy~!" / "ǃ~Cassidy~ǃ"). Only those differences are ignored: a different
        // letter or digit is a different avatar ("Summer V1" is not "Summer V2").
        var nameMatches = ImageUrlHelper.SameAvatarName(
            avatarName,
            friend.CurrentAvatarName);
        var nameUnknown = string.IsNullOrWhiteSpace(friend.CurrentAvatarName);
        // A row that already draws a picture is not overwritten by a different one. When the
        // profile omits the avatar's name, its current avatar may be a later switch, and the
        // picture on screen is the one this row is about.
        // The payload's avatar is this row's avatar only when it names the one the log wrote.
        // VRChat's friend payload almost never carries that name, and right after a switch it
        // still describes the avatar the player wore before it - so its picture is exactly the
        // borrowed one. The id is kept: reading it answers with the avatar's own record and
        // name, which is what confirms a picture, and a private avatar stays private.
        // A row about this account must not adopt the account's previous avatar just because
        // the payload omits its name: right after a switch that payload is the avatar worn
        // before it, and the self row is exactly the one that would then draw it.
        var pictureConflicts = ImageUrlHelper.PicturesDiffer(entry.AvatarUrl, ownAvatarUrl);
        if (!pictureConflicts &&
            !string.IsNullOrWhiteSpace(friend.CurrentAvatar) &&
            (nameMatches || (nameUnknown && !requireNameMatch)))
        {
            entry.AvatarId = friend.CurrentAvatar;
            // The friend's own record gave this id, so it identifies the avatar even when
            // VRChat omitted its picture: the id lookup supplies that picture, and a refused
            // record is private rather than a reason to search the name.
            entry.AvatarIdIsAuthoritative = true;
            // This id is the avatar VRChat's own user record says they wear right now, the
            // only one that may be reported as private when VRChat refuses the record.
            entry.AvatarIdIsCurrentAvatar = true;
            if (nameMatches)
            {
                entry.AvatarUrl = ownAvatarUrl ?? string.Empty;
                entry.AvatarPictureSource = string.IsNullOrWhiteSpace(entry.AvatarUrl)
                    ? string.Empty
                    : "The player's own VRChat record - this avatar's name";
            }

            AvatarPictureDiagnostics.Record(
                "person-record",
                friend.Id,
                avatarName,
                entry.AvatarAuthor,
                nameMatches ? entry.AvatarUrl : null,
                nameMatches
                    ? "the friend's own current record names this avatar"
                    : "the record did not name this avatar: id kept, picture not taken");
            if (string.IsNullOrWhiteSpace(entry.AvatarAuthor) &&
                !string.IsNullOrWhiteSpace(friend.CurrentAvatarAuthorName))
            {
                // The log only prints an author when it unpacked the avatar this
                // session; the profile knows it, and a name-plus-author lookup can
                // open the right record where a bare name cannot.
                entry.AvatarAuthor = friend.CurrentAvatarAuthorName;
            }

            if (!string.IsNullOrWhiteSpace(friend.CurrentAvatarName))
            {
                entry.SetAvatarName(friend.CurrentAvatarName);
            }

            if (nameMatches)
            {
                return;
            }

            // An unnamed record still leaves the row without a picture. This player's own
            // history may know an avatar by this name, which is a picture this row can claim;
            // the id stays the record's.
        }

        if (_accountId is null)
        {
            return;
        }

        var known = _friendAvatars
            .Load(_accountId, friend.Id)
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate.AvatarId))
            .OrderByDescending(candidate => candidate.IsCurrent)
            .ThenByDescending(candidate => candidate.LastSeen)
            .FirstOrDefault(candidate =>
                string.Equals(candidate.Name, avatarName, StringComparison.OrdinalIgnoreCase));
        if (known is null)
        {
            return;
        }

        // The log named no id, so the only claim here is this player's own history entry
        // under that name. Rows stored by the old name search look the same as real
        // history, so an unconfirmed row is never allowed to name a switch: it would be
        // exactly the same-named stranger's avatar that poisoned this history in the first
        // place. The row keeps whatever its own record gave and stays openable by picture.
        if (!known.IsConfirmed)
        {
            AvatarPictureDiagnostics.Record(
                "history",
                friend.Id,
                avatarName,
                entry.AvatarAuthor,
                known.ThumbnailUrl,
                "unconfirmed history row: a name alone cannot identify an avatar");
            return;
        }

        if (!ImageUrlHelper.AuthorFits(known.AuthorName, entry.AvatarAuthor))
        {
            AvatarPictureDiagnostics.Record(
                "history",
                friend.Id,
                avatarName,
                entry.AvatarAuthor,
                known.ThumbnailUrl,
                "history row by another creator");
            return;
        }

        if (!entry.HasAvatar)
        {
            entry.AvatarId = known.AvatarId;
            // This is an avatar this player was actually seen wearing under this name, so its
            // id identifies the switch even though VRChat's log carries no id.
            entry.AvatarIdIsAuthoritative = true;
        }

        entry.AvatarUrl = !string.IsNullOrWhiteSpace(known.ThumbnailUrl)
            ? known.ThumbnailUrl
            : known.ImageUrl;
        entry.AvatarPictureSource = "Saved avatar history - the same name and creator";
        AvatarPictureDiagnostics.Record(
            "history",
            friend.Id,
            avatarName,
            entry.AvatarAuthor,
            entry.AvatarUrl,
            "confirmed history row under the name the log wrote");
    }

    /// <summary>
    /// Gives the signed-in account's newest log-only switch the avatar the account endpoint
    /// reported. VRChat's log knows the name; only the account record knows the id and the
    /// picture, and a public search by name can find a different avatar that shares it.
    /// </summary>
    private bool StampSelfSwitchAvatar(VrcUser self)
    {
        var avatarName = self.CurrentAvatarName;
        if (string.IsNullOrWhiteSpace(self.Id) ||
            string.IsNullOrWhiteSpace(self.CurrentAvatar) ||
            string.IsNullOrWhiteSpace(avatarName))
        {
            return false;
        }

        var since = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(2);
        // VRChat's log and the account record can spell the same own upload differently
        // ("pixal-ft_uwu" / "pixel-ft_uwu"), so an exact comparison would leave the log row
        // without the id the record just supplied. This is the account's own row, so a near
        // name is the same switch.
        var row = _allEntries
            .Where(entry => entry.Type == ActivityType.AvatarChanged &&
                            !entry.AvatarIdIsAuthoritative &&
                            entry.Timestamp >= since &&
                            string.Equals(entry.UserId, self.Id, StringComparison.Ordinal) &&
                            (string.Equals(
                                 entry.EffectiveAvatarName,
                                 avatarName,
                                 StringComparison.OrdinalIgnoreCase) ||
                             ImageUrlHelper.AvatarNamesLikelyMatch(
                                 entry.EffectiveAvatarName,
                                 avatarName)))
            .OrderByDescending(entry => entry.Timestamp)
            .FirstOrDefault();
        if (row is null)
        {
            return false;
        }

        row.AvatarId = self.CurrentAvatar;
        row.SetAvatarName(avatarName);
        // The account endpoint is the authority on what this account is wearing.
        row.AvatarIdIsAuthoritative = true;
        row.AvatarIdIsCurrentAvatar = true;
        var image = ImageUrlHelper.PickAvatarThumbnailUrl(
            null,
            null,
            self.CurrentAvatarThumbnailImageUrl,
            self.CurrentAvatarImageUrl,
            256);
        if (!string.IsNullOrWhiteSpace(image))
        {
            row.AvatarUrl = image;
            row.AvatarPictureSource = "The account's own VRChat record";
        }

        return true;
    }

    /// <summary>
    /// The picture of the avatar an id names, taken only when that record answers with the
    /// name the row is about. The instance activity box keeps a row's id even when the
    /// player's profile does not name its avatar, and this is what supplies the picture for
    /// it: a record that names another avatar (the one worn before the switch) is refused
    /// instead of drawn. Returns null for a private or unavailable record.
    /// </summary>
    public async Task<string?> ResolveAvatarPictureByIdAsync(string avatarId, string? avatarName)
    {
        if (string.IsNullOrWhiteSpace(avatarId))
        {
            return null;
        }

        try
        {
            var avatar = await _api.GetAvatarAsync(avatarId);
            // A private record that VRChat answers is still this row's avatar, and its
            // picture is what the row should draw. Only a record VRChat will not expose is
            // left without one.
            if (avatar is null || avatar.IsUnavailable)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(avatarName) &&
                !string.IsNullOrWhiteSpace(avatar.Name) &&
                !string.Equals(
                    avatar.Name.Trim(),
                    avatarName.Trim(),
                    StringComparison.OrdinalIgnoreCase))
            {
                AvatarPictureDiagnostics.Record(
                    "instance-row",
                    null,
                    avatarName,
                    null,
                    null,
                    $"the record for this id is another avatar ({avatar.Name}): not drawn");
                return null;
            }

            var image = !string.IsNullOrWhiteSpace(avatar.ThumbnailImageUrl)
                ? avatar.ThumbnailImageUrl
                : avatar.ImageUrl;
            return string.IsNullOrWhiteSpace(image)
                ? null
                : ImageUrlHelper.ToThumbnailUrl(image, 256) ?? image;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"avatar id picture {avatarId}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The picture for an avatar VRChat's log named. The instance activity box uses
    /// this for its avatar rows, so a switch resolves exactly the way this page's own
    /// logged-switch rows resolve it instead of growing a second lookup.
    /// </summary>
    public async Task<string?> ResolveLoggedAvatarImageAsync(string avatarName, string? avatarAuthor)
    {
        if (string.IsNullOrWhiteSpace(avatarName))
        {
            return null;
        }

        // A name is not an identity. With no creator from the log, any cached or found
        // avatar under that name may belong to somebody else entirely - VRChat names are
        // not unique - and adopting its picture is how one player's row ended up drawing
        // a stranger's avatar. The row keeps the picture its own record gave, or none.
        if (string.IsNullOrWhiteSpace(avatarAuthor))
        {
            AvatarPictureDiagnostics.Record(
                "name-picture",
                null,
                avatarName,
                null,
                null,
                "the log named no creator: no search, the row keeps its own picture");
            return null;
        }

        var remembered = AvatarLookupCache.FindByName(avatarName);
        if (remembered is not null && ImageUrlHelper.AuthorFits(remembered.AuthorName, avatarAuthor))
        {
            AvatarPictureDiagnostics.Record(
                "name-picture",
                null,
                avatarName,
                avatarAuthor,
                AvatarImage(remembered),
                "cached record by the same creator");
            return AvatarImage(remembered);
        }

        var match = await FindLoggedAvatarAsync(avatarName, avatarAuthor);
        if (match is null)
        {
            AvatarPictureDiagnostics.Record(
                "name-picture",
                null,
                avatarName,
                avatarAuthor,
                null,
                "no record by that creator");
            return null;
        }

        AvatarPictureDiagnostics.Record(
            "name-picture",
            null,
            avatarName,
            avatarAuthor,
            AvatarImage(match),
            "index record by the creator the log named");
        return AvatarImage(match);
    }

    /// <summary>
    /// Finds the public avatar VRChat's log named. The public index is the source of
    /// truth for a public avatar name: VRChat's marketplace search can return a private
    /// same-name duplicate, which used to make a public avatar look private.
    /// </summary>
    private async Task<Avatar?> FindLoggedAvatarAsync(string avatarName, string? avatarAuthor)
    {
        Avatar? match = null;
        try
        {
            var primary = await _api.SearchAllCommunityAvatarsAsync(
                avatarName,
                limit: 25,
                providerLimit: 25,
                providers: new[] { "avtrDB" });
            match = PickMatchingAvatar(primary, avatarName, avatarAuthor);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"log avatar primary index {avatarName}: {ex.Message}");
        }

        if (match is null)
        {
            try
            {
                var result = await _api.SearchAvatarsAsync(new AvatarFilter
                {
                    SearchTerm = avatarName,
                    PageSize = 50,
                    ReleaseStatus = "all"
                });
                match = PickMatchingAvatar(result.Avatars, avatarName, avatarAuthor);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"log avatar VRChat search {avatarName}: {ex.Message}");
            }
        }

        if (match is null)
        {
            try
            {
                var community = await _api.SearchAllCommunityAvatarsAsync(
                    avatarName,
                    limit: 50,
                    providerLimit: 50);
                match = PickMatchingAvatar(community, avatarName, avatarAuthor);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"log avatar index search {avatarName}: {ex.Message}");
            }
        }

        if (match is null || string.IsNullOrWhiteSpace(match.Id))
        {
            return null;
        }

        AvatarLookupCache.Remember(match);
        return match;
    }

    private static string AvatarImage(Avatar avatar)
    {
        var image = !string.IsNullOrWhiteSpace(avatar.ThumbnailImageUrl)
            ? avatar.ThumbnailImageUrl
            : avatar.ImageUrl;
        return string.IsNullOrWhiteSpace(image)
            ? string.Empty
            : ImageUrlHelper.ToThumbnailUrl(image, 256) ?? image;
    }

    private void QueueLoggedAvatarLookup(
        ActivityEntry entry,
        string avatarName,
        string? avatarAuthor)
    {
        if (_accountId is null ||
            (string.IsNullOrWhiteSpace(avatarName) && !entry.HasAvatar) ||
            IsAvatarRowSettled(entry) ||
            !_loggedAvatarLookups.Add(entry.Id))
        {
            return;
        }

        _ = ResolveLoggedAvatarAsync(entry, avatarName, avatarAuthor);
    }

    private async Task ResolveLoggedAvatarAsync(
        ActivityEntry entry,
        string avatarName,
        string? avatarAuthor)
    {
        var retryable = false;
        System.Threading.Interlocked.Increment(ref _avatarRowResolutionsStarted);
        try
        {
            Avatar? direct = null;
            Avatar? knownPrivate = null;
            if (entry.HasAvatar)
            {
                direct = await _api.GetAvatarAsync(entry.AvatarId);
                if (direct is not null)
                {
                    // A saved id may belong to another avatar that shares the name, so the
                    // author the log named has to agree before the record is accepted. Its
                    // name has to agree too: an id read from a friend record a moment after
                    // the switch can open the avatar they wore before it, and adopting that
                    // record drew the previous avatar's picture on this row and renamed it.
                    var authorFits = AvatarAuthorFits(entry, direct);
                    var nameFits = string.IsNullOrWhiteSpace(direct.Name) ||
                                   string.IsNullOrWhiteSpace(avatarName) ||
                                   ImageUrlHelper.SameAvatarName(avatarName, direct.Name);
                    if (!nameFits)
                    {
                        AvatarPictureDiagnostics.Record(
                            "row-record",
                            entry.UserId,
                            avatarName,
                            entry.AvatarAuthor,
                            entry.AvatarUrl,
                            $"the record for this id is another avatar ({direct.Name}): not adopted");
                    }

                    // The id came with the row, so a creator that disagrees (a renamed uploader)
                    // must not strand its picture; the record's own name is still the check
                    // that it is this row's avatar.
                    var recordIsThisAvatar = nameFits && (authorFits || entry.AvatarIdIsAuthoritative);
                    if (!direct.IsPrivate && !direct.IsUnavailable && recordIsThisAvatar)
                    {
                        AvatarLookupCache.Remember(direct);
                        var directImage = !string.IsNullOrWhiteSpace(direct.ThumbnailImageUrl)
                            ? direct.ThumbnailImageUrl
                            : direct.ImageUrl;
                        if (!string.IsNullOrWhiteSpace(directImage))
                        {
                            entry.AvatarUrl = ImageUrlHelper.ToThumbnailUrl(directImage, 256) ?? directImage;
                        }

                        entry.AvatarPictureSource = "VRChat's record for this row's saved id";
                        AvatarPictureDiagnostics.Record(
                            "row-record",
                            entry.UserId,
                            avatarName,
                            entry.AvatarAuthor,
                            entry.AvatarUrl,
                            "record read by the row's saved id, creator agrees");

                        entry.SetAvatarName(string.IsNullOrWhiteSpace(direct.Name) ? avatarName : direct.Name);
                        SaveHistory();
                        return;
                    }

                    if (direct.IsPrivate && authorFits && nameFits)
                    {
                        // VRChat answered for this exact id and said private. That is the
                        // answer, not a reason to look for a different avatar by name.
                        knownPrivate = direct;
                    }
                }
            }

            if (entry.HasAvatar && direct is null)
            {
                // VRChat would not answer for this id, which is not proof that the avatar
                // is private. A public index listing this exact id is the same avatar, so
                // it fills the row before any name search can return a namesake instead.
                Avatar? publicById = null;
                try
                {
                    // The row's own picture has to agree with the index record, so a stale
                    // id cannot make the row open some other avatar. Only a picture that
                    // came with the id from the player's record is trusted; a name-search
                    // guess may draw a different avatar and must not lock this one.
                    var rowPicture = entry.AvatarIdIsAuthoritative ? entry.AvatarUrl : null;
                    publicById = await _api.FindPublicAvatarByIdAsync(
                        entry.AvatarId,
                        avatarName,
                        rowPicture);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"log avatar public id {entry.AvatarId}: {ex.Message}");
                }

                if (publicById is not null && AvatarAuthorFits(entry, publicById))
                {
                    AvatarLookupCache.Remember(publicById);
                    entry.AvatarId = publicById.Id;
                    var publicImage = !string.IsNullOrWhiteSpace(publicById.ThumbnailImageUrl)
                        ? publicById.ThumbnailImageUrl
                        : publicById.ImageUrl;
                    if (!string.IsNullOrWhiteSpace(publicImage))
                    {
                        entry.AvatarUrl = ImageUrlHelper.ToThumbnailUrl(publicImage, 256) ?? publicImage;
                    }

                    entry.SetAvatarName(
                        string.IsNullOrWhiteSpace(publicById.Name) ? avatarName : publicById.Name);
                    AvatarPictureDiagnostics.Record(
                        "row-public-id",
                        entry.UserId,
                        avatarName,
                        entry.AvatarAuthor,
                        entry.AvatarUrl,
                        "public index record carrying the row's own id");

                    entry.AvatarPictureSource = "A public avatar index (by this row's id)";

                    if (_accountId is not null && !string.IsNullOrWhiteSpace(entry.UserId))
                    {
                        _friendAvatars.RememberDetails(
                            _accountId,
                            entry.UserId,
                            publicById,
                            isCurrent: false);
                    }

                    SaveHistory();
                    return;
                }
            }

            if (entry.AvatarIdIsAuthoritative || entry.AvatarIdIsCurrentAvatar)
            {
                // The id came from the player's own record or from an avatar they were seen
                // wearing. VRChat refusing it means private or unlisted; a name search would
                // only find a different avatar that shares the name, so the row keeps the
                // avatar and picture its own record gave.
                if (knownPrivate is not null)
                {
                    AvatarLookupCache.Remember(knownPrivate);
                }

                AvatarPictureDiagnostics.Record(
                    "row-refused",
                    entry.UserId,
                    avatarName,
                    entry.AvatarAuthor,
                    entry.AvatarUrl,
                    entry.AvatarIdIsCurrentAvatar
                        ? "the player's current record refused the id: private"
                        : "a saved id was refused: no name search may replace it");
                return;
            }

            if (_accountId is not null &&
                string.Equals(entry.UserId, _accountId, StringComparison.Ordinal))
            {
                // The account record names the avatar this account wears, and the own library
                // holds an older switch. Neither asks VRChat here: this runs for every visible
                // row, and a request per row competes with the roster polls.
                var own = await _api.ResolveAccountAvatarAsync(avatarName, avatarAuthor);
                if (own is not null)
                {
                    entry.AvatarId = own.Id;
                    var ownImage = AvatarImage(own);
                    if (!string.IsNullOrWhiteSpace(ownImage))
                    {
                        entry.AvatarUrl = ownImage;
                        entry.AvatarPictureSource = "Your own VRChat avatar record";
                    }

                    entry.SetAvatarName(string.IsNullOrWhiteSpace(own.Name) ? avatarName : own.Name);
                    AvatarLookupCache.Remember(own);
                    AvatarPictureDiagnostics.Record(
                        "row-own-library",
                        entry.UserId,
                        avatarName,
                        entry.AvatarAuthor,
                        entry.AvatarUrl,
                        "the signed-in account's own avatar record");
                    SaveHistory();
                    return;
                }
            }

            var match = await FindLoggedAvatarAsync(avatarName, avatarAuthor);
            if (match is null)
            {
                return;
            }

            entry.AvatarId = match.Id;
            var image = !string.IsNullOrWhiteSpace(match.ThumbnailImageUrl)
                ? match.ThumbnailImageUrl
                : match.ImageUrl;
            entry.AvatarUrl = ImageUrlHelper.ToThumbnailUrl(image, 256) ?? image;
            entry.AvatarPictureSource = "A public avatar index (by name and creator)";
            entry.SetAvatarName(string.IsNullOrWhiteSpace(match.Name) ? avatarName : match.Name);
            AvatarPictureDiagnostics.Record(
                "row-name-search",
                entry.UserId,
                avatarName,
                entry.AvatarAuthor,
                entry.AvatarUrl,
                "index record by the creator the log named");

            // A name search is a guess about which avatar the player wore; storing it in
            // their avatar history made the guess permanent for every later row.
            SaveHistory();
        }
        catch (Exception ex)
        {
            // A request that failed is not an answer: the row keeps its turn.
            retryable = true;
            Debug.WriteLine($"log avatar resolution {avatarName}: {ex.Message}");
        }
        finally
        {
            if (!retryable)
            {
                SettleAvatarRow(entry);
            }

            _loggedAvatarLookups.Remove(entry.Id);
        }
    }

    /// <summary>
    /// One row's question: the id and name it saved, plus the creator the log gave it.
    /// A creator that arrives later is a new question, which ApplyLoggedAvatarAuthor asks.
    /// </summary>
    private static string AvatarRowKey(ActivityEntry entry)
        => $"{entry.Id}|{entry.AvatarId}|{entry.EffectiveAvatarName}|{entry.AvatarAuthor}";

    private bool IsAvatarRowSettled(ActivityEntry entry)
        => _settledAvatarRows.Contains(AvatarRowKey(entry));

    /// <summary>
    /// Stops re-asking for a row that already produced an answer, including "no index
    /// knows this avatar". Nothing is settled when the attempt threw, so an outage still
    /// gets retried. Cleared by an account switch and by Reset.
    /// </summary>
    private void SettleAvatarRow(ActivityEntry entry)
    {
        if (_settledAvatarRows.Count < MaxSettledAvatarRows)
        {
            _settledAvatarRows.Add(AvatarRowKey(entry));
        }
    }

    private static bool AvatarAuthorFits(ActivityEntry entry, Avatar avatar)
        => ImageUrlHelper.AuthorFits(avatar.AuthorName, entry.AvatarAuthor);

    private static Avatar? PickMatchingAvatar(
        IEnumerable<Avatar> avatars,
        string name,
        string? author)
    {
        var candidates = avatars
            .Where(avatar => !string.IsNullOrWhiteSpace(avatar.Id) &&
                             !VrcApiClient.IsPlaceholderAvatarId(avatar.Id) &&
                             !avatar.IsPrivate &&
                             !avatar.IsUnavailable &&
                             string.Equals(avatar.Name, name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        // Only an avatar created by the author the log paired with this switch is that
        // avatar. A bare name - or a record with no author - cannot tell two avatars with
        // the same name apart, and picking one is what showed a stranger's avatar.
        return candidates.FirstOrDefault(avatar =>
            !string.IsNullOrWhiteSpace(author) &&
            !string.IsNullOrWhiteSpace(avatar.AuthorName) &&
            ImageUrlHelper.AuthorFits(avatar.AuthorName, author));
    }

    /// <summary>
    /// Applies the fast online-friend refresh without pretending that the
    /// offline friends in the previous complete snapshot disappeared. This lets
    /// avatar changes show up from the background refresh instead of waiting
    /// for a full offline download.
    /// </summary>
    public void ApplyOnlineFriends(
        IReadOnlyList<VrcUser> friends,
        IReadOnlySet<string>? knownOfflineFriendIds = null)
    {
        var online = friends.ToList();
        if (_previousFriends is null)
        {
            // Establish the baseline from this online set. The complete list is
            // merged on the next full load, but until then the next online poll
            // can already detect avatar/profile changes instead of treating
            // every poll as another first load.
            _previousFriends = online;
            var seededBioEntries = ObserveFriendBios(online, DateTimeOffset.UtcNow);
            RenderFeed(online, previous: null);
            if (seededBioEntries.Count > 0)
            {
                _allEntries = MergeEntries(_allEntries, seededBioEntries);
                ApplyFilterAndSearch();
                HasLoaded = true;
                SaveHistory();
            }

            return;
        }

        var profileChanges = FindProfileAvatarChanges(online, _previousFriends);
        var onlineById = online
            .Where(friend => !string.IsNullOrWhiteSpace(friend.Id))
            .GroupBy(friend => friend.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var current = _previousFriends
            .Select(friend => onlineById.TryGetValue(friend.Id, out var updated) ? updated : friend)
            .ToList();
        var knownIds = new HashSet<string>(current.Select(friend => friend.Id), StringComparer.Ordinal);
        current.AddRange(online.Where(friend => knownIds.Add(friend.Id)));

        // The online endpoint is a complete online set. A friend who was online
        // in the previous snapshot and is absent now went offline. Without this
        // demotion a 30-second online poll could never produce Offline rows, and
        // the friend would keep a stale world forever. When /auth/user supplies
        // the offline bucket, use it as confirmation instead of guessing from a
        // possibly truncated page.
        for (var index = 0; index < current.Count; index++)
        {
            var friend = current[index];
            if (onlineById.ContainsKey(friend.Id) || IsOfflineUser(friend))
            {
                continue;
            }

            if (knownOfflineFriendIds is not null &&
                !knownOfflineFriendIds.Contains(friend.Id))
            {
                continue;
            }

            current[index] = AsOffline(friend);
        }

        var bioEntries = ObserveFriendBios(online, DateTimeOffset.UtcNow);
        // Most polls see exactly the same people in exactly the same worlds.
        // Rebuilding the page for that produced a visible freeze every poll,
        // so an unchanged snapshot only refreshes the bookkeeping.
        var signature = FriendSignature.Compute(current);
        if (bioEntries.Count == 0 && _previousFeedSignature == signature)
        {
            _previousFriends = current;
            return;
        }

        _previousFeedSignature = signature;
        SetFeed(current);
        if (bioEntries.Count > 0)
        {
            _allEntries = MergeEntries(_allEntries, bioEntries);
            ApplyFilterAndSearch();
            HasLoaded = true;
            SaveHistory();
        }

        QueueProfileAvatarChanges(profileChanges);
    }

    /// <summary>
    /// Records the signed-in account as a feed subject too. VRChat's pipeline
    /// sends user-location/user-update for this account, but the friend-only
    /// feed path never saw it, so the account's own online/offline, world moves,
    /// avatar and bio changes were missing.
    /// </summary>
    public void ApplyCurrentUser(VrcUser user)
    {
        if (user is null || string.IsNullOrWhiteSpace(user.Id))
        {
            return;
        }

        var previous = _previousSelfUser;
        _previousSelfUser = CloneUser(user);

        var entries = previous is null
            ? _feedService.BuildFeedFromFriends(new[] { user })
            : _feedService.BuildFeedFromFriends(new[] { user }, new[] { previous });
        MarkSelfEntries(entries);
        var bioEntry = ObserveBioValueCore(
            user,
            user.Bio,
            DateTimeOffset.UtcNow,
            addEntry: true,
            updateCheckedAt: true);
        if (bioEntry is not null)
        {
            // The shared feed builder words rows for friends. Replace its self
            // bio duplicate with the version that says "your bio".
            entries.RemoveAll(entry =>
                entry.Type == ActivityType.BioChanged &&
                string.Equals(entry.UserId, user.Id, StringComparison.Ordinal));
            entries.Add(bioEntry);
        }

        // A self switch first seen in VRChat's log has the new name but no id.
        // When /auth/user catches up with the same name, it is the same switch,
        // not a second one; let the existing log row keep the event - and give that
        // row the record, so View avatar opens the avatar this account wears instead
        // of a public search result that shares the name.
        var stampedSelfSwitch = false;
        if (previous is not null &&
            string.IsNullOrWhiteSpace(previous.CurrentAvatar) &&
            !string.IsNullOrWhiteSpace(user.CurrentAvatar) &&
            string.Equals(
                previous.CurrentAvatarName,
                user.CurrentAvatarName,
                StringComparison.OrdinalIgnoreCase))
        {
            stampedSelfSwitch = StampSelfSwitchAvatar(user);
            entries.RemoveAll(entry =>
                entry.Type == ActivityType.AvatarChanged &&
                string.Equals(entry.UserId, user.Id, StringComparison.Ordinal));
        }

        SaveBioBaselines();
        if (entries.Count == 0)
        {
            if (stampedSelfSwitch)
            {
                // The log row itself changed, so the list has to redraw even though the
                // account endpoint added no row of its own.
                ApplyFilterAndSearch();
                SaveHistory();
            }

            return;
        }

        _allEntries = MergeEntries(_allEntries, entries);
        ApplyFilterAndSearch();
        HasLoaded = true;
        SaveHistory();
        QueueAvatarHydration();
    }

    /// <summary>
    /// Records a profile bio fetched outside the friend-list payload. VRCX keeps
    /// a persisted bio baseline and checks one stale friend at a time because
    /// the realtime friend-update payload usually carries no bio at all.
    /// </summary>
    public bool ObserveProfileBio(VrcUser friend, string? bio, DateTimeOffset checkedAt)
    {
        if (friend is null || string.IsNullOrWhiteSpace(friend.Id) || bio is null)
        {
            return false;
        }

        var normalized = bio.Trim();
        var entry = ObserveBioValueCore(
            friend,
            normalized,
            checkedAt,
            addEntry: true,
            updateCheckedAt: true);
        SaveBioBaselines();

        if (_previousSelfUser is { } self &&
            string.Equals(friend.Id, self.Id, StringComparison.Ordinal))
        {
            self.Bio = normalized;
        }

        var knownFriend = _previousFriends?.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, friend.Id, StringComparison.Ordinal));
        if (knownFriend is not null)
        {
            knownFriend.Bio = normalized;
        }

        if (entry is null)
        {
            return false;
        }

        _allEntries = MergeEntries(_allEntries, new[] { entry });
        ApplyFilterAndSearch();
        HasLoaded = true;
        SaveHistory();
        return true;
    }

    private int _bioBaselineSavePending;

    private void QueueBioBaselineSave()
    {
        if (Interlocked.Exchange(ref _bioBaselineSavePending, 1) == 1)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                SaveBioBaselines();
            }
            finally
            {
                Interlocked.Exchange(ref _bioBaselineSavePending, 0);
            }
        });
    }

    /// <summary>
    /// Returns the first friend whose bio has never been checked or is older
    /// than <paramref name="minimumAge"/>. The caller supplies the priority
    /// order (self, then online friends, then the rest).
    /// </summary>
    /// <summary>
    /// Marks a profile as checked even when VRChat omitted the bio field, so
    /// the scanner does not hammer the same profile every few seconds.
    /// </summary>
    public void MarkBioChecked(string userId, DateTimeOffset checkedAt)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return;
        }

        if (_bioBaselines.TryGetValue(userId, out var baseline))
        {
            baseline.CheckedAt = checkedAt;
        }
        else
        {
            _bioBaselines[userId] = new BioBaseline
            {
                Bio = null,
                CheckedAt = checkedAt
            };
        }

        SaveBioBaselines();
    }

    public bool IsBioCheckDue(
        string userId,
        DateTimeOffset now,
        TimeSpan minimumAge)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return false;
        }

        return !_bioBaselines.TryGetValue(userId, out var baseline) ||
               now - baseline.CheckedAt >= minimumAge;
    }

    public string? NextBioCandidateId(
        IEnumerable<string> orderedUserIds,
        DateTimeOffset now,
        TimeSpan minimumAge)
    {
        foreach (var userId in orderedUserIds)
        {
            if (IsBioCheckDue(userId, now, minimumAge))
            {
                return userId;
            }
        }

        return null;
    }

    private List<ActivityEntry> ObserveFriendBios(
        IEnumerable<VrcUser> friends,
        DateTimeOffset observedAt)
    {
        var entries = new List<ActivityEntry>();
        var changed = false;
        foreach (var friend in friends)
        {
            if (friend.Bio is null || string.IsNullOrWhiteSpace(friend.Id))
            {
                continue;
            }

            var normalized = friend.Bio.Trim();
            if (!_bioBaselines.TryGetValue(friend.Id, out var known) ||
                !string.Equals(known.Bio, normalized, StringComparison.Ordinal))
            {
                changed = true;
            }

            var entry = ObserveBioValueCore(
                friend,
                normalized,
                observedAt,
                addEntry: true,
                updateCheckedAt: false);
            if (entry is not null)
            {
                entries.Add(entry);
            }
        }

        if (changed)
        {
            SaveBioBaselines();
        }

        return entries;
    }

    private ActivityEntry? ObserveBioValueCore(
        VrcUser friend,
        string? bio,
        DateTimeOffset observedAt,
        bool addEntry,
        bool updateCheckedAt)
    {
        if (bio is null || string.IsNullOrWhiteSpace(friend.Id))
        {
            return null;
        }

        var normalized = bio.Trim();
        ActivityEntry? entry = null;
        if (_bioBaselines.TryGetValue(friend.Id, out var baseline))
        {
            if (addEntry &&
                baseline.Bio is not null &&
                !string.Equals(baseline.Bio, normalized, StringComparison.Ordinal))
            {
                entry = CreateBioEntry(friend, normalized, baseline.Bio, observedAt);
            }

            if (string.Equals(baseline.Bio, normalized, StringComparison.Ordinal))
            {
                if (updateCheckedAt)
                {
                    baseline.CheckedAt = observedAt;
                }

                return entry;
            }
        }

        _bioBaselines[friend.Id] = new BioBaseline
        {
            Bio = normalized,
            CheckedAt = observedAt
        };
        return entry;
    }

    private ActivityEntry CreateBioEntry(
        VrcUser friend,
        string bio,
        string previousBio,
        DateTimeOffset timestamp)
    {
        var isSelf = IsSelfUser(friend.Id);
        return new ActivityEntry
        {
            Id = $"bio-{friend.Id}-{ActivityFeedService.ContentKey(previousBio)}-{ActivityFeedService.ContentKey(bio)}",
            Type = ActivityType.BioChanged,
            UserId = friend.Id,
            UserName = friend.Username,
            DisplayName = friend.DisplayName,
            IsSelf = isSelf,
            Tags = friend.Tags,
            DeveloperType = friend.DeveloperType,
            AvatarUrl = AvatarThumbnailUrl(friend),
            Location = string.Equals(friend.Location, "offline", StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : friend.Location ?? string.Empty,
            Timestamp = timestamp,
            IsOnline = !IsOfflineUser(friend),
            Details = bio.Length == 0
                ? (isSelf ? "cleared your bio" : "cleared their bio")
                : $"changed {(isSelf ? "your" : "their")} bio · {(bio.Length > 80 ? bio[..80].TrimEnd() + "…" : bio)}"
        };
    }

    private bool IsSelfUser(string? userId)
        => !string.IsNullOrWhiteSpace(_accountId) &&
           string.Equals(_accountId, userId, StringComparison.Ordinal);

    /// <summary>
    /// The most recent stored switch by this account that carries the avatar's id and picture for
    /// a name the log spelled this way (or close enough). VRChat's log gives no id, so a later
    /// switch to the same avatar reuses the one an earlier record confirmed.
    /// </summary>
    public ActivityEntry? FindOwnAvatarEvidence(string? name, string? accountId)
    {
        var wanted = (name ?? string.Empty).Trim();
        if (wanted.Length == 0 || string.IsNullOrWhiteSpace(accountId))
        {
            return null;
        }

        return _allEntries
            .Where(entry => entry.IsAvatarChange &&
                            entry.IsSelf &&
                            entry.HasAvatar &&
                            entry.HasAvatarImage &&
                            string.Equals(entry.UserId, accountId, StringComparison.Ordinal) &&
                            (string.Equals(entry.EffectiveAvatarName, wanted, StringComparison.OrdinalIgnoreCase) ||
                             ImageUrlHelper.AvatarNamesLikelyMatch(wanted, entry.EffectiveAvatarName)))
            .OrderByDescending(entry => entry.Timestamp)
            .FirstOrDefault();
    }

    private void MarkSelfEntries(IEnumerable<ActivityEntry> entries)
    {
        if (_accountId is null)
        {
            return;
        }

        foreach (var entry in entries)
        {
            if (!string.Equals(entry.UserId, _accountId, StringComparison.Ordinal))
            {
                continue;
            }

            entry.IsSelf = true;
            if (entry.Type != ActivityType.BioChanged)
            {
                continue;
            }

            if (string.Equals(entry.Details, "cleared their bio", StringComparison.Ordinal))
            {
                entry.Details = "cleared your bio";
            }
            else if (entry.Details.StartsWith("changed their bio · ", StringComparison.Ordinal))
            {
                entry.Details = "changed your bio · " + entry.Details["changed their bio · ".Length..];
            }
        }
    }

    private void SaveBioBaselines()
    {
        if (_accountId is not null)
        {
            _store.SaveBioBaselines(_accountId, _bioBaselines);
        }
    }

    private static bool IsOfflineUser(VrcUser friend)
        => string.Equals(friend.Status, "offline", StringComparison.OrdinalIgnoreCase) ||
           string.IsNullOrWhiteSpace(friend.Location) ||
           string.Equals(friend.Location, "offline", StringComparison.OrdinalIgnoreCase);

    private static VrcUser AsOffline(VrcUser friend)
    {
        var offline = CloneUser(friend);
        offline.Location = "offline";
        offline.Status = "offline";
        offline.State = "offline";
        return offline;
    }

    private static VrcUser CloneUser(VrcUser user)
        => JsonSerializer.Deserialize<VrcUser>(
               JsonSerializer.Serialize(user)) ?? new VrcUser();

    /// <summary>
    /// VRChat moved friend avatar changes onto the profile image fields. A
    /// changed currentAvatar is still handled by the normal feed builder; this
    /// finds the image-only changes and resolves whether the new picture is an
    /// avatar (not a custom profile icon), matching VRCX's feed behavior.
    /// </summary>
    private static List<ProfileAvatarCandidate> FindProfileAvatarChanges(
        IReadOnlyList<VrcUser> current,
        IReadOnlyList<VrcUser>? previous)
    {
        var changes = new List<ProfileAvatarCandidate>();
        if (previous is null || previous.Count == 0)
        {
            return changes;
        }

        // A plain loop, not GroupBy().ToDictionary(): this runs against the whole
        // friend list on every presence poll, and the grouping objects were most
        // of what the shortcut still allocated.
        var previousById = new Dictionary<string, VrcUser>(previous.Count, StringComparer.Ordinal);
        foreach (var before in previous)
        {
            if (!string.IsNullOrWhiteSpace(before.Id))
            {
                previousById.TryAdd(before.Id, before);
            }
        }

        foreach (var friend in current)
        {
            if (string.IsNullOrWhiteSpace(friend.Id) ||
                !previousById.TryGetValue(friend.Id, out var before))
            {
                continue;
            }

            var currentImage = DetectProfileAvatarChange(friend, before);
            if (string.IsNullOrWhiteSpace(currentImage))
            {
                continue;
            }

            var fileId = ImageUrlHelper.ExtractFileId(currentImage);
            if (!string.IsNullOrWhiteSpace(fileId))
            {
                var previousImage = ProfileAvatarImage(before);
                var previousFileId = ImageUrlHelper.ExtractFileId(previousImage);
                changes.Add(new ProfileAvatarCandidate(friend, currentImage, fileId, previousFileId));
            }
        }

        return changes;
    }

    private void QueueProfileAvatarChanges(IEnumerable<ProfileAvatarCandidate> changes)
    {
        if (_accountId is null)
        {
            return;
        }

        foreach (var change in changes)
        {
            var key = change.Friend.Id + "|" + change.PreviousFileId + "|" + change.FileId;
            if (!_profileAvatarLookups.Add(key))
            {
                continue;
            }

            _ = ResolveProfileAvatarChangeAsync(change, key);
        }
    }

    private async Task ResolveProfileAvatarChangeAsync(ProfileAvatarCandidate change, string key)
    {
        try
        {
            var file = await _api.GetFileAsync(change.FileId);
            if (file is null || !file.IsAvatarImage)
            {
                return;
            }

            // Ignore a lookup that finished after the friend moved on again.
            var latest = _previousFriends?.FirstOrDefault(friend =>
                string.Equals(friend.Id, change.Friend.Id, StringComparison.Ordinal));
            if (latest is null ||
                !string.Equals(ProfileAvatarImage(latest), change.ImageUrl, StringComparison.Ordinal))
            {
                return;
            }

            AddProfileAvatarChange(change, file.AvatarName);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"avatar profile image lookup {change.FileId}: {ex.Message}");
        }
        finally
        {
            _profileAvatarLookups.Remove(key);
        }
    }

    private void AddProfileAvatarChange(ProfileAvatarCandidate change, string? avatarName)
    {
        var friend = change.Friend;
        var imageUrl = change.ImageUrl;
        var entryId = $"avatar-{friend.Id}-profile-{change.PreviousFileId ?? "none"}-{change.FileId}";
        if (_allEntries.Any(entry => string.Equals(entry.Id, entryId, StringComparison.Ordinal)))
        {
            return;
        }

        var entry = new ActivityEntry
        {
            Id = entryId,
            Type = ActivityType.AvatarChanged,
            UserId = friend.Id,
            UserName = friend.Username,
            DisplayName = friend.DisplayName,
            Tags = friend.Tags,
            DeveloperType = friend.DeveloperType,
            AvatarUrl = ImageUrlHelper.ToThumbnailUrl(imageUrl, 256) ?? imageUrl,
            Location = friend.Location ?? string.Empty,
            Timestamp = DateTimeOffset.UtcNow,
            IsOnline = !string.Equals(friend.Location, "offline", StringComparison.OrdinalIgnoreCase),
            Details = "changed avatar",
            AvatarPictureSource = "The picture VRChat reported for this avatar"
        };
        entry.SetAvatarName(avatarName);

        _allEntries = MergeEntries(_allEntries, new[] { entry });
        ApplyFilterAndSearch();
        HasLoaded = true;
        SaveHistory();
        QueueAvatarHydration();
    }

    internal static string? DetectProfileAvatarChange(VrcUser current, VrcUser previous)
    {
        var previousAvatar = AvatarIdentity(previous);
        var currentAvatar = AvatarIdentity(current);
        if (!string.IsNullOrWhiteSpace(currentAvatar) &&
            !string.Equals(previousAvatar, currentAvatar, StringComparison.Ordinal))
        {
            // The normal avatar-id/image comparison already creates this row.
            return null;
        }

        var previousImage = ProfileAvatarImage(previous);
        var currentImage = ProfileAvatarImage(current);
        return string.IsNullOrWhiteSpace(currentImage) ||
               string.Equals(previousImage, currentImage, StringComparison.Ordinal)
            ? null
            : currentImage;
    }

    private static string? AvatarIdentity(VrcUser friend)
    {
        if (!string.IsNullOrWhiteSpace(friend.CurrentAvatar))
        {
            return friend.CurrentAvatar;
        }

        if (!string.IsNullOrWhiteSpace(friend.CurrentAvatarThumbnailImageUrl))
        {
            return friend.CurrentAvatarThumbnailImageUrl;
        }

        return friend.CurrentAvatarImageUrl;
    }

    private static string? ProfileAvatarImage(VrcUser friend)
    {
        if (string.Equals(friend.BannerType, "avatarBanner", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(friend.BannerUrl))
        {
            return friend.BannerUrl;
        }

        // VRChat's user payload now carries the profile/avatar picture in
        // iconUrl. The remaining fields are legacy fallbacks from older builds.
        if (!string.IsNullOrWhiteSpace(friend.IconUrl))
        {
            return friend.IconUrl;
        }

        if (!string.IsNullOrWhiteSpace(friend.ProfilePicOverrideThumbnail))
        {
            return friend.ProfilePicOverrideThumbnail;
        }

        return string.IsNullOrWhiteSpace(friend.ProfilePicOverride)
            ? null
            : friend.ProfilePicOverride;
    }

    /// <summary>
    /// Shows the online portion of the friend list while the complete list is
    /// loading. This deliberately does not advance the snapshot, so a partial
    /// list can never be mistaken for friends who were removed.
    /// </summary>
    public void ShowOnlineFriends(IReadOnlyList<VrcUser> friends)
    {
        var current = friends.ToList();
        RenderFeed(current, previous: null);
    }

    private void SetFeed(IReadOnlyList<VrcUser> friends)
    {
        var current = friends.ToList();
        var previous = _previousFriends;
        _previousFriends = current;
        RenderFeed(current, previous);
    }

    /// <summary>
    /// Records a friendship change that was confirmed against VRChat's
    /// friendStatus endpoint. List diffs never call this directly.
    /// </summary>
    public void ReportFriendChange(
        VrcUser friend,
        bool added,
        DateTimeOffset? timestamp = null,
        bool detectedAfterRelaunch = false)
    {
        if (string.IsNullOrWhiteSpace(friend.Id))
        {
            return;
        }

        var type = added ? ActivityType.FriendAdded : ActivityType.FriendRemoved;
        var lastRelationshipEvent = _allEntries
            .Where(entry =>
                (entry.Type is ActivityType.FriendAdded or ActivityType.FriendRemoved) &&
                string.Equals(entry.UserId, friend.Id, StringComparison.Ordinal))
            .OrderByDescending(entry => entry.Timestamp)
            .FirstOrDefault();
        if (lastRelationshipEvent?.Type == type)
        {
            // A relaunch can re-detect the same state against an older snapshot.
            // The relationship state has not changed since the last event.
            return;
        }

        var at = timestamp ?? DateTimeOffset.UtcNow;

        var entry = new ActivityEntry
        {
            Id = $"friend-{(added ? "added" : "removed")}-{friend.Id}-{Guid.NewGuid():N}",
            Type = type,
            UserId = friend.Id,
            UserName = friend.Username,
            DisplayName = friend.DisplayName,
            Tags = friend.Tags,
            DeveloperType = friend.DeveloperType,
            AvatarUrl = AvatarThumbnailUrl(friend),
            Location = friend.Location ?? string.Empty,
            Timestamp = at,
            IsOnline = added,
            DetectedAfterRelaunch = detectedAfterRelaunch,
            Details = added ? "friended you" : "unfriended you"
        };

        _allEntries.Insert(0, entry);
        if (_allEntries.Count > MaxRetainedEntries)
        {
            _allEntries.RemoveRange(MaxRetainedEntries, _allEntries.Count - MaxRetainedEntries);
        }

        ApplyFilterAndSearch();
        HasLoaded = true;
        SaveHistory();
    }

    private static string AvatarThumbnailUrl(VrcUser friend)
        => ImageUrlHelper.PersonThumbnailUrl(friend) ?? string.Empty;

    private void RenderFeed(IReadOnlyList<VrcUser> friends, IReadOnlyList<VrcUser>? previous)
    {
        var freshEntries = _feedService.BuildFeedFromFriends(friends, previous);
        var knownIds = new HashSet<string>(_allEntries.Select(entry => entry.Id), StringComparer.Ordinal);
        var hasNewEntries = freshEntries.Any(entry => knownIds.Add(entry.Id));
        HasLoaded = true;
        ErrorMessage = null;
        if (!hasNewEntries)
        {
            // The five-second online poll usually finds nothing new. Rebuilding
            // the visible collection every time made a 2,000-friend timeline
            // stutter; leave it untouched when the feed did not change.
            return;
        }

        _allEntries = MergeEntries(_allEntries, freshEntries);
        ApplyFilterAndSearch();
        SaveHistory();
        QueueAvatarHydration();
    }

    /// <summary>
    /// The store keeps the new rows in memory immediately and writes the ~14 MB
    /// file on a worker thread, so this call is cheap on the UI thread.
    /// </summary>
    private void SaveHistory()
    {
        if (_accountId is not null)
        {
            _store.Save(_accountId, _allEntries);
        }
    }

    /// <summary>Waits for queued feed writes; used by tests and shutdown.</summary>
    internal Task FlushSaveAsync() => _store.FlushAsync();

    private const int MaxRetainedEntries = 20_000;

    /// <summary>
    /// Keeps the activity timeline stable between friend-list refreshes. A
    /// refresh only adds newly observed events; it must not erase an avatar or
    /// bio change that was detected on the previous snapshot.
    /// </summary>
    internal static List<ActivityEntry> MergeEntries(
        IReadOnlyList<ActivityEntry> existing,
        IReadOnlyList<ActivityEntry> fresh)
    {
        var byId = new Dictionary<string, ActivityEntry>(StringComparer.Ordinal);
        foreach (var entry in existing)
        {
            byId[entry.Id] = entry;
        }

        // Only avatar-change rows can be duplicates, so index those by user
        // instead of scanning the whole 20k timeline for every fresh row.
        var avatarByUser = new Dictionary<string, List<ActivityEntry>>(StringComparer.Ordinal);
        void IndexAvatar(ActivityEntry entry)
        {
            if (entry.Type != ActivityType.AvatarChanged || string.IsNullOrWhiteSpace(entry.UserId))
            {
                return;
            }

            if (!avatarByUser.TryGetValue(entry.UserId, out var list))
            {
                list = new List<ActivityEntry>();
                avatarByUser[entry.UserId] = list;
            }

            list.Add(entry);
        }

        // Rebuilt snapshots can hand the same event a new id: a friend whose
        // record flaps between online and offline keeps producing a row stamped
        // with the original transition time. Those duplicates grew the timeline
        // and rewrote the whole feed file every few seconds, so treat a row that
        // matches an existing row's type, user and event time as the same event.
        var eventKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in byId.Values)
        {
            IndexAvatar(entry);
            eventKeys.Add(EventKey(entry));
        }

        foreach (var entry in fresh)
        {
            ActivityEntry? duplicate = null;
            if (entry.Type == ActivityType.AvatarChanged &&
                !string.IsNullOrWhiteSpace(entry.UserId) &&
                avatarByUser.TryGetValue(entry.UserId, out var candidates))
            {
                duplicate = candidates.FirstOrDefault(existing => IsSameAvatarSwitch(existing, entry));
            }
            if (duplicate is not null)
            {
                // Prefer the row that already has the real avatar id/picture.
                if (string.IsNullOrWhiteSpace(duplicate.AvatarId) &&
                    !string.IsNullOrWhiteSpace(entry.AvatarId))
                {
                    byId.Remove(duplicate.Id);
                    byId[entry.Id] = entry;
                    eventKeys.Add(EventKey(entry));
                }

                continue;
            }

            if (!eventKeys.Add(EventKey(entry)))
            {
                continue;
            }

            if (byId.TryAdd(entry.Id, entry))
            {
                IndexAvatar(entry);
            }
        }

        return byId.Values
            .OrderByDescending(entry => entry.Timestamp)
            .Take(MaxRetainedEntries)
            .ToList();
    }

    /// <summary>
    /// Identity of an event independent of its generated row id, so a rebuilt
    /// snapshot cannot add the same transition twice.
    /// </summary>
    private static string EventKey(ActivityEntry entry)
        => $"{(int)entry.Type}|{entry.UserId}|{entry.Timestamp.UtcTicks}";

    /// <summary>
    /// A log-only avatar row and the API row for the same switch can arrive
    /// seconds apart. Treat them as one event only while one side still lacks
    /// an id, so two deliberate switches back to the same avatar stay separate.
    /// </summary>
    private static bool IsSameAvatarSwitch(ActivityEntry left, ActivityEntry right)
    {
        if (left.Id == right.Id ||
            left.Type != ActivityType.AvatarChanged ||
            right.Type != ActivityType.AvatarChanged ||
            !string.Equals(left.UserId, right.UserId, StringComparison.Ordinal) ||
            !string.Equals(
                left.EffectiveAvatarName,
                right.EffectiveAvatarName,
                StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrWhiteSpace(left.AvatarId) &&
             !string.IsNullOrWhiteSpace(right.AvatarId)) ||
            Math.Abs((left.Timestamp - right.Timestamp).TotalSeconds) > 8)
        {
            return false;
        }

        return true;
    }

    private void QueueAvatarHydration()
    {
        if (!_avatarHydration.IsCompleted || _allEntries.Count == 0)
        {
            return;
        }

        _avatarHydration = HydrateAvatarNamesSafelyAsync(_allEntries);
    }

    /// <summary>Test seam: one hydration pass over the loaded rows, awaited.</summary>
    internal Task HydrateAvatarNamesForTestsAsync()
    {
        _avatarHydration = HydrateAvatarNamesSafelyAsync(_allEntries);
        return _avatarHydration;
    }

    /// <summary>Test seam: whether this row already produced an answer and is left alone.</summary>
    internal bool IsAvatarRowSettledForTests(ActivityEntry entry) => IsAvatarRowSettled(entry);

    private async Task HydrateAvatarNamesSafelyAsync(IReadOnlyList<ActivityEntry> entries)
    {
        try
        {
            await HydrateAvatarNamesAsync(entries);
        }
        catch (Exception ex)
        {
            // Activity history should still be usable when an avatar index is down.
            Debug.WriteLine(ex);
        }
    }

    /// <summary>
    /// Friend payloads often omit currentAvatar while keeping the avatar picture.
    /// Recover the id from this account's remembered resolutions, retained friend
    /// history, or the public avatar indexes — the same path a profile uses.
    /// </summary>
    private async Task HydrateAvatarNamesAsync(IReadOnlyList<ActivityEntry> entries)
    {
        // Resolving ids from local history is synchronous work over every avatar
        // row in the feed. Let the caller (account switch, startup) return first
        // and let that work interleave with the network waits that follow.
        await Task.Yield();

        var avatarEntries = entries
            .Where(entry => entry.Type == ActivityType.AvatarChanged)
            .ToList();
        if (avatarEntries.Count == 0)
        {
            return;
        }

        var names = new Dictionary<string, string?>(StringComparer.Ordinal);
        var changed = ResolveAvatarIdsFromLocalHistory(avatarEntries, names);
        changed |= await ResolveAvatarIdsFromImagesAsync(avatarEntries, names);

        // Backfill the handful of most recent log-only rows on startup. The
        // full history is left alone so a large Activity list does not burst the
        // community indexes.
        foreach (var unresolved in avatarEntries
                     .Where(entry => entry.HasAvatarName)
                     .OrderByDescending(entry => entry.Timestamp)
                     .Take(3))
        {
            QueueLoggedAvatarLookup(
                unresolved,
                unresolved.EffectiveAvatarName,
                unresolved.AvatarAuthor);
        }

        // A switch row that kept an id and no picture is settled by reading that id: the
        // record's own name is the check, so a row whose id still points at a previous
        // avatar is refused instead of drawing it. This is what heals rows an older build
        // saved with the previous avatar's picture.
        foreach (var unresolved in avatarEntries
                     .Where(entry => entry.HasAvatar && !entry.HasAvatarImage)
                     .OrderByDescending(entry => entry.Timestamp)
                     .Take(MaxAvatarPictureLookupsPerPass))
        {
            QueueLoggedAvatarLookup(
                unresolved,
                unresolved.EffectiveAvatarName,
                unresolved.AvatarAuthor);
        }

        // Ask the API only for the avatars this feed is still missing a name
        // for. This loop used to call GetAvatarAsync once per avatar row on
        // every refresh, so a deep timeline fired hundreds of requests for names
        // it already had. Group by id, remember the answers, and spend at most a
        // bounded number of lookups per pass.
        var pendingNames = avatarEntries
            .Where(entry => entry.HasAvatar &&
                            !entry.HasAvatarName &&
                            !_resolvedAvatarNames.ContainsKey(entry.AvatarId))
            .GroupBy(entry => entry.AvatarId, StringComparer.Ordinal)
            .OrderByDescending(group => group.Max(entry => entry.Timestamp))
            .Take(MaxAvatarNameLookupsPerPass)
            .ToList();

        foreach (var group in pendingNames)
        {
            if (!_resolvedAvatarNames.TryGetValue(group.Key, out var name) ||
                string.IsNullOrWhiteSpace(name))
            {
                if (!names.TryGetValue(group.Key, out name) || string.IsNullOrWhiteSpace(name))
                {
                    name = null;
                    try
                    {
                        name = (await _api.GetAvatarAsync(group.Key))?.Name;
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine(ex);
                    }
                }

                _resolvedAvatarNames[group.Key] = name;
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            foreach (var entry in group)
            {
                var before = entry.Details;
                entry.SetAvatarName(name);
                changed |= !string.Equals(before, entry.Details, StringComparison.Ordinal);
            }
        }

        if (changed)
        {
            SaveHistory();
        }
    }

    private bool ResolveAvatarIdsFromLocalHistory(
        IReadOnlyList<ActivityEntry> entries,
        Dictionary<string, string?> names)
    {
        if (_accountId is null)
        {
            return false;
        }

        var changed = false;
        var histories = new Dictionary<string, IReadOnlyList<FriendAvatar>>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.HasAvatarImage)
            {
                if (entry.HasAvatar)
                {
                    continue;
                }

                var known = _friendAvatars.GetImageResolution(_accountId, entry.AvatarUrl);
                if (string.IsNullOrWhiteSpace(known?.AvatarId))
                {
                    continue;
                }

                entry.AvatarId = known.AvatarId;
                // Keyed by the picture the row draws, so the id belongs to that avatar.
                entry.AvatarIdIsAuthoritative = true;
                if (!string.IsNullOrWhiteSpace(known.ReleaseStatus) &&
                    !string.Equals(known.ReleaseStatus, "private", StringComparison.OrdinalIgnoreCase))
                {
                    names.TryAdd(entry.AvatarId, null);
                }

                changed = true;
                continue;
            }

            if (string.IsNullOrWhiteSpace(entry.UserId))
            {
                continue;
            }

            if (!histories.TryGetValue(entry.UserId, out var history))
            {
                history = _friendAvatars.Load(_accountId, entry.UserId);
                histories[entry.UserId] = history;
            }

            FriendAvatar? match;
            if (entry.HasAvatar)
            {
                // The row kept the id its own record gave it, so only a confirmed row with
                // that same avatar id *and* the name VRChat's log wrote is this avatar. An id
                // that still points at the avatar worn before the switch names another one,
                // and matching on the name alone is what drew that avatar's picture here.
                match = history.FirstOrDefault(candidate =>
                    candidate.IsConfirmed &&
                    !string.IsNullOrWhiteSpace(candidate.AvatarId) &&
                    string.Equals(candidate.AvatarId, entry.AvatarId, StringComparison.Ordinal) &&
                    (string.IsNullOrWhiteSpace(entry.EffectiveAvatarName) ||
                     string.Equals(candidate.Name, entry.EffectiveAvatarName, StringComparison.OrdinalIgnoreCase)));
            }
            else
            {
                match = history
                    .Where(candidate => !string.IsNullOrWhiteSpace(candidate.AvatarId))
                    .OrderByDescending(candidate => candidate.IsCurrent)
                    .ThenByDescending(candidate => candidate.LastSeen)
                    .FirstOrDefault(candidate =>
                        string.Equals(
                            candidate.Name,
                            entry.EffectiveAvatarName,
                            StringComparison.OrdinalIgnoreCase));
            }

            if (match is null || string.IsNullOrWhiteSpace(match.AvatarId))
            {
                continue;
            }

            if (!match.IsConfirmed)
            {
                // A row without confirmation may be an old name-search guess; a name alone
                // is not enough to turn it into this row's avatar.
                AvatarPictureDiagnostics.Record(
                    "history-name",
                    entry.UserId,
                    entry.EffectiveAvatarName,
                    entry.AvatarAuthor,
                    match.ThumbnailUrl,
                    "unconfirmed history row skipped");
                continue;
            }

            var image = !string.IsNullOrWhiteSpace(match.ThumbnailUrl)
                ? match.ThumbnailUrl
                : match.ImageUrl;
            if (string.IsNullOrWhiteSpace(image))
            {
                continue;
            }

            if (!entry.HasAvatar)
            {
                entry.AvatarId = match.AvatarId;
                // This avatar is in the player's own history under this name, so the id
                // identifies the switch; a name search must not overrule it.
                entry.AvatarIdIsAuthoritative = true;
            }

            entry.AvatarUrl = image;
            entry.AvatarPictureSource = entry.HasAvatar
                ? "Saved avatar history - the same avatar id and name"
                : "Saved avatar history - the same name and creator";
            names.TryAdd(match.AvatarId, match.Name);
            changed = true;
        }

        return changed;
    }

    private async Task<bool> ResolveAvatarIdsFromImagesAsync(
        IReadOnlyList<ActivityEntry> entries,
        Dictionary<string, string?> names)
    {
        var pending = entries
            .Where(entry => !entry.HasAvatar && entry.HasAvatarImage)
            .Where(entry =>
            {
                var fileId = ImageUrlHelper.ExtractFileId(entry.AvatarUrl);
                return string.IsNullOrWhiteSpace(fileId) || !_unresolvedAvatarImages.Contains(fileId);
            })
            .ToList();
        if (pending.Count == 0)
        {
            return false;
        }

        var lookups = new Dictionary<string, (string Url, string UserId)>(StringComparer.Ordinal);
        foreach (var entry in pending)
        {
            var fileId = ImageUrlHelper.ExtractFileId(entry.AvatarUrl);
            if (!string.IsNullOrWhiteSpace(fileId))
            {
                lookups.TryAdd(fileId, (entry.AvatarUrl, entry.UserId));
            }
        }

        if (lookups.Count == 0)
        {
            return false;
        }

        using var gate = new SemaphoreSlim(4);
        var tasks = lookups.Select(async lookup =>
        {
            await gate.WaitAsync();
            try
            {
                var avatar = await _api.ResolveCommunityAvatarByImageAsync(
                    lookup.Value.Url,
                    lookup.Value.UserId);
                return (lookup.Key, Avatar: avatar, Failed: false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
                return (lookup.Key, Avatar: (Avatar?)null, Failed: true);
            }
            finally
            {
                gate.Release();
            }
        });

        var resolved = await Task.WhenAll(tasks);
        var byFileId = resolved
            .Where(result => result.Avatar is not null &&
                             !string.IsNullOrWhiteSpace(result.Avatar.Id))
            .ToDictionary(result => result.Key, result => result.Avatar!, StringComparer.Ordinal);

        // A clean "no match" is final for this session; a failed request is not,
        // so it is retried on the next refresh.
        if (_unresolvedAvatarImages.Count < MaxUnresolvedAvatarImages)
        {
            foreach (var result in resolved)
            {
                if (!result.Failed && result.Avatar is null)
                {
                    _unresolvedAvatarImages.Add(result.Key);
                }
            }
        }

        var changed = false;
        foreach (var entry in pending)
        {
            var fileId = ImageUrlHelper.ExtractFileId(entry.AvatarUrl);
            if (fileId is null ||
                !byFileId.TryGetValue(fileId, out var avatar))
            {
                continue;
            }

            entry.AvatarId = avatar.Id;
            // The index matched this row's own picture, which is evidence for the avatar.
            entry.AvatarIdIsAuthoritative = true;
            names.TryAdd(avatar.Id, avatar.Name);
            _friendAvatars.RememberImageResolution(
                _accountId,
                entry.AvatarUrl,
                avatar.Id,
                avatar.ReleaseStatus);
            AvatarPictureDiagnostics.Record(
                "picture-index",
                entry.UserId,
                entry.EffectiveAvatarName,
                entry.AvatarAuthor,
                entry.AvatarUrl,
                "index matched this row's own picture");
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// Rebuilds the visible list from the full feed, so changing the filter or
    /// the search never drops entries from the underlying set.
    /// </summary>
    private void ApplyFilterAndSearch()
    {
        var filtered = _feedService.FilterByType(_allEntries, SelectedFilter);
        if (!ShowOfflineFriends)
        {
            filtered = filtered.Where(entry => entry.Type != ActivityType.FriendOffline).ToList();
        }

        var query = SearchQuery?.Trim() ?? string.Empty;
        filtered = query.Length == 0 ? filtered : SearchEntries(filtered, query);

        // A new filter or search is a new result set, so it always starts at the
        // first page. A refresh keeps the page the reader is already on.
        var pageKey = $"{SelectedFilter?.ToString() ?? "all"}|{ShowOfflineFriends}|{query}";
        if (!string.Equals(pageKey, _pageKey, StringComparison.Ordinal))
        {
            _pageKey = pageKey;
            _pageIndex = 0;
        }

        _filteredEntries = filtered;
        if (_pageIndex >= PageCount)
        {
            _pageIndex = Math.Max(0, PageCount - 1);
        }

        PublishPage();
        SearchPerson = query.Length == 0 ? null : FindSearchPerson(query);
        OnPropertyChanged(nameof(NoEntriesText));
    }

    private void PublishPage()
    {
        var page = _filteredEntries.Skip(_pageIndex * PageSize).Take(PageSize).ToList();
        // An event that lands off this page, or an avatar name resolving, leaves
        // the visible rows identical. Replacing the collection anyway throws away
        // every realised row and rebuilds the list for nothing.
        if (!IsSamePage(page))
        {
            Entries = new ObservableCollection<ActivityEntry>(page);
        }

        OnPropertyChanged(nameof(PageCount));
        OnPropertyChanged(nameof(CurrentPage));
        OnPropertyChanged(nameof(PageText));
        OnPropertyChanged(nameof(PageSummaryText));
        OnPropertyChanged(nameof(HasPreviousPage));
        OnPropertyChanged(nameof(HasNextPage));
        OnPropertyChanged(nameof(HasPages));
        PreviousPageCommand.RaiseCanExecuteChanged();
        NextPageCommand.RaiseCanExecuteChanged();
        QueueVisibleAvatarLookups();
    }

    /// <summary>
    /// Gives stored rows the creator VRChat's current log knows for the avatar that player is
    /// wearing. A row an earlier run saved kept no creator because VRChat's unpack line arrived
    /// after it was written, and without a creator its card could not identify the avatar, so it
    /// stayed locked until that person switched again. The log only knows each player's current
    /// avatar, so an older switch keeps its own rows as they are rather than borrowing a creator
    /// for an avatar the player no longer wears, and only the last day's rows are considered: a
    /// row from months ago may be a different avatar that shared the name. One pass, and it
    /// starts no lookups of its own: the visible page resolves on its own schedule.
    /// </summary>
    public void ApplyLoggedAvatarAuthors(
        IReadOnlyDictionary<string, (string AvatarName, string Author)> byUser)
    {
        if (_accountId is null || byUser.Count == 0)
        {
            return;
        }

        var healed = false;
        var since = DateTimeOffset.UtcNow - TimeSpan.FromHours(24);
        foreach (var entry in _allEntries)
        {
            if (!entry.IsAvatarChange ||
                entry.Timestamp < since ||
                !entry.HasAvatarName ||
                !string.IsNullOrWhiteSpace(entry.AvatarAuthor) ||
                string.IsNullOrWhiteSpace(entry.UserId) ||
                !byUser.TryGetValue(entry.UserId, out var logged) ||
                string.IsNullOrWhiteSpace(logged.Author) ||
                !ImageUrlHelper.SameAvatarName(entry.EffectiveAvatarName, logged.AvatarName))
            {
                continue;
            }

            entry.AvatarAuthor = logged.Author;
            healed = true;
        }

        if (healed)
        {
            SaveHistory();
            QueueVisibleAvatarLookups();
        }
    }

    /// <summary>
    /// Resolves the avatar rows the reader can actually see. The startup backfill only covers
    /// the newest rows, so an older switch row on page 5 kept an empty slot for good. Each
    /// visible page now asks for its own rows, once per id or picture per session.
    /// </summary>
    private void QueueVisibleAvatarLookups()
    {
        if (_accountId is null || _entries.Count == 0)
        {
            return;
        }

        List<ActivityEntry>? pictured = null;
        foreach (var entry in _entries)
        {
            if (!entry.IsAvatarChange)
            {
                continue;
            }

            if (entry.HasAvatar)
            {
                if (!entry.HasAvatarImage && _avatarRowLookups.Add(entry.Id + "|id"))
                {
                    // Its own id is what confirms the picture, so a row without one is read even
                    // when VRChat's log named no avatar: the record's name fills both in.
                    QueueLoggedAvatarLookup(entry, entry.EffectiveAvatarName, entry.AvatarAuthor);
                }

                continue;
            }

            // This account's own switch has no id from the log, but its own record already
            // names the avatar, so the row's picture is one local read away. Other players'
            // name-only rows stay unqueued: with no creator a search is exactly the guess
            // 1.0.157 stopped making.
            if (entry.IsSelf &&
                entry.HasAvatarName &&
                _avatarRowLookups.Add(entry.Id + "|self"))
            {
                QueueLoggedAvatarLookup(entry, entry.EffectiveAvatarName, entry.AvatarAuthor);
                continue;
            }

            // A row the log wrote a creator for is found by name and creator; a row with a
            // name alone stays as it is, because a namesake may be somebody else's avatar.
            // This is what fills a stored row whose creator arrived after the switch was saved.
            if (entry.HasAvatarName &&
                !string.IsNullOrWhiteSpace(entry.AvatarAuthor) &&
                _avatarRowLookups.Add(entry.Id + "|author"))
            {
                QueueLoggedAvatarLookup(entry, entry.EffectiveAvatarName, entry.AvatarAuthor);
                continue;
            }

            if (entry.HasAvatarImage && _avatarRowLookups.Add(entry.Id + "|picture"))
            {
                (pictured ??= new List<ActivityEntry>()).Add(entry);
            }
        }

        if (pictured is not null)
        {
            // The picture's own file is what identifies the avatar in the public indexes, which
            // is what gives View avatar an id to open.
            _ = ResolveAvatarIdsFromImagesAsync(
                pictured,
                new Dictionary<string, string?>(StringComparer.Ordinal));
        }
    }

    private bool IsSamePage(IReadOnlyList<ActivityEntry> page)
    {
        var current = _entries;
        if (current.Count != page.Count)
        {
            return false;
        }

        for (var i = 0; i < page.Count; i++)
        {
            if (!ReferenceEquals(current[i], page[i]))
            {
                return false;
            }
        }

        return true;
    }

    private void PreviousPage()
    {
        if (!HasPreviousPage)
        {
            return;
        }

        _pageIndex--;
        BumpPageToken();
        PublishPage();
    }

    private void NextPage()
    {
        if (!HasNextPage)
        {
            return;
        }

        _pageIndex++;
        BumpPageToken();
        PublishPage();
    }

    private void BumpPageToken()
    {
        _pageToken++;
        OnPropertyChanged(nameof(PageToken));
    }

    /// <summary>
    /// Searching by id, or by the name someone uses now, must still return the
    /// rows they generated under an older name. Every name seen for an account
    /// is treated as an alias of that account id.
    /// </summary>
    private List<ActivityEntry> SearchEntries(List<ActivityEntry> entries, string query)
    {
        var matched = _feedService.Search(entries, query);
        var ids = new HashSet<string>(
            matched.Select(entry => entry.UserId).Where(id => !string.IsNullOrWhiteSpace(id)),
            StringComparer.Ordinal);

        foreach (var person in KnownPeople())
        {
            if (ActivityFeedService.MatchesUserId(person.Id, query) ||
                person.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                person.Username.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                ids.Add(person.Id);
            }
        }

        if (ids.Count == 0)
        {
            return matched;
        }

        var direct = new HashSet<ActivityEntry>(matched);
        return entries
            .Where(entry => direct.Contains(entry) || ids.Contains(entry.UserId))
            .ToList();
    }

    /// <summary>
    /// Everyone the feed has seen, with the newest known name and picture per
    /// account. Entries supply the history, then the live roster and signed-in
    /// account overwrite them so renames resolve to the same user id.
    /// </summary>
    private List<KnownPerson> KnownPeople()
    {
        var people = new Dictionary<string, KnownPerson>(StringComparer.Ordinal);

        void Remember(
            string id,
            string? displayName,
            string? username,
            string? avatarUrl,
            List<string>? tags = null,
            string? developerType = null)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return;
            }

            people[id] = new KnownPerson(
                id,
                displayName ?? string.Empty,
                username ?? string.Empty,
                avatarUrl ?? string.Empty,
                tags,
                developerType);
        }

        foreach (var entry in _allEntries)
        {
            Remember(entry.UserId, entry.DisplayName, entry.UserName, entry.AvatarUrl);
        }

        foreach (var friend in _previousFriends ?? Array.Empty<VrcUser>())
        {
            Remember(
                friend.Id,
                friend.DisplayName,
                friend.Username,
                AvatarThumbnailUrl(friend),
                friend.Tags,
                friend.DeveloperType);
        }

        var self = _previousSelfUser;
        if (self is not null)
        {
            Remember(
                self.Id,
                self.DisplayName,
                self.Username,
                AvatarThumbnailUrl(self),
                self.Tags,
                self.DeveloperType);
        }

        return people.Values.ToList();
    }

    private ActivityEntry? FindSearchPerson(string query)
    {
        var matches = KnownPeople()
            .Where(person =>
                ActivityFeedService.MatchesUserId(person.Id, query) ||
                person.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                person.Username.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToList();

        // A world or activity search should not pretend it found one person.
        if (matches.Count != 1)
        {
            return null;
        }

        var person = matches[0];
        return new ActivityEntry
        {
            Id = $"search-person-{person.Id}",
            UserId = person.Id,
            DisplayName = string.IsNullOrWhiteSpace(person.DisplayName)
                ? person.Username
                : person.DisplayName,
            UserName = person.Username,
            AvatarUrl = person.AvatarUrl,
            Tags = person.Tags,
            DeveloperType = person.DeveloperType,
            IsSelf = string.Equals(person.Id, _accountId, StringComparison.Ordinal)
        };
    }

    private sealed record KnownPerson(
        string Id,
        string DisplayName,
        string Username,
        string AvatarUrl,
        List<string>? Tags,
        string? DeveloperType);

    public void SetDefaultFilter(string? filter)
    {
        var option = Filters.FirstOrDefault(candidate =>
            candidate.Type is { } type &&
            (string.Equals(filter, type.ToString(), StringComparison.OrdinalIgnoreCase) ||
             string.Equals(filter, candidate.Label, StringComparison.OrdinalIgnoreCase)));
        _suppressFilterChanged = true;
        try
        {
            SelectedFilterOption = option ?? Filters[0];
        }
        finally
        {
            _suppressFilterChanged = false;
        }
    }

    private void SyncSelectedFilterOption()
    {
        var option = Filters.FirstOrDefault(candidate => candidate.Type == _selectedFilter) ?? Filters[0];
        if (!ReferenceEquals(option, _selectedFilterOption))
        {
            _selectedFilterOption = option;
            OnPropertyChanged(nameof(SelectedFilterOption));
        }
    }

    private void ClearSearch()
    {
        SearchQuery = string.Empty;
        ApplyFilterAndSearch();
    }
}

public sealed record ActivityFilterOption(string Label, ActivityType? Type);

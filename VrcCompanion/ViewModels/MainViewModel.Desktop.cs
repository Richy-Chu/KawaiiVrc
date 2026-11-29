using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using VrcCompanion.Models;
using VrcCompanion.Services;

namespace VrcCompanion.ViewModels;

/// <summary>
/// The desktop-side half of the shell: tray and alerts, the interface lock,
/// hotkeys and panic, the compact sidebar, the Social page, pinned worlds,
/// status rules, backups and the local integration API.
///
/// It is a partial class so the 11k-line shell only gained a handful of call
/// sites; everything here reads the same state the rest of the shell does and
/// follows the same rules (no request per row, no file work on the UI thread,
/// no new polling beyond the two cheap timers below).
/// </summary>
public sealed partial class MainViewModel
{
    private readonly ToastPresenter _toasts = new();
    private readonly SpeechService _speech = new();
    private readonly DiscordWebhook _webhook = new();
    private readonly IntegrationApi _integrationApi = new();
    private readonly SocialViewModel _social = new();
    private readonly PinnedWorldsViewModel _pinnedWorlds = new();
    private readonly IAfkSensor _afkSensor = new AfkSensor();
    private readonly HashSet<string> _favoriteMedia = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PresenceNote> _presenceNotes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _announcedNotifications = new(StringComparer.Ordinal);
    private readonly HashSet<string> _recentAlertKeys = new(StringComparer.Ordinal);

    private DispatcherTimer? _desktopTimer;
    private Window? _compactWindow;
    private string _statusBeforeRules = string.Empty;
    private string _statusDescriptionBeforeRules = string.Empty;
    private string _appliedRuleId = string.Empty;
    private bool _automationBusy;
    private bool _isLocked;
    private bool _compactMode;
    private bool _startupMaintenanceStarted;
    private string _backupStatusText = string.Empty;
    private string _integrationStatusText = "Off";
    private string _newRuleWhen = "alone";
    private string _newRuleStatus = "busy";
    private int _newRuleFriends = 1;

    /// <summary>
    /// Raised when something must land on screen - a profile opened from the
    /// sidebar or a toast - so the window is shown, never toggled away.
    /// </summary>
    public event Action? ShowMainWindowRequested;

    /// <summary>Raised by panic and the tray's Exit item.</summary>
    public event Action? HideMainWindowRequested;

    /// <summary>Raised when the interface lock changes, so the window can cover itself.</summary>
    public event Action? LockStateChanged;

    /// <summary>Raised when the compact sidebar should open or close.</summary>
    public event Action? CompactModeChanged;

    /// <summary>Raised when hotkey settings changed, so the window re-registers them.</summary>
    public event Action? HotkeysChanged;

    /// <summary>Raised when the tray icon is switched on or off while running.</summary>
    public event Action? TrayIconChanged;

    // ---------------------------------------------------------------- setup

    /// <summary>Called once at the end of the shell constructor.</summary>
    private void InitializeDesktopFeatures()
    {
        _favoriteMedia.Clear();
        foreach (var path in _settings.FavoriteMediaPaths)
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                _favoriteMedia.Add(path);
            }
        }

        _toasts.Enabled = _settings.AlertsToast;
        _toasts.Seconds = _settings.AlertsToastSeconds;
        _speech.Enabled = _settings.AlertsSpeech;
        _webhook.Url = _settings.AlertsWebhookUrl;

        SocialViewModel = _social;
        PinnedWorldsViewModel = _pinnedWorlds;
        _social.Configure(
            () => CurrentUser is { } user ? BuildMediaHistory(user.Id) : Array.Empty<InstanceHistoryEntry>(),
            () => _settings.SocialRangeDays);
        _pinnedWorlds.JoinRequested += item => _ = JoinPinnedWorldAsync(item);
        _pinnedWorlds.OpenRequested += item => OpenPinnedWorld(item);
        _pinnedWorlds.UnpinRequested += item => UnpinWorld(item.WorldId);

        MediaViewModel.SetFavorites(_favoriteMedia);
        MediaViewModel.FavoritesChanged += PersistMediaFavorites;
        MediaViewModel.ExportFavoritesRequested += paths => _ = ExportMediaAsync(paths);

        StatusRules = new ObservableCollection<StatusRule>(_settings.StatusRules ?? new List<StatusRule>());
        foreach (var rule in StatusRules)
        {
            if (string.IsNullOrWhiteSpace(rule.Id))
            {
                rule.Id = Guid.NewGuid().ToString("N");
            }
        }

        if (!TestHooks.AllowDesktopIntegration)
        {
            // A test run builds no tray icon, no shortcut, no toast window and no
            // listening socket; the policy logic is unit-tested on its own.
            return;
        }

        _integrationApi.Publish("app", new { state = "started" });
        if (_settings.IntegrationApiEnabled)
        {
            StartIntegrationApi();
        }

        _desktopTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(15)
        };
        _desktopTimer.Tick += (_, _) => OnDesktopTick();
        _desktopTimer.Start();

        _ = RunStartupMaintenanceAsync();
    }

    private void InitializeDesktopCommands()
    {
        LockNowCommand = Track(new RelayCommand(LockNow));
        UnlockCommand = Track(new RelayCommand<string>(pin => TryUnlock(pin)));
        PanicCommand = Track(new AsyncRelayCommand(PanicAsync, () => !IsBusy));
        OpenMainWindowCommand = Track(new RelayCommand(OpenMainWindow));
        OpenAlertsCommand = Track(new RelayCommand(OpenAlertSettings));
        ToggleCompactCommand = Track(new RelayCommand(() => SetCompactMode(!_compactMode)));
        BackupNowCommand = Track(new AsyncRelayCommand(BackupNowAsync, () => !IsBusy));
        RestoreBackupCommand = Track(new AsyncRelayCommand(RestoreBackupAsync, () => !IsBusy));
        OpenBackupFolderCommand = Track(new RelayCommand(OpenBackupFolder));
        ExportSessionsCommand = Track(new AsyncRelayCommand(ExportSessionsAsync, () => !IsBusy));
        SetLockPinCommand = Track(new RelayCommand(SetLockPin, () => PinDraft.Length >= PinLock.MinimumLength));
        ClearLockPinCommand = Track(new RelayCommand(ClearLockPin, () => HasLockPin));
        ApplyHotkeysCommand = Track(new RelayCommand(() => HotkeysChanged?.Invoke()));
        ToggleIntegrationApiCommand = Track(new RelayCommand(ToggleIntegrationApi));
        CopyIntegrationUrlCommand = Track(new RelayCommand(CopyIntegrationUrl));
        AddStatusRuleCommand = Track(new RelayCommand(AddStatusRule));
        RemoveStatusRuleCommand = Track(new RelayCommand<StatusRule>(RemoveStatusRule, rule => rule is not null));
        RefreshSocialCommand = Track(new RelayCommand(() => _social.Refresh(force: true)));
        RefreshPinnedWorldsCommand = Track(new RelayCommand(() => _ = RefreshPinnedWorldsAsync(force: true)));
        TogglePinnedWorldCommand = Track(new RelayCommand<WorldItem>(TogglePinnedWorld, world => world is not null));
        ExportMediaFavoritesCommand = Track(new AsyncRelayCommand(
            () => ExportMediaAsync(_favoriteMedia.ToList()),
            () => _favoriteMedia.Count > 0));
        SendMediaToDiscordCommand = Track(new AsyncRelayCommand(OpenMediaViewerToDiscordAsync, () => !IsBusy));
        OpenSocialPersonCommand = Track(new RelayCommand<SocialPersonRow>(OpenSocialPerson, row => row is not null));
        OpenSocialWorldCommand = Track(new AsyncRelayCommand<string>(id => OpenContinuityWorldAsync(id), id => !string.IsNullOrWhiteSpace(id)));
        PinWorldCommand = Track(new RelayCommand(PinWorldFromInput, () => !string.IsNullOrWhiteSpace(PinWorldInput)));
    }

    // ------------------------------------------------------------- queries

    public SocialViewModel SocialViewModel { get; private set; } = new();

    public PinnedWorldsViewModel PinnedWorldsViewModel { get; private set; } = new();

    public ObservableCollection<StatusRule> StatusRules { get; private set; } = new();

    public RelayCommand LockNowCommand { get; private set; } = null!;
    public RelayCommand<string> UnlockCommand { get; private set; } = null!;
    public AsyncRelayCommand PanicCommand { get; private set; } = null!;
    public RelayCommand OpenMainWindowCommand { get; private set; } = null!;
    public RelayCommand OpenAlertsCommand { get; private set; } = null!;
    public RelayCommand ToggleCompactCommand { get; private set; } = null!;
    public AsyncRelayCommand BackupNowCommand { get; private set; } = null!;
    public AsyncRelayCommand RestoreBackupCommand { get; private set; } = null!;
    public RelayCommand OpenBackupFolderCommand { get; private set; } = null!;
    public AsyncRelayCommand ExportSessionsCommand { get; private set; } = null!;
    public RelayCommand SetLockPinCommand { get; private set; } = null!;
    public RelayCommand ClearLockPinCommand { get; private set; } = null!;
    public RelayCommand ApplyHotkeysCommand { get; private set; } = null!;
    public RelayCommand ToggleIntegrationApiCommand { get; private set; } = null!;
    public RelayCommand CopyIntegrationUrlCommand { get; private set; } = null!;
    public RelayCommand AddStatusRuleCommand { get; private set; } = null!;
    public RelayCommand<StatusRule> RemoveStatusRuleCommand { get; private set; } = null!;
    public RelayCommand RefreshSocialCommand { get; private set; } = null!;
    public RelayCommand RefreshPinnedWorldsCommand { get; private set; } = null!;
    public RelayCommand<WorldItem> TogglePinnedWorldCommand { get; private set; } = null!;
    public AsyncRelayCommand ExportMediaFavoritesCommand { get; private set; } = null!;
    public AsyncRelayCommand SendMediaToDiscordCommand { get; private set; } = null!;
    public RelayCommand<SocialPersonRow> OpenSocialPersonCommand { get; private set; } = null!;
    public AsyncRelayCommand<string> OpenSocialWorldCommand { get; private set; } = null!;
    public RelayCommand PinWorldCommand { get; private set; } = null!;

    private string _pinWorldInput = string.Empty;

    /// <summary>A world id or any VRChat world link, pasted to pin that world.</summary>
    public string PinWorldInput
    {
        get => _pinWorldInput;
        set
        {
            if (SetProperty(ref _pinWorldInput, value ?? string.Empty))
            {
                PinWorldCommand.RaiseCanExecuteChanged();
            }
        }
    }

    private void PinWorldFromInput()
    {
        var match = System.Text.RegularExpressions.Regex.Match(
            PinWorldInput ?? string.Empty,
            "wrld_[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
        if (!match.Success)
        {
            InfoMessage = "That does not contain a VRChat world id (wrld_…).";
            return;
        }

        var worldId = match.Value;
        if (!_settings.PinnedWorldIds.Contains(worldId, StringComparer.Ordinal))
        {
            _settings.PinnedWorldIds.Add(worldId);
            _settingsStore.Save();
        }

        PinWorldInput = string.Empty;
        _ = RefreshPinnedWorldsAsync(force: true);
    }

    public bool IsLocked
    {
        get => _isLocked;
        private set
        {
            if (SetProperty(ref _isLocked, value))
            {
                LockStateChanged?.Invoke();
            }
        }
    }

    public bool HasLockPin => !string.IsNullOrWhiteSpace(_settings.LockPinHash);

    public bool CompactMode => _compactMode;

    /// <summary>One line for the sidebar: who you are and where, in as few words as fit.</summary>
    public string CompactPresenceText
    {
        get
        {
            if (!IsLoggedIn || CurrentUser is null)
            {
                return "Not signed in";
            }

            var location = CurrentUser.Location ?? string.Empty;
            if (string.Equals(location, "offline", StringComparison.OrdinalIgnoreCase))
            {
                return "Offline";
            }

            if (LaunchService.IsLocation(location))
            {
                var worldName = InstanceViewModel?.WorldName;
                return string.IsNullOrWhiteSpace(worldName) ? "In a world" : worldName;
            }

            return "Online on the desktop";
        }
    }

    public string BackupStatusText
    {
        get => _backupStatusText;
        private set => SetProperty(ref _backupStatusText, value);
    }

    public string IntegrationStatusText
    {
        get => _integrationStatusText;
        private set => SetProperty(ref _integrationStatusText, value);
    }

    public bool IntegrationRunning => _integrationApi.IsRunning;

    /// <summary>Brings the main window on screen; the sidebar's open button uses it.</summary>
    public void OpenMainWindow() => ShowMainWindowRequested?.Invoke();

    public void HideMainWindow() => HideMainWindowRequested?.Invoke();

    /// <summary>A status line the window can report (a hotkey that is already taken).</summary>
    public void NotifyInfo(string message) => InfoMessage = message;

    /// <summary>The window tells the shell when its visible state changes.</summary>
    public void SetMainWindowVisible(bool visible)
    {
        if (visible && _compactWindow is { IsVisible: true })
        {
            // The sidebar is a glare-free view of the same state; the main
            // window is the fuller one, so the sidebar steps aside.
            SetCompactMode(false);
        }
    }

    // --------------------------------------------------------------- lock

    public void LockNow()
    {
        if (!HasLockPin)
        {
            InfoMessage = "Set an interface code in Settings → Privacy before locking.";
            return;
        }

        CloseCompactWindow();
        // A toast over the cover would show the names the lock is hiding.
        _toasts.CloseAll();
        IsLocked = true;
    }

    public bool TryUnlock(string? pin)
    {
        if (!PinLock.Verify(pin, _settings.LockPinHash))
        {
            return false;
        }

        IsLocked = false;
        return true;
    }

    public string PinDraft { get; set; } = string.Empty;

    private void SetLockPin()
    {
        if (PinDraft.Length < PinLock.MinimumLength)
        {
            InfoMessage = $"The code needs at least {PinLock.MinimumLength} characters.";
            return;
        }

        _settings.LockPinHash = PinLock.Create(PinDraft);
        _settingsStore.Save();
        PinDraft = string.Empty;
        OnPropertyChanged(nameof(PinDraft));
        OnPropertyChanged(nameof(HasLockPin));
        InfoMessage = "Interface code saved. The window locks itself after the idle time you set.";
    }

    private void ClearLockPin()
    {
        _settings.LockPinHash = string.Empty;
        _settingsStore.Save();
        IsLocked = false;
        OnPropertyChanged(nameof(HasLockPin));
        InfoMessage = "Interface code removed.";
    }

    // ------------------------------------------------------------- panic

    /// <summary>
    /// One action that makes the app quiet: the chatbox stops, the status goes
    /// offline if the reader asked for that, and the window leaves the screen.
    /// Nothing destructive happens to the account or its history.
    /// </summary>
    public async Task PanicAsync()
    {
        try
        {
            if (_settings.PanicStopChatbox && ChatboxViewModel is not null)
            {
                ChatboxViewModel.OscEnabled = false;
            }

            if (_settings.PanicStatusOffline && IsLoggedIn && CurrentUser is not null)
            {
                try
                {
                    await _api.UpdateStatusAsync("offline", string.Empty).ConfigureAwait(true);
                    CurrentUser.Status = "offline";
                    CurrentUser.State = "offline";
                    OnPropertyChanged(nameof(CurrentUser));
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
                {
                    Debug.WriteLine($"panic status: {ex.Message}");
                }
            }

            if (_settings.PanicCloseGame)
            {
                await LaunchService.CloseGameAsync().ConfigureAwait(true);
            }
        }
        finally
        {
            CloseCompactWindow();
            HideMainWindowRequested?.Invoke();
            InfoMessage = "Panic: chatbox stopped and the window is out of the way. Press your hotkey to come back.";
        }
    }

    // ------------------------------------------------------- compact mode

    private void SetCompactMode(bool enabled)
    {
        if (_compactMode == enabled)
        {
            return;
        }

        _compactMode = enabled;
        OnPropertyChanged(nameof(CompactMode));
        CompactModeChanged?.Invoke();
        if (!enabled)
        {
            CloseCompactWindow();
        }
        else
        {
            OpenCompactWindow();
        }
    }

    private void OpenCompactWindow()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || !dispatcher.CheckAccess())
        {
            return;
        }

        if (_compactWindow is null)
        {
            _compactWindow = new Controls.CompactWindow(this, () => SetCompactMode(false))
            {
                Topmost = _settings.DesktopCompactTopmost
            };
            _compactWindow.Closed += (_, _) => _compactWindow = null;
            _compactWindow.Show();
        }
        else
        {
            _compactWindow.Activate();
        }
    }

    private void CloseCompactWindow()
    {
        var window = _compactWindow;
        _compactWindow = null;
        if (window is not null)
        {
            try
            {
                window.Close();
            }
            catch (InvalidOperationException)
            {
                // Already closing.
            }
        }
    }

    // ------------------------------------------------------ status rules

    public string NewRuleWhen
    {
        get => _newRuleWhen;
        set => SetProperty(ref _newRuleWhen, value);
    }

    public string NewRuleStatus
    {
        get => _newRuleStatus;
        set => SetProperty(ref _newRuleStatus, value);
    }

    public int NewRuleFriends
    {
        get => _newRuleFriends;
        set => SetProperty(ref _newRuleFriends, Math.Max(1, value));
    }

    private string _newRuleStart = "22:00";
    private string _newRuleEnd = "08:00";

    /// <summary>Local start of a scheduled rule's window ("HH:mm").</summary>
    public string NewRuleStart
    {
        get => _newRuleStart;
        set => SetProperty(ref _newRuleStart, value ?? string.Empty);
    }

    /// <summary>Local end of a scheduled rule's window ("HH:mm").</summary>
    public string NewRuleEnd
    {
        get => _newRuleEnd;
        set => SetProperty(ref _newRuleEnd, value ?? string.Empty);
    }

    public ObservableCollection<string> StatusRuleConditions { get; } = new()
    {
        "alone",
        "with-friends",
        "in-world",
        "schedule"
    };

    public ObservableCollection<string> StatusRuleStatuses { get; } = new()
    {
        "active",
        "join me",
        "ask me",
        "busy",
        "offline"
    };

    public bool HasStatusRules => StatusRules.Count > 0;

    private void AddStatusRule()
    {
        var rule = new StatusRule
        {
            Name = _newRuleWhen switch
            {
                "alone" => "When I am alone",
                "with-friends" => $"With {_newRuleFriends}+ friends",
                "in-world" => "In any world",
                _ => "Scheduled"
            },
            When = _newRuleWhen,
            Status = _newRuleStatus,
            MinFriends = _newRuleFriends,
            StartTime = string.IsNullOrWhiteSpace(_newRuleStart) ? "22:00" : _newRuleStart.Trim(),
            EndTime = string.IsNullOrWhiteSpace(_newRuleEnd) ? "08:00" : _newRuleEnd.Trim()
        };
        StatusRules.Add(rule);
        SaveStatusRules();
    }

    private void RemoveStatusRule(StatusRule? rule)
    {
        if (rule is null)
        {
            return;
        }

        StatusRules.Remove(rule);
        SaveStatusRules();
    }

    private void SaveStatusRules()
    {
        _settings.StatusRules = StatusRules.ToList();
        _settingsStore.Save();
        OnPropertyChanged(nameof(HasStatusRules));
    }

    private async Task EvaluateStatusRulesAsync()
    {
        if (_automationBusy ||
            !_settings.StatusRulesEnabled ||
            !IsLoggedIn ||
            CurrentUser is null ||
            StatusRules.Count == 0)
        {
            return;
        }

        var location = CurrentUser.Location ?? string.Empty;
        var inWorld = LaunchService.IsLocation(location);
        var inInstance = inWorld
            ? Friends.Count(friend => friend.IsOnline && SameWorld(friend.Location, location))
            : 0;
        var context = new StatusContext(inWorld, inInstance, OnlineFriendCount, DateTimeOffset.UtcNow);
        var decision = StatusAutomation.Decide(StatusRules, context);

        if (decision is null)
        {
            if (_settings.StatusRestorePrevious &&
                _appliedRuleId.Length > 0 &&
                _statusBeforeRules.Length > 0 &&
                !string.Equals(CurrentUser.Status, _statusBeforeRules, StringComparison.OrdinalIgnoreCase))
            {
                await ApplyAutomatedStatusAsync(_statusBeforeRules, _statusDescriptionBeforeRules, ruleId: string.Empty)
                    .ConfigureAwait(true);
            }

            _appliedRuleId = string.Empty;
            return;
        }

        if (string.Equals(_appliedRuleId, decision.Rule.Id, StringComparison.Ordinal) &&
            string.Equals(CurrentUser.Status, decision.Status, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (_appliedRuleId.Length == 0)
        {
            _statusBeforeRules = CurrentUser.Status ?? "active";
            _statusDescriptionBeforeRules = CurrentUser.StatusDescription ?? string.Empty;
        }

        await ApplyAutomatedStatusAsync(decision.Status, decision.Description, decision.Rule.Id).ConfigureAwait(true);
    }

    private async Task ApplyAutomatedStatusAsync(string status, string description, string ruleId)
    {
        _automationBusy = true;
        try
        {
            await _api.UpdateStatusAsync(status, description).ConfigureAwait(true);
            if (CurrentUser is not null)
            {
                CurrentUser.Status = status;
                CurrentUser.StatusDescription = description;
                OnPropertyChanged(nameof(CurrentUser));
            }

            _appliedRuleId = ruleId;
            PublishIntegrationEvent("status", new { status, rule = ruleId });
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            Debug.WriteLine($"status rule: {ex.Message}");
        }
        finally
        {
            _automationBusy = false;
        }
    }

    // ------------------------------------------------------ alerts/notify

    private void OnDesktopTick()
    {
        try
        {
            // No early return here: one disabled feature must not stop the others.
            if (HasLockPin &&
                !IsLocked &&
                _settings.LockAfterMinutes > 0 &&
                PinLock.ShouldAutoLock(_settings.LockAfterMinutes, _afkSensor.GetIdleTime()))
            {
                LockNow();
            }

            if (_settings.StatusRulesEnabled)
            {
                _ = EvaluateStatusRulesAsync();
            }

            if (_presenceNotes.Count > 0 &&
                DateTimeOffset.UtcNow - _lastPresencePrune > TimeSpan.FromHours(6))
            {
                PrunePresenceNotes();
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Debug.WriteLine($"desktop tick: {ex.Message}");
        }
    }

    private DateTimeOffset _lastPresencePrune = DateTimeOffset.UtcNow;

    private void PrunePresenceNotes()
    {
        _lastPresencePrune = DateTimeOffset.UtcNow;
        _presenceNotes.Clear();
        _recentAlertKeys.Clear();
        _announcedNotifications.Clear();
    }

    /// <summary>
    /// Called after a realtime friend update. Announces a real transition only:
    /// online, offline, or joining the world this account is standing in.
    /// </summary>
    private void AnnounceFriendPresence(FriendItem friend, bool wasOnline, string previousLocation)
    {
        try
        {
            if (friend is null)
            {
                return;
            }

            var location = friend.Location;
            var isOnline = friend.IsOnline;
            var key = friend.Id;

            PublishIntegrationEvent("friend", new
            {
                id = friend.Id,
                name = friend.DisplayName,
                online = isOnline,
                location
            });

            if (!NotificationPolicy.AnyChannelEnabled(_settings))
            {
                return;
            }

            _presenceNotes[key] = new PresenceNote(isOnline, location, DateTimeOffset.UtcNow);
            var note = new PresenceNote(isOnline, previousLocation, DateTimeOffset.UtcNow);

            if (!wasOnline && isOnline)
            {
                Announce(new AlertMessage(
                    NotificationKind.FriendOnline,
                    friend.DisplayName,
                    string.IsNullOrWhiteSpace(friend.WorldName) ? "is online" : $"is online · {friend.WorldName}",
                    friend.Id,
                    friend.AvatarUrl,
                    location,
                    CanOpen: true));
            }
            else if (wasOnline && !isOnline)
            {
                Announce(new AlertMessage(
                    NotificationKind.FriendOffline,
                    friend.DisplayName,
                    "went offline",
                    friend.Id,
                    friend.AvatarUrl,
                    location,
                    CanOpen: true));
            }
            else if (isOnline &&
                     note.Location is { Length: > 0 } &&
                     !string.Equals(note.Location, location, StringComparison.Ordinal) &&
                     SameWorld(location, CurrentUser?.Location ?? string.Empty))
            {
                Announce(new AlertMessage(
                    NotificationKind.FriendJoinedWorld,
                    friend.DisplayName,
                    string.IsNullOrWhiteSpace(friend.WorldName) ? "joined your world" : $"joined {friend.WorldName}",
                    friend.Id,
                    friend.AvatarUrl,
                    location,
                    CanOpen: true));
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            Debug.WriteLine($"presence alert: {ex.Message}");
        }
    }

    /// <summary>New notification rows only, so a refresh never re-announces.</summary>
    private void AnnounceNewNotifications(IEnumerable<NotificationItem> items)
    {
        if (!NotificationPolicy.AnyChannelEnabled(_settings))
        {
            return;
        }

        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Id) || !_announcedNotifications.Add(item.Id))
            {
                continue;
            }

            var kind = item.Type.ToLowerInvariant() switch
            {
                "invite" => NotificationKind.Invite,
                "requestinvite" or "inviterequest" => NotificationKind.InviteRequest,
                "friendrequest" => NotificationKind.FriendRequest,
                var type when type.Contains("group", StringComparison.Ordinal) => NotificationKind.GroupInvite,
                _ => NotificationKind.Notification
            };

            var title = string.IsNullOrWhiteSpace(item.SenderName) ? KindTitle(kind) : item.SenderName;
            var body = string.IsNullOrWhiteSpace(item.MessageText) ? KindTitle(kind) : item.MessageText;

            Announce(new AlertMessage(kind, title, body, item.SenderUserId, null, null, CanOpen: true));
        }
    }

    private static string KindTitle(NotificationKind kind) => kind switch
    {
        NotificationKind.Invite => "World invite",
        NotificationKind.InviteRequest => "Invite request",
        NotificationKind.FriendRequest => "Friend request",
        NotificationKind.GroupInvite => "Group invite",
        _ => "VRChat notification"
    };

    /// <summary>
    /// The single gate every alert passes through: event filter, Do Not Disturb,
    /// quiet hours, then the four channels. Identical alerts inside 45 seconds
    /// are dropped so a flapping presence cannot spam the screen.
    /// </summary>
    private void Announce(AlertMessage message)
    {
        if (!TestHooks.AllowDesktopIntegration)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (!NotificationPolicy.ShouldAnnounce(message.Kind, _settings, now))
        {
            return;
        }

        var key = $"{message.Kind}|{message.UserId}|{message.Title}|{message.Body}";
        if (_recentAlertKeys.Contains(key))
        {
            return;
        }

        _recentAlertKeys.Add(key);
        if (_recentAlertKeys.Count > 64)
        {
            _recentAlertKeys.Remove(_recentAlertKeys.First());
        }

        _integrationApi.Publish("alert", new
        {
            kind = NotificationPolicy.KindsInWords(message.Kind),
            title = message.Title,
            body = message.Body,
            userId = message.UserId
        });

        if (_settings.AlertsToast && !IsLocked)
        {
            _toasts.Enabled = true;
            _toasts.Seconds = _settings.AlertsToastSeconds;
            _toasts.Show(message, ActivateAlert);
        }

        if (_settings.AlertsSound)
        {
            try
            {
                System.Media.SystemSounds.Asterisk.Play();
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Debug.WriteLine($"alert sound: {ex.Message}");
            }
        }

        if (_settings.AlertsSpeech)
        {
            _speech.Enabled = true;
            _speech.Speak(NotificationPolicy.SpeechText(message));
        }

        if (!string.IsNullOrWhiteSpace(_settings.AlertsWebhookUrl))
        {
            _webhook.Url = _settings.AlertsWebhookUrl;
            _webhook.Enqueue(message);
        }
    }

    /// <summary>A clicked alert opens the person or the notification it is about.</summary>
    private void ActivateAlert(AlertMessage message)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => ActivateAlert(message));
            return;
        }

        ShowMainWindowRequested?.Invoke();
        if (!string.IsNullOrWhiteSpace(message.UserId))
        {
            // The same popup the friends list opens; a sender who is not on the
            // friends list still gets a popup, read by id, exactly as a recent
            // player or a group member does.
            var friend = Friends.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, message.UserId, StringComparison.Ordinal));
            if (friend is not null || message.UserId.StartsWith("usr_", StringComparison.Ordinal))
            {
                OpenProfilePopup(
                    message.UserId,
                    friend?.DisplayName ?? message.Title,
                    friend?.AvatarUrl ?? string.Empty);
                return;
            }

            // A group invite names a group, which has no profile popup; its
            // notification row is where the invite can be answered.
        }

        SelectedSection = _notificationsNav;
    }

    // --------------------------------------------------------- social page

    /// <summary>The section switch calls this; a hidden page does no work.</summary>
    private void OnSectionShown(string key)
    {
        if (string.Equals(key, "social", StringComparison.Ordinal))
        {
            _social.SetActive(true);
        }

        if (string.Equals(key, "worlds", StringComparison.Ordinal))
        {
            _ = RefreshPinnedWorldsAsync(force: false);
        }

        if (string.Equals(key, "settings", StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(BackupStatusText));
        }
    }

    // -------------------------------------------------------- pinned worlds

    private DateTimeOffset _pinnedLoadedAt = DateTimeOffset.MinValue;
    private bool _pinnedLoading;

    private async Task RefreshPinnedWorldsAsync(bool force)
    {
        if (_pinnedLoading)
        {
            return;
        }

        var ids = _settings.PinnedWorldIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .Take(8)
            .ToList();
        if (ids.Count == 0)
        {
            _pinnedWorlds.Clear();
            return;
        }

        if (!force && DateTimeOffset.UtcNow - _pinnedLoadedAt < TimeSpan.FromSeconds(90))
        {
            return;
        }

        _pinnedLoading = true;
        _pinnedWorlds.IsLoading = true;
        try
        {
            var items = new List<PinnedWorldItem>();
            foreach (var worldId in ids)
            {
                // One read per pinned world, spaced like every other page read.
                var instances = await _api.GetWorldInstancesAsync(worldId).ConfigureAwait(true);
                var world = await _api.GetWorldAsync(worldId).ConfigureAwait(true);
                var friendsHere = Friends
                    .Where(friend => friend.IsOnline && SameWorld(friend.Location, worldId))
                    .ToList();
                var best = instances
                    .Where(instance => !instance.Full)
                    .OrderByDescending(instance => instance.UserCount)
                    .FirstOrDefault() ?? instances.FirstOrDefault();

                var worldName = world?.Name;
                if (string.IsNullOrWhiteSpace(worldName))
                {
                    worldName = best?.World?.Name;
                }
                if (string.IsNullOrWhiteSpace(worldName))
                {
                    worldName = worldId;
                }

                items.Add(new PinnedWorldItem(
                    worldId,
                    worldName!,
                    world?.ThumbnailImageUrl ?? best?.World?.ThumbnailImageUrl ?? string.Empty,
                    instances.Count,
                    friendsHere.Count,
                    friendsHere.Count == 0
                        ? "Nobody you know is there"
                        : string.Join(", ", friendsHere.Take(3).Select(friend => friend.DisplayName)) +
                          (friendsHere.Count > 3 ? $" +{friendsHere.Count - 3}" : string.Empty),
                    best?.Location ?? string.Empty,
                    best is not null));
            }

            _pinnedWorlds.Apply(items);
            _pinnedLoadedAt = DateTimeOffset.UtcNow;
            _pinnedWorlds.StatusText = items.Count == 0 ? string.Empty : $"Updated {DateTime.Now:t}";
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            _pinnedWorlds.StatusText = "Pinned worlds could not be read right now.";
        }
        finally
        {
            _pinnedLoading = false;
            _pinnedWorlds.IsLoading = false;
        }
    }

    private void TogglePinnedWorld(WorldItem? world)
    {
        if (world is null || string.IsNullOrWhiteSpace(world.Id))
        {
            return;
        }

        if (_settings.PinnedWorldIds.Contains(world.Id, StringComparer.Ordinal))
        {
            UnpinWorld(world.Id);
        }
        else
        {
            _settings.PinnedWorldIds.Add(world.Id);
            _settingsStore.Save();
            world.IsPinned = true;
            InfoMessage = $"{world.Name} is pinned. Its public instances and friends show on the Worlds page.";
            _ = RefreshPinnedWorldsAsync(force: true);
        }
    }

    private void UnpinWorld(string worldId)
    {
        _settings.PinnedWorldIds.RemoveAll(id => string.Equals(id, worldId, StringComparison.Ordinal));
        _settingsStore.Save();
        foreach (var world in Worlds)
        {
            if (string.Equals(world.Id, worldId, StringComparison.Ordinal))
            {
                world.IsPinned = false;
            }
        }

        _ = RefreshPinnedWorldsAsync(force: true);
    }

    private async Task JoinPinnedWorldAsync(PinnedWorldItem item)
    {
        if (string.IsNullOrWhiteSpace(item.JoinLocation))
        {
            return;
        }

        await LaunchLocationAsync(item.JoinLocation, DefaultLaunchMode, ActiveLaunchArguments).ConfigureAwait(true);
    }

    /// <summary>
    /// Opens the app's world dialog for a pinned world, the same one a world row
    /// opens: details, public instances, join and invite all live there. A search
    /// would have made the reader pick the world a second time.
    /// </summary>
    private void OpenPinnedWorld(PinnedWorldItem item)
    {
        var existing = Worlds.FirstOrDefault(world =>
            string.Equals(world.Id, item.WorldId, StringComparison.Ordinal));
        if (existing is not null)
        {
            OpenWorldCommand.Execute(existing);
            return;
        }

        // With an instance to point at, the dialog opens with that instance pinned
        // at the top of its list; without one, it still opens the same dialog.
        if (!string.IsNullOrWhiteSpace(item.JoinLocation) &&
            LaunchService.GetWorldIdFromLocation(item.JoinLocation) is not null)
        {
            _ = OpenWorldDetailsForLocationAsync(item.JoinLocation);
            return;
        }

        _ = OpenContinuityWorldAsync(item.WorldId);
    }

    /// <summary>
    /// Settings → Alerts, for the sidebar's Alerts button and anything else that
    /// offers to change what the app tells you. The tab index matches the
    /// SettingsTemplate order (System, Interface, Social, Browser, Advanced, Alerts…).
    /// </summary>
    private void OpenAlertSettings()
    {
        SelectedSection = Sections.First(section => section.Key == "settings");
        SettingsTabIndex = SettingsAlertsTabIndex;
    }

    /// <summary>The Alerts tab's position in the settings tab strip.</summary>
    public const int SettingsAlertsTabIndex = 5;

    private int _settingsTabIndex;

    /// <summary>The settings tab strip's selection, so a button can open one tab.</summary>
    public int SettingsTabIndex
    {
        get => _settingsTabIndex;
        set => SetProperty(ref _settingsTabIndex, Math.Max(0, value));
    }

    // ------------------------------------------------------------- backup

    private async Task RunStartupMaintenanceAsync()
    {
        if (_startupMaintenanceStarted)
        {
            return;
        }

        _startupMaintenanceStarted = true;
        await Task.Delay(TimeSpan.FromSeconds(20)).ConfigureAwait(true);
        if (!_settings.BackupOnStart)
        {
            return;
        }

        var last = _settings.LastBackupAt;
        if (last is not null && DateTimeOffset.Now - last.Value < TimeSpan.FromHours(24))
        {
            return;
        }

        await BackupNowAsync().ConfigureAwait(true);
    }

    private string BackupFolderOrDefault()
        => string.IsNullOrWhiteSpace(_settings.BackupFolder)
            ? Path.Combine(UserDataPaths.Directory, "backups")
            : _settings.BackupFolder;

    private async Task BackupNowAsync()
    {
        var folder = BackupFolderOrDefault();
        var file = Path.Combine(folder, DataBackupService.DefaultBackupName(DateTimeOffset.Now));
        BackupStatusText = "Backing up…";
        try
        {
            var result = await Task.Run(() =>
                DataBackupService.CreateBackup(UserDataPaths.Directory, file, _settings.BackupKeep))
                .ConfigureAwait(true);
            if (result.Success)
            {
                _settings.LastBackupAt = DateTimeOffset.Now;
                _settingsStore.Save();
                var megabytes = result.Bytes / (1024.0 * 1024.0);
                BackupStatusText = result.Skipped.Count == 0
                    ? $"Backed up {megabytes:0.0} MB to {Path.GetFileName(result.Path)}."
                    : $"Backed up {megabytes:0.0} MB; {result.Skipped.Count} file(s) were in use.";
            }
            else
            {
                BackupStatusText = "Backup failed: " + (result.Error ?? "unknown error");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            BackupStatusText = "Backup failed: " + ex.Message;
        }
    }

    private async Task RestoreBackupAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose a KawaiiVrc backup",
            Filter = "KawaiiVrc backup (*.zip)|*.zip",
            InitialDirectory = BackupFolderOrDefault()
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var result = await Task.Run(() =>
            DataBackupService.StageRestore(dialog.FileName, UserDataPaths.Directory))
            .ConfigureAwait(true);
        BackupStatusText = result.Success
            ? $"{result.Files} file(s) staged. Restart KawaiiVrc to load the restored data."
            : "Restore failed: " + (result.Error ?? "unknown error");
    }

    private void OpenBackupFolder()
    {
        var folder = BackupFolderOrDefault();
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            BackupStatusText = "Could not open the folder: " + ex.Message;
        }
    }

    private async Task ExportSessionsAsync()
    {
        if (CurrentUser is null)
        {
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "Export your sessions",
            Filter = "CSV (*.csv)|*.csv",
            FileName = $"KawaiiVrc-sessions-{DateTime.Now:yyyy-MM-dd}.csv",
            InitialDirectory = UserDataPaths.Directory
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var entries = BuildMediaHistory(CurrentUser.Id);
            var csv = DataBackupService.BuildSessionsCsv(entries);
            await File.WriteAllTextAsync(dialog.FileName, csv).ConfigureAwait(true);
            BackupStatusText = $"Exported {entries.Count:N0} sessions to {Path.GetFileName(dialog.FileName)}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            BackupStatusText = "Export failed: " + ex.Message;
        }
    }

    // ----------------------------------------------------- integration api

    private void StartIntegrationApi()
    {
        _integrationApi.Start(
            Math.Clamp(_settings.IntegrationApiPort, 1024, 65535),
            _settings.IntegrationApiToken,
            BuildIntegrationSnapshot);
        IntegrationStatusText = _integrationApi.IsRunning
            ? $"Running on {_integrationApi.Address}"
            : "Could not start: " + _integrationApi.LastError;
        OnPropertyChanged(nameof(IntegrationRunning));
    }

    private void ToggleIntegrationApi()
    {
        if (_integrationApi.IsRunning)
        {
            _integrationApi.Stop();
            _settings.IntegrationApiEnabled = false;
            IntegrationStatusText = "Off";
        }
        else
        {
            _settings.IntegrationApiEnabled = true;
            StartIntegrationApi();
        }

        _settingsStore.Save();
        OnPropertyChanged(nameof(IntegrationRunning));
    }

    private void CopyIntegrationUrl()
    {
        if (!_integrationApi.IsRunning)
        {
            return;
        }

        try
        {
            Clipboard.SetText(_integrationApi.Address + "/state");
            InfoMessage = "Integration API address copied.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.ExternalException)
        {
            Debug.WriteLine($"clipboard: {ex.Message}");
        }
    }

    /// <summary>The read-only state an external overlay asks for.</summary>
    private IntegrationSnapshot BuildIntegrationSnapshot()
    {
        var user = CurrentUser;
        var location = user?.Location ?? "offline";
        var worldId = location.StartsWith("wrld_", StringComparison.Ordinal)
            ? location.Split(':')[0]
            : string.Empty;
        var friendsHere = Friends
            .Where(friend => friend.IsOnline && SameWorld(friend.Location, location))
            .ToList();

        return new IntegrationSnapshot(
            user?.Id ?? string.Empty,
            user?.DisplayName ?? string.Empty,
            user?.Status ?? "offline",
            user?.StatusDescription ?? string.Empty,
            location,
            worldId,
            InstanceViewModel?.WorldName ?? string.Empty,
            user?.CurrentAvatar ?? string.Empty,
            user?.CurrentAvatarName ?? string.Empty,
            InstanceViewModel?.Players.Count ?? friendsHere.Count,
            friendsHere.Count,
            Friends
                .Where(friend => friend.IsOnline)
                .Select(friend => new IntegrationPerson(
                    friend.Id,
                    friend.DisplayName,
                    friend.User.Status ?? "offline",
                    friend.Location,
                    friend.User.CurrentAvatarName ?? string.Empty))
                .ToList(),
            DateTimeOffset.UtcNow);
    }

    private void PublishIntegrationEvent(string type, object payload)
    {
        try
        {
            _integrationApi.Publish(type, payload);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            Debug.WriteLine($"integration event: {ex.Message}");
        }
    }

    /// <summary>A Social row opens the same profile popup the Friends page uses.</summary>
    private void OpenSocialPerson(SocialPersonRow? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.UserId))
        {
            return;
        }

        // Works for someone met in an instance who is not on the friends list:
        // the popup reads the record by id, so no list entry is needed.
        OpenUserProfile(row.UserId, row.Name, row.AvatarUrl);
    }

    // ------------------------------------------------------------- media

    private void PersistMediaFavorites()
    {
        _settings.FavoriteMediaPaths = _favoriteMedia.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
        _settingsStore.Save();
        ExportMediaFavoritesCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(HasFavoriteMedia));
    }

    public bool HasFavoriteMedia => _favoriteMedia.Count > 0;

    /// <summary>Copies the chosen pictures into one zip the reader can keep or share.</summary>
    private async Task ExportMediaAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            InfoMessage = "No favourite pictures to export yet.";
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "Export favourite pictures",
            Filter = "ZIP archive (*.zip)|*.zip",
            FileName = $"KawaiiVrc-pictures-{DateTime.Now:yyyy-MM-dd}.zip",
            InitialDirectory = MediaViewModel.RootPath
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var result = await Task.Run(() => DataBackupService.CreateFileZip(paths, dialog.FileName))
            .ConfigureAwait(true);
        InfoMessage = result.Success
            ? $"Exported {paths.Count} picture(s) to {Path.GetFileName(dialog.FileName)}."
            : "Export failed: " + (result.Error ?? "unknown error");
    }

    private async Task OpenMediaViewerToDiscordAsync()
    {
        if (string.IsNullOrWhiteSpace(_settings.AlertsWebhookUrl))
        {
            InfoMessage = "Add a Discord webhook in Settings → Alerts first.";
            return;
        }

        var path = MediaViewModel.SelectedMedia?.Path;
        if (string.IsNullOrWhiteSpace(path))
        {
            InfoMessage = "Open a picture in the Media viewer first.";
            return;
        }

        _webhook.Url = _settings.AlertsWebhookUrl;
        var sent = await _webhook.SendFileAsync(path, $"From VRChat · {MediaViewModel.ViewerWorldName}".TrimEnd(' ', '·'))
            .ConfigureAwait(true);
        InfoMessage = sent ? "Picture sent to Discord." : "Discord refused the upload: " + _webhook.LastError;
    }

    // ------------------------------------------------------ settings props

    private void SaveSetting(Action apply, Action? after = null, [System.Runtime.CompilerServices.CallerMemberName] string? property = null)
    {
        apply();
        _settingsStore.Save();
        after?.Invoke();
        OnPropertyChanged(property);
    }

    public bool TrayIconEnabled
    {
        get => _settings.DesktopTrayIcon;
        set
        {
            if (_settings.DesktopTrayIcon == value) return;
            SaveSetting(() => _settings.DesktopTrayIcon = value, () => TrayIconChanged?.Invoke());
        }
    }

    public bool CloseToTray
    {
        get => _settings.DesktopCloseToTray;
        set
        {
            if (_settings.DesktopCloseToTray == value) return;
            SaveSetting(() => _settings.DesktopCloseToTray = value);
        }
    }

    public bool StartWithWindows
    {
        get => _settings.DesktopStartWithWindows;
        set
        {
            if (_settings.DesktopStartWithWindows == value) return;
            var applied = StartupRegistration.SetEnabled(value);
            SaveSetting(() => _settings.DesktopStartWithWindows = applied && value,
                () =>
                {
                    if (!applied)
                    {
                        InfoMessage = "Windows did not accept the startup entry.";
                    }
                });
        }
    }

    public bool StartMinimized
    {
        get => _settings.DesktopStartMinimized;
        set
        {
            if (_settings.DesktopStartMinimized == value) return;
            SaveSetting(() => _settings.DesktopStartMinimized = value);
        }
    }

    public bool CompactAlwaysOnTop
    {
        get => _settings.DesktopCompactTopmost;
        set
        {
            if (_settings.DesktopCompactTopmost == value) return;
            SaveSetting(() => _settings.DesktopCompactTopmost = value,
                () =>
                {
                    if (_compactWindow is not null)
                    {
                        _compactWindow.Topmost = value;
                    }
                });
        }
    }

    public bool AlertsToast
    {
        get => _settings.AlertsToast;
        set
        {
            if (_settings.AlertsToast == value) return;
            SaveSetting(() => _settings.AlertsToast = value, () => _toasts.Enabled = value);
        }
    }

    public bool AlertsSound
    {
        get => _settings.AlertsSound;
        set
        {
            if (_settings.AlertsSound == value) return;
            SaveSetting(() => _settings.AlertsSound = value);
        }
    }

    public bool AlertsSpeech
    {
        get => _settings.AlertsSpeech;
        set
        {
            if (_settings.AlertsSpeech == value) return;
            SaveSetting(() => _settings.AlertsSpeech = value, () => _speech.Enabled = value);
        }
    }

    public string AlertsWebhookUrl
    {
        get => _settings.AlertsWebhookUrl;
        set
        {
            if (_settings.AlertsWebhookUrl == value) return;
            SaveSetting(() => _settings.AlertsWebhookUrl = value ?? string.Empty,
                () => _webhook.Url = _settings.AlertsWebhookUrl);
        }
    }

    public bool AlertsDoNotDisturb
    {
        get => _settings.AlertsDoNotDisturb;
        set
        {
            if (_settings.AlertsDoNotDisturb == value) return;
            SaveSetting(() => _settings.AlertsDoNotDisturb = value);
        }
    }

    public bool AlertsQuietHours
    {
        get => _settings.AlertsQuietHours;
        set
        {
            if (_settings.AlertsQuietHours == value) return;
            SaveSetting(() => _settings.AlertsQuietHours = value);
        }
    }

    public string AlertsQuietStart
    {
        get => _settings.AlertsQuietStart;
        set
        {
            if (_settings.AlertsQuietStart == value) return;
            SaveSetting(() => _settings.AlertsQuietStart = value ?? "23:00");
        }
    }

    public string AlertsQuietEnd
    {
        get => _settings.AlertsQuietEnd;
        set
        {
            if (_settings.AlertsQuietEnd == value) return;
            SaveSetting(() => _settings.AlertsQuietEnd = value ?? "08:00");
        }
    }

    public int AlertsToastSeconds
    {
        get => _settings.AlertsToastSeconds;
        set
        {
            var seconds = Math.Clamp(value, 3, 30);
            if (_settings.AlertsToastSeconds == seconds) return;
            SaveSetting(() => _settings.AlertsToastSeconds = seconds, () => _toasts.Seconds = seconds);
        }
    }

    public bool AlertsFriendOnline
    {
        get => _settings.AlertsFriendOnline;
        set
        {
            if (_settings.AlertsFriendOnline == value) return;
            SaveSetting(() => _settings.AlertsFriendOnline = value);
        }
    }

    public bool AlertsFriendOffline
    {
        get => _settings.AlertsFriendOffline;
        set
        {
            if (_settings.AlertsFriendOffline == value) return;
            SaveSetting(() => _settings.AlertsFriendOffline = value);
        }
    }

    public bool AlertsFriendJoinedWorld
    {
        get => _settings.AlertsFriendJoinedWorld;
        set
        {
            if (_settings.AlertsFriendJoinedWorld == value) return;
            SaveSetting(() => _settings.AlertsFriendJoinedWorld = value);
        }
    }

    public bool AlertsInvite
    {
        get => _settings.AlertsInvite;
        set
        {
            if (_settings.AlertsInvite == value) return;
            SaveSetting(() => _settings.AlertsInvite = value);
        }
    }

    public bool AlertsInviteRequest
    {
        get => _settings.AlertsInviteRequest;
        set
        {
            if (_settings.AlertsInviteRequest == value) return;
            SaveSetting(() => _settings.AlertsInviteRequest = value);
        }
    }

    public bool AlertsFriendRequest
    {
        get => _settings.AlertsFriendRequest;
        set
        {
            if (_settings.AlertsFriendRequest == value) return;
            SaveSetting(() => _settings.AlertsFriendRequest = value);
        }
    }

    public bool AlertsGroupInvite
    {
        get => _settings.AlertsGroupInvite;
        set
        {
            if (_settings.AlertsGroupInvite == value) return;
            SaveSetting(() => _settings.AlertsGroupInvite = value);
        }
    }

    public bool AlertsNotification
    {
        get => _settings.AlertsNotification;
        set
        {
            if (_settings.AlertsNotification == value) return;
            SaveSetting(() => _settings.AlertsNotification = value);
        }
    }

    public bool HotkeysEnabled
    {
        get => _settings.HotkeysEnabled;
        set
        {
            if (_settings.HotkeysEnabled == value) return;
            SaveSetting(() => _settings.HotkeysEnabled = value, () => HotkeysChanged?.Invoke());
        }
    }

    public string HotkeyPanic
    {
        get => _settings.HotkeyPanic;
        set
        {
            if (_settings.HotkeyPanic == value) return;
            SaveSetting(() => _settings.HotkeyPanic = value ?? string.Empty, () => HotkeysChanged?.Invoke());
        }
    }

    public string HotkeyToggleWindow
    {
        get => _settings.HotkeyToggleWindow;
        set
        {
            if (_settings.HotkeyToggleWindow == value) return;
            SaveSetting(() => _settings.HotkeyToggleWindow = value ?? string.Empty, () => HotkeysChanged?.Invoke());
        }
    }

    public string HotkeyLock
    {
        get => _settings.HotkeyLock;
        set
        {
            if (_settings.HotkeyLock == value) return;
            SaveSetting(() => _settings.HotkeyLock = value ?? string.Empty, () => HotkeysChanged?.Invoke());
        }
    }

    public bool PanicStopChatbox
    {
        get => _settings.PanicStopChatbox;
        set
        {
            if (_settings.PanicStopChatbox == value) return;
            SaveSetting(() => _settings.PanicStopChatbox = value);
        }
    }

    public bool PanicStatusOffline
    {
        get => _settings.PanicStatusOffline;
        set
        {
            if (_settings.PanicStatusOffline == value) return;
            SaveSetting(() => _settings.PanicStatusOffline = value);
        }
    }

    public bool PanicCloseGame
    {
        get => _settings.PanicCloseGame;
        set
        {
            if (_settings.PanicCloseGame == value) return;
            SaveSetting(() => _settings.PanicCloseGame = value);
        }
    }

    public int LockAfterMinutes
    {
        get => _settings.LockAfterMinutes;
        set
        {
            var minutes = Math.Clamp(value, 0, 240);
            if (_settings.LockAfterMinutes == minutes) return;
            SaveSetting(() => _settings.LockAfterMinutes = minutes);
        }
    }

    public int SocialRangeDays
    {
        get => _settings.SocialRangeDays;
        set
        {
            var days = Math.Clamp(value, 0, 3650);
            if (_settings.SocialRangeDays == days) return;
            SaveSetting(() => _settings.SocialRangeDays = days, () => _social.Refresh(force: true));
        }
    }

    public bool BackupOnStart
    {
        get => _settings.BackupOnStart;
        set
        {
            if (_settings.BackupOnStart == value) return;
            SaveSetting(() => _settings.BackupOnStart = value);
        }
    }

    public string BackupFolder
    {
        get => _settings.BackupFolder;
        set
        {
            if (_settings.BackupFolder == value) return;
            SaveSetting(() => _settings.BackupFolder = value ?? string.Empty);
        }
    }

    public int BackupKeep
    {
        get => _settings.BackupKeep;
        set
        {
            var keep = Math.Clamp(value, 1, 60);
            if (_settings.BackupKeep == keep) return;
            SaveSetting(() => _settings.BackupKeep = keep);
        }
    }

    public int IntegrationApiPort
    {
        get => _settings.IntegrationApiPort;
        set
        {
            var port = Math.Clamp(value, 1024, 65535);
            if (_settings.IntegrationApiPort == port) return;
            SaveSetting(() => _settings.IntegrationApiPort = port, () =>
            {
                if (_integrationApi.IsRunning)
                {
                    StartIntegrationApi();
                }
            });
        }
    }

    public string IntegrationApiToken
    {
        get => _settings.IntegrationApiToken;
        set
        {
            if (_settings.IntegrationApiToken == value) return;
            SaveSetting(() => _settings.IntegrationApiToken = value ?? string.Empty, () =>
            {
                _integrationApi.Token = _settings.IntegrationApiToken;
            });
        }
    }

    public bool StatusRulesEnabled
    {
        get => _settings.StatusRulesEnabled;
        set
        {
            if (_settings.StatusRulesEnabled == value) return;
            SaveSetting(() => _settings.StatusRulesEnabled = value);
        }
    }

    public bool StatusRestorePrevious
    {
        get => _settings.StatusRestorePrevious;
        set
        {
            if (_settings.StatusRestorePrevious == value) return;
            SaveSetting(() => _settings.StatusRestorePrevious = value);
        }
    }

    // ------------------------------------------------------------- helper

    /// <summary>
    /// Two locations are the same world when their world ids match. An instance
    /// suffix (region, owner) is not part of the question.
    /// </summary>
    internal static bool SameWorld(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        static string WorldOf(string location)
        {
            var colon = location.IndexOf(':');
            return colon > 0 ? location[..colon] : location;
        }

        var leftWorld = WorldOf(left);
        return leftWorld.StartsWith("wrld_", StringComparison.Ordinal) &&
               string.Equals(leftWorld, WorldOf(right), StringComparison.OrdinalIgnoreCase);
    }

    private readonly record struct PresenceNote(bool Online, string Location, DateTimeOffset At);

    private void ShutdownDesktopFeatures()
    {
        _desktopTimer?.Stop();
        CloseCompactWindow();
        _toasts.CloseAll();
        _speech.Dispose();
        _webhook.Dispose();
        _integrationApi.Dispose();
    }
}

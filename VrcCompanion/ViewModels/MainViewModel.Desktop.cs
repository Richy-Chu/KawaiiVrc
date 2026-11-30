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
        _social.SelfUserId = CurrentUser?.Id ?? string.Empty;
        _social.OpenSessionWorldRequested += worldId => _ = OpenContinuityWorldAsync(worldId);

        // A row the log only knew an id for gets its picture and its world name from VRChat,
        // through the same reads the Recent Players page uses. A world that resolves is written
        // back to the history, so the name is not looked up again on the next refresh.
        _social.PersonImageLookup = async userId =>
            ImageUrlHelper.PersonThumbnailUrl(await _api.GetUserAsync(userId).ConfigureAwait(true));
        _social.WorldLookup = worldId => _api.GetWorldAsync(worldId);
        _social.WorldResolved = world => _instanceHistoryStore.UpdateLocationWorld(
            world.Id,
            world.Name,
            ImageUrlHelper.PickWorldThumbnailUrl(world.ThumbnailImageUrl, world.ImageUrl) ?? string.Empty,
            world.AuthorName);
        _pinnedWorlds.HasPinned = _settings.PinnedWorldIds.Count > 0;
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
        SelectSocialRangeCommand = Track(new RelayCommand<int>(days => SocialRangeDays = days));
        RefreshSocialCommand = Track(new RelayCommand(() =>
        {
            _social.SelfUserId = CurrentUser?.Id ?? string.Empty;
            _social.Refresh(force: true);
        }));
        RefreshPinnedWorldsCommand = Track(new RelayCommand(() => _ = RefreshPinnedWorldsAsync(force: true)));
        TogglePinnedWorldCommand = Track(new RelayCommand<WorldItem>(TogglePinnedWorld, world => world is not null));
        ExportMediaFavoritesCommand = Track(new AsyncRelayCommand(
            () => ExportMediaAsync(_favoriteMedia.ToList()),
            () => _favoriteMedia.Count > 0));
        SendMediaToDiscordCommand = Track(new AsyncRelayCommand(OpenMediaViewerToDiscordAsync, () => !IsBusy));
        OpenSocialPersonCommand = Track(new RelayCommand<SocialPersonRow>(OpenSocialPerson, row => row is not null));
        OpenSocialSessionPersonCommand = Track(new RelayCommand<SocialSessionPersonRow>(
            row =>
            {
                if (row is null || string.IsNullOrWhiteSpace(row.UserId))
                {
                    return;
                }

                OpenProfilePopup(row.UserId, row.Name, row.AvatarUrl);
            },
            row => row is not null && !string.IsNullOrWhiteSpace(row.UserId)));
        OpenSocialWorldCommand = Track(new AsyncRelayCommand<string>(id => OpenContinuityWorldAsync(id), id => !string.IsNullOrWhiteSpace(id)));
        PinWorldCommand = Track(new RelayCommand(PinWorldFromInput, () => !string.IsNullOrWhiteSpace(PinWorldInput)));
        BackupFriendsCommand = Track(new AsyncRelayCommand(BackupFriendsAsync, () => !IsBusy));
        RestoreFriendsCommand = Track(new AsyncRelayCommand(RestoreFriendsAsync, () => !IsBusy && !IsFriendsRestoreRunning));
        CancelFriendsRestoreCommand = Track(new RelayCommand(CancelFriendsRestore, () => IsFriendsRestoreRunning));
        BackupAvatarsCommand = Track(new AsyncRelayCommand(BackupAvatarsAsync, () => !IsBusy));
        RestoreFavoritesCommand = Track(new AsyncRelayCommand(RestoreFavoritesAsync, () => !IsBusy));
        BackupUploadedAvatarsCommand = Track(new AsyncRelayCommand(BackupUploadedAvatarsAsync, () => !IsBusy && !IsAvatarBackupRunning));
        OpenReuploadHelperCommand = Track(new RelayCommand(OpenReuploadHelper));
        CloseReuploadCommand = Track(new RelayCommand(() => IsReuploadOpen = false));
        NextReuploadCommand = Track(new RelayCommand(NextReupload, () => HasNextReupload));
        PreviousReuploadCommand = Track(new RelayCommand(PreviousReupload, () => HasPreviousReupload));
        LoadReuploadTargetsCommand = Track(new AsyncRelayCommand(LoadReuploadTargetsAsync, () => !IsReuploadUploading));
        ApplyAvatarUploadCommand = Track(new AsyncRelayCommand(RestoreAvatarAsync, () => CanApplyAvatarUpload));
        ChooseReuploadBundleCommand = Track(new RelayCommand(ChooseReuploadBundle));
        ChooseUbzigCommand = Track(new RelayCommand(ChooseUbzig));
        UploadBundleAsAvatarCommand = Track(new AsyncRelayCommand(UploadBundleAsAvatarAsync, () => CanUploadBundle));
        ChoosePublishBundleCommand = Track(new RelayCommand(ChoosePublishBundle));
        ChoosePublishBundlePictureCommand = Track(new RelayCommand(ChoosePublishBundlePicture));
        PublishBundleCommand = Track(new AsyncRelayCommand(PublishBundleAsAvatarAsync, () => CanPublishBundle));
        CancelPublishBundleCommand = Track(new RelayCommand(CancelPublishBundle, () => IsPublishUploading));
        SwitchReuploadAccountCommand = Track(new AsyncRelayCommand(
            SwitchReuploadAccountAsync, () => ShowReuploadSignIn && !IsReuploadSwitching));
        UseReuploadAccountCommand = Track(new RelayCommand<ReuploadAccountOption>(
            UseReuploadAccount, option => option is not null && !IsReuploadSwitching));
        UseReuploadSourceCommand = Track(new RelayCommand<ReuploadBackupOption>(
            UseReuploadSource, option => option is not null));
        CancelBundleUploadCommand = Track(new RelayCommand(CancelBundleUpload, () => IsBundleUploading));
        SaveCurrentBundleCommand = Track(new AsyncRelayCommand(SaveCurrentBundleAsync, () => !IsBundleUploading && CurrentReupload is not null));
        RestoreAllBundlesCommand = Track(new AsyncRelayCommand(RestoreAllBundlesAsync, () => !IsBundleUploading && !IsBusy && HasReuploadItems));
        CancelAvatarBackupCommand = Track(new RelayCommand(CancelAvatarBackup, () => IsAvatarBackupRunning));
        BackupFavoritesCommand = Track(new AsyncRelayCommand(BackupFavoritesAsync, () => !IsAvatarBackupRunning));
        RestoreSavedFavoritesCommand = Track(new AsyncRelayCommand(RestoreSavedFavoritesAsync, () => !IsAvatarBackupRunning));
        MarkReuploadedCommand = Track(new RelayCommand(MarkReuploaded, () => CurrentReupload is not null));
        CopyReuploadNameCommand = Track(new RelayCommand(CopyReuploadName, () => CurrentReupload is not null));
        OpenReuploadImageCommand = Track(new RelayCommand(OpenReuploadImage, () => !string.IsNullOrWhiteSpace(CurrentReupload?.ImagePath)));
        OpenAvatarBackupFolderCommand = Track(new RelayCommand(OpenAvatarBackupFolder));
        RefreshDataHealthCommand = Track(new RelayCommand(RefreshDataHealth));
        ChooseReuploadCustomPictureCommand = Track(new RelayCommand(ChooseReuploadCustomPicture));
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
    public RelayCommand<int> SelectSocialRangeCommand { get; private set; } = null!;
    public RelayCommand RefreshSocialCommand { get; private set; } = null!;
    public RelayCommand RefreshPinnedWorldsCommand { get; private set; } = null!;
    public RelayCommand<WorldItem> TogglePinnedWorldCommand { get; private set; } = null!;
    public AsyncRelayCommand ExportMediaFavoritesCommand { get; private set; } = null!;
    public AsyncRelayCommand SendMediaToDiscordCommand { get; private set; } = null!;
    public RelayCommand<SocialPersonRow> OpenSocialPersonCommand { get; private set; } = null!;
    public RelayCommand<SocialSessionPersonRow> OpenSocialSessionPersonCommand { get; private set; } = null!;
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
        _pinnedWorlds.HasPinned = true;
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

    /// <summary>
    /// The window tells the shell when its visible state changes. The sidebar is
    /// deliberately not closed here: a profile opened from a sidebar row shows the
    /// main window over it, and taking the sidebar away at that moment was the
    /// reason a click appeared to close it.
    /// </summary>
    public void SetMainWindowVisible(bool visible)
    {
    }

    /// <summary>Puts the sidebar back where it was left, inside the visible desktop.</summary>
    public void RestoreCompactBounds(Window window)
    {
        if (_settings.CompactWindowWidth is not > 0 || _settings.CompactWindowHeight is not > 0)
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            return;
        }

        var width = Math.Max(window.MinWidth, _settings.CompactWindowWidth ?? window.Width);
        var height = Math.Max(window.MinHeight, _settings.CompactWindowHeight ?? window.Height);
        var left = _settings.CompactWindowLeft ?? window.Left;
        var top = _settings.CompactWindowTop ?? window.Top;

        var virtualLeft = SystemParameters.VirtualScreenLeft;
        var virtualTop = SystemParameters.VirtualScreenTop;
        var virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
        var virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;

        // A monitor that was unplugged must not leave the window off screen.
        if (left + 80 > virtualRight || top + 60 > virtualBottom || left < virtualLeft - 20 || top < virtualTop - 20)
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            return;
        }

        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Width = width;
        window.Height = height;
        window.Left = left;
        window.Top = top;
    }

    /// <summary>Remembers the sidebar's bounds once it is closed, so the next open is where it was.</summary>
    public void SaveCompactBounds(Window window)
    {
        var bounds = window.RestoreBounds;
        if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        _settings.CompactWindowLeft = bounds.Left;
        _settings.CompactWindowTop = bounds.Top;
        _settings.CompactWindowWidth = bounds.Width;
        _settings.CompactWindowHeight = bounds.Height;
        _settingsStore.Save();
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
        // Panic is fired and forgotten (hotkey, tray, sidebar), so nothing in it
        // may throw: an escaping exception becomes an unobserved task exception,
        // which the finalizer rethrows and ends the process - that was the app
        // closing itself when VRChat refused the offline status.
        var gameCloseRequested = _settings.PanicCloseGame;
        var gameClosed = false;
        // Null means panic was not asked to change the status at all.
        string? statusNote = null;
        try
        {
            if (_settings.PanicStopChatbox && ChatboxViewModel is not null)
            {
                ChatboxViewModel.OscEnabled = false;
            }

            if (_settings.PanicStatusOffline && IsLoggedIn && CurrentUser is not null)
            {
                statusNote = await TryQuietStatusAsync().ConfigureAwait(true);
            }

            if (gameCloseRequested)
            {
                try
                {
                    gameClosed = await LaunchService.CloseGameAsync().ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"panic close VRChat: {ex}");
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"panic: {ex}");
            LifecycleLog.Write($"panic failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try
            {
                // "Close VRChat" means close VRChat, not the companion: the app and
                // the sidebar both stay exactly where they were. Only a panic with
                // that option off puts the window away (and then the sidebar goes
                // with it), because there is nothing else for panic to show.
                if (gameCloseRequested)
                {
                    ShowMainWindowRequested?.Invoke();
                }
                else
                {
                    CloseCompactWindow();
                    HideMainWindowRequested?.Invoke();
                }

                InfoMessage = PanicMessage(gameCloseRequested, gameClosed, statusNote);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"panic window: {ex}");
            }
        }
    }

    /// <summary>
    /// Puts the account into the quietest status it is allowed to use. VRChat
    /// reserves 'offline' for admins: an ordinary account is refused, and that
    /// refusal used to escape panic. Busy is the quiet status everyone can set.
    /// Returns a short note for the message.
    /// </summary>
    private async Task<string> TryQuietStatusAsync()
    {
        try
        {
            await _api.UpdateStatusAsync("offline", string.Empty).ConfigureAwait(true);
            ApplyStatus("offline");
            return string.Empty;
        }
        catch (VrcApiException ex) when (ex.StatusCode is 400 or 401 or 403)
        {
            Debug.WriteLine($"panic offline status: {ex.Message}");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"panic offline status: {ex}");
            return "your status could not be changed";
        }

        try
        {
            await _api.UpdateStatusAsync("busy", string.Empty).ConfigureAwait(true);
            ApplyStatus("busy");
            return "VRChat only allows offline for admins, so your status is busy";
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"panic busy status: {ex}");
            return "your status could not be changed";
        }
    }

    private void ApplyStatus(string status)
    {
        if (CurrentUser is null)
        {
            return;
        }

        CurrentUser.Status = status;
        CurrentUser.State = status;
        OnPropertyChanged(nameof(CurrentUser));
    }

    private static string PanicMessage(bool closeRequested, bool gameClosed, string? statusNote)
    {
        var status = statusNote is null
            ? string.Empty
            : string.IsNullOrEmpty(statusNote)
                ? "your status is offline"
                : statusNote;

        if (!closeRequested)
        {
            return status.Length == 0
                ? "Panic: the chatbox is stopped. The window is out of the way; press your hotkey to come back."
                : $"Panic: chatbox stopped and {status}. The window is out of the way; press your hotkey to come back.";
        }

        var game = gameClosed
            ? "VRChat is closed"
            : "VRChat did not close - it is still running";
        return status.Length == 0
            ? $"Panic: the chatbox is stopped and {game}."
            : $"Panic: the chatbox is stopped, {status} and {game}.";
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
            // The account can change while the app runs, so the "(you)" row is
            // decided from the session that is signed in now.
            _social.SelfUserId = CurrentUser?.Id ?? string.Empty;
            _social.SetActive(true);
        }

        if (string.Equals(key, "worlds", StringComparison.Ordinal))
        {
            _ = RefreshPinnedWorldsAsync(force: false);
        }

        if (string.Equals(key, "settings", StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(BackupStatusText));
            RefreshDataHealth();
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
            _pinnedWorlds.HasPinned = true;
            world.IsPinned = true;
            InfoMessage = $"{world.Name} is pinned. Its public instances and friends show on the Worlds page.";
            _ = RefreshPinnedWorldsAsync(force: true);
        }
    }

    private void UnpinWorld(string worldId)
    {
        _settings.PinnedWorldIds.RemoveAll(id => string.Equals(id, worldId, StringComparison.Ordinal));
        _settingsStore.Save();
        _pinnedWorlds.HasPinned = _settings.PinnedWorldIds.Count > 0;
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
        // the popup reads the record by id, so no list entry is needed. The window
        // is raised first in case it was behind something.
        OpenProfilePopup(row.UserId, row.Name, row.AvatarUrl);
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

    /// <summary>
    /// The Social range as a fixed list. A free-text box clipped its digits as
    /// soon as the window got narrow; a picker cannot.
    /// </summary>
    public IReadOnlyList<SocialRangeOption> SocialRangeOptions { get; } = new[]
    {
        new SocialRangeOption(7, "7 days"),
        new SocialRangeOption(30, "30 days"),
        new SocialRangeOption(90, "90 days"),
        new SocialRangeOption(365, "1 year"),
        new SocialRangeOption(0, "All time")
    };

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

    // ------------------------------------------------ friend/avatar backups

    /// <summary>The uploaded avatars on disk, walked one at a time by the re-upload popup.</summary>
    public ObservableCollection<UploadedAvatarItem> ReuploadItems { get; } = new();

    /// <summary>Every backup on this computer: the "restore from" picker.</summary>
    /// <summary>
    /// Every avatar backup on this computer, one row each with its own button. It used to be
    /// a dropdown, which needed a selection and a close to line up: the reader could open it,
    /// see the other backup listed and end up with the old one still chosen.
    /// </summary>
    public ObservableCollection<ReuploadBackupOption> ReuploadSources { get; } = new();

    /// <summary>Accounts a restore can be aimed at: the app's own saved sessions.</summary>
    public ObservableCollection<ReuploadAccountOption> ReuploadDestinations { get; } = new();

    private UploadedAvatarBackup? _reuploadBackup;
    private int _reuploadIndex;
    private bool _isReuploadOpen;
    private ReuploadBackupOption? _reuploadSource;
    private ReuploadAccountOption? _reuploadTarget;
    private string? _reuploadSessionForTarget;

    public bool IsReuploadOpen
    {
        get => _isReuploadOpen;
        private set => SetProperty(ref _isReuploadOpen, value);
    }

    /// <summary>
    /// The backup on screen. It can belong to any account this computer has a backup of,
    /// including one that can no longer be signed in to: the restore puts it back on the
    /// account chosen in <see cref="ReuploadTarget"/>, which is how the avatars of a lost
    /// account come back on a new or different one.
    /// </summary>
    public ReuploadBackupOption? ReuploadSource
    {
        get => _reuploadSource;
        set
        {
            if (SetProperty(ref _reuploadSource, value))
            {
                SyncReuploadSourceSelection();
                LoadReuploadBackupForSource();
            }
        }
    }

    /// <summary>Marks exactly one row as the one whose backup is on screen.</summary>
    private void SyncReuploadSourceSelection()
    {
        foreach (var option in ReuploadSources)
        {
            option.IsSelected = ReferenceEquals(option, _reuploadSource) ||
                                (option.AccountId.Length > 0 &&
                                 string.Equals(option.AccountId, _reuploadSource?.AccountId, StringComparison.Ordinal));
        }
    }

    /// <summary>One button per saved backup in step 1: it selects that backup and shows it.</summary>
    public RelayCommand<ReuploadBackupOption> UseReuploadSourceCommand { get; private set; } = null!;

    private void UseReuploadSource(ReuploadBackupOption? option)
    {
        if (option is null)
        {
            return;
        }

        ReuploadSource = option;
    }

    public bool HasReuploadBackups => ReuploadSources.Count > 0;

    /// <summary>Which backup is shown, in one line, and why it is still usable.</summary>
    public string ReuploadSourceText => ReuploadSources.Count == 0
        ? "This computer has no avatar backup yet. Sign in as an account you still have and back it up once; the backup stays here even if you lose that account."
        : ReuploadSource is null
            ? "Choose which saved backup to restore."
            : $"From {ReuploadSource.DisplayName}'s backup. Its files are on this computer, so restoring it needs nothing from that account.";

    public int ReuploadIndex
    {
        get => _reuploadIndex;
        private set
        {
            if (SetProperty(ref _reuploadIndex, value))
            {
                OnPropertyChanged(nameof(CurrentReupload));
                OnPropertyChanged(nameof(ReuploadPositionText));
                OnPropertyChanged(nameof(HasNextReupload));
                OnPropertyChanged(nameof(HasPreviousReupload));
                NextReuploadCommand.RaiseCanExecuteChanged();
                PreviousReuploadCommand.RaiseCanExecuteChanged();
                SaveCurrentBundleCommand.RaiseCanExecuteChanged();
                SyncReuploadBundle();
                MarkReuploadedCommand.RaiseCanExecuteChanged();
                CopyReuploadNameCommand.RaiseCanExecuteChanged();
                OpenReuploadImageCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public UploadedAvatarItem? CurrentReupload => ReuploadItems.Count == 0 || _reuploadIndex >= ReuploadItems.Count
        ? null
        : ReuploadItems[_reuploadIndex];

    public bool HasReuploadItems => ReuploadItems.Count > 0;

    public bool HasNextReupload => _reuploadIndex + 1 < ReuploadItems.Count;

    public bool HasPreviousReupload => _reuploadIndex > 0;

    public string ReuploadPositionText => ReuploadItems.Count == 0
        ? "Nothing saved yet"
        : $"{_reuploadIndex + 1} of {ReuploadItems.Count}";

    public string ReuploadSummaryText
    {
        get
        {
            if (_reuploadBackup is null)
            {
                return "Back up an account's uploaded avatars first; that saves each name and picture here, and it stays after that account is gone.";
            }

            var done = _reuploadBackup.Avatars.Count(item => item.Reuploaded);
            return $"{done:N0} of {_reuploadBackup.Avatars.Count:N0} marked as re-uploaded. Saved {_reuploadBackup.SavedAt.LocalDateTime:g}.";
        }
    }

    /// <summary>What the backup holds for the selected account, in one line.</summary>
    public string ReuploadBundleSummaryText
    {
        get
        {
            if (_reuploadBackup is null || _reuploadBackup.Avatars.Count == 0)
            {
                return "Nothing is saved in this backup.";
            }

            var from = string.IsNullOrWhiteSpace(_reuploadBackup.AccountName)
                ? "This backup"
                : $"{_reuploadBackup.AccountName}'s backup";
            var both = _reuploadBackup.BothPlatformCount;
            var bundles = _reuploadBackup.BundleCount;
            return $"{from}: {_reuploadBackup.Avatars.Count:N0} avatar(s) saved · {bundles:N0} with a bundle" +
                   (both > 0 ? $" · {both:N0} on both PC and Quest" : string.Empty) +
                   $" · saved {_reuploadBackup.SavedAt.LocalDateTime:g}";
        }
    }

    /// <summary>
    /// What a bulk restore will make and what it will leave out, said before it starts: an
    /// avatar without its own bundle, or without the saved picture a new avatar needs, cannot
    /// be restored, and finding that out after a run of 500 is too late.
    /// </summary>
    public string ReuploadRestorePlanText
    {
        get
        {
            if (_reuploadBackup is null || _reuploadBackup.Avatars.Count == 0)
            {
                return string.Empty;
            }

            var total = _reuploadBackup.Avatars.Count;
            var accountId = CurrentUser?.Id;
            var own = OwnAvatarSets();
            var ready = 0;
            var noBundle = 0;
            var noPicture = 0;
            var already = 0;
            foreach (var entry in _reuploadBackup.Avatars)
            {
                if (!entry.HasAnyBundle)
                {
                    noBundle++;
                }
                else if (string.IsNullOrWhiteSpace(entry.ImageFile) || !File.Exists(entry.ImageFile))
                {
                    noPicture++;
                }
                else if (entry.WasRestoredOn(accountId, _reuploadBackup.AccountId) &&
                         !RestoredCopyIsGone(entry, entry.Title, accountId, own))
                {
                    already++;
                }
                else
                {
                    ready++;
                }
            }

            var accountName = string.IsNullOrWhiteSpace(CurrentUser?.DisplayName)
                ? "this account"
                : CurrentUser!.DisplayName;
            if (ready == 0)
            {
                return already > 0
                    ? $"Nothing left for {accountName}: all {already:N0} avatar(s) that can be restored are already there. They stay in the backup, so pick another account in step 2, or use “Restore this avatar” to put one back again."
                    : $"Nothing can be restored yet: all {total:N0} of these avatars are missing a bundle or a picture. Open the backup folder to see what was saved.";
            }

            var skipped = new List<string>();
            if (noBundle > 0)
            {
                skipped.Add($"{noBundle:N0} with no bundle");
            }

            if (noPicture > 0)
            {
                skipped.Add($"{noPicture:N0} with no picture");
            }

            if (already > 0)
            {
                skipped.Add($"{already:N0} already on {accountName}");
            }

            var crossAccount = !string.IsNullOrWhiteSpace(_reuploadBackup.AccountId) &&
                               !string.Equals(_reuploadBackup.AccountId, accountId, StringComparison.Ordinal);
            return (skipped.Count == 0
                       ? $"Makes {ready:N0} new avatars on {accountName} - every saved avatar has a bundle and a picture."
                       : $"Makes {ready:N0} new avatars on {accountName} and skips {string.Join(", ", skipped)} of {total:N0}.") +
                   " They are made a few seconds apart so VRChat's upload rate limit is not hit." +
                   (crossAccount
                       ? " The bundles were built for the original avatars, so VRChat's security check can still refuse a copy: it names the avatar it came from."
                       : string.Empty);
        }
    }

    /// <summary>The favourite line in the helper.</summary>
    public string ReuploadFavoritesText
    {
        get
        {
            var count = _reuploadBackup?.Favorites.Count ?? 0;
            var from = string.IsNullOrWhiteSpace(_reuploadBackup?.AccountName)
                ? "this backup"
                : $"{_reuploadBackup!.AccountName}'s backup";
            return count == 0
                ? $"No favourite avatars saved in {from} yet."
                : $"{count:N0} favourite avatar(s) in {from} - a restore adds them to whichever account is signed in.";
        }
    }

    /// <summary>
    /// This popup is a restore, not a Unity checklist: it keeps each avatar's name, picture
    /// and bundle on this computer, and puts them back on whichever account is signed in.
    /// </summary>
    public string ReuploadNote => "A backup stays on this computer, so it can be restored onto any VRChat account you can sign in to - a different account, or a brand-new one if the old account is gone. Pick which backup it comes from, pick the account that should get it, then restore. Each avatar is created as a new one; nothing on that account is replaced.";

    /// <summary>The account's own avatars, as targets for a restored picture/name.</summary>
    public ObservableCollection<ReuploadTargetAvatar> ReuploadTargetAvatars { get; } = new();

    private ReuploadTargetAvatar? _reuploadTargetAvatar;
    private bool _isReuploadUploading;
    private bool _reuploadAlsoRename = true;
    private string _reuploadUploadStatus = string.Empty;

    public ReuploadTargetAvatar? ReuploadTargetAvatar
    {
        get => _reuploadTargetAvatar;
        set
        {
            if (SetProperty(ref _reuploadTargetAvatar, value))
            {
                OnPropertyChanged(nameof(HasReuploadTargetAvatar));
                ApplyAvatarUploadCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasReuploadTargetAvatar => ReuploadTargetAvatar is not null;

    /// <summary>Renaming is optional: the picture alone is often all that is missing.</summary>
    public bool ReuploadAlsoRename
    {
        get => _reuploadAlsoRename;
        set => SetProperty(ref _reuploadAlsoRename, value);
    }

    public bool IsReuploadUploading
    {
        get => _isReuploadUploading;
        private set
        {
            if (SetProperty(ref _isReuploadUploading, value))
            {
                OnPropertyChanged(nameof(CanApplyAvatarUpload));
                ApplyAvatarUploadCommand.RaiseCanExecuteChanged();
                LoadReuploadTargetsCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string ReuploadUploadStatus
    {
        get => _reuploadUploadStatus;
        private set => SetProperty(ref _reuploadUploadStatus, value);
    }

    public bool CanApplyAvatarUpload =>
        !IsReuploadUploading &&
        ReuploadAccountMatches &&
        ReuploadTargetAvatar is not null &&
        CurrentReupload is { HasImage: true };

    /// <summary>
    /// Loads the signed-in account's own avatars so the saved picture has somewhere
    /// to go. Only the current session can write, so another account means switching
    /// first; the list says what is actually reachable.
    /// </summary>
    private async Task LoadReuploadTargetsAsync()
    {
        if (CurrentUser is null)
        {
            ReuploadUploadStatus = "Sign in first: an avatar picture can only be changed on the account that owns it.";
            return;
        }

        IsReuploadUploading = true;
        ReuploadUploadStatus = "Reading your uploaded avatars…";
        try
        {
            var avatars = AvatarViewModel?.LoadedLibrary ?? Array.Empty<Avatar>();
            if (avatars.Count == 0)
            {
                avatars = await _api.GetOwnAvatarsAsync().ConfigureAwait(true);
            }

            ReuploadTargetAvatars.Clear();
            foreach (var avatar in avatars
                         .Where(avatar => !string.IsNullOrWhiteSpace(avatar.Id))
                         .OrderBy(avatar => avatar.DisplayName, StringComparer.OrdinalIgnoreCase))
            {
                ReuploadTargetAvatars.Add(new ReuploadTargetAvatar(
                    avatar.Id,
                    avatar.DisplayName,
                    avatar.DisplayImageUrl));
            }

            ReuploadTargetAvatar = ReuploadTargetAvatars.FirstOrDefault(target =>
                                        string.Equals(target.Id, CurrentReupload?.Id, StringComparison.Ordinal))
                                    ?? ReuploadTargetAvatars.FirstOrDefault();

            ReuploadUploadStatus = ReuploadTargetAvatars.Count == 0
                ? "This account has no uploaded avatars to restore onto yet."
                : $"Choose where the saved picture goes ({ReuploadTargetAvatars.Count:N0} of your avatars).";
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            ReuploadUploadStatus = "Could not read your uploaded avatars: " + ex.Message;
        }
        finally
        {
            IsReuploadUploading = false;
        }
    }

    /// <summary>
    /// Uploads the saved PNG to the chosen avatar and, when asked, puts the saved
    /// name back too. This is a real write to VRChat: the picture goes through
    /// file/image (tag avatarimage) and the avatar record is pointed at it.
    /// </summary>
    private async Task RestoreAvatarAsync()
    {
        var item = CurrentReupload;
        var target = ReuploadTargetAvatar;
        if (item is null || target is null)
        {
            return;
        }

        if (!ReuploadAccountMatches)
        {
            ReuploadUploadStatus = ReuploadTarget is null
                ? "Sign in first: a picture can only be changed by the account that owns the avatar."
                : $"Sign in as {ReuploadTarget.DisplayName} first: VRChat only lets the owning account change an avatar.";
            return;
        }

        if (!item.HasImage || !File.Exists(item.ImagePath))
        {
            ReuploadUploadStatus = "This saved avatar has no picture file. Back up again to download it.";
            return;
        }

        IsReuploadUploading = true;
        ReuploadUploadStatus = $"Uploading the picture to {target.Name}…";
        try
        {
            var uploaded = await _api.UploadAvatarImageAsync(target.Id, item.ImagePath).ConfigureAwait(true);
            if (!uploaded)
            {
                ReuploadUploadStatus = "VRChat refused the picture upload. Check you are signed in as its owner.";
                return;
            }

            if (ReuploadAlsoRename &&
                !string.IsNullOrWhiteSpace(item.Title) &&
                !string.Equals(item.Title, target.Name, StringComparison.Ordinal))
            {
                await _api.UpdateAvatarAsync(target.Id, name: item.Title).ConfigureAwait(true);
            }

            item.IsReuploaded = true;
            if (_reuploadBackup is not null)
            {
                AvatarBackupService.SetReuploaded(_reuploadBackup, item.Id, true);
            }

            ReuploadUploadStatus = $"Restored \"{item.Title}\" onto {target.Name}.";
            OnPropertyChanged(nameof(ReuploadSummaryText));
        }
        catch (VrcApiException ex)
        {
            ReuploadUploadStatus = ex.StatusCode switch
            {
                401 => "The session expired. Sign in again as the account that owns this avatar.",
                403 => "VRChat says you do not own that avatar, so its picture cannot be changed.",
                429 => "VRChat is throttling uploads. Wait a minute and try again.",
                _ => $"Upload failed ({ex.StatusCode}): {ex.Message}"
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            ReuploadUploadStatus = "Upload failed: " + ex.Message;
        }
        finally
        {
            IsReuploadUploading = false;
        }
    }

    // ------------------------------------------- restoring the avatar itself
    // The picture is only half of an avatar. VRChat's web API also accepts a bundle:
    // a file record, a BLAKE2b-256 signed version, its parts, then an avatar record.
    // That is how the community uploaders put an avatar on any account, and it is
    // what this does with the .vrca the reader picks.
    private string _reuploadBundlePath = string.Empty;
    private bool _reuploadBundlePublic;
    private bool _isBundleUploading;
    private string _reuploadBundleStatus = string.Empty;
    private CancellationTokenSource? _bundleUpload;
    private string _reuploadBundlePlatform = VrcFileUpload.PcPlatform;
    private string _reuploadBundleIdentityText = string.Empty;
    private bool _reuploadBundleIdentityIsWarning;
    private CancellationTokenSource? _bundleIdentityCheck;
    private readonly Dictionary<string, AvatarBundleIdentity> _bundleIdentityCache =
        new(StringComparer.OrdinalIgnoreCase);

    public string ReuploadBundlePath
    {
        get => _reuploadBundlePath;
        private set
        {
            if (SetProperty(ref _reuploadBundlePath, value))
            {
                OnPropertyChanged(nameof(HasReuploadBundle));
                OnPropertyChanged(nameof(ReuploadBundleText));
                OnPropertyChanged(nameof(ReuploadBundlePlatformText));
                OnPropertyChanged(nameof(CanUploadBundle));
                UploadBundleAsAvatarCommand.RaiseCanExecuteChanged();
                QueueBundleIdentityCheck();
            }
        }
    }

    public bool HasReuploadBundle =>
        !string.IsNullOrWhiteSpace(_reuploadBundlePath) && File.Exists(_reuploadBundlePath);

    public string ReuploadBundleText
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_reuploadBundlePath))
            {
                return "No bundle chosen yet.";
            }

            if (!File.Exists(_reuploadBundlePath))
            {
                return "That bundle file is gone; choose it again.";
            }

            var info = new FileInfo(_reuploadBundlePath);
            return $"{Path.GetFileName(_reuploadBundlePath)} · {info.Length / (1024d * 1024d):N1} MB";
        }
    }

    // ---------------------------------------- which avatar the 3D file was built for
    // VRChat bakes the avatar id into a bundle, so a file copied from an avatar still
    // carries that avatar's id. A restore makes a new avatar with a new id, and VRChat
    // refuses to load a bundle that names a different avatar as "Security checks failed",
    // which is exactly what a restored copy of another account's file does.

    /// <summary>The format the chosen .vrca is sent as; a file name is only a guess.</summary>
    public string ReuploadBundlePlatform
    {
        get => _reuploadBundlePlatform;
        private set
        {
            if (SetProperty(ref _reuploadBundlePlatform, value))
            {
                OnPropertyChanged(nameof(ReuploadBundleIsPc));
                OnPropertyChanged(nameof(ReuploadBundleIsQuest));
                OnPropertyChanged(nameof(ReuploadBundlePlatformText));
            }
        }
    }

    public bool ReuploadBundleIsPc
    {
        get => !VrcFileUpload.IsAndroidPlatform(_reuploadBundlePlatform);
        set
        {
            if (value)
            {
                ReuploadBundlePlatform = VrcFileUpload.PcPlatform;
            }
        }
    }

    public bool ReuploadBundleIsQuest
    {
        get => VrcFileUpload.IsAndroidPlatform(_reuploadBundlePlatform);
        set
        {
            if (value)
            {
                ReuploadBundlePlatform = VrcFileUpload.AndroidPlatform;
            }
        }
    }

    public string ReuploadBundlePlatformText
    {
        get
        {
            // Saving an avatar's bundles writes the PC and Quest files side by side, so a chosen
            // one brings its companion along: both are sent as one avatar, not two.
            if (HasReuploadBundle && AvatarBundleExport.CompanionBundlePath(_reuploadBundlePath) is not null)
            {
                return "Both builds will be sent as one avatar: the PC and Quest files saved side by side.";
            }

            return VrcFileUpload.IsAndroidPlatform(_reuploadBundlePlatform)
                ? "Sent to VRChat as a Quest (Android) build."
                : "Sent to VRChat as a PC (Windows) build.";
        }
    }

    /// <summary>What the chosen file says about the avatar it was built for.</summary>
    public string ReuploadBundleIdentityText
    {
        get => _reuploadBundleIdentityText;
        private set => SetProperty(ref _reuploadBundleIdentityText, value);
    }

    /// <summary>True when the file belongs to a different avatar, which VRChat will refuse.</summary>
    public bool ReuploadBundleIdentityIsWarning
    {
        get => _reuploadBundleIdentityIsWarning;
        private set => SetProperty(ref _reuploadBundleIdentityIsWarning, value);
    }

    /// <summary>Reads the chosen bundle off the UI thread and describes what it carries.</summary>
    private void QueueBundleIdentityCheck()
    {
        _bundleIdentityCheck?.Cancel();
        _bundleIdentityCheck?.Dispose();
        _bundleIdentityCheck = null;

        var path = _reuploadBundlePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            ReuploadBundleIdentityIsWarning = false;
            ReuploadBundleIdentityText = string.Empty;
            return;
        }

        ReuploadBundleIdentityIsWarning = false;
        ReuploadBundleIdentityText = "Reading the avatar id inside this 3D file…";
        var request = new CancellationTokenSource();
        _bundleIdentityCheck = request;
        _ = DescribeBundleIdentityAsync(path, CurrentReupload?.Id ?? string.Empty, request);
    }

    private async Task DescribeBundleIdentityAsync(string path, string expectedId, CancellationTokenSource request)
    {
        AvatarBundleIdentity identity;
        try
        {
            identity = await Task.Run(() => ReadBundleIdentity(path), request.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            // An unobserved task exception can end the process once it is finalized.
            identity = new AvatarBundleIdentity(null, null, ex.Message);
        }

        if (!ReferenceEquals(request, _bundleIdentityCheck) || request.IsCancellationRequested)
        {
            return;
        }

        ApplyBundleIdentity(identity, expectedId);
    }

    /// <summary>A file is read once per version of it; browsing back and forth is not a re-read.</summary>
    private AvatarBundleIdentity ReadBundleIdentity(string path)
    {
        var info = new FileInfo(path);
        var key = $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        lock (_bundleIdentityCache)
        {
            if (_bundleIdentityCache.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }

        var identity = AvatarBundleReader.Read(path);
        lock (_bundleIdentityCache)
        {
            if (_bundleIdentityCache.Count > 64)
            {
                _bundleIdentityCache.Clear();
            }

            _bundleIdentityCache[key] = identity;
        }

        return identity;
    }

    private void ApplyBundleIdentity(AvatarBundleIdentity identity, string expectedId)
    {
        if (string.IsNullOrWhiteSpace(identity.AvatarId))
        {
            ReuploadBundleIdentityIsWarning = false;
            ReuploadBundleIdentityText =
                "The avatar id inside this 3D file could not be read: " + identity.Note +
                " The file is uploaded as it is, so VRChat may still refuse it as a copy of another avatar.";
            return;
        }

        if (!string.IsNullOrWhiteSpace(expectedId) &&
            !string.Equals(identity.AvatarId, expectedId, StringComparison.OrdinalIgnoreCase))
        {
            ReuploadBundleIdentityIsWarning = true;
            ReuploadBundleIdentityText =
                $"This 3D file was built for {identity.AvatarId}, not for this saved avatar ({expectedId}). " +
                "The restore writes the new avatar's id into the file before uploading, so this may still work - " +
                "but check that this is the file you meant to restore.";
            return;
        }

        ReuploadBundleIdentityIsWarning = false;
        ReuploadBundleIdentityText = string.IsNullOrWhiteSpace(expectedId)
            ? $"This 3D file carries {identity.AvatarId}, the id of the avatar it was built for."
            : $"This 3D file carries {identity.AvatarId}, the id of the avatar it was built for, and that matches this saved avatar. " +
              "A restored copy is a new avatar, so the restore writes that new id into the file before uploading it.";
    }

    // ------------------------------------------ a new name or picture for one restore
    // The saved name and picture are the way back to the same avatar. A reader who wants a
    // new route can replace either one, or both, and the box below shows what will be sent.

    private bool _reuploadUseCustomName;
    private string _reuploadCustomName = string.Empty;
    private bool _reuploadUseCustomPicture;
    private string _reuploadCustomPicturePath = string.Empty;

    /// <summary>Restore under a typed name instead of the one the backup saved.</summary>
    public bool ReuploadUseCustomName
    {
        get => _reuploadUseCustomName;
        set
        {
            if (!SetProperty(ref _reuploadUseCustomName, value))
            {
                return;
            }

            if (value && string.IsNullOrWhiteSpace(_reuploadCustomName))
            {
                _reuploadCustomName = CurrentReupload?.Title ?? string.Empty;
                OnPropertyChanged(nameof(ReuploadCustomName));
            }

            OnPropertyChanged(nameof(ReuploadRestoreNameText));
        }
    }

    /// <summary>What the name box holds; the sanitiser runs when the restore is pressed.</summary>
    public string ReuploadCustomName
    {
        get => _reuploadCustomName;
        set
        {
            if (SetProperty(ref _reuploadCustomName, value))
            {
                OnPropertyChanged(nameof(ReuploadRestoreNameText));
            }
        }
    }

    /// <summary>The name that is actually sent, after trimming and the length cap.</summary>
    public string ReuploadRestoreNameText =>
        $"Uploads as \"{RestoreName}\".";

    /// <summary>Restore with a picture from this computer instead of the saved one.</summary>
    public bool ReuploadUseCustomPicture
    {
        get => _reuploadUseCustomPicture;
        set
        {
            if (!SetProperty(ref _reuploadUseCustomPicture, value))
            {
                return;
            }

            OnPropertyChanged(nameof(ReuploadCustomPictureText));
            OnPropertyChanged(nameof(CanUploadBundle));
            UploadBundleAsAvatarCommand.RaiseCanExecuteChanged();
        }
    }

    public bool HasReuploadCustomPicture =>
        !string.IsNullOrWhiteSpace(_reuploadCustomPicturePath) && File.Exists(_reuploadCustomPicturePath);

    public string ReuploadCustomPicturePath
    {
        get => _reuploadCustomPicturePath;
        private set
        {
            if (SetProperty(ref _reuploadCustomPicturePath, value))
            {
                OnPropertyChanged(nameof(HasReuploadCustomPicture));
                OnPropertyChanged(nameof(ReuploadCustomPictureText));
                OnPropertyChanged(nameof(CanUploadBundle));
                UploadBundleAsAvatarCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string ReuploadCustomPictureText
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_reuploadCustomPicturePath))
            {
                return "No picture chosen yet - the saved one is used.";
            }

            if (!File.Exists(_reuploadCustomPicturePath))
            {
                return "That picture file is gone; choose it again.";
            }

            var info = new FileInfo(_reuploadCustomPicturePath);
            return $"{Path.GetFileName(_reuploadCustomPicturePath)} · {info.Length / (1024d * 1024d):N1} MB";
        }
    }

    /// <summary>The picture a restore uploads: the chosen file, else the one saved with the avatar.</summary>
    private string RestoreImagePath =>
        ReuploadUseCustomPicture && HasReuploadCustomPicture
            ? _reuploadCustomPicturePath
            : CurrentReupload?.ImagePath ?? string.Empty;

    private bool HasRestoreImage =>
        !string.IsNullOrWhiteSpace(RestoreImagePath) && File.Exists(RestoreImagePath);

    /// <summary>The name a restore sends: the typed one, else the saved one, always cleaned.</summary>
    private string RestoreName =>
        ReuploadUseCustomName && !string.IsNullOrWhiteSpace(_reuploadCustomName)
            ? VrcFileUpload.SanitizeAvatarName(_reuploadCustomName)
            : VrcFileUpload.SanitizeAvatarName(CurrentReupload?.Title);

    private void ChooseReuploadCustomPicture()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose the picture this restore uploads",
            Filter = "Pictures (*.png;*.jpg;*.jpeg;*.webp)|*.png;*.jpg;*.jpeg;*.webp|All files (*.*)|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog() == true)
        {
            ReuploadCustomPicturePath = dialog.FileName;
            ReuploadUseCustomPicture = true;
            ReuploadBundleStatus = HasRestoreImage
                ? "Ready: the restore uses the picture you chose."
                : "Choose a picture file that still exists.";
        }
    }

    /// <summary>Private by default: a new avatar does not have to be listed to be worn.</summary>
    public bool ReuploadBundlePublic
    {
        get => _reuploadBundlePublic;
        set => SetProperty(ref _reuploadBundlePublic, value);
    }

    public bool IsBundleUploading
    {
        get => _isBundleUploading;
        private set
        {
            if (SetProperty(ref _isBundleUploading, value))
            {
                OnPropertyChanged(nameof(CanUploadBundle));
                UploadBundleAsAvatarCommand.RaiseCanExecuteChanged();
                CancelBundleUploadCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string ReuploadBundleStatus
    {
        get => _reuploadBundleStatus;
        private set => SetProperty(ref _reuploadBundleStatus, value);
    }

    public bool CanUploadBundle =>
        !IsBundleUploading &&
        ReuploadAccountMatches &&
        HasReuploadBundle &&
        HasRestoreImage;

    private void ChooseReuploadBundle()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose the avatar bundle",
            Filter = "VRChat avatar bundle (*.vrca)|*.vrca|All files (*.*)|*.*",
            CheckFileExists = true
        };

        var folder = string.IsNullOrWhiteSpace(CurrentReupload?.ImagePath)
            ? null
            : Path.GetDirectoryName(CurrentReupload!.ImagePath);
        if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
        {
            dialog.InitialDirectory = folder;
        }

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        ReuploadBundlePath = dialog.FileName;
        ReuploadBundlePlatform = VrcFileUpload.PlatformForBundleFile(
            dialog.FileName, _reuploadBundlePlatform);
        ReuploadBundleStatus = ReuploadAccountMatches
            ? "Ready. The bundle is uploaded to the signed-in account and becomes a new avatar."
            : ReuploadTarget is null
                ? "Sign in first: the avatar is created on the signed-in account."
                : $"Sign in as {ReuploadTarget.DisplayName} before uploading: the avatar is created on the signed-in account.";
    }

    private void CancelBundleUpload()
    {
        _bundleUpload?.Cancel();
        ReuploadBundleStatus = "Cancelling…";
    }

    /// <summary>A saved bundle is the one thing a restore cannot invent, so it is chosen for the reader.</summary>
    private void SyncReuploadBundle()
    {
        var item = CurrentReupload;
        ReuploadBundlePath = item switch
        {
            { HasBundle: true } => item.BundlePath,
            { HasQuestBundle: true } => item.QuestBundlePath,
            _ => string.Empty
        };

        // The slot a saved bundle came from says which platform it is; a file name is
        // only a fallback, and a hand-picked file keeps the choice the reader made.
        if (item is not null)
        {
            ReuploadBundlePlatform = item switch
            {
                { HasBundle: true } => VrcFileUpload.PlatformForBundleFile(
                    item.BundlePath, VrcFileUpload.PcPlatform),
                { HasQuestBundle: true } => VrcFileUpload.PlatformForBundleFile(
                    item.QuestBundlePath, VrcFileUpload.AndroidPlatform),
                _ => _reuploadBundlePlatform
            };
        }

        // The name box starts from the avatar on screen, so a custom name never carries
        // over from the previous one.
        if (ReuploadUseCustomName)
        {
            ReuploadCustomName = item?.Title ?? string.Empty;
        }

        OnPropertyChanged(nameof(ReuploadRestoreNameText));
    }

    /// <summary>Every real bundle of an avatar: the PC one, the Quest one, or both.</summary>
    private static IEnumerable<AvatarUnityPackage> BundlesOf(Avatar avatar) =>
        avatar.UnityPackages.Where(package =>
            !package.IsImpostor &&
            !string.Equals(package.ScanStatus, "failed", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(package.AssetUrl) &&
            (VrcFileUpload.IsPcPlatform(package.Platform) || VrcFileUpload.IsAndroidPlatform(package.Platform)));

    /// <summary>One bundle of one saved avatar that still has to come down.</summary>
    private sealed record BundleJob(
        UploadedAvatarSnapshot Entry,
        string Platform,
        string AssetUrl,
        string UnityVersion,
        string Path,
        string Name);

    /// <summary>
    /// Every bundle the backup does not have yet, PC and Quest, with the readable name
    /// the file gets. Bundles already on disk are left alone, so a second run only
    /// downloads what is new and a cancelled run continues where it stopped.
    /// </summary>
    private List<BundleJob> BundleJobs(
        UploadedAvatarBackup backup,
        IReadOnlyList<Avatar> avatars,
        string accountName)
    {
        var jobs = new List<BundleJob>();
        foreach (var avatar in avatars)
        {
            var entry = backup.Avatars.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, avatar.Id, StringComparison.Ordinal));
            if (entry is null)
            {
                continue;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var package in BundlesOf(avatar))
            {
                var isPc = VrcFileUpload.IsPcPlatform(package.Platform);
                var platform = isPc ? VrcFileUpload.PcPlatform : VrcFileUpload.AndroidPlatform;
                if (!seen.Add(platform))
                {
                    continue;
                }

                if (isPc ? entry.HasBundle : entry.HasQuestBundle)
                {
                    continue;
                }

                var path = AvatarBackupService.ResolveBundlePath(backup, entry, platform, accountName);
                jobs.Add(new BundleJob(
                    entry,
                    platform,
                    package.AssetUrl!,
                    string.IsNullOrWhiteSpace(package.UnityVersion)
                        ? VrcFileUpload.DefaultUnityVersion
                        : package.UnityVersion,
                    path,
                    entry.Title));
            }
        }

        return jobs;
    }

    /// <summary>
    /// Downloads this avatar's own bundle into the backup folder. VRChat serves it only
    /// to the account that owns the avatar, which is why this is per avatar and says so
    /// when it is refused.
    /// </summary>
    private async Task SaveCurrentBundleAsync()
    {
        var item = CurrentReupload;
        if (item is null)
        {
            return;
        }

        if (_reuploadBackup is null)
        {
            ReuploadBundleStatus = "Open the helper from a saved account first.";
            return;
        }

        var entry = _reuploadBackup.Avatars.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, item.Id, StringComparison.Ordinal));
        if (entry is null)
        {
            ReuploadBundleStatus = "This avatar is not in the saved list any more. Run the backup again.";
            return;
        }

        IsBundleUploading = true;
        ReuploadBundleStatus = "Reading the avatar record…";
        try
        {
            var avatar = (AvatarViewModel?.LoadedLibrary ?? Array.Empty<Avatar>())
                .FirstOrDefault(candidate => string.Equals(candidate.Id, item.Id, StringComparison.Ordinal));
            avatar ??= await _api.GetAvatarAsync(item.Id).ConfigureAwait(true);

            var packages = avatar is null ? new List<AvatarUnityPackage>() : BundlesOf(avatar).ToList();
            if (avatar is null || packages.Count == 0)
            {
                ReuploadBundleStatus = "VRChat did not report a bundle for this avatar - it may be an impostor or a removed upload.";
                return;
            }

            var saved = 0;
            long totalBytes = 0;
            foreach (var package in packages)
            {
                var isPc = VrcFileUpload.IsPcPlatform(package.Platform);
                if (isPc ? entry.HasBundle : entry.HasQuestBundle)
                {
                    continue;
                }

                var platform = isPc ? VrcFileUpload.PcPlatform : VrcFileUpload.AndroidPlatform;
                var label = VrcFileUpload.PlatformLabel(platform);
                ReuploadBundleStatus = $"Downloading the {label} bundle…";
                var path = AvatarBackupService.ResolveBundlePath(
                    _reuploadBackup, entry, platform, CurrentUser?.DisplayName ?? string.Empty);
                var bytes = await _api.DownloadAvatarBundleAsync(package.AssetUrl!, path).ConfigureAwait(true);

                AvatarBackupService.SetBundle(
                    _reuploadBackup, entry.Id, path, platform, package.UnityVersion, writeIndex: false);
                if (isPc)
                {
                    item.BundlePath = path;
                    item.BundleBytes = bytes;
                    item.BundlePlatform = "PC";
                    item.UnityVersion = package.UnityVersion;
                }
                else
                {
                    item.QuestBundlePath = path;
                    item.QuestBundleBytes = bytes;
                    item.QuestUnityVersion = package.UnityVersion;
                }

                saved++;
                totalBytes += bytes;
            }

            AvatarBackupService.Save(_reuploadBackup);
            SyncReuploadBundle();
            ReuploadBundleStatus = saved == 0
                ? $"Both bundles were already saved ({entry.BundleText})."
                : $"Saved {saved:N0} bundle(s), {totalBytes / (1024d * 1024d):N1} MB ({entry.BundleText}). Restoring now puts it back on both platforms.";
        }
        catch (VrcApiException ex)
        {
            var owner = _reuploadBackup is { AccountName.Length: > 0 } source ? source.AccountName : "its owner";
            ReuploadBundleStatus = ex.StatusCode switch
            {
                401 => "The session expired. Sign in again as the account that owns this avatar.",
                403 or 404 => $"VRChat only serves an avatar's bundle to the account that owns it. Sign in as {owner} to save this one - every bundle already saved can still be restored.",
                _ => $"The bundle was not saved ({ex.StatusCode}): {ex.Message}"
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or TaskCanceledException)
        {
            ReuploadBundleStatus = "The bundle was not saved: " + ex.Message;
        }
        finally
        {
            IsBundleUploading = false;
        }
    }

    /// <summary>
    /// Restores every saved avatar that has a bundle in one run: each is uploaded to the
    /// signed-in account as a new avatar with its saved name and picture.
    /// </summary>
    private async Task RestoreAllBundlesAsync()
    {
        EnsureReuploadBackupLoaded();
        if (_reuploadBackup is null)
        {
            BackupStatusText = "Run “Back up uploaded avatars” first: the bundles it saves are what this restores, and they stay after that account is gone.";
            return;
        }

        if (!ReuploadAccountMatches)
        {
            BackupStatusText = ReuploadTarget is null
                ? "Sign in first: avatars are created on the signed-in account."
                : $"Sign in as {ReuploadTarget.DisplayName} first: avatars are created on the signed-in account.";
            return;
        }

        // An avatar already created on this account is skipped, not hidden: the backup
        // keeps it, so another account can still receive it, while a rerun on this one
        // does not make a second copy of every avatar and flood the account.
        var targetAccountId = CurrentUser?.Id ?? string.Empty;
        var own = OwnAvatarSets();
        var pending = new List<UploadedAvatarSnapshot>();
        var alreadyHere = 0;
        foreach (var entry in _reuploadBackup.Avatars)
        {
            if (!entry.HasAnyBundle)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(entry.ImageFile) || !File.Exists(entry.ImageFile))
            {
                continue;
            }

            // A copy deleted on VRChat's website or in the game cannot clear the backup's own
            // note, so a note alone must not keep an avatar out of the run for ever.
            if (entry.WasRestoredOn(targetAccountId, _reuploadBackup.AccountId) &&
                !RestoredCopyIsGone(entry, entry.Title, targetAccountId, own))
            {
                alreadyHere++;
                continue;
            }

            pending.Add(entry);
        }

        if (pending.Count == 0)
        {
            BackupStatusText = alreadyHere > 0
                ? $"All {alreadyHere:N0} saved avatar(s) are already on {CurrentUser?.DisplayName}. Use “Restore this avatar” to put one back again on purpose."
                : "No saved bundles with a picture yet. Run “Back up uploaded avatars” and try again.";
            return;
        }

        _bundleUpload = new CancellationTokenSource();
        IsBundleUploading = true;
        var restored = 0;
        var failed = 0;
        var bothPlatforms = 0;
        var throttled = false;
        try
        {
            for (var index = 0; index < pending.Count; index++)
            {
                var entry = pending[index];
                var name = string.IsNullOrWhiteSpace(entry.Title) ? "Restored avatar" : entry.Title;
                _bundleUpload.Token.ThrowIfCancellationRequested();
                if (index > 0)
                {
                    // VRChat throttles a burst of avatar creations. Pacing the run is what
                    // keeps a long restore from being cut off halfway through.
                    await Task.Delay(TimeSpan.FromSeconds(2.5), _bundleUpload.Token).ConfigureAwait(true);
                }

                BackupStatusText = $"Restoring {name} ({index + 1:N0} of {pending.Count:N0})…";
                ReuploadBundleStatus = BackupStatusText;
                try
                {
                    // Both builds are sent as one avatar: VRChat keeps one record with a
                    // bundle per platform, so PC and Quest see the same restored avatar.
                    var primary = entry.HasBundle ? entry.BundlePath : entry.QuestBundlePath;
                    var primaryPlatform = VrcFileUpload.PlatformForBundleFile(
                        primary,
                        entry.HasBundle ? VrcFileUpload.PcPlatform : VrcFileUpload.AndroidPlatform);
                    var quest = VrcFileUpload.IsAndroidPlatform(primaryPlatform) || !entry.HasQuestBundle
                        ? null
                        : entry.QuestBundlePath;
                    var created = await _api.UploadAvatarBundleAsync(
                        primary,
                        entry.ImageFile,
                        name,
                        "private",
                        progress: null,
                        _bundleUpload.Token,
                        quest,
                        entry.UnityVersion,
                        entry.QuestUnityVersion,
                        primaryPlatform).ConfigureAwait(true);
                    AvatarBackupService.MarkRestoredOn(
                        _reuploadBackup, entry.Id, targetAccountId, created.AvatarId, writeIndex: false);
                    restored++;
                    if (quest is not null)
                    {
                        bothPlatforms++;
                    }
                }
                catch (VrcApiException ex)
                {
                    failed++;
                    ReuploadBundleStatus = ex.StatusCode switch
                    {
                        401 => "The session expired. Sign in again and restore.",
                        // VRChat's own words, never a guess: the same status covers a refused
                        // storage part, a refused picture and a refused avatar record.
                        403 => $"VRChat would not create {name} (403): {ex.Message}",
                        429 => "VRChat is throttling uploads. The run stops here so it does not make it worse; the avatars already made stay and the rest are kept in the backup.",
                        _ => $"{name} failed ({ex.StatusCode}): {ex.Message}"
                    };
                    if (ex.StatusCode == 429)
                    {
                        throttled = true;
                        break;
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or FileNotFoundException)
                {
                    failed++;
                    ReuploadBundleStatus = $"{name} failed: {ex.Message}";
                }
            }

            RefreshReuploadItems();
            await ReloadAvatarLibraryAfterRestoreAsync();
            var both = bothPlatforms > 0 ? $" {bothPlatforms:N0} of them on both PC and Quest at once." : string.Empty;
            var skipped = alreadyHere > 0 ? $" {alreadyHere:N0} already on this account were skipped." : string.Empty;
            var from = string.IsNullOrWhiteSpace(_reuploadBackup.AccountName)
                ? "the saved backup"
                : $"{_reuploadBackup.AccountName}'s backup";
            BackupStatusText = throttled
                ? $"Restored {restored:N0} avatar(s) from {from} onto {CurrentUser?.DisplayName}. VRChat began throttling, so the run stopped; press Restore again in a few minutes and it continues with what is left.{skipped}"
                : failed == 0
                    ? $"Restored {restored:N0} avatar(s) from {from} onto {CurrentUser?.DisplayName}.{both}{skipped}"
                    : $"Restored {restored:N0} of {pending.Count:N0} avatar(s) from {from}; {failed:N0} failed. {ReuploadBundleStatus}{skipped}";
        }
        catch (OperationCanceledException)
        {
            BackupStatusText = $"Restore cancelled. {restored:N0} avatar(s) were already created.";
        }
        finally
        {
            // One write for the whole run; the marks were made without a write each.
            if (_reuploadBackup is not null)
            {
                AvatarBackupService.Save(_reuploadBackup);
            }

            _bundleUpload?.Dispose();
            _bundleUpload = null;
            IsBundleUploading = false;
        }
    }

    /// <summary>
    /// Uploads the chosen .vrca as a brand-new avatar on this account: file record,
    /// signed version, parts, then the avatar record with the saved name and picture.
    /// </summary>
    private async Task UploadBundleAsAvatarAsync()
    {
        var item = CurrentReupload;
        if (item is null || !HasReuploadBundle)
        {
            return;
        }

        if (!ReuploadAccountMatches)
        {
            ReuploadBundleStatus = ReuploadTarget is null
                ? "Sign in first: the avatar is created on the signed-in account."
                : $"Sign in as {ReuploadTarget.DisplayName} first: the avatar is created on the signed-in account.";
            return;
        }

        if (!HasRestoreImage)
        {
            ReuploadBundleStatus = ReuploadUseCustomPicture && !string.IsNullOrWhiteSpace(_reuploadCustomPicturePath)
                ? "That custom picture is gone; choose it again."
                : "A new avatar needs a picture. This saved one has none, so choose a custom picture first.";
            return;
        }

        var name = RestoreName;
        var imagePath = RestoreImagePath;

        // The platform is the reader's own choice (PC or Quest), defaulted from the file name
        // and the slot the bundle was saved in, and a pair a save wrote side by side goes up as
        // one avatar on both platforms - the same shape a publish uses.
        var (bundle, questBundle, primaryPlatform) = VrcFileUpload.PairBundlePlatforms(
            ReuploadBundlePath,
            item.HasQuestBundle ? item.QuestBundlePath : null,
            _reuploadBundlePlatform,
            item.HasBundle ? VrcFileUpload.PcPlatform : VrcFileUpload.AndroidPlatform);

        // A restore pressed twice made two avatars with the same name on the account, which
        // looks like a bug in the app. The backup remembers which accounts this avatar was
        // already created on, and the library catches one restored before that was recorded.
        var saved = _reuploadBackup?.Avatars.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, item.Id, StringComparison.Ordinal));
        var alreadyHere = saved?.WasRestoredOn(CurrentUser?.Id, _reuploadBackup?.AccountId) == true;
        if (alreadyHere && saved is not null &&
            RestoredCopyIsGone(saved, name, CurrentUser?.Id, OwnAvatarSets()))
        {
            // The copy was deleted outside this app (the website, the game, or before the
            // delete-clears-the-note change). Forget it: the account is the truth, and a
            // restore of a deleted avatar is exactly what the reader is asking for.
            if (_reuploadBackup is not null && !string.IsNullOrWhiteSpace(CurrentUser?.Id))
            {
                AvatarBackupService.ClearRestoredOn(_reuploadBackup, saved.Id, CurrentUser.Id);
            }

            alreadyHere = false;
            OnPropertyChanged(nameof(ReuploadRestorePlanText));
        }

        if (!ReuploadAllowDuplicate && (alreadyHere || AccountHasAvatarNamed(name)))
        {
            ReuploadBundleStatus = alreadyHere
                ? $"\"{item.Title}\" was already restored on {ReuploadTarget?.DisplayName ?? "this account"}. " +
                  "Tick \"Add another copy\" below to make a second one."
                : $"{ReuploadTarget?.DisplayName ?? "This account"} already has an avatar called \"{name}\". " +
                  "Restoring now would make a second copy. Tick \"Add another copy\" below to do that, or type a different name above.";
            return;
        }

        IsBundleUploading = true;
        _bundleUpload = new CancellationTokenSource();
        ReuploadBundleStatus = "Preparing the bundle…";
        var progress = new Progress<string>(text => ReuploadBundleStatus = text);
        try
        {
            var result = await _api.UploadAvatarBundleAsync(
                bundle,
                imagePath,
                name,
                ReuploadBundlePublic ? "public" : "private",
                progress,
                _bundleUpload.Token,
                questBundle,
                item.UnityVersion,
                item.QuestUnityVersion,
                primaryPlatform);

            item.IsReuploaded = true;
            if (_reuploadBackup is not null && !string.IsNullOrWhiteSpace(CurrentUser?.Id))
            {
                AvatarBackupService.MarkRestoredOn(
                    _reuploadBackup, item.Id, CurrentUser.Id, result.AvatarId);
            }

            await ReloadAvatarLibraryAfterRestoreAsync();

            const string stays = " It stays in this backup, so it can be restored onto another account too.";

            if (!string.IsNullOrWhiteSpace(result.AvatarId))
            {
                var target = new ReuploadTargetAvatar(result.AvatarId, name, item.ImagePath);
                ReuploadTargetAvatars.Insert(0, target);
                ReuploadTargetAvatar = target;
                ReuploadBundleStatus = $"Uploaded \"{name}\" as a new avatar: {result.AvatarId}.{stays}";
            }
            else
            {
                ReuploadBundleStatus = $"Uploaded \"{name}\". Reload your avatars to see the new one.{stays}";
            }

            OnPropertyChanged(nameof(ReuploadSummaryText));
        }
        catch (OperationCanceledException)
        {
            ReuploadBundleStatus = "Upload cancelled. Nothing was added to the account.";
        }
        catch (Exception ex) when (ex is VrcApiException or HttpRequestException or IOException or InvalidOperationException or FileNotFoundException)
        {
            ReuploadBundleStatus = VrcFileUpload.UploadFailureText(ex);
        }
        finally
        {
            _bundleUpload?.Dispose();
            _bundleUpload = null;
            IsBundleUploading = false;
        }
    }

    // ------------------------------- publishing one .vrca with no saved avatar behind it
    // Every step above starts from a saved avatar, because that is what carries the name and
    // the picture an avatar record needs. A bundle that came from somewhere else - a Unity
    // project's build, a file a friend sent - has neither, so it is published from its own
    // card: the reader types the name and picks the picture, and no backup is read at all.

    private string _publishBundlePath = string.Empty;
    private string _publishBundleName = string.Empty;
    private string _publishBundlePicturePath = string.Empty;
    private string _publishBundlePlatform = VrcFileUpload.PcPlatform;
    private bool _publishBundlePublic;
    private bool _publishBundleAllowDuplicate;
    private bool _isPublishUploading;
    private string _publishBundleStatus = string.Empty;
    private string _publishBundleIdentityText = string.Empty;
    private bool _publishBundleIdentityIsWarning;
    private CancellationTokenSource? _publishUpload;
    private CancellationTokenSource? _publishIdentityCheck;

    public string PublishBundlePath
    {
        get => _publishBundlePath;
        private set
        {
            if (SetProperty(ref _publishBundlePath, value))
            {
                OnPropertyChanged(nameof(HasPublishBundle));
                OnPropertyChanged(nameof(PublishBundleText));
                OnPropertyChanged(nameof(PublishBundleSendNameText));
                OnPropertyChanged(nameof(PublishBundlePlatformText));
                OnPropertyChanged(nameof(CanPublishBundle));
                PublishBundleCommand.RaiseCanExecuteChanged();
                QueuePublishBundleIdentityCheck();
            }
        }
    }

    public bool HasPublishBundle =>
        !string.IsNullOrWhiteSpace(_publishBundlePath) && File.Exists(_publishBundlePath);

    public string PublishBundleText
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_publishBundlePath))
            {
                return "No .vrca chosen yet.";
            }

            if (!File.Exists(_publishBundlePath))
            {
                return "That bundle file is gone; choose it again.";
            }

            var info = new FileInfo(_publishBundlePath);
            return $"{Path.GetFileName(_publishBundlePath)} · {info.Length / (1024d * 1024d):N1} MB";
        }
    }

    /// <summary>The name the new avatar is listed with, typed by the reader.</summary>
    public string PublishBundleName
    {
        get => _publishBundleName;
        set
        {
            if (SetProperty(ref _publishBundleName, value))
            {
                OnPropertyChanged(nameof(PublishBundleSendNameText));
            }
        }
    }

    /// <summary>The name actually sent, cleaned the same way a restore's name is.</summary>
    private string PublishBundleSendName =>
        VrcFileUpload.SanitizeAvatarName(
            string.IsNullOrWhiteSpace(_publishBundleName)
                ? NameFromBundleFile(_publishBundlePath)
                : _publishBundleName);

    public string PublishBundleSendNameText =>
        string.IsNullOrWhiteSpace(_publishBundleName) && string.IsNullOrWhiteSpace(_publishBundlePath)
            ? "Choose a .vrca or type a name."
            : $"Publishes as \"{PublishBundleSendName}\".";

    /// <summary>The picture the avatar is listed with; a record cannot be made without one.</summary>
    public string PublishBundlePicturePath
    {
        get => _publishBundlePicturePath;
        private set
        {
            if (SetProperty(ref _publishBundlePicturePath, value))
            {
                OnPropertyChanged(nameof(HasPublishBundlePicture));
                OnPropertyChanged(nameof(PublishBundlePictureText));
                OnPropertyChanged(nameof(CanPublishBundle));
                PublishBundleCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasPublishBundlePicture =>
        !string.IsNullOrWhiteSpace(_publishBundlePicturePath) && File.Exists(_publishBundlePicturePath);

    public string PublishBundlePictureText
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_publishBundlePicturePath))
            {
                return "No picture chosen yet; a new avatar needs one.";
            }

            if (!File.Exists(_publishBundlePicturePath))
            {
                return "That picture file is gone; choose it again.";
            }

            var info = new FileInfo(_publishBundlePicturePath);
            return $"Picture: {Path.GetFileName(_publishBundlePicturePath)} · {info.Length / (1024d * 1024d):N1} MB";
        }
    }

    /// <summary>The format the chosen .vrca is sent as; a file name is only a guess.</summary>
    public string PublishBundlePlatform
    {
        get => _publishBundlePlatform;
        private set
        {
            if (SetProperty(ref _publishBundlePlatform, value))
            {
                OnPropertyChanged(nameof(PublishBundleIsPc));
                OnPropertyChanged(nameof(PublishBundleIsQuest));
                OnPropertyChanged(nameof(PublishBundlePlatformText));
            }
        }
    }

    public bool PublishBundleIsPc
    {
        get => !VrcFileUpload.IsAndroidPlatform(_publishBundlePlatform);
        set
        {
            if (value)
            {
                PublishBundlePlatform = VrcFileUpload.PcPlatform;
            }
        }
    }

    public bool PublishBundleIsQuest
    {
        get => VrcFileUpload.IsAndroidPlatform(_publishBundlePlatform);
        set
        {
            if (value)
            {
                PublishBundlePlatform = VrcFileUpload.AndroidPlatform;
            }
        }
    }

    public string PublishBundlePlatformText
    {
        get
        {
            // A PC and a Quest build saved side by side are one avatar with two builds, the
            // same way a restore reads them; sending them as two leaves two half copies.
            if (HasPublishBundle && AvatarBundleExport.CompanionBundlePath(_publishBundlePath) is not null)
            {
                return "Both builds will be published as one avatar: the PC and Quest files saved side by side.";
            }

            return VrcFileUpload.IsAndroidPlatform(_publishBundlePlatform)
                ? "Published to VRChat as a Quest (Android) build."
                : "Published to VRChat as a PC (Windows) build.";
        }
    }

    /// <summary>Private by default: nothing has to be listed to be worn.</summary>
    public bool PublishBundlePublic
    {
        get => _publishBundlePublic;
        set => SetProperty(ref _publishBundlePublic, value);
    }

    /// <summary>A second avatar with the same name is rarely wanted, so it is opt-in.</summary>
    public bool PublishBundleAllowDuplicate
    {
        get => _publishBundleAllowDuplicate;
        set => SetProperty(ref _publishBundleAllowDuplicate, value);
    }

    public bool IsPublishUploading
    {
        get => _isPublishUploading;
        private set
        {
            if (SetProperty(ref _isPublishUploading, value))
            {
                OnPropertyChanged(nameof(CanPublishBundle));
                PublishBundleCommand.RaiseCanExecuteChanged();
                CancelPublishBundleCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string PublishBundleStatus
    {
        get => _publishBundleStatus;
        private set => SetProperty(ref _publishBundleStatus, value);
    }

    public bool CanPublishBundle =>
        !IsPublishUploading &&
        CurrentUser is not null &&
        HasPublishBundle &&
        HasPublishBundlePicture;

    /// <summary>What the chosen file says about the avatar it was built for.</summary>
    public string PublishBundleIdentityText
    {
        get => _publishBundleIdentityText;
        private set => SetProperty(ref _publishBundleIdentityText, value);
    }

    /// <summary>True when the id inside the file could not be read, which VRChat may refuse.</summary>
    public bool PublishBundleIdentityIsWarning
    {
        get => _publishBundleIdentityIsWarning;
        private set => SetProperty(ref _publishBundleIdentityIsWarning, value);
    }

    /// <summary>
    /// The name a saved bundle file suggests: "Neko (PC) - Author.vrca" is Neko's avatar,
    /// so the platform marker and the author are not part of the name.
    /// </summary>
    internal static string NameFromBundleFile(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path ?? string.Empty).Trim();
        foreach (var marker in new[] { " (PC)", " (Quest)" })
        {
            var index = stem.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (index > 0)
            {
                stem = stem[..index];
                break;
            }
        }

        stem = stem.Trim();
        return string.IsNullOrWhiteSpace(stem) ? "New avatar" : stem;
    }

    /// <summary>Applies a file the reader picked; the dialogs and the tests both come through here.</summary>
    internal void PublishBundlePicked(string path)
    {
        PublishBundlePath = path;
        PublishBundlePlatform = VrcFileUpload.PlatformForBundleFile(path, _publishBundlePlatform);
        if (string.IsNullOrWhiteSpace(_publishBundleName))
        {
            PublishBundleName = NameFromBundleFile(path);
        }
    }

    internal void PublishBundlePicturePicked(string path)
    {
        PublishBundlePicturePath = path;
    }

    private void ChoosePublishBundle()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose the avatar bundle to publish",
            Filter = "VRChat avatar bundle (*.vrca)|*.vrca|All files (*.*)|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        PublishBundlePicked(dialog.FileName);
        PublishBundleStatus = CanPublishBundle
            ? "Ready. Press Publish as a new avatar."
            : CurrentUser is null
                ? "Sign in first: the avatar is created on the signed-in account."
                : "Choose a picture next: a new avatar needs one.";
    }

    private void ChoosePublishBundlePicture()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose the picture this avatar is listed with",
            Filter = "Pictures (*.png;*.jpg;*.jpeg;*.webp)|*.png;*.jpg;*.jpeg;*.webp|All files (*.*)|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        PublishBundlePicturePicked(dialog.FileName);
        PublishBundleStatus = CanPublishBundle
            ? "Ready. Press Publish as a new avatar."
            : "Choose a .vrca next: the bundle is the avatar.";
    }

    /// <summary>Reads the chosen bundle off the UI thread and says what it carries.</summary>
    private void QueuePublishBundleIdentityCheck()
    {
        _publishIdentityCheck?.Cancel();
        _publishIdentityCheck?.Dispose();
        _publishIdentityCheck = null;

        var path = _publishBundlePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            PublishBundleIdentityIsWarning = false;
            PublishBundleIdentityText = string.Empty;
            return;
        }

        PublishBundleIdentityIsWarning = false;
        PublishBundleIdentityText = "Reading the avatar id inside this 3D file…";
        var request = new CancellationTokenSource();
        _publishIdentityCheck = request;
        _ = DescribePublishBundleIdentityAsync(path, request);
    }

    private async Task DescribePublishBundleIdentityAsync(string path, CancellationTokenSource request)
    {
        AvatarBundleIdentity identity;
        try
        {
            identity = await Task.Run(() => ReadBundleIdentity(path), request.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            // An unobserved task exception can end the process once it is finalized.
            identity = new AvatarBundleIdentity(null, null, ex.Message);
        }

        if (!ReferenceEquals(request, _publishIdentityCheck) || request.IsCancellationRequested)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(identity.AvatarId))
        {
            PublishBundleIdentityIsWarning = true;
            PublishBundleIdentityText =
                "The avatar id inside this 3D file could not be read: " + identity.Note +
                " VRChat's security check may refuse a file it cannot match.";
            return;
        }

        PublishBundleIdentityIsWarning = false;
        PublishBundleIdentityText =
            $"This 3D file carries {identity.AvatarId}, the avatar it was built for. " +
            "Publishing makes a new avatar and writes that new id into the file before uploading it.";
    }

    /// <summary>
    /// Publishes a chosen .vrca as a brand-new avatar on the signed-in account, with the name
    /// and picture the reader typed and picked here. No saved backup is read: that is the whole
    /// point of this path, and it is the same VRChat call a restore makes.
    /// </summary>
    private async Task PublishBundleAsAvatarAsync()
    {
        if (!HasPublishBundle)
        {
            PublishBundleStatus = "Choose the .vrca to publish first.";
            return;
        }

        if (!HasPublishBundlePicture)
        {
            PublishBundleStatus = "A new avatar needs a picture. Choose one first.";
            return;
        }

        if (CurrentUser is null)
        {
            PublishBundleStatus = "Sign in first: the avatar is created on the signed-in account.";
            return;
        }

        var name = PublishBundleSendName;
        if (!PublishBundleAllowDuplicate && AccountHasAvatarNamed(name))
        {
            PublishBundleStatus =
                $"{CurrentUser.DisplayName} already has an avatar called \"{name}\". " +
                "Tick \"Publish even if this account already has…\" to make a second copy, or type a different name.";
            return;
        }

        var picture = _publishBundlePicturePath;
        var (bundle, questBundle, primaryPlatform) =
            VrcFileUpload.PairBundlePlatforms(_publishBundlePath, null, _publishBundlePlatform);

        IsPublishUploading = true;
        _publishUpload = new CancellationTokenSource();
        PublishBundleStatus = "Preparing the bundle…";
        var progress = new Progress<string>(text => PublishBundleStatus = text);
        try
        {
            var result = await _api.UploadAvatarBundleAsync(
                bundle,
                picture,
                name,
                PublishBundlePublic ? "public" : "private",
                progress,
                _publishUpload.Token,
                questBundle,
                string.Empty,
                string.Empty,
                primaryPlatform).ConfigureAwait(true);

            LifecycleLog.Write(
                $"bundle published: {result.AvatarId} \"{name}\" from {Path.GetFileName(_publishBundlePath)}");

            await ReloadAvatarLibraryAfterRestoreAsync();

            PublishBundleStatus = string.IsNullOrWhiteSpace(result.AvatarId)
                ? $"Published \"{name}\". Reload your avatars to see the new one."
                : $"Published \"{name}\" as a new avatar: {result.AvatarId}.";
        }
        catch (OperationCanceledException)
        {
            PublishBundleStatus = "Publish cancelled. Nothing was added to the account.";
        }
        catch (Exception ex) when (ex is VrcApiException or HttpRequestException or IOException or InvalidOperationException or FileNotFoundException)
        {
            LifecycleLog.Write($"bundle publish failed: {ex.GetType().Name}: {ex.Message}");
            PublishBundleStatus = VrcFileUpload.UploadFailureText(ex);
        }
        finally
        {
            _publishUpload?.Dispose();
            _publishUpload = null;
            IsPublishUploading = false;
        }
    }

    private void CancelPublishBundle()
    {
        _publishUpload?.Cancel();
        PublishBundleStatus = "Cancelling the publish…";
    }

    private double _reuploadOffsetX;
    private double _reuploadOffsetY;

    /// <summary>The helper window's own position, moved by dragging its title bar.</summary>
    public double ReuploadOffsetX
    {
        get => _reuploadOffsetX;
        set => SetProperty(ref _reuploadOffsetX, value);
    }

    public double ReuploadOffsetY
    {
        get => _reuploadOffsetY;
        set => SetProperty(ref _reuploadOffsetY, value);
    }

    /// <summary>Moves the helper by a mouse drag, in window pixels.</summary>
    public void MoveReuploadBy(double deltaX, double deltaY)
    {
        ReuploadOffsetX += deltaX;
        ReuploadOffsetY += deltaY;
    }

    private bool _showReuploadAdvanced;

    /// <summary>The optional parts of the helper stay folded away until asked for.</summary>
    public bool ShowReuploadAdvanced
    {
        get => _showReuploadAdvanced;
        set => SetProperty(ref _showReuploadAdvanced, value);
    }

    /// <summary>The account a restore is created on: whoever is picked here must be signed in.</summary>
    public ReuploadAccountOption? ReuploadTarget
    {
        get => _reuploadTarget;
        set
        {
            if (SetProperty(ref _reuploadTarget, value))
            {
                OnPropertyChanged(nameof(ReuploadTargetText));
                OnPropertyChanged(nameof(ReuploadAccountMatches));
                OnPropertyChanged(nameof(ShowReuploadSignIn));
                OnPropertyChanged(nameof(CanApplyAvatarUpload));
                OnPropertyChanged(nameof(CanUploadBundle));
                ApplyAvatarUploadCommand.RaiseCanExecuteChanged();
                UploadBundleAsAvatarCommand.RaiseCanExecuteChanged();
                SwitchReuploadAccountCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public string ReuploadTargetText => ReuploadTarget is null
        ? "No account to restore into yet. Sign in, and it is listed here."
        : ReuploadAccountMatches
            ? $"Restoring into {ReuploadTarget.DisplayName}, the account that is signed in."
            : CurrentUser is null
                ? $"Sign in to {ReuploadTarget.DisplayName} to restore into it: avatars are created on the signed-in account."
                : $"You are signed in as {CurrentUser.DisplayName}. Sign in to {ReuploadTarget.DisplayName} to restore into it.";

    /// <summary>
    /// A restore writes to the session that is signed in, so the account picked as the
    /// destination has to be that one. The backup it came from does not have to match:
    /// any saved account's backup restores onto any account.
    /// </summary>
    public bool ReuploadAccountMatches =>
        ReuploadTarget is not null &&
        CurrentUser is not null &&
        string.Equals(ReuploadTarget.AccountId, CurrentUser.Id, StringComparison.Ordinal);

    /// <summary>The "sign in as this account" shortcut, only when it would change anything.</summary>
    public bool ShowReuploadSignIn => ReuploadTarget is not null && !ReuploadAccountMatches;

    /// <summary>
    /// Signs in the account picked in step 2, from inside the restore window, and says what
    /// happened right there. It used to run the Accounts page's command, whose busy flag and
    /// error only showed over there, so a pick in this list looked like it did nothing.
    /// </summary>
    public void ReuploadDestinationPicked()
    {
        if (ReuploadAccountMatches)
        {
            ReuploadSwitchStatus = string.Empty;
            return;
        }

        if (SwitchReuploadAccountCommand.CanExecute(null))
        {
            SwitchReuploadAccountCommand.Execute(null);
        }
        else if (ReuploadTarget is not null)
        {
            ReuploadSwitchStatus = $"Choose a saved account first, or use the Accounts page to sign in as {ReuploadTarget.DisplayName}.";
        }
    }

    private string _reuploadSwitchStatus = string.Empty;
    private bool _reuploadSwitchBusy;
    private bool _reuploadAllowDuplicate;

    /// <summary>The result of the sign-in started from step 2, in the window that started it.</summary>
    public string ReuploadSwitchStatus
    {
        get => _reuploadSwitchStatus;
        private set => SetProperty(ref _reuploadSwitchStatus, value);
    }

    public bool IsReuploadSwitching
    {
        get => _reuploadSwitchBusy;
        private set
        {
            if (SetProperty(ref _reuploadSwitchBusy, value))
            {
                SwitchReuploadAccountCommand.RaiseCanExecuteChanged();
                UseReuploadAccountCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>A second avatar with the same name is rarely wanted, so it is opt-in.</summary>
    public bool ReuploadAllowDuplicate
    {
        get => _reuploadAllowDuplicate;
        set => SetProperty(ref _reuploadAllowDuplicate, value);
    }

    public AsyncRelayCommand SwitchReuploadAccountCommand { get; private set; } = null!;

    /// <summary>One button per account in step 2: it selects that account and signs it in.</summary>
    public RelayCommand<ReuploadAccountOption> UseReuploadAccountCommand { get; private set; } = null!;

    private void UseReuploadAccount(ReuploadAccountOption? option)
    {
        if (option is null)
        {
            return;
        }

        ReuploadTarget = option;
        ReuploadDestinationPicked();
    }

    private async Task SwitchReuploadAccountAsync()
    {
        var target = ReuploadTarget;
        if (target is null || MultiAccountViewModel is null)
        {
            return;
        }

        if (ReuploadAccountMatches)
        {
            ReuploadSwitchStatus = $"You are already signed in as {target.DisplayName}.";
            return;
        }

        IsReuploadSwitching = true;
        ReuploadSwitchStatus = $"Signing in as {target.DisplayName}…";
        try
        {
            var switched = await MultiAccountViewModel.SwitchToAccountAsync(target.AccountId).ConfigureAwait(true);
            if (switched)
            {
                ReuploadSwitchStatus = $"Signed in as {MultiAccountViewModel.ActiveAccountLabel}. Step 2 now restores into it.";
                ReuploadUploadStatus = string.Empty;
            }
            else
            {
                ReuploadSwitchStatus = MultiAccountViewModel.ErrorMessage ??
                                       $"Could not sign in as {target.DisplayName}.";
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
        {
            ReuploadSwitchStatus = "Could not switch accounts: " + ex.Message;
        }
        finally
        {
            IsReuploadSwitching = false;
        }
    }

    /// <summary>
    /// The ids and names on the signed-in account, but only when the list held here is
    /// complete. A throttled read is short and would look like "that copy is gone", which
    /// would make a duplicate; with no trustworthy list this returns null and the backup's
    /// own note stands.
    /// </summary>
    private (HashSet<string> Ids, HashSet<string> Names)? OwnAvatarSets()
    {
        if (AvatarViewModel?.LibraryComplete != true && !_api.OwnAvatarsAreComplete)
        {
            return null;
        }

        IReadOnlyList<Avatar>? avatars = AvatarViewModel?.LoadedLibrary;
        if (avatars is null || avatars.Count == 0)
        {
            avatars = _api.TryGetCachedOwnAvatars(out var cached) ? cached : null;
        }

        if (avatars is null || avatars.Count == 0)
        {
            return null;
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var avatar in avatars)
        {
            if (!string.IsNullOrWhiteSpace(avatar.Id))
            {
                ids.Add(avatar.Id);
            }

            if (!string.IsNullOrWhiteSpace(avatar.Name))
            {
                names.Add(avatar.Name.Trim());
            }
        }

        return (ids, names);
    }

    /// <summary>
    /// Whether the copy a remembered restore made has been deleted from the account. The
    /// backup's note is only a hint: a delete on VRChat's website or in the game cannot
    /// update it, and the entry then refused a fresh restore with "already restored" for
    /// good. Only a complete own list can answer this.
    /// </summary>
    internal static bool RestoredCopyIsGone(
        UploadedAvatarSnapshot entry,
        string name,
        string? accountId,
        (HashSet<string> Ids, HashSet<string> Names)? own)
    {
        if (own is null)
        {
            return false;
        }

        var createdId = entry.RestoredCopyOn(accountId);
        if (!string.IsNullOrWhiteSpace(createdId))
        {
            return !own.Value.Ids.Contains(createdId);
        }

        return !own.Value.Names.Contains((name ?? string.Empty).Trim());
    }

    /// <summary>
    /// Reads the account's own avatars again after a restore, so the avatar that was just
    /// made appears in the library instead of only on the next launch.
    /// </summary>
    private async Task ReloadAvatarLibraryAfterRestoreAsync()
    {
        var avatars = AvatarViewModel;
        if (avatars is null || avatars.IsBusy)
        {
            return;
        }

        try
        {
            await avatars.LoadAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is VrcApiException or HttpRequestException or OperationCanceledException)
        {
            // The restore itself already succeeded; the library catches up on its own.
        }
    }

    /// <summary>Whether the signed-in account already has an avatar with this name.</summary>
    private bool AccountHasAvatarNamed(string name)
    {
        IReadOnlyList<Avatar>? avatars = AvatarViewModel?.LoadedLibrary;
        if (avatars is null || avatars.Count == 0)
        {
            avatars = _api.TryGetCachedOwnAvatars(out var cached) ? cached : null;
        }

        return avatars?.Any(avatar =>
            string.Equals(avatar.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase)) == true;
    }

    public AsyncRelayCommand BackupFriendsCommand { get; private set; } = null!;
    public AsyncRelayCommand RestoreFriendsCommand { get; private set; } = null!;
    public RelayCommand CancelFriendsRestoreCommand { get; private set; } = null!;
    public AsyncRelayCommand BackupAvatarsCommand { get; private set; } = null!;
    public AsyncRelayCommand RestoreFavoritesCommand { get; private set; } = null!;
    public AsyncRelayCommand BackupUploadedAvatarsCommand { get; private set; } = null!;

    public RelayCommand OpenReuploadHelperCommand { get; private set; } = null!;
    public RelayCommand CloseReuploadCommand { get; private set; } = null!;
    public RelayCommand NextReuploadCommand { get; private set; } = null!;
    public RelayCommand PreviousReuploadCommand { get; private set; } = null!;
    public RelayCommand MarkReuploadedCommand { get; private set; } = null!;
    public AsyncRelayCommand LoadReuploadTargetsCommand { get; private set; } = null!;
    public AsyncRelayCommand ApplyAvatarUploadCommand { get; private set; } = null!;
    public RelayCommand ChooseReuploadBundleCommand { get; private set; } = null!;

    /// <summary>Picks the ubzig.exe that rebuilds a restored bundle for a current VRChat SDK.</summary>
    public RelayCommand ChooseUbzigCommand { get; private set; } = null!;

    /// <summary>
    /// What a restore does to the bundle it uploads. VRChat's security check refuses a bundle
    /// built for an old Unity revision, so the file itself has to be rebuilt; only UBZig does
    /// that, and without it this app can only rename the avatar the bundle points at.
    /// </summary>
    public string UbzigStatusText => UbzigHotSwap.IsAvailable
        ? $"A restored bundle is rebuilt for Unity {UbzigHotSwap.TargetUnityVersion} and VRCSDK " +
          $"{UbzigHotSwap.TargetSdkVersion}, which is what VRChat's security check reads."
        : "No ubzig.exe found. Bundles are only renamed to the new avatar's id, and VRChat usually " +
          "refuses those copies with \"security checks failed\". Pick ubzig.exe from the VRC Avatar " +
          "Uploader folder to rebuild them properly.";

    public bool HasUbzig => UbzigHotSwap.IsAvailable;

    public string UbzigPathText => UbzigHotSwap.FoundPath ?? string.Empty;

    private void RefreshUbzigStatus()
    {
        OnPropertyChanged(nameof(UbzigStatusText));
        OnPropertyChanged(nameof(HasUbzig));
        OnPropertyChanged(nameof(UbzigPathText));
    }

    private void ChooseUbzig()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose ubzig.exe",
            Filter = "UBZig (ubzig.exe)|ubzig.exe|Programs (*.exe)|*.exe|All files (*.*)|*.*",
            CheckFileExists = true
        };

        var found = UbzigHotSwap.FoundPath;
        if (!string.IsNullOrWhiteSpace(found) &&
            Path.GetDirectoryName(found) is { Length: > 0 } folder &&
            Directory.Exists(folder))
        {
            dialog.InitialDirectory = folder;
        }

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        // Keep a copy of the picked tool in this app's own folder, so moving or deleting the
        // folder it came from does not silently turn the rebuild off again.
        var chosen = dialog.FileName;
        var tools = UserDataPaths.Combine("tools");
        try
        {
            Directory.CreateDirectory(tools);
            var target = Path.Combine(tools, UbzigHotSwap.ExecutableName);
            File.Copy(chosen, target, overwrite: true);
            chosen = target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The picked file itself still works; it just depends on where it lives.
        }

        _settings.UbzigPath = chosen;
        _settingsStore.Save();
        UbzigHotSwap.ConfiguredPath = chosen;
        RefreshUbzigStatus();
        ReuploadBundleStatus = UbzigHotSwap.IsAvailable
            ? $"ubzig.exe ready at {chosen}. Bundles are now rebuilt for {UbzigHotSwap.TargetUnityVersion}."
            : $"That file could not be used ({chosen}).";
    }
    public RelayCommand ChooseReuploadCustomPictureCommand { get; private set; } = null!;
    public AsyncRelayCommand UploadBundleAsAvatarCommand { get; private set; } = null!;

    /// <summary>Publishes a chosen .vrca on its own, with a typed name and a picked picture.</summary>
    public RelayCommand ChoosePublishBundleCommand { get; private set; } = null!;
    public RelayCommand ChoosePublishBundlePictureCommand { get; private set; } = null!;
    public AsyncRelayCommand PublishBundleCommand { get; private set; } = null!;
    public RelayCommand CancelPublishBundleCommand { get; private set; } = null!;
    public RelayCommand CancelBundleUploadCommand { get; private set; } = null!;
    public AsyncRelayCommand SaveCurrentBundleCommand { get; private set; } = null!;
    public AsyncRelayCommand RestoreAllBundlesCommand { get; private set; } = null!;
    public RelayCommand CancelAvatarBackupCommand { get; private set; } = null!;
    public AsyncRelayCommand BackupFavoritesCommand { get; private set; } = null!;
    public AsyncRelayCommand RestoreSavedFavoritesCommand { get; private set; } = null!;
    public RelayCommand CopyReuploadNameCommand { get; private set; } = null!;
    public RelayCommand OpenReuploadImageCommand { get; private set; } = null!;
    public RelayCommand OpenAvatarBackupFolderCommand { get; private set; } = null!;
    public RelayCommand RefreshDataHealthCommand { get; private set; } = null!;

    private async Task BackupFriendsAsync()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Back up your friends",
            Filter = "JSON (*.json)|*.json",
            FileName = $"KawaiiVrc-friends-{DateTime.Now:yyyy-MM-dd}.json",
            InitialDirectory = UserDataPaths.Directory
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var rows = Friends.Select(friend => new
            {
                id = friend.Id,
                displayName = friend.DisplayName,
                trust = friend.TrustLabel,
                status = friend.User.Status,
                statusDescription = friend.User.StatusDescription,
                location = friend.Location,
                worldName = friend.WorldName,
                avatarUrl = friend.AvatarUrl,
                favorite = friend.IsFavorite
            }).ToList();

            var json = System.Text.Json.JsonSerializer.Serialize(
                new { exportedAt = DateTimeOffset.Now, account = CurrentUser?.DisplayName, friends = rows },
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(dialog.FileName, json).ConfigureAwait(true);
            BackupStatusText = $"Backed up {rows.Count:N0} friend(s) to {Path.GetFileName(dialog.FileName)}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            BackupStatusText = "Friend backup failed: " + ex.Message;
        }
    }

    private bool _isFriendsRestoreRunning;
    private CancellationTokenSource? _friendsRestore;

    /// <summary>A friend restore sends one request per person, so it can be stopped and resumed.</summary>
    public bool IsFriendsRestoreRunning
    {
        get => _isFriendsRestoreRunning;
        private set
        {
            if (SetProperty(ref _isFriendsRestoreRunning, value))
            {
                RestoreFriendsCommand.RaiseCanExecuteChanged();
                CancelFriendsRestoreCommand.RaiseCanExecuteChanged();
            }
        }
    }

    private void CancelFriendsRestore()
    {
        if (!IsFriendsRestoreRunning)
        {
            return;
        }

        _friendsRestore?.Cancel();
        BackupStatusText = "Cancelling the friend restore…";
    }

    /// <summary>
    /// Puts a saved friend list back. VRChat has no way to add a friend outright, so this
    /// sends a request to everyone in the file who is not a friend any more; each person
    /// sees the request and accepts it.
    /// </summary>
    private async Task RestoreFriendsAsync()
    {
        if (CurrentUser is null)
        {
            BackupStatusText = "Sign in first: friends belong to an account.";
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Restore friends from a backup",
            Filter = "JSON (*.json)|*.json",
            CheckFileExists = true,
            InitialDirectory = UserDataPaths.Directory
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var ids = new List<string>();
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(
                await File.ReadAllTextAsync(dialog.FileName).ConfigureAwait(true));
            var root = document.RootElement;
            if (root.ValueKind == System.Text.Json.JsonValueKind.Object &&
                root.TryGetProperty("friends", out var array) &&
                array.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var item in array.EnumerateArray())
                {
                    if (item.ValueKind == System.Text.Json.JsonValueKind.Object &&
                        item.TryGetProperty("id", out var id) &&
                        !string.IsNullOrWhiteSpace(id.GetString()))
                    {
                        ids.Add(id.GetString()!);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            BackupStatusText = "That file is not a KawaiiVrc friend backup: " + ex.Message;
            return;
        }

        var known = Friends
            .Select(friend => friend.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);
        var missing = ids.Distinct(StringComparer.Ordinal).Where(id => !known.Contains(id)).ToList();
        if (missing.Count == 0)
        {
            BackupStatusText = ids.Count == 0
                ? "That backup has no friends in it."
                : $"All {ids.Count:N0} friend(s) in that backup are already on this account.";
            return;
        }

        var sent = 0;
        var skipped = 0;
        _friendsRestore = new CancellationTokenSource();
        var token = _friendsRestore.Token;
        IsFriendsRestoreRunning = true;
        try
        {
            foreach (var id in missing)
            {
                token.ThrowIfCancellationRequested();
                BackupStatusText = $"Sending friend requests: {sent:N0} of {missing.Count:N0}… (Cancel stops after the current one)";
                try
                {
                    await _api.SendFriendRequestAsync(id).ConfigureAwait(true);
                    sent++;
                }
                catch (VrcApiException ex) when (ex.StatusCode is 400 or 403 or 404)
                {
                    skipped++;
                }
                catch (VrcApiException ex) when (ex.StatusCode == 429)
                {
                    BackupStatusText = $"VRChat is throttling friend requests. {sent:N0} of {missing.Count:N0} sent; run it again in a few minutes for the rest.";
                    return;
                }

                // VRChat dislikes a burst of requests; one every second is enough.
                await Task.Delay(TimeSpan.FromSeconds(1.2), token).ConfigureAwait(true);
            }

            BackupStatusText = $"Sent {sent:N0} of {missing.Count:N0} friend request(s)" +
                               (skipped > 0 ? $"; {skipped:N0} could not be sent." : ".") +
                               " VRChat has no instant friend restore, so each person accepts their request.";
        }
        catch (OperationCanceledException)
        {
            BackupStatusText = $"Friend restore cancelled after {sent:N0} of {missing.Count:N0} request(s). The ones already sent stay sent.";
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            BackupStatusText = "Friend restore stopped: " + ex.Message;
        }
        finally
        {
            _friendsRestore?.Dispose();
            _friendsRestore = null;
            IsFriendsRestoreRunning = false;
        }
    }

    private async Task BackupAvatarsAsync()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Back up your avatar lists",
            Filter = "JSON (*.json)|*.json",
            FileName = $"KawaiiVrc-avatars-{DateTime.Now:yyyy-MM-dd}.json",
            InitialDirectory = UserDataPaths.Directory
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var avatarViewModel = AvatarViewModel;
            var uploaded = avatarViewModel?.LoadedLibrary ?? Array.Empty<Avatar>();
            var favorites = avatarViewModel?.LoadedFavorites ?? Array.Empty<Avatar>();

            static object Shape(Avatar avatar) => new
            {
                id = avatar.Id,
                name = avatar.DisplayName,
                author = avatar.AuthorName,
                authorId = avatar.AuthorId,
                releaseStatus = avatar.ReleaseStatus,
                imageUrl = avatar.DisplayImageUrl,
                thumbnailUrl = avatar.ThumbnailImageUrl
            };

            var json = System.Text.Json.JsonSerializer.Serialize(
                new
                {
                    exportedAt = DateTimeOffset.Now,
                    account = CurrentUser?.DisplayName,
                    uploaded = uploaded.Select(Shape).ToList(),
                    favourites = favorites.Select(Shape).ToList()
                },
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true });

            await File.WriteAllTextAsync(dialog.FileName, json).ConfigureAwait(true);
            BackupStatusText = $"Backed up {uploaded.Count:N0} uploaded and {favorites.Count:N0} favourite avatar(s) to {Path.GetFileName(dialog.FileName)}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            BackupStatusText = "Avatar backup failed: " + ex.Message;
        }
    }

    /// <summary>
    /// Puts the avatars a backup list holds back into this account's favourites. A
    /// favourite is only an id kept on the account, so this is the one part of a
    /// backup that moves to another account without any file: VRChat supplies the
    /// avatars themselves.
    /// </summary>
    private async Task RestoreFavoritesAsync()
    {
        if (CurrentUser is null)
        {
            BackupStatusText = "Sign in first: favourites belong to an account.";
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Restore favourite avatars",
            Filter = "JSON (*.json)|*.json",
            CheckFileExists = true,
            InitialDirectory = UserDataPaths.Directory
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        List<string> ids;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(
                await File.ReadAllTextAsync(dialog.FileName).ConfigureAwait(true));
            var root = document.RootElement;
            ids = new List<string>();
            if (root.ValueKind == System.Text.Json.JsonValueKind.Object &&
                (root.TryGetProperty("favourites", out var array) || root.TryGetProperty("favorites", out array)) &&
                array.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var item in array.EnumerateArray())
                {
                    if (item.ValueKind == System.Text.Json.JsonValueKind.Object &&
                        item.TryGetProperty("id", out var id) &&
                        !string.IsNullOrWhiteSpace(id.GetString()))
                    {
                        ids.Add(id.GetString()!);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            BackupStatusText = "That file is not a KawaiiVrc avatar backup: " + ex.Message;
            return;
        }

        ids = ids.Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0)
        {
            BackupStatusText = "That backup has no favourite avatars in it.";
            return;
        }

        await AddFavoriteIdsAsync(ids).ConfigureAwait(true);
    }

    // ------------------------------------------------- backing up the bundles
    // One avatar can be on PC, on Quest, or both. The backup keeps each of those
    // bundles, and a restore sends them together as one avatar, so both platforms
    // see it without a second upload. A large library is gigabytes, so this runs
    // with a visible position, a per-avatar line and a cancel that stops it.

    private bool _isAvatarBackupRunning;
    private bool _backupLibraryWasPartial;
    private double _avatarBackupProgress;
    private string _avatarBackupProgressText = string.Empty;
    private CancellationTokenSource? _avatarBackup;

    public bool IsAvatarBackupRunning
    {
        get => _isAvatarBackupRunning;
        private set
        {
            if (SetProperty(ref _isAvatarBackupRunning, value))
            {
                OnPropertyChanged(nameof(CanStartAvatarBackup));
                BackupUploadedAvatarsCommand.RaiseCanExecuteChanged();
                CancelAvatarBackupCommand.RaiseCanExecuteChanged();
                BackupFavoritesCommand.RaiseCanExecuteChanged();
                RestoreSavedFavoritesCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>0 to 1 over the whole run: pictures first, then each bundle.</summary>
    public double AvatarBackupProgress
    {
        get => _avatarBackupProgress;
        private set => SetProperty(ref _avatarBackupProgress, Math.Clamp(value, 0, 1));
    }

    /// <summary>What is happening now, including which avatar and how many megabytes.</summary>
    public string AvatarBackupProgressText
    {
        get => _avatarBackupProgressText;
        private set => SetProperty(ref _avatarBackupProgressText, value);
    }

    public bool CanStartAvatarBackup => CurrentUser is not null && !IsAvatarBackupRunning;

    private void CancelAvatarBackup()
    {
        if (!IsAvatarBackupRunning)
        {
            return;
        }

        _avatarBackup?.Cancel();
        AvatarBackupProgressText = "Cancelling after the current file…";
    }

    private async Task BackupUploadedAvatarsAsync()
    {
        if (IsAvatarBackupRunning)
        {
            return;
        }

        if (CurrentUser is null)
        {
            BackupStatusText = "Sign in first: uploaded avatars belong to an account.";
            return;
        }

        var accountId = CurrentUser.Id;
        var accountName = CurrentUser.DisplayName ?? string.Empty;
        _avatarBackup = new CancellationTokenSource();
        var token = _avatarBackup.Token;
        IsAvatarBackupRunning = true;
        AvatarBackupProgress = 0;
        AvatarBackupProgressText = "Reading your uploaded avatars…";
        BackupStatusText = "Backing up your uploaded avatars…";
        try
        {
            // The avatar tab's own read is reused when it is this account's, so a
            // backup does not repeat the whole library download.
            var avatars = await ReadOwnAvatarsAsync(token).ConfigureAwait(true);
            if (avatars.Count == 0)
            {
                BackupStatusText = "VRChat did not return any uploaded avatars to save.";
                AvatarBackupProgressText = "Nothing to save.";
                return;
            }

            // This is the same list the Avatars tab shows, so it is handed to the tab's own
            // cache: opening the tab after a backup then always has something to render,
            // even if VRChat is throttling the list at that moment.
            AvatarLibraryCache.Save(accountId, avatars);

            AvatarBackupProgressText = $"Saving names and pictures (0 of {avatars.Count:N0})…";
            var pictureProgress = new Progress<(int Done, int Total)>(row =>
            {
                AvatarBackupProgress = row.Total == 0 ? 0 : 0.35 * row.Done / row.Total;
                AvatarBackupProgressText = row.Done >= row.Total
                    ? $"Saved {row.Total:N0} names and pictures. Bundles come next…"
                    : $"Saving pictures {row.Done:N0} of {row.Total:N0}…";
            });

            var backup = await Task.Run(() => AvatarBackupService.SaveAsync(
                    accountId,
                    avatars,
                    (done, total) => ((IProgress<(int, int)>)pictureProgress).Report((done, total)),
                    token,
                    accountName),
                token).ConfigureAwait(true);

            _reuploadBackup = backup;
            RefreshReuploadItems();

            // The helper is now showing this account's backup, not whatever was selected
            // before the run started.
            ShowBackupForAccount(accountId);

            var jobs = BundleJobs(backup, avatars, accountName);
            var saved = 0;
            var refused = 0;
            var failed = 0;
            var cancelled = false;
            long bytes = 0;
            for (var index = 0; index < jobs.Count; index++)
            {
                if (token.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                var job = jobs[index];
                var position = index + 1;
                var label = VrcFileUpload.PlatformLabel(job.Platform);
                AvatarBackupProgress = 0.35 + 0.63 * index / Math.Max(1, jobs.Count);
                AvatarBackupProgressText = $"Bundle {position:N0} of {jobs.Count:N0} · {job.Name} ({label})";
                var byteProgress = new Progress<(long Done, long Total)>(row =>
                {
                    var done = row.Done / (1024d * 1024d);
                    AvatarBackupProgressText = row.Total > 0
                        ? $"Bundle {position:N0} of {jobs.Count:N0} · {job.Name} ({label}) · {done:N1} of {row.Total / (1024d * 1024d):N1} MB"
                        : $"Bundle {position:N0} of {jobs.Count:N0} · {job.Name} ({label}) · {done:N1} MB";
                });

                try
                {
                    bytes += await _api.DownloadAvatarBundleAsync(job.AssetUrl, job.Path, token, byteProgress)
                        .ConfigureAwait(true);
                    AvatarBackupService.SetBundle(
                        backup, job.Entry.Id, job.Path, job.Platform, job.UnityVersion, writeIndex: false);
                    saved++;
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    break;
                }
                catch (VrcApiException ex) when (ex.StatusCode is 403 or 404)
                {
                    // VRChat only serves a bundle to the account that owns it.
                    refused++;
                }
                catch (VrcApiException ex) when (ex.StatusCode == 429)
                {
                    // Do not keep knocking while VRChat is throttling. The files
                    // already saved stay saved and the next run continues from here.
                    failed += jobs.Count - index;
                    break;
                }
                catch (Exception ex) when (ex is VrcApiException or HttpRequestException or IOException or InvalidOperationException)
                {
                    failed++;
                    Debug.WriteLine($"avatar bundle backup {job.Entry.Id}: {ex.Message}");
                }
            }

            // One write for the whole run instead of one per file.
            AvatarBackupService.Save(backup);

            var favoritesSaved = await TrySaveFavoritesAsync(backup, token).ConfigureAwait(true);
            RefreshReuploadItems();
            OnPropertyChanged(nameof(ReuploadFavoritesText));

            var gigabytes = bytes / (1024d * 1024d * 1024d);
            var summary = $"{backup.Avatars.Count:N0} avatar(s), {saved:N0} new bundle(s), " +
                          $"{backup.BothPlatformCount:N0} with both PC and Quest, {gigabytes:N1} GB downloaded";
            if (favoritesSaved > 0)
            {
                summary += $", {favoritesSaved:N0} favourite(s) saved";
            }

            var note = refused > 0
                ? $" {refused:N0} bundle(s) could not be downloaded: VRChat only serves them to the account that owns the avatar."
                : string.Empty;
            if (_backupLibraryWasPartial)
            {
                note += " VRChat slowed the avatar list, so this is what it had returned; refresh the Avatars tab and back up again for the rest.";
            }
            var trouble = failed > 0
                ? $" {failed:N0} stopped early - press Back up again to retry only what is missing."
                : string.Empty;
            BackupStatusText = (cancelled ? "Backup cancelled. " : string.Empty) +
                               $"{summary}.{note}{trouble}";
            AvatarBackupProgress = 1;
            AvatarBackupProgressText = cancelled
                ? "Cancelled. Everything saved so far is kept."
                : $"Done. Bundles are in {AvatarBackupService.FolderFor(accountId)}";
        }
        catch (OperationCanceledException)
        {
            BackupStatusText = "Backup cancelled. The avatars and pictures already saved are kept.";
            AvatarBackupProgressText = "Cancelled.";
        }
        catch (VrcApiException ex)
        {
            // This is the line that used to leave the window saying "Reading your
            // uploaded avatars…" for ever when an alt account was throttled.
            BackupStatusText = ex.StatusCode switch
            {
                401 => "The session expired. Sign in again and back up.",
                429 => "VRChat is throttling avatar reads. Wait a minute, then press Back up again: it continues where it stopped.",
                _ => $"The backup stopped: {ex.Message}"
            };
            AvatarBackupProgressText = "Stopped: " + BackupStatusText;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or InvalidOperationException)
        {
            BackupStatusText = "Uploaded avatar backup failed: " + ex.Message;
            AvatarBackupProgressText = "Stopped: " + ex.Message;
        }
        finally
        {
            _avatarBackup?.Dispose();
            _avatarBackup = null;
            IsAvatarBackupRunning = false;
            // Bundle counts in the "restore from" list come from the index, which has
            // just been written.
            RefreshReuploadAccounts();
            RefreshReuploadItems();
        }
    }

    /// <summary>
    /// The account's library for a backup. The avatars tab has usually read it already,
    /// and it is the same list, so it is reused instead of asking VRChat for every page
    /// again - a backup is not worth another full library download and the throttle it
    /// brings. Only a tab that has never loaded one costs a read here.
    /// </summary>
    private async Task<IReadOnlyList<Avatar>> ReadOwnAvatarsAsync(CancellationToken token)
    {
        _backupLibraryWasPartial = false;
        if (AvatarViewModel is { HasLoaded: true } tab && tab.LoadedLibrary.Count > 0)
        {
            _backupLibraryWasPartial = !tab.LibraryComplete;
            return tab.LoadedLibrary;
        }

        if (_api.TryGetCachedOwnAvatars(out var cached) && cached.Count > 0)
        {
            _backupLibraryWasPartial = !_api.OwnAvatarsAreComplete;
            return cached;
        }

        return await _api.GetOwnAvatarsAsync(token).ConfigureAwait(true);
    }

    private async Task<int> TrySaveFavoritesAsync(UploadedAvatarBackup backup, CancellationToken token)
    {
        var favorites = AvatarViewModel?.AllFavorites ?? Array.Empty<Avatar>();
        if (favorites.Count == 0)
        {
            return backup.Favorites.Count;
        }

        try
        {
            return await AvatarBackupService.SaveFavoritesAsync(backup, favorites, token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException)
        {
            Debug.WriteLine($"favourite avatar backup: {ex.Message}");
            return backup.Favorites.Count;
        }
    }

    /// <summary>Backs up only the favourite avatars, with their names and pictures.</summary>
    private async Task BackupFavoritesAsync()
    {
        if (CurrentUser is null)
        {
            BackupStatusText = "Sign in first: favourites belong to an account.";
            return;
        }

        if (IsAvatarBackupRunning)
        {
            return;
        }

        var favorites = AvatarViewModel?.AllFavorites ?? Array.Empty<Avatar>();
        if (favorites.Count == 0)
        {
            BackupStatusText = "No favourite avatars are loaded yet. Open the Avatars tab once, then back them up.";
            return;
        }

        var accountId = CurrentUser.Id;
        var own = AvatarBackupService.Load(accountId) ?? new UploadedAvatarBackup
        {
            AccountId = accountId,
            AccountName = CurrentUser.DisplayName ?? string.Empty
        };

        IsAvatarBackupRunning = true;
        AvatarBackupProgressText = "Saving your favourite avatars…";
        try
        {
            // Saved into the signed-in account's own folder; the helper stays on whichever
            // backup was being read, unless that is this one.
            var saved = await AvatarBackupService.SaveFavoritesAsync(own, favorites).ConfigureAwait(true);
            RefreshReuploadAccounts();
            if (string.Equals(_reuploadBackup?.AccountId, accountId, StringComparison.Ordinal))
            {
                LoadReuploadBackupForSource();
            }

            OnPropertyChanged(nameof(ReuploadFavoritesText));
            BackupStatusText = $"Backed up {saved:N0} favourite avatar(s) with their names and pictures. They can be restored on any account.";
            AvatarBackupProgressText = $"{saved:N0} favourite avatar(s) saved.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or InvalidOperationException)
        {
            BackupStatusText = "Favourite backup failed: " + ex.Message;
            AvatarBackupProgressText = "Stopped: " + ex.Message;
        }
        finally
        {
            IsAvatarBackupRunning = false;
        }
    }

    /// <summary>Puts back the favourite avatars saved in this account's backup.</summary>
    private async Task RestoreSavedFavoritesAsync()
    {
        if (CurrentUser is null)
        {
            BackupStatusText = "Sign in first: favourites belong to an account.";
            return;
        }

        EnsureReuploadBackupLoaded();
        if (_reuploadBackup is null || _reuploadBackup.Favorites.Count == 0)
        {
            var from = string.IsNullOrWhiteSpace(_reuploadBackup?.AccountName)
                ? "This backup has"
                : $"{_reuploadBackup!.AccountName}'s backup has";
            BackupStatusText = $"{from} no favourite avatars saved. Back up your favourites first.";
            return;
        }

        var ids = _reuploadBackup.Favorites
            .Select(favorite => favorite.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        await AddFavoriteIdsAsync(ids).ConfigureAwait(true);
    }

    /// <summary>Adds favourite ids to the signed-in account, skipping the ones already there.</summary>
    private async Task AddFavoriteIdsAsync(IReadOnlyList<string> ids)
    {
        if (ids.Count == 0)
        {
            BackupStatusText = "That backup has no favourite avatars in it.";
            return;
        }

        IsAvatarBackupRunning = true;
        try
        {
            var current = await _api.GetAvatarFavoritesAsync().ConfigureAwait(true);
            var have = current
                .Select(favorite => favorite.FavoriteId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToHashSet(StringComparer.Ordinal);
            var missing = ids.Where(id => !have.Contains(id)).ToList();

            if (missing.Count == 0)
            {
                BackupStatusText = $"All {ids.Count:N0} favourite avatar(s) are already on this account.";
                return;
            }

            var added = 0;
            foreach (var id in missing)
            {
                try
                {
                    await _api.AddAvatarFavoriteAsync(id).ConfigureAwait(true);
                    added++;
                }
                catch (VrcApiException ex) when (ex.StatusCode is 400 or 403 or 404)
                {
                    // Gone or no longer favouritable: keep going with the rest.
                }
                catch (VrcApiException ex) when (ex.StatusCode == 429)
                {
                    BackupStatusText = $"VRChat is throttling favourites. {added:N0} of {missing.Count:N0} were added; try again in a minute.";
                    return;
                }

                BackupStatusText = $"Restoring favourites: {added:N0} of {missing.Count:N0}…";
            }

            BackupStatusText = $"Added {added:N0} of {missing.Count:N0} favourite avatar(s) to {CurrentUser?.DisplayName}.";
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException or IOException)
        {
            BackupStatusText = "Favourite restore failed: " + ex.Message;
        }
        finally
        {
            IsAvatarBackupRunning = false;
        }
    }

    private void OpenReuploadHelper()
    {
        ReuploadOffsetX = 0;
        ReuploadOffsetY = 0;
        ReloadReuploadBackup();
        IsReuploadOpen = true;

        // The picture-only restore needs the account's own avatar list, which is a
        // large request. It is loaded when that section is opened instead of every
        // time this window opens, so the helper never triggers a throttle by itself.
    }

    /// <summary>
    /// Refreshes both pickers and the index of the chosen backup. Called on open and after
    /// an account switch: a switch changes which account a restore can go into, not which
    /// backup is being read, so the chosen backup keeps its place.
    /// </summary>
    public void ReloadReuploadBackup()
    {
        RefreshReuploadAccounts();
        LoadReuploadBackupForSource();
        BackupFavoritesCommand.RaiseCanExecuteChanged();
        RestoreSavedFavoritesCommand.RaiseCanExecuteChanged();
        if (IsReuploadOpen && ReuploadTargetAvatars.Count == 0)
        {
            ReuploadUploadStatus = "Load your avatars only if you want to put a picture back on one you already have. Restoring a saved avatar makes a new one.";
        }
    }

    /// <summary>
    /// Reads the chosen backup's index. Nothing is fetched from VRChat here, so moving
    /// between the backups this computer holds costs one small file and never touches the
    /// rate limit.
    /// </summary>
    private void LoadReuploadBackupForSource()
    {
        var accountId = _reuploadSource?.AccountId;
        _reuploadBackup = string.IsNullOrWhiteSpace(accountId) ? null : AvatarBackupService.Load(accountId);
        // RefreshReuploadItems raises the summary, favourites and item text.
        RefreshReuploadItems();
        OnPropertyChanged(nameof(ReuploadSourceText));
    }

    /// <summary>
    /// After a backup run this computer now holds that account's folder, so the helper moves
    /// to it. Only a row that is actually in the list is selected: a picker pointing at an
    /// entry it is not showing would read as nothing chosen.
    /// </summary>
    private void ShowBackupForAccount(string accountId)
    {
        RefreshReuploadAccounts();
        var source = ReuploadSources.FirstOrDefault(candidate =>
            string.Equals(candidate.AccountId, accountId, StringComparison.Ordinal));
        if (source is null)
        {
            return;
        }

        _reuploadSource = source;
        SyncReuploadSourceSelection();
        OnPropertyChanged(nameof(ReuploadSource));
        OnPropertyChanged(nameof(ReuploadSourceText));
    }

    /// <summary>Keeps the restore target on the avatar the checklist is showing.</summary>
    private void SyncReuploadTarget()
    {
        var id = CurrentReupload?.Id;
        if (!string.IsNullOrWhiteSpace(id) &&
            ReuploadTargetAvatars.FirstOrDefault(target =>
                string.Equals(target.Id, id, StringComparison.Ordinal)) is { } match)
        {
            ReuploadTargetAvatar = match;
        }

        OnPropertyChanged(nameof(CanApplyAvatarUpload));
        ApplyAvatarUploadCommand.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// Fills the two pickers. "From" is every backup folder on this computer - whether or
    /// not that account can still be signed in to - and "Into" is the accounts this app can
    /// sign in to. The current choices are kept when they are still listed, so an unrelated
    /// refresh never moves the reader off the restore they are setting up.
    /// </summary>
    private void RefreshReuploadAccounts()
    {
        var chosenSource = _reuploadSource?.AccountId;
        ReuploadSources.Clear();

        // One row per account, newest backup first. Two folders can describe the same account
        // (a second run before this version kept its own), and the list used to show both as
        // identical rows - the newer one is the one a restore wants.
        foreach (var saved in AvatarBackupService.ListBackups()
                     .GroupBy(backup => backup.AccountId, StringComparer.Ordinal)
                     .Select(group => group.OrderByDescending(backup => backup.SavedAt).First())
                     .OrderByDescending(backup => backup.SavedAt))
        {
            ReuploadSources.Add(new ReuploadBackupOption(
                saved.AccountId, saved.DisplayName, saved.AvatarCount, saved.BundleCount, saved.SavedAt));
        }

        var chosenTarget = _reuploadTarget?.AccountId;
        ReuploadDestinations.Clear();
        var signedIn = CurrentUser?.Id;
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (CurrentUser is not null && !string.IsNullOrWhiteSpace(signedIn))
        {
            // First, always: it is the one place a restore can go right now.
            ReuploadDestinations.Add(new ReuploadAccountOption(
                CurrentUser.Id, CurrentUser.DisplayName ?? string.Empty, IsSignedIn: true));
            seenIds.Add(CurrentUser.Id);
            if (!string.IsNullOrWhiteSpace(CurrentUser.DisplayName))
            {
                seenNames.Add(CurrentUser.DisplayName);
            }
        }

        if (MultiAccountViewModel?.Accounts is { } accounts)
        {
            foreach (var account in accounts)
            {
                if (string.IsNullOrWhiteSpace(account.Id) || !seenIds.Add(account.Id))
                {
                    continue;
                }

                // The saved list can name one account twice (a row stored before its id was
                // known), which listed "chebe · signed in" twice in the picker.
                if (!string.IsNullOrWhiteSpace(account.DisplayName) && !seenNames.Add(account.DisplayName))
                {
                    continue;
                }

                ReuploadDestinations.Add(new ReuploadAccountOption(account.Id, account.DisplayName));
            }
        }

        _reuploadSource = ReuploadSources.FirstOrDefault(source =>
                             string.Equals(source.AccountId, chosenSource, StringComparison.Ordinal))
                         ?? ReuploadSources.FirstOrDefault(source =>
                             string.Equals(source.AccountId, signedIn, StringComparison.Ordinal))
                         ?? ReuploadSources.FirstOrDefault();

        // The reader's pick is kept while that account is still listed: every refresh used
        // to snap back to the signed-in account, which made choosing another one impossible.
        // A real account switch still moves the pick to the account that is signed in now.
        var sessionChanged = !string.Equals(_reuploadSessionForTarget, signedIn, StringComparison.Ordinal);
        _reuploadSessionForTarget = signedIn;
        var kept = ReuploadDestinations.FirstOrDefault(destination =>
            string.Equals(destination.AccountId, chosenTarget, StringComparison.Ordinal));
        var current = ReuploadDestinations.FirstOrDefault(destination => destination.IsSignedIn);
        _reuploadTarget = !sessionChanged && kept is not null
            ? kept
            : current ?? kept ?? ReuploadDestinations.FirstOrDefault();

        SyncReuploadSourceSelection();
        OnPropertyChanged(nameof(HasReuploadBackups));
        OnPropertyChanged(nameof(ReuploadSource));
        OnPropertyChanged(nameof(ReuploadSourceText));
        OnPropertyChanged(nameof(ReuploadTarget));
        OnPropertyChanged(nameof(ReuploadTargetText));
        OnPropertyChanged(nameof(ReuploadAccountMatches));
        OnPropertyChanged(nameof(ShowReuploadSignIn));
        OnPropertyChanged(nameof(ReuploadRestorePlanText));
        OnPropertyChanged(nameof(CanApplyAvatarUpload));
        OnPropertyChanged(nameof(CanUploadBundle));
        ApplyAvatarUploadCommand.RaiseCanExecuteChanged();
        UploadBundleAsAvatarCommand.RaiseCanExecuteChanged();
        PublishBundleCommand?.RaiseCanExecuteChanged();
        SwitchReuploadAccountCommand?.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// The index of the backup a restore would use, read on demand. A restore pressed
    /// straight from the Data page must not say "back up first" when the backup is already
    /// on disk - and it uses the backup that is selected, which may belong to another
    /// account than the one signed in.
    /// </summary>
    private void EnsureReuploadBackupLoaded()
    {
        if (ReuploadSources.Count == 0 && ReuploadDestinations.Count == 0)
        {
            RefreshReuploadAccounts();
        }

        var accountId = _reuploadSource?.AccountId ?? CurrentUser?.Id;
        if (string.IsNullOrWhiteSpace(accountId))
        {
            return;
        }

        if (_reuploadBackup is not null &&
            string.Equals(_reuploadBackup.AccountId, accountId, StringComparison.Ordinal))
        {
            return;
        }

        _reuploadBackup = AvatarBackupService.Load(accountId);
        RefreshReuploadItems();
    }

    private void RefreshReuploadItems()
    {
        // The row the reader is on is kept across a refresh: a restore marks an avatar
        // without removing it, and jumping back to the first one made it look gone.
        var shownId = CurrentReupload?.Id;
        ReuploadItems.Clear();
        if (_reuploadBackup is not null)
        {
            foreach (var entry in _reuploadBackup.Avatars.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
            {
                ReuploadItems.Add(new UploadedAvatarItem(entry));
            }
        }

        var shown = 0;
        if (!string.IsNullOrWhiteSpace(shownId))
        {
            for (var index = 0; index < ReuploadItems.Count; index++)
            {
                if (string.Equals(ReuploadItems[index].Id, shownId, StringComparison.Ordinal))
                {
                    shown = index;
                    break;
                }
            }
        }

        ReuploadIndex = shown;
        OnPropertyChanged(nameof(HasReuploadItems));
        OnPropertyChanged(nameof(ReuploadSummaryText));
        OnPropertyChanged(nameof(CurrentReupload));
        OnPropertyChanged(nameof(ReuploadPositionText));
        OnPropertyChanged(nameof(HasNextReupload));
        OnPropertyChanged(nameof(HasPreviousReupload));
        OnPropertyChanged(nameof(CanApplyAvatarUpload));
        OnPropertyChanged(nameof(ReuploadFavoritesText));
        OnPropertyChanged(nameof(ReuploadBundleSummaryText));
        OnPropertyChanged(nameof(ReuploadRestorePlanText));
        OnPropertyChanged(nameof(ReuploadRestoreNameText));
        ApplyAvatarUploadCommand.RaiseCanExecuteChanged();
        SaveCurrentBundleCommand.RaiseCanExecuteChanged();
        RestoreAllBundlesCommand.RaiseCanExecuteChanged();
        SyncReuploadTarget();
        SyncReuploadBundle();
    }

    private void NextReupload()
    {
        if (HasNextReupload)
        {
            ReuploadIndex++;
            SyncReuploadTarget();
        }
    }

    private void PreviousReupload()
    {
        if (HasPreviousReupload)
        {
            ReuploadIndex--;
            SyncReuploadTarget();
        }
    }

    private void MarkReuploaded()
    {
        var item = CurrentReupload;
        if (item is null || _reuploadBackup is null)
        {
            return;
        }

        item.IsReuploaded = !item.IsReuploaded;
        AvatarBackupService.SetReuploaded(_reuploadBackup, item.Id, item.IsReuploaded);
        OnPropertyChanged(nameof(ReuploadSummaryText));
    }

    private void CopyReuploadName()
    {
        var item = CurrentReupload;
        if (item is null)
        {
            return;
        }

        try
        {
            Clipboard.SetText(item.Title);
            BackupStatusText = $"Copied \"{item.Title}\".";
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.ExternalException)
        {
            Debug.WriteLine($"clipboard: {ex.Message}");
        }
    }

    private void OpenReuploadImage()
    {
        var path = CurrentReupload?.ImagePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            BackupStatusText = "That avatar's picture was not saved; run the uploaded backup again.";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            BackupStatusText = "Could not open the picture: " + ex.Message;
        }
    }

    // ------------------------------------------------------------ data health

    /// <summary>The local stores, newest first, so "which one is current" is answerable.</summary>
    public ObservableCollection<DataFileRow> DataFiles { get; } = new();

    private string _dataHealthText = string.Empty;

    public string DataHealthText
    {
        get => _dataHealthText;
        private set => SetProperty(ref _dataHealthText, value);
    }

    /// <summary>
    /// Reads file dates and sizes only - no SQLite open, no request - and names the store
    /// written most recently. The instance-history database is called out separately
    /// because it is the one a reader usually wants to check after a restore.
    /// </summary>
    private void RefreshDataHealth()
    {
        var folder = UserDataPaths.Directory;
        var known = new (string Label, string File)[ ]
        {
            ("Settings", "settings.json"),
            ("Activity feed", "activity.json"),
            ("Friend avatars", "friend-avatars.json"),
            ("Instance history database", "instance-history.db"),
            ("Friend notes", "friend-notes.json")
        };

        var rows = new List<DataFileRow>();
        foreach (var (label, file) in known)
        {
            var path = Path.Combine(folder, file);
            try
            {
                if (!File.Exists(path))
                {
                    rows.Add(new DataFileRow(label, file, null, null));
                    continue;
                }

                var info = new FileInfo(path);
                rows.Add(new DataFileRow(label, file, info.Length, info.LastWriteTime));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                rows.Add(new DataFileRow(label, file, null, null));
            }
        }

        var newest = rows
            .Where(row => row.LastWrite is not null)
            .OrderByDescending(row => row.LastWrite!.Value)
            .FirstOrDefault();

        DataFiles.Clear();
        foreach (var row in rows.OrderByDescending(row => row.LastWrite ?? DateTime.MinValue))
        {
            row.IsNewest = ReferenceEquals(row, newest);
            DataFiles.Add(row);
        }

        var database = rows.FirstOrDefault(row => row.FileName == "instance-history.db");
        var databaseText = database?.Exists == true
            ? $"Instance history database: {database.SizeText}, last written {database.UpdatedText}."
            : "Instance history database: not created yet.";

        DataHealthText = newest is null
            ? databaseText + " Nothing in the data folder has been written yet."
            : $"Newest store: {newest.Label} · {newest.UpdatedText}. {databaseText}";
    }

    private void OpenAvatarBackupFolder()
    {
        var accountId = CurrentUser?.Id;
        var folder = string.IsNullOrWhiteSpace(accountId)
            ? AvatarBackupService.RootFolder
            : AvatarBackupService.FolderFor(accountId);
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

/// <summary>One saved uploaded avatar in the re-upload checklist.</summary>
public sealed class UploadedAvatarItem : ViewModelBase
{
    private bool _isReuploaded;

    public UploadedAvatarItem(UploadedAvatarSnapshot snapshot)
    {
        Id = snapshot.Id;
        Title = snapshot.Title;
        Subtitle = snapshot.Subtitle;
        ImagePath = snapshot.ImageFile;
        Status = snapshot.ReleaseStatus;
        BundlePath = snapshot.HasBundle ? snapshot.BundlePath : string.Empty;
        BundleBytes = snapshot.BundleBytes;
        BundlePlatform = snapshot.BundlePlatform;
        UnityVersion = snapshot.UnityVersion;
        QuestBundlePath = snapshot.HasQuestBundle ? snapshot.QuestBundlePath : string.Empty;
        QuestBundleBytes = snapshot.QuestBundleBytes;
        QuestUnityVersion = snapshot.QuestUnityVersion;
        _isReuploaded = snapshot.Reuploaded;
    }

    private string _bundlePath = string.Empty;
    private long _bundleBytes;
    private string _bundlePlatform = string.Empty;
    private string _questBundlePath = string.Empty;
    private long _questBundleBytes;

    /// <summary>The saved PC .vrca for this avatar, if its bundle was backed up.</summary>
    public string BundlePath
    {
        get => _bundlePath;
        set
        {
            if (SetProperty(ref _bundlePath, value))
            {
                OnPropertyChanged(nameof(HasBundle));
                OnPropertyChanged(nameof(HasAnyBundle));
                OnPropertyChanged(nameof(BundleText));
                OnPropertyChanged(nameof(BundleFilesText));
            }
        }
    }

    public long BundleBytes
    {
        get => _bundleBytes;
        set
        {
            if (SetProperty(ref _bundleBytes, value))
            {
                OnPropertyChanged(nameof(BundleText));
            }
        }
    }

    public string BundlePlatform
    {
        get => _bundlePlatform;
        set
        {
            if (SetProperty(ref _bundlePlatform, value))
            {
                OnPropertyChanged(nameof(BundleText));
            }
        }
    }

    /// <summary>The Unity build the PC bundle was made with, sent back with a restore.</summary>
    public string UnityVersion { get; set; } = string.Empty;

    /// <summary>The saved Quest .vrca, when the avatar had one.</summary>
    public string QuestBundlePath
    {
        get => _questBundlePath;
        set
        {
            if (SetProperty(ref _questBundlePath, value))
            {
                OnPropertyChanged(nameof(HasQuestBundle));
                OnPropertyChanged(nameof(HasAnyBundle));
                OnPropertyChanged(nameof(BundleText));
                OnPropertyChanged(nameof(BundleFilesText));
            }
        }
    }

    public long QuestBundleBytes
    {
        get => _questBundleBytes;
        set
        {
            if (SetProperty(ref _questBundleBytes, value))
            {
                OnPropertyChanged(nameof(BundleText));
            }
        }
    }

    public string QuestUnityVersion { get; set; } = string.Empty;

    public bool HasBundle => !string.IsNullOrWhiteSpace(BundlePath) && File.Exists(BundlePath);

    public bool HasQuestBundle => !string.IsNullOrWhiteSpace(QuestBundlePath) && File.Exists(QuestBundlePath);

    public bool HasAnyBundle => HasBundle || HasQuestBundle;

    public string BundleText
    {
        get
        {
            if (!HasAnyBundle)
            {
                return "No bundle saved for this avatar";
            }

            var parts = new List<string>();
            if (HasBundle)
            {
                parts.Add($"PC {BundleBytes / (1024d * 1024d):N1} MB");
            }

            if (HasQuestBundle)
            {
                parts.Add($"Quest {QuestBundleBytes / (1024d * 1024d):N1} MB");
            }

            return "Bundle saved: " + string.Join(" · ", parts);
        }
    }

    /// <summary>The actual file names, so the folder can be recognised from here.</summary>
    public string BundleFilesText
    {
        get
        {
            var files = new List<string>();
            if (HasBundle)
            {
                files.Add(Path.GetFileName(BundlePath));
            }

            if (HasQuestBundle)
            {
                files.Add(Path.GetFileName(QuestBundlePath));
            }

            return string.Join("  ·  ", files);
        }
    }

    public string Id { get; }

    public string Title { get; }

    public string Subtitle { get; }

    public string ImagePath { get; }

    public string Status { get; }

    public bool HasImage => !string.IsNullOrWhiteSpace(ImagePath);

    public bool IsReuploaded
    {
        get => _isReuploaded;
        set
        {
            if (SetProperty(ref _isReuploaded, value))
            {
                OnPropertyChanged(nameof(StateText));
            }
        }
    }

    public string StateText => IsReuploaded ? "Re-uploaded" : "Not re-uploaded yet";
}

/// <summary>One choice of how far back the Social page counts (0 = all time).</summary>
public sealed record SocialRangeOption(int Days, string Label);

/// <summary>
/// One row of the restore helper: either a backup this computer holds ("restore from")
/// or an account a restore can be aimed at ("into").
/// </summary>
/// <summary>
/// One saved avatar backup in step 1. A row of its own with a button, because a dropdown
/// made choosing another account's backup a selection plus a close that could miss.
/// </summary>
public sealed class ReuploadBackupOption : ViewModelBase
{
    private bool _isSelected;

    public ReuploadBackupOption(
        string accountId,
        string displayName,
        int avatarCount,
        int bundleCount,
        DateTimeOffset savedAt)
    {
        AccountId = accountId;
        DisplayName = displayName;
        AvatarCount = avatarCount;
        BundleCount = bundleCount;
        SavedAt = savedAt;
    }

    public string AccountId { get; }

    public string DisplayName { get; }

    public int AvatarCount { get; }

    public int BundleCount { get; }

    public DateTimeOffset SavedAt { get; }

    /// <summary>The line under the name: what is in it and when it was saved.</summary>
    public string RowHint
    {
        get
        {
            var counts = BundleCount > 0
                ? $"{AvatarCount:N0} avatar(s), {BundleCount:N0} with a bundle"
                : $"{AvatarCount:N0} avatar(s), none with a bundle";
            return SavedAt == DateTimeOffset.MinValue
                ? counts
                : $"{counts} · saved {SavedAt.ToLocalTime():yyyy-MM-dd HH:mm}";
        }
    }

    /// <summary>Whether this row is the backup on screen.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                OnPropertyChanged(nameof(ActionLabel));
            }
        }
    }

    /// <summary>What the row's own button does, so a click is never a guess.</summary>
    public string ActionLabel => IsSelected ? "Showing this backup" : "Use this backup";
}

public sealed record ReuploadAccountOption(
    string AccountId,
    string DisplayName,
    int AvatarCount = 0,
    int BundleCount = 0,
    bool IsSignedIn = false)
{
    public string Label => AvatarCount > 0
        ? $"{DisplayName} · {AvatarCount:N0} avatar(s)" +
          (BundleCount > 0 ? $", {BundleCount:N0} with a bundle" : string.Empty)
        : IsSignedIn
            ? $"{DisplayName} · signed in"
            : DisplayName;

    /// <summary>The line under the name in the restore window's account list.</summary>
    public string RowHint => IsSignedIn
        ? "Signed in now - a restore lands here."
        : "Saved on this PC - the button signs it in without leaving this window.";

    /// <summary>What the row's own button does, so a click is never a guess.</summary>
    public string ActionLabel => IsSignedIn ? "Use this account" : "Sign in & use";
}

/// <summary>One of the account's own avatars a saved picture can be restored onto.</summary>
public sealed record ReuploadTargetAvatar(string Id, string Name, string ImageUrl)
{
    public string Label => string.IsNullOrWhiteSpace(Name) ? Id : Name;
}

/// <summary>One local store on the Data page: does it exist, how big, and when was it last written.</summary>
public sealed class DataFileRow : ViewModelBase
{
    public DataFileRow(string label, string fileName, long? bytes, DateTime? lastWrite)
    {
        Label = label;
        FileName = fileName;
        Bytes = bytes;
        LastWrite = lastWrite;
    }

    public string Label { get; }

    public string FileName { get; }

    public long? Bytes { get; }

    public DateTime? LastWrite { get; }

    public bool Exists => Bytes is not null;

    public string SizeText => Bytes is null
        ? "not created"
        : Bytes.Value >= 1024 * 1024
            ? $"{Bytes.Value / (1024.0 * 1024.0):0.0} MB"
            : $"{Math.Max(1, Bytes.Value / 1024)} KB";

    public string UpdatedText => LastWrite is null
        ? "—"
        : LastWrite.Value.Date == DateTime.Today
            ? $"today {LastWrite.Value:HH:mm}"
            : $"{LastWrite.Value:yyyy-MM-dd HH:mm}";

    private bool _isNewest;

    /// <summary>The store written most recently; the answer to "which one is current".</summary>
    public bool IsNewest
    {
        get => _isNewest;
        set
        {
            if (SetProperty(ref _isNewest, value))
            {
                OnPropertyChanged(nameof(NewestBadge));
            }
        }
    }

    public string NewestBadge => IsNewest ? "NEWEST" : string.Empty;
}

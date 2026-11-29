using System;
using System.Windows;
using System.Windows.Interop;
using VrcCompanion.Controls;
using VrcCompanion.Services;

namespace VrcCompanion;

/// <summary>
/// The window's desktop shell: the tray icon, the global hotkeys and the lock
/// cover. Kept out of MainWindow.xaml.cs because none of it touches the section
/// cache, the polls or the image pipeline - it only shows, hides and covers the
/// same window.
/// </summary>
public partial class MainWindow
{
    private void InitializeDesktopShell()
    {
        SourceInitialized += (_, _) => AttachDesktopHotkeys();
        Loaded += (_, _) =>
        {
            if (_viewModel.StartMinimized && _trayIcon is not null)
            {
                HideToTray();
            }
        };
    }

    private void AttachDesktopHotkeys()
    {
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            _hotkeys = new GlobalHotkey();
            _hotkeys.PanicPressed += () => _ = _viewModel.PanicAsync();
            _hotkeys.ToggleWindowPressed += ToggleWindowFromTray;
            _hotkeys.LockPressed += _viewModel.LockNow;
            _hotkeys.Attach(handle);
            ApplyHotkeys();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            LifecycleLog.Write($"hotkeys: {ex.Message}");
        }
    }

    private void ApplyHotkeys()
    {
        if (_hotkeys is null)
        {
            return;
        }

        _hotkeys.Apply(
            _viewModel.HotkeysEnabled,
            _viewModel.HotkeyPanic,
            _viewModel.HotkeyToggleWindow,
            _viewModel.HotkeyLock);

        if (!string.IsNullOrWhiteSpace(_hotkeys.LastError))
        {
            _viewModel.NotifyInfo("Shortcut not registered: " + _hotkeys.LastError);
        }
    }

    /// <summary>The Desktop tab can turn the tray icon on or off without a restart.</summary>
    private void ApplyTrayIconSetting()
    {
        if (_viewModel.TrayIconEnabled)
        {
            EnsureTrayIcon();
            return;
        }

        _trayIcon?.Dispose();
        _trayIcon = null;
    }

    private void EnsureTrayIcon()
    {
        if (_trayIcon is not null)
        {
            return;
        }

        _trayIcon = new TrayIcon();
        if (!_trayIcon.Show())
        {
            _trayIcon.Dispose();
            _trayIcon = null;
            LifecycleLog.Write("tray: the icon could not be created");
            return;
        }

        // A click on the icon raises the window when it is behind something and
        // tucks it away when it is the window you are already looking at.
        _trayIcon.OpenRequested += ToggleWindowFromTray;
        _trayIcon.SidebarRequested += () => _viewModel.ToggleCompactCommand.Execute(null);
        _trayIcon.LockRequested += _viewModel.LockNow;
        _trayIcon.PanicRequested += () => _ = _viewModel.PanicAsync();
        _trayIcon.ExitRequested += ExitFromTray;
    }

    private void ToggleWindowFromTray()
    {
        if (IsVisible && WindowState != WindowState.Minimized && IsActive)
        {
            HideToTray();
            return;
        }

        ShowMainWindow();
    }

    private void ShowMainWindow()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        // A process in the background sometimes cannot take the foreground; the
        // topmost pulse is the documented workaround and is undone at once.
        Topmost = true;
        Topmost = false;
        Focus();
        _viewModel.SetMainWindowVisible(true);
    }

    private void HideToTray()
    {
        if (_trayIcon is null)
        {
            // Without a tray icon, hiding would strand the app.
            WindowState = WindowState.Minimized;
            return;
        }

        Hide();
        _viewModel.SetMainWindowVisible(false);
    }

    private void ExitFromTray()
    {
        _reallyClosing = true;
        try
        {
            Close();
        }
        finally
        {
            Application.Current?.Shutdown();
        }
    }

    private void ApplyLockState()
    {
        if (_viewModel.IsLocked)
        {
            if (_lockWindow is not null)
            {
                _lockWindow.Activate();
                return;
            }

            _lockWindow = new LockWindow(_viewModel.TryUnlock);
            _lockWindow.Closed += (_, _) => _lockWindow = null;
            _lockWindow.Show();
            _lockWindow.Activate();
        }
        else if (_lockWindow is not null)
        {
            var window = _lockWindow;
            _lockWindow = null;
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
}

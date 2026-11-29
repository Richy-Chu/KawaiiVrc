using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace VrcCompanion.Services;

/// <summary>
/// The notification-area icon. It owns a message-only window purely to receive
/// the icon's callback messages, and its menu opens the app, locks it, runs
/// panic or quits. No WinForms is involved, so the app keeps its WPF-only
/// dependency set.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const int WmApp = 0x8000;
    private const int WmTrayCallback = WmApp + 1;
    private const int WmLButtonUp = 0x0202;
    private const int WmLButtonDoubleClick = 0x0203;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;

    private const uint MfString = 0x00000000;
    private const uint MfSeparator = 0x00000800;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCommand = 0x0100;

    private const int CommandOpen = 1;
    private const int CommandSidebar = 2;
    private const int CommandLock = 3;
    private const int CommandPanic = 4;
    private const int CommandExit = 5;

    private HwndSource? _source;
    private IntPtr _icon;
    private bool _added;
    private readonly uint _id = 1;

    public event Action? OpenRequested;

    /// <summary>The compact sidebar, which the tray can open beside the window.</summary>
    public event Action? SidebarRequested;

    public event Action? LockRequested;

    public event Action? PanicRequested;

    public event Action? ExitRequested;

    public bool IsVisible => _added;

    /// <summary>Creates the icon. Safe to call twice; the second call keeps the first icon.</summary>
    public bool Show()
    {
        if (_added)
        {
            return true;
        }

        try
        {
            var parameters = new HwndSourceParameters("KawaiiVrcTray")
            {
                ParentWindow = new IntPtr(-3), // HWND_MESSAGE: a message-only window.
                WindowStyle = 0,
                Width = 0,
                Height = 0
            };
            _source = new HwndSource(parameters);
            _source.AddHook(WndProc);

            _icon = LoadApplicationIcon();
            var data = CreateData();
            _added = Shell_NotifyIcon(NimAdd, ref data);
            return _added;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ExternalException or DllNotFoundException)
        {
            Debug.WriteLine($"tray icon: {ex.Message}");
            _added = false;
            return false;
        }
    }

    public void Hide()
    {
        if (!_added || _source is null)
        {
            return;
        }

        var data = CreateData();
        Shell_NotifyIcon(NimDelete, ref data);
        _added = false;
    }

    /// <summary>A balloon for something the reader should notice even while hidden.</summary>
    public void Notify(string title, string text)
    {
        if (!_added || _source is null)
        {
            return;
        }

        var data = CreateData();
        data.uFlags = NifInfo;
        data.szInfoTitle = Truncate(title, 63);
        data.szInfo = Truncate(text, 255);
        data.dwInfoFlags = 0x00000001; // NIIF_INFO
        Shell_NotifyIcon(NimModify, ref data);
    }

    private NOTIFYICONDATA CreateData() => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _source?.Handle ?? IntPtr.Zero,
        uID = _id,
        uFlags = NifMessage | NifIcon | NifTip,
        uCallbackMessage = WmTrayCallback,
        hIcon = _icon,
        szTip = "KawaiiVrc - friends, activity and alerts"
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmTrayCallback)
        {
            return IntPtr.Zero;
        }

        var mouse = lParam.ToInt32();
        if (mouse is WmLButtonUp or WmLButtonDoubleClick)
        {
            OpenRequested?.Invoke();
            handled = true;
        }
        else if (mouse is WmRButtonUp or WmContextMenu)
        {
            ShowMenu();
            handled = true;
        }

        return IntPtr.Zero;
    }

    private void ShowMenu()
    {
        if (_source is null)
        {
            return;
        }

        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            return;
        }

        try
        {
            AppendMenu(menu, MfString, CommandOpen, "Open KawaiiVrc");
            AppendMenu(menu, MfString, CommandSidebar, "Sidebar");
            AppendMenu(menu, MfString, CommandLock, "Lock");
            AppendMenu(menu, MfString, CommandPanic, "Panic");
            AppendMenu(menu, MfSeparator, 0, null);
            AppendMenu(menu, MfString, CommandExit, "Exit");

            GetCursorPos(out var point);
            // Without the foreground window the menu does not close when the
            // reader clicks elsewhere, which is a classic tray bug.
            SetForegroundWindow(_source.Handle);
            var command = TrackPopupMenuEx(
                menu,
                TpmRightButton | TpmReturnCommand,
                point.X,
                point.Y,
                _source.Handle,
                IntPtr.Zero);
            PostMessage(_source.Handle, 0x0000, IntPtr.Zero, IntPtr.Zero);

            switch (command)
            {
                case CommandOpen:
                    OpenRequested?.Invoke();
                    break;
                case CommandSidebar:
                    SidebarRequested?.Invoke();
                    break;
                case CommandLock:
                    LockRequested?.Invoke();
                    break;
                case CommandPanic:
                    PanicRequested?.Invoke();
                    break;
                case CommandExit:
                    ExitRequested?.Invoke();
                    break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private static IntPtr LoadApplicationIcon()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(path) &&
                ExtractIconEx(path, 0, out var large, out var small, 1) > 0)
            {
                if (small != IntPtr.Zero)
                {
                    if (large != IntPtr.Zero)
                    {
                        DestroyIcon(large);
                    }
                    return small;
                }
                return large;
            }
        }
        catch (Exception ex) when (ex is ExternalException or DllNotFoundException)
        {
            Debug.WriteLine($"tray icon load: {ex.Message}");
        }

        return IntPtr.Zero;
    }

    private static string Truncate(string text, int length)
        => text.Length <= length ? text : text[..length];

    public void Dispose()
    {
        Hide();
        if (_icon != IntPtr.Zero)
        {
            DestroyIcon(_icon);
            _icon = IntPtr.Zero;
        }

        if (_source is not null)
        {
            _source.RemoveHook(WndProc);
            _source.Dispose();
            _source = null;
        }
    }

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NifInfo = 0x00000010;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "Shell_NotifyIconW")]
    private static extern bool Shell_NotifyIcon(uint message, ref NOTIFYICONDATA data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int ExtractIconEx(string path, int index, out IntPtr large, out IntPtr small, int count);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, int id, string? text);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr window, IntPtr parameters);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}

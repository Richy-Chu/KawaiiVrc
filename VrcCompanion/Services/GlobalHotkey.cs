using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace VrcCompanion.Services;

/// <summary>
/// Registers system-wide hotkeys on the main window's message loop. A gesture
/// that another app already holds fails to register; the reader is told rather
/// than left with a shortcut that silently does nothing.
/// </summary>
public sealed class GlobalHotkey : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const int IdPanic = 0x4B01;
    private const int IdToggle = 0x4B02;
    private const int IdLock = 0x4B03;

    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;

    private HwndSource? _source;
    private IntPtr _handle;

    public event Action? PanicPressed;

    public event Action? ToggleWindowPressed;

    public event Action? LockPressed;

    /// <summary>Gestures that could not be registered, by purpose.</summary>
    public string LastError { get; private set; } = string.Empty;

    public void Attach(IntPtr handle)
    {
        if (_handle == handle && _source is not null)
        {
            return;
        }

        Detach();
        _handle = handle;
        _source = HwndSource.FromHwnd(handle);
        _source?.AddHook(WndProc);
    }

    /// <summary>
    /// Registers the three shortcuts. An empty gesture disables that one. The
    /// previous set is removed first, so changing a shortcut in settings needs
    /// no restart.
    /// </summary>
    public void Apply(bool enabled, string? panic, string? toggleWindow, string? lockWindow)
    {
        UnregisterAll();
        LastError = string.Empty;
        if (!enabled || _handle == IntPtr.Zero)
        {
            return;
        }

        var failures = new List<string>();
        if (!TryRegister(IdPanic, panic, "Panic", failures))
        {
            // Already noted.
        }
        TryRegister(IdToggle, toggleWindow, "Show/hide", failures);
        TryRegister(IdLock, lockWindow, "Lock", failures);
        LastError = string.Join(", ", failures);
    }

    private bool TryRegister(int id, string? gesture, string label, List<string> failures)
    {
        if (string.IsNullOrWhiteSpace(gesture))
        {
            return false;
        }

        if (!TryParse(gesture, out var modifiers, out var virtualKey))
        {
            failures.Add($"{label}: '{gesture}' is not a shortcut");
            return false;
        }

        if (!RegisterHotKey(_handle, id, modifiers, virtualKey))
        {
            failures.Add($"{label}: {gesture} is already taken");
            return false;
        }

        return true;
    }

    /// <summary>Parses "Ctrl+Shift+P" into Win32 modifiers and a virtual key.</summary>
    public static bool TryParse(string? gesture, out uint modifiers, out uint virtualKey)
    {
        modifiers = 0;
        virtualKey = 0;
        if (string.IsNullOrWhiteSpace(gesture))
        {
            return false;
        }

        var parts = gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
        {
            return false;
        }

        for (var index = 0; index < parts.Length; index++)
        {
            var part = parts[index];
            var isLast = index == parts.Length - 1;
            if (!isLast)
            {
                switch (part.ToLowerInvariant())
                {
                    case "ctrl" or "control":
                        modifiers |= ModControl;
                        continue;
                    case "shift":
                        modifiers |= ModShift;
                        continue;
                    case "alt":
                        modifiers |= ModAlt;
                        continue;
                    case "win" or "windows":
                        modifiers |= ModWin;
                        continue;
                    default:
                        return false;
                }
            }

            if (!Enum.TryParse<Key>(part, ignoreCase: true, out var key) ||
                key is Key.None or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift)
            {
                if (!TryParseFunctionKey(part, out key))
                {
                    return false;
                }
            }

            virtualKey = (uint)KeyInterop.VirtualKeyFromKey(key);
            return virtualKey != 0;
        }

        return false;
    }

    /// <summary>"F5" and digits are not all Key enum names; accept them by name.</summary>
    private static bool TryParseFunctionKey(string part, out Key key)
    {
        key = Key.None;
        if (part.Length >= 2 && (part[0] is 'F' or 'f') && int.TryParse(part[1..], out var number) &&
            number is >= 1 and <= 24)
        {
            key = (Key)((int)Key.F1 + number - 1);
            return true;
        }

        if (part.Length >= 2 && (part[0] is 'D' or 'd') && int.TryParse(part[1..], out var digit) &&
            digit is >= 0 and <= 9)
        {
            key = (Key)((int)Key.D0 + digit);
            return true;
        }

        return false;
    }

    private IntPtr WndProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmHotkey)
        {
            return IntPtr.Zero;
        }

        handled = true;
        switch (wParam.ToInt32())
        {
            case IdPanic:
                PanicPressed?.Invoke();
                break;
            case IdToggle:
                ToggleWindowPressed?.Invoke();
                break;
            case IdLock:
                LockPressed?.Invoke();
                break;
        }

        return IntPtr.Zero;
    }

    private void UnregisterAll()
    {
        if (_handle == IntPtr.Zero)
        {
            return;
        }

        foreach (var id in new[] { IdPanic, IdToggle, IdLock })
        {
            try
            {
                UnregisterHotKey(_handle, id);
            }
            catch (Exception ex) when (ex is ExternalException or DllNotFoundException)
            {
                Debug.WriteLine($"hotkey unregister: {ex.Message}");
            }
        }
    }

    public void Detach()
    {
        UnregisterAll();
        if (_source is not null)
        {
            _source.RemoveHook(WndProc);
            _source = null;
        }
        _handle = IntPtr.Zero;
    }

    public void Dispose() => Detach();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr window, int id);
}

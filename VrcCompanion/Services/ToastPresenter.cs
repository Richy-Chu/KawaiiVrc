using System.Windows;
using VrcCompanion.Controls;

namespace VrcCompanion.Services;

/// <summary>
/// Shows alerts bottom-right, newest at the bottom, at most three at a time.
/// A fourth alert replaces the oldest so a burst of friend updates cannot
/// cover the screen.
/// </summary>
public sealed class ToastPresenter
{
    private const int Maximum = 3;
    private readonly List<ToastWindow> _windows = new();
    private readonly object _sync = new();

    /// <summary>Updated from settings; false stops every toast.</summary>
    public bool Enabled { get; set; } = true;

    public int Seconds { get; set; } = 7;

    public int ShownCount { get; private set; }

    public void Show(AlertMessage message, Action<AlertMessage>? activate)
    {
        if (!Enabled)
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return;
        }

        if (!dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => Show(message, activate));
            return;
        }

        lock (_sync)
        {
            while (_windows.Count >= Maximum)
            {
                var oldest = _windows[0];
                _windows.RemoveAt(0);
                try
                {
                    oldest.Close();
                }
                catch (InvalidOperationException)
                {
                    // Already closing.
                }
            }

            var window = new ToastWindow(message, Seconds, activate);
            window.Closed += (_, _) =>
            {
                lock (_sync)
                {
                    _windows.Remove(window);
                }
                Reposition();
            };
            _windows.Add(window);
            window.Show();
            ShownCount++;
            Reposition();
        }
    }

    public void CloseAll()
    {
        lock (_sync)
        {
            foreach (var window in _windows.ToList())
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
            _windows.Clear();
        }
    }

    private void Reposition()
    {
        var area = SystemParameters.WorkArea;
        var offset = 12.0;
        for (var index = _windows.Count - 1; index >= 0; index--)
        {
            var window = _windows[index];
            var height = window.ActualHeight > 0 ? window.ActualHeight : 84;
            window.Left = Math.Max(area.Left, area.Right - window.Width - 16);
            window.Top = Math.Max(area.Top, area.Bottom - offset - height);
            offset += height + 8;
        }
    }
}

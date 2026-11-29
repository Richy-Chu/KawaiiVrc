using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;

namespace VrcCompanion.Controls;

/// <summary>
/// Covers every screen until the right code is entered. It is a plain window
/// rather than an overlay so it also covers the app when the main window is in
/// the tray, and so nothing underneath can be clicked.
/// </summary>
public partial class LockWindow : Window
{
    private readonly Func<string, bool> _unlock;
    private bool _unlocked;

    public LockWindow()
    {
        InitializeComponent();
        _unlock = _ => false;
    }

    public LockWindow(Func<string, bool> unlock)
        : this()
    {
        _unlock = unlock;
        Loaded += (_, _) =>
        {
            PinBox.Focus();
            Keyboard.Focus(PinBox);
        };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_unlocked)
        {
            // Alt+F4 is not a way past a lock.
            e.Cancel = true;
        }
        base.OnClosing(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    private void OnPinKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            TryUnlock();
            e.Handled = true;
        }
    }

    private void OnUnlockClick(object sender, RoutedEventArgs e) => TryUnlock();

    private void TryUnlock()
    {
        if (_unlock(PinBox.Password))
        {
            _unlocked = true;
            Close();
            return;
        }

        ErrorText.Visibility = Visibility.Visible;
        PinBox.Clear();
        PinBox.Focus();
    }
}

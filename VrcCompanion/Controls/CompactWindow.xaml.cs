using System;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace VrcCompanion.Controls;

/// <summary>
/// The narrow sidebar window: presence at the top, every online friend, and
/// the three actions a reader needs without the full window. It shares the
/// shell's view model, so signing out, locking and panic behave exactly as
/// they do in the main window.
///
/// The window has no chrome, so it carries its own drag bar and resize grip,
/// and it remembers where it was left. Opening a profile from a row no longer
/// takes the sidebar away: the main window shows over it and the sidebar stays
/// exactly where it was.
/// </summary>
public partial class CompactWindow : Window
{
    private readonly Action? _closed;

    public CompactWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => RestoreWindowBounds();
    }

    public CompactWindow(object viewModel, Action? closed = null)
        : this()
    {
        DataContext = viewModel;
        _closed = closed;
    }

    private void RestoreWindowBounds()
    {
        if (DataContext is ViewModels.MainViewModel shell)
        {
            shell.RestoreCompactBounds(this);
        }
    }

    /// <summary>
    /// Moves the window by the header. The header grid is hit-testable across its
    /// whole width, so the empty space between the title and the buttons drags
    /// too; double-clicking still opens the main window.
    /// </summary>
    private void OnHeaderDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            if (DataContext is ViewModels.MainViewModel shell)
            {
                shell.OpenMainWindow();
            }
            return;
        }

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // The button was released before the drag started.
        }
    }

    private void OnResizeGrip(object sender, DragDeltaEventArgs e)
    {
        Width = Math.Max(MinWidth, ActualWidth + e.HorizontalChange);
        Height = Math.Max(MinHeight, ActualHeight + e.VerticalChange);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is ViewModels.MainViewModel shell)
        {
            shell.SaveCompactBounds(this);
        }

        _closed?.Invoke();
        base.OnClosed(e);
    }
}

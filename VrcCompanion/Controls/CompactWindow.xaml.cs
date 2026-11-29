using System;
using System.Windows;
using System.Windows.Input;

namespace VrcCompanion.Controls;

/// <summary>
/// The narrow sidebar window: presence at the top, every online friend, and
/// the three actions a reader needs without the full window. It shares the
/// shell's view model, so signing out, locking and panic behave exactly as
/// they do in the main window.
/// </summary>
public partial class CompactWindow : Window
{
    private readonly Action? _closed;

    public CompactWindow()
    {
        InitializeComponent();
        MainWindowViewModelTypeCheck();
    }

    public CompactWindow(object viewModel, Action? closed = null)
        : this()
    {
        DataContext = viewModel;
        _closed = closed;
    }

    private static void MainWindowViewModelTypeCheck()
    {
        // The DataContext is the shell; nothing else is needed at construction.
    }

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

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed?.Invoke();
        base.OnClosed(e);
    }
}

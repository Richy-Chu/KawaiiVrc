using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using VrcCompanion.Services;

namespace VrcCompanion.Controls;

/// <summary>
/// One desktop alert. It is its own topmost window so it appears while the main
/// window is in the tray or behind VRChat, and it never takes focus.
/// </summary>
public partial class ToastWindow : Window
{
    private readonly DispatcherTimer _timer;
    private readonly Action<AlertMessage>? _activate;
    private readonly AlertMessage _message;

    public ToastWindow()
    {
        InitializeComponent();
        _timer = new DispatcherTimer();
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            Close();
        };
        _message = new AlertMessage(NotificationKind.Notification, string.Empty, string.Empty);
    }

    public ToastWindow(AlertMessage message, int seconds, Action<AlertMessage>? activate)
        : this()
    {
        _message = message;
        _activate = activate;
        TitleText.Text = message.Title;
        BodyText.Text = message.Body;
        BodyText.Visibility = string.IsNullOrWhiteSpace(message.Body) ? Visibility.Collapsed : Visibility.Visible;
        Glyph.Text = GlyphFor(message.Kind);
        HintText.Visibility = activate is null ? Visibility.Collapsed : Visibility.Visible;
        _timer.Interval = TimeSpan.FromSeconds(Math.Clamp(seconds, 3, 30));
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        _timer.Start();
    }

    private void OnSurfaceClick(object sender, MouseButtonEventArgs e)
    {
        _timer.Stop();
        try
        {
            _activate?.Invoke(_message);
        }
        finally
        {
            Close();
        }
    }

    private void OnSurfaceEnter(object sender, MouseEventArgs e) => _timer.Stop();

    private void OnSurfaceLeave(object sender, MouseEventArgs e)
    {
        if (IsVisible)
        {
            _timer.Start();
        }
    }

    private static string GlyphFor(NotificationKind kind) => kind switch
    {
        NotificationKind.FriendOnline => "\uE716",
        NotificationKind.FriendOffline => "\uE716",
        NotificationKind.FriendJoinedWorld => "\uE7F4",
        NotificationKind.Invite => "\uE8FA",
        NotificationKind.InviteRequest => "\uE8FA",
        NotificationKind.FriendRequest => "\uE8FA",
        NotificationKind.GroupInvite => "\uE902",
        _ => "\uEA8F"
    };
}

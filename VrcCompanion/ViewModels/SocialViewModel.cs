using System.Collections.ObjectModel;
using System.Windows;
using VrcCompanion.Models;
using VrcCompanion.Services;

namespace VrcCompanion.ViewModels;

public sealed record SocialPersonRow(
    string UserId,
    string Name,
    string Initial,
    string AvatarUrl,
    string TimeText,
    string SessionsText,
    double BarWidth);

public sealed record SocialWorldRow(
    string WorldId,
    string Name,
    string ThumbnailUrl,
    string TimeText,
    string VisitsText,
    double BarWidth);

public sealed record SocialDayRow(string Label, string TimeText, double BarHeight);

/// <summary>
/// The Social page: hours played, the people those hours were spent with, the
/// worlds, and the last week. Everything comes from the local instance history
/// through the same provider the Media page uses, built off the UI thread and
/// at most once a minute.
/// </summary>
public sealed class SocialViewModel : ViewModelBase
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(1);

    private Func<IReadOnlyList<InstanceHistoryEntry>>? _entries;
    private Func<int>? _rangeDays;
    private DateTimeOffset _lastBuilt = DateTimeOffset.MinValue;
    private bool _building;
    private bool _isLoading;
    private string _statusText = string.Empty;
    private string _rangeLabel = "All time";
    private string _totalTimeText = "0m";
    private string _sessionText = "0";
    private string _worldText = "0";
    private string _peopleText = "0";

    public SocialViewModel()
    {
        RefreshCommand = new RelayCommand(() => Refresh(force: true));
    }

    public ObservableCollection<SocialPersonRow> People { get; } = new();

    public ObservableCollection<SocialWorldRow> Worlds { get; } = new();

    public ObservableCollection<SocialDayRow> Days { get; } = new();

    public RelayCommand RefreshCommand { get; }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value))
            {
                OnPropertyChanged(nameof(HasNoData));
            }
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string RangeLabel
    {
        get => _rangeLabel;
        private set => SetProperty(ref _rangeLabel, value);
    }

    public string TotalTimeText
    {
        get => _totalTimeText;
        private set => SetProperty(ref _totalTimeText, value);
    }

    public string SessionText
    {
        get => _sessionText;
        private set => SetProperty(ref _sessionText, value);
    }

    public string WorldText
    {
        get => _worldText;
        private set => SetProperty(ref _worldText, value);
    }

    public string PeopleText
    {
        get => _peopleText;
        private set => SetProperty(ref _peopleText, value);
    }

    public bool HasData => People.Count > 0 || Worlds.Count > 0;

    public bool HasNoData => !IsLoading && !HasData;

    public bool HasPeople => People.Count > 0;

    public bool HasWorlds => Worlds.Count > 0;

    /// <summary>Called once by the shell, with the Media page's own history provider.</summary>
    public void Configure(Func<IReadOnlyList<InstanceHistoryEntry>> entries, Func<int> rangeDays)
    {
        _entries = entries;
        _rangeDays = rangeDays;
    }

    /// <summary>Only the visible section refreshes, so a background tab costs nothing.</summary>
    public void SetActive(bool active)
    {
        if (active)
        {
            Refresh(force: false);
        }
    }

    public void Refresh(bool force)
    {
        if (_entries is null || _rangeDays is null || _building)
        {
            return;
        }

        if (!force && DateTimeOffset.UtcNow - _lastBuilt < RefreshInterval)
        {
            return;
        }

        _building = true;
        IsLoading = true;
        _ = BuildAsync(force);
    }

    private async Task BuildAsync(bool force)
    {
        try
        {
            var entries = _entries;
            var range = _rangeDays;
            if (entries is null || range is null)
            {
                return;
            }

            var days = range();
            var summary = await Task.Run(() => SocialSummary.Build(entries(), days, DateTimeOffset.UtcNow))
                .ConfigureAwait(false);
            _lastBuilt = DateTimeOffset.UtcNow;

            var apply = () => Apply(summary);
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
            {
                apply();
            }
            else
            {
                dispatcher.BeginInvoke(apply);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            StatusText = "The history could not be read right now.";
        }
        finally
        {
            _building = false;
        }
    }

    private void Apply(SocialSummary summary)
    {
        People.Clear();
        foreach (var person in summary.People)
        {
            People.Add(new SocialPersonRow(
                person.UserId,
                person.DisplayName,
                Initial(person.DisplayName),
                person.AvatarUrl,
                FormatDuration(person.Duration),
                person.Sessions == 1 ? "1 session" : $"{person.Sessions} sessions",
                Bar(person.Duration, summary.People.Count > 0 ? summary.People[0].Duration : TimeSpan.Zero)));
        }

        Worlds.Clear();
        foreach (var world in summary.Worlds)
        {
            Worlds.Add(new SocialWorldRow(
                world.WorldId,
                world.WorldName,
                world.ThumbnailUrl,
                FormatDuration(world.Duration),
                world.Visits == 1 ? "1 visit" : $"{world.Visits} visits",
                Bar(world.Duration, summary.Worlds.Count > 0 ? summary.Worlds[0].Duration : TimeSpan.Zero)));
        }

        Days.Clear();
        var longest = summary.Days.Count == 0 ? TimeSpan.Zero : summary.Days.Max(day => day.Duration);
        foreach (var day in summary.Days)
        {
            Days.Add(new SocialDayRow(
                day.Day.ToString("ddd"),
                day.Duration == TimeSpan.Zero ? "–" : FormatDuration(day.Duration),
                longest == TimeSpan.Zero ? 2 : Math.Max(2, day.Duration.TotalMinutes / longest.TotalMinutes * 64)));
        }

        RangeLabel = summary.RangeLabel;
        TotalTimeText = FormatDuration(summary.TotalDuration);
        SessionText = summary.SessionCount.ToString("N0");
        WorldText = summary.WorldCount.ToString("N0");
        PeopleText = summary.PeopleCount.ToString("N0");
        StatusText = summary.IsEmpty
            ? "No sessions recorded yet. Your own VRChat log fills this in as you play."
            : $"From your own logs · {summary.RangeLabel.ToLowerInvariant()}";

        IsLoading = false;
        OnPropertyChanged(nameof(HasData));
        OnPropertyChanged(nameof(HasNoData));
        OnPropertyChanged(nameof(HasPeople));
        OnPropertyChanged(nameof(HasWorlds));
    }

    private static double Bar(TimeSpan value, TimeSpan maximum)
        => maximum <= TimeSpan.Zero ? 0 : Math.Max(3, value.TotalMinutes / maximum.TotalMinutes * 150);

    public static string FormatDuration(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            return "0m";
        }

        if (duration.TotalHours >= 1)
        {
            var hours = (int)duration.TotalHours;
            var minutes = duration.Minutes;
            return minutes == 0 ? $"{hours}h" : $"{hours}h {minutes}m";
        }

        return $"{Math.Max(1, (int)Math.Round(duration.TotalMinutes))}m";
    }

    private static string Initial(string name)
    {
        var text = name.Trim();
        return text.Length == 0 ? "?" : text[..1].ToUpperInvariant();
    }
}

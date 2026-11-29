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
    double BarWidth,
    bool IsSelf = false)
{
    /// <summary>The name with a plain "(you)" so the reader's own row is never read as a stranger.</summary>
    public string Label => IsSelf ? $"{Name} (you)" : Name;

    public string SelfBadge => IsSelf ? "YOU" : string.Empty;
}

/// <summary>Somebody who was in one visited instance, ready for the session popup.</summary>
public sealed record SocialSessionPersonRow(
    string UserId,
    string Name,
    string Initial,
    string AvatarUrl,
    string TimeText,
    bool IsSelf = false)
{
    public string Label => IsSelf ? $"{Name} (you)" : Name;

    public string SelfBadge => IsSelf ? "YOU" : string.Empty;
}

/// <summary>One visit with the selected person, ready for the Social list.</summary>
public sealed record SocialSessionRow(
    string WorldId,
    string WorldName,
    string WorldThumbnailUrl,
    string DetailText,
    string TimeText,
    string PeopleText,
    IReadOnlyList<SocialSessionPersonRow> Participants)
{
    public string LocationText => Participants.Count == 0
        ? "Nobody else recorded in the log for this visit."
        : Participants.Count == 1
            ? "1 person was in this instance with you."
            : $"{Participants.Count} people were in this instance with you.";
};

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

    /// <summary>Raised when a session row should open its world through the shell.</summary>
    public event Action<string>? OpenSessionWorldRequested;

    public SocialViewModel()
    {
        RefreshCommand = new RelayCommand(() => Refresh(force: true));
        ShowSessionsCommand = new RelayCommand<SocialPersonRow>(ShowSessions, row => row is not null);
        CloseSessionsCommand = new RelayCommand(() =>
        {
            CloseSession();
            _sessionRows.Clear();
            SelectedPerson = null;
            Sessions.Clear();
            OnPropertyChanged(nameof(SessionsSummaryText));
        });
        OpenSessionCommand = new RelayCommand<SocialSessionRow>(OpenSession, row => row is not null);
        CloseSessionCommand = new RelayCommand(CloseSession, () => HasOpenSession);
        PreviousSessionCommand = new RelayCommand(
            () => StepSession(-1),
            () => SessionIndex > 0);
        NextSessionCommand = new RelayCommand(
            () => StepSession(1),
            () => SessionIndex >= 0 && SessionIndex < _sessionRows.Count - 1);
        OpenSessionWorldCommand = new RelayCommand(
            () =>
            {
                var row = CurrentSession;
                if (row is not null && !string.IsNullOrWhiteSpace(row.WorldId))
                {
                    OpenSessionWorldRequested?.Invoke(row.WorldId);
                }
            },
            () => CurrentSession is { } row && !string.IsNullOrWhiteSpace(row.WorldId));
    }

    /// <summary>
    /// Lists every visit with one person. A session count on the page is a number;
    /// this is the list behind it, so "3 sessions" can be looked at instead of
    /// guessed at.
    /// </summary>
    private void ShowSessions(SocialPersonRow? row)
    {
        if (row is null)
        {
            return;
        }

        SelectedPerson = row;
        Sessions.Clear();
        _sessionRows.Clear();
        CloseSession();

        var entries = _entries;
        if (entries is not null)
        {
            var since = _rangeDays is { } range && range() > 0
                ? DateTimeOffset.UtcNow.AddDays(-range())
                : DateTimeOffset.MinValue;

            foreach (var session in SocialSummary.SessionsFor(entries(), row.UserId, row.Name, SelfUserId)
                         .Where(session => (session.JoinedAt + session.Duration) >= since))
            {
                var participants = session.Participants
                    .Select(person => new SocialSessionPersonRow(
                        person.UserId,
                        person.DisplayName,
                        Initial(person.DisplayName),
                        person.AvatarUrl,
                        FormatDuration(person.Duration),
                        person.IsSelf))
                    .ToList();

                var sessionRow = new SocialSessionRow(
                    session.WorldId,
                    session.WorldName,
                    session.WorldThumbnailUrl,
                    session.JoinedAt.ToLocalTime().ToString("ddd d MMM · HH:mm"),
                    FormatDuration(session.Duration),
                    participants.Count == 1 ? "1 person there" : $"{participants.Count} people there",
                    participants);
                _sessionRows.Add(sessionRow);
                Sessions.Add(sessionRow);
            }
        }

        OnPropertyChanged(nameof(SessionsSummaryText));
    }

    // --------------------------------------------------- one session, opened

    private readonly List<SocialSessionRow> _sessionRows = new();
    private SocialSessionRow? _currentSession;
    private int _sessionIndex = -1;

    /// <summary>
    /// The popup behind one session row: who was there, for how long, and the
    /// world it happened in, with Previous/Next across this person's visits.
    /// </summary>
    private void OpenSession(SocialSessionRow? row)
    {
        if (row is null)
        {
            return;
        }

        var index = _sessionRows.IndexOf(row);
        if (index < 0)
        {
            _sessionRows.Add(row);
            index = _sessionRows.Count - 1;
        }

        _sessionIndex = index;
        ShowSession(row);
    }

    private void StepSession(int delta)
    {
        var next = _sessionIndex + delta;
        if (next < 0 || next >= _sessionRows.Count)
        {
            return;
        }

        _sessionIndex = next;
        ShowSession(_sessionRows[next]);
    }

    private void ShowSession(SocialSessionRow row)
    {
        _currentSession = row;
        SessionPeople.Clear();
        foreach (var person in row.Participants)
        {
            SessionPeople.Add(person);
        }

        OnPropertyChanged(nameof(CurrentSession));
        OnPropertyChanged(nameof(HasOpenSession));
        OnPropertyChanged(nameof(SessionWorldName));
        OnPropertyChanged(nameof(SessionWorldThumbnailUrl));
        OnPropertyChanged(nameof(SessionWhenText));
        OnPropertyChanged(nameof(SessionDurationText));
        OnPropertyChanged(nameof(SessionPeopleTitle));
        OnPropertyChanged(nameof(SessionPeopleNote));
        OnPropertyChanged(nameof(SessionIndexText));
        OnPropertyChanged(nameof(HasPreviousSession));
        OnPropertyChanged(nameof(HasNextSession));
        PreviousSessionCommand.RaiseCanExecuteChanged();
        NextSessionCommand.RaiseCanExecuteChanged();
        OpenSessionWorldCommand.RaiseCanExecuteChanged();
        CloseSessionCommand.RaiseCanExecuteChanged();
    }

    private void CloseSession()
    {
        if (_currentSession is null)
        {
            return;
        }

        _currentSession = null;
        _sessionIndex = -1;
        SessionPeople.Clear();
        OnPropertyChanged(nameof(CurrentSession));
        OnPropertyChanged(nameof(HasOpenSession));
        OnPropertyChanged(nameof(SessionIndexText));
        OnPropertyChanged(nameof(HasPreviousSession));
        OnPropertyChanged(nameof(HasNextSession));
        PreviousSessionCommand.RaiseCanExecuteChanged();
        NextSessionCommand.RaiseCanExecuteChanged();
        OpenSessionWorldCommand.RaiseCanExecuteChanged();
        CloseSessionCommand.RaiseCanExecuteChanged();
    }

    public SocialSessionRow? CurrentSession => _currentSession;

    public bool HasOpenSession => _currentSession is not null;

    public string SessionWorldName => _currentSession?.WorldName ?? string.Empty;

    public string SessionWorldThumbnailUrl => _currentSession?.WorldThumbnailUrl ?? string.Empty;

    public string SessionWhenText => _currentSession?.DetailText ?? string.Empty;

    public string SessionDurationText => _currentSession?.TimeText ?? string.Empty;

    public string SessionPeopleTitle => SessionPeople.Count == 0
        ? "Nobody recorded"
        : $"{SessionPeople.Count:N0} in this session";

    public string SessionPeopleNote => _currentSession?.LocationText ?? string.Empty;

    public string SessionIndexText => _sessionIndex < 0
        ? string.Empty
        : $"Session {_sessionIndex + 1} of {_sessionRows.Count}";

    public int SessionIndex => _sessionIndex;

    public bool HasPreviousSession => _sessionIndex > 0;

    public bool HasNextSession => _sessionIndex >= 0 && _sessionIndex < _sessionRows.Count - 1;

    public ObservableCollection<SocialSessionPersonRow> SessionPeople { get; } = new();

    public ObservableCollection<SocialPersonRow> People { get; } = new();

    public ObservableCollection<SocialWorldRow> Worlds { get; } = new();

    public ObservableCollection<SocialDayRow> Days { get; } = new();

    /// <summary>Every visit with <see cref="SelectedPersonName"/>, newest first.</summary>
    public ObservableCollection<SocialSessionRow> Sessions { get; } = new();

    private SocialPersonRow? _selectedPerson;

    public SocialPersonRow? SelectedPerson
    {
        get => _selectedPerson;
        private set
        {
            if (SetProperty(ref _selectedPerson, value))
            {
                OnPropertyChanged(nameof(HasSelectedPerson));
                OnPropertyChanged(nameof(SessionsTitle));
            }
        }
    }

    public bool HasSelectedPerson => SelectedPerson is not null;

    public string SessionsTitle => SelectedPerson is null
        ? string.Empty
        : $"Sessions with {SelectedPerson.Name}";

    public string SessionsSummaryText => Sessions.Count switch
    {
        0 => "No visits recorded with them in this range.",
        1 => "1 visit in this range. Click one to open that world.",
        var count => $"{count:N0} visits in this range. Click one to open that world."
    };

    public RelayCommand RefreshCommand { get; }

    public RelayCommand<SocialPersonRow> ShowSessionsCommand { get; }

    public RelayCommand CloseSessionsCommand { get; }

    public RelayCommand<SocialSessionRow> OpenSessionCommand { get; }

    public RelayCommand CloseSessionCommand { get; }

    public RelayCommand PreviousSessionCommand { get; }

    public RelayCommand NextSessionCommand { get; }

    public RelayCommand OpenSessionWorldCommand { get; }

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

    /// <summary>The signed-in account, so its own row can be labelled "(you)".</summary>
    public string SelfUserId { get; set; } = string.Empty;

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
            var self = SelfUserId;
            var summary = await Task.Run(() => SocialSummary.Build(entries(), days, DateTimeOffset.UtcNow, self))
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
                Bar(person.Duration, summary.People.Count > 0 ? summary.People[0].Duration : TimeSpan.Zero),
                person.IsSelf));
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
                longest == TimeSpan.Zero ? 2 : Math.Max(4, day.Duration.TotalMinutes / longest.TotalMinutes * 92)));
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

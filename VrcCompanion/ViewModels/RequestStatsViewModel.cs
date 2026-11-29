using System;
using System.Collections.ObjectModel;
using System.Windows.Threading;
using VrcCompanion.Services;

namespace VrcCompanion.ViewModels;

/// <summary>
/// The Settings page's view of <see cref="RequestTrace"/>: how many reads this session has
/// made, which endpoints take the longest, and - the part a reader actually needs - which
/// requests failed and why. "The app is slow" and "this page says failed" are answered here
/// and in %LOCALAPPDATA%\VrcCompanion\requests.log without opening a file. It only ticks
/// while the Settings section is on screen, and its work is one lock and a few short strings.
/// </summary>
public sealed class RequestStatsViewModel : ViewModelBase
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(2);
    private const int MaxRows = 8;
    private const int MaxFailures = 12;

    private readonly DispatcherTimer _timer;
    private string _summaryText = string.Empty;
    private string _windowText = string.Empty;

    public RequestStatsViewModel()
    {
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = RefreshInterval };
        _timer.Tick += (_, _) => Refresh();
        Rows = new ObservableCollection<RequestStatRow>();
        Failures = new ObservableCollection<RequestFailureRow>();
        RefreshCommand = new RelayCommand(Refresh);
        Refresh();
    }

    /// <summary>The endpoints with the slowest single request, worst first.</summary>
    public ObservableCollection<RequestStatRow> Rows { get; }

    /// <summary>The newest failed requests, newest first.</summary>
    public ObservableCollection<RequestFailureRow> Failures { get; }

    public RelayCommand RefreshCommand { get; }

    public string SummaryText
    {
        get => _summaryText;
        private set => SetProperty(ref _summaryText, value);
    }

    public string WindowText
    {
        get => _windowText;
        private set => SetProperty(ref _windowText, value);
    }

    public bool HasRows => Rows.Count > 0;

    public bool HasFailures => Failures.Count > 0;

    public string FailuresHint => Failures.Count == 0
        ? "No request has failed this session."
        : "A 429 is VRChat throttling the app (wait a minute); a 401 means the session needs a fresh sign-in; a 0 is a timeout or no connection.";

    public string LogPathText => "Full log: " + RequestTrace.FilePath;

    /// <summary>Only the open Settings section reads the counters.</summary>
    public void SetActive(bool active)
    {
        if (active)
        {
            Refresh();
            _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
    }

    private void Refresh()
    {
        SummaryText = RequestTrace.SessionSummary();
        WindowText = RequestTrace.Snapshot();

        var rows = RequestTrace.Slowest(MaxRows);
        Rows.Clear();
        foreach (var row in rows)
        {
            Rows.Add(new RequestStatRow(row));
        }

        var failures = RequestTrace.Failures(MaxFailures);
        Failures.Clear();
        foreach (var failure in failures)
        {
            Failures.Add(new RequestFailureRow(failure));
        }

        OnPropertyChanged(nameof(HasRows));
        OnPropertyChanged(nameof(HasFailures));
        OnPropertyChanged(nameof(FailuresHint));
    }
}

/// <summary>One endpoint line on the Settings page, split into columns a table can align.</summary>
public sealed class RequestStatRow
{
    internal RequestStatRow(RequestTrace.EndpointStat stat)
    {
        Endpoint = stat.Endpoint;
        CountText = stat.Count.ToString("N0");
        FailedText = stat.Failed > 0 ? stat.Failed.ToString("N0") : "–";
        AverageText = $"{stat.Average.TotalMilliseconds:0} ms";
        MaxText = $"{stat.Max.TotalMilliseconds:0} ms";
        HasFailures = stat.Failed > 0;
        IsSlow = stat.Max >= TimeSpan.FromSeconds(1);
        Detail = stat.Failed > 0
            ? $"x{stat.Count:N0} · avg {stat.Average.TotalMilliseconds:0}ms · max {stat.Max.TotalMilliseconds:0}ms · {stat.Failed:N0} failed"
            : $"x{stat.Count:N0} · avg {stat.Average.TotalMilliseconds:0}ms · max {stat.Max.TotalMilliseconds:0}ms";
    }

    public string Endpoint { get; }

    public string CountText { get; }

    public string FailedText { get; }

    public string AverageText { get; }

    public string MaxText { get; }

    public bool HasFailures { get; }

    public bool IsSlow { get; }

    public string Detail { get; }
}

/// <summary>One failed request, said in words a reader can act on.</summary>
public sealed class RequestFailureRow
{
    internal RequestFailureRow(RequestTrace.FailureRecord failure)
    {
        Endpoint = failure.Endpoint;
        StatusText = failure.Status == 0 ? "no response" : failure.Status.ToString();
        HintText = Explain(failure.Status);
        TimeText = failure.At.ToString("HH:mm:ss");
        Detail = failure.Path;
        IsThrottle = failure.Status == 429;
    }

    public string Endpoint { get; }

    public string StatusText { get; }

    public string HintText { get; }

    public string TimeText { get; }

    public string Detail { get; }

    public bool IsThrottle { get; }

    private static string Explain(int status) => status switch
    {
        0 => "Timed out or offline",
        401 => "Session expired - sign in again",
        403 => "Not allowed for this account",
        404 => "Not found (expired invite or avatar)",
        429 => "VRChat is throttling - wait a minute",
        >= 500 => "VRChat server error - retry later",
        _ => "Refused by VRChat"
    };
}

using System;
using System.Collections.ObjectModel;
using System.Windows.Threading;
using VrcCompanion.Services;

namespace VrcCompanion.ViewModels;

/// <summary>
/// The Settings page's view of <see cref="RequestTrace"/>: how many reads this session has
/// made, and which endpoints take the longest. "The app is slow" is answered here and in
/// %LOCALAPPDATA%\VrcCompanion\requests.log without opening a file. It only ticks while the
/// Settings section is on screen, and its work is one lock and a few short strings.
/// </summary>
public sealed class RequestStatsViewModel : ViewModelBase
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(2);
    private const int MaxRows = 8;

    private readonly DispatcherTimer _timer;
    private string _summaryText = string.Empty;
    private string _windowText = string.Empty;

    public RequestStatsViewModel()
    {
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = RefreshInterval };
        _timer.Tick += (_, _) => Refresh();
        Rows = new ObservableCollection<RequestStatRow>();
        RefreshCommand = new RelayCommand(Refresh);
        Refresh();
    }

    /// <summary>The endpoints with the slowest single request, worst first.</summary>
    public ObservableCollection<RequestStatRow> Rows { get; }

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

        OnPropertyChanged(nameof(HasRows));
    }
}

/// <summary>One endpoint line on the Settings page.</summary>
public sealed class RequestStatRow
{
    internal RequestStatRow(RequestTrace.EndpointStat stat)
    {
        Endpoint = stat.Endpoint;
        Detail = stat.Failed > 0
            ? $"x{stat.Count:N0} · avg {stat.Average.TotalMilliseconds:0}ms · max {stat.Max.TotalMilliseconds:0}ms · {stat.Failed:N0} failed"
            : $"x{stat.Count:N0} · avg {stat.Average.TotalMilliseconds:0}ms · max {stat.Max.TotalMilliseconds:0}ms";
    }

    public string Endpoint { get; }

    public string Detail { get; }
}

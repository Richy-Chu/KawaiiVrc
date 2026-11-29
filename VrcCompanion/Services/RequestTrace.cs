using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace VrcCompanion.Services;

/// <summary>
/// Counts the requests the app makes and writes a small window summary beside the other app
/// data, so a report of "this is slow" can be checked against what was actually requested.
/// Nothing reads the file; deleting it is always safe.
///
/// One line per 30-second window names the endpoint groups, how many requests each made and
/// how long they took. A single request over a second is written on its own line, because one
/// slow endpoint is what a reader feels as "loading is stuck".
/// </summary>
internal static class RequestTrace
{
    public const string FileName = "requests.log";

    private const long MaxBytes = 256 * 1024;
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SlowRequest = TimeSpan.FromMilliseconds(1000);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Counter> Counters = new(StringComparer.Ordinal);
    private static DateTimeOffset _windowStart = DateTimeOffset.UtcNow;
    private static int _windowRequests;
    private static int _windowFailed;
    private static int _windowThrottled;
    private static TimeSpan _windowWaited;

    // The whole session, for the Settings page. The window above answers "what just
    // happened"; these answer "what has this app been doing", which is what a reader who
    // says "it is slow" is asking about.
    private static readonly Dictionary<string, Counter> SessionCounters = new(StringComparer.Ordinal);
    private static DateTimeOffset _sessionStart = DateTimeOffset.UtcNow;
    private static int _sessionRequests;
    private static int _sessionFailed;
    private static int _sessionThrottled;
    private static TimeSpan _sessionQueued;

    /// <summary>The last failures, so Settings can say what failed rather than only how many.</summary>
    private static readonly Queue<FailureRecord> FailureLog = new();
    private const int MaxFailures = 40;

    /// <summary>One request that did not answer normally.</summary>
    internal readonly record struct FailureRecord(
        string Method,
        string Endpoint,
        string Path,
        int Status,
        TimeSpan Elapsed,
        DateTimeOffset At);

    public static string FilePath => UserDataPaths.Combine(FileName);

    /// <summary>
    /// Records one finished request. <paramref name="source"/> names the host group
    /// ("api" or "index"), <paramref name="path"/> its endpoint, <paramref name="waited"/>
    /// the time spent queued behind the app's own gate and <paramref name="elapsed"/> the
    /// whole call.
    /// </summary>
    public static void Record(
        string source,
        string method,
        string path,
        int status,
        TimeSpan waited,
        TimeSpan elapsed,
        bool throttled = false)
    {
        try
        {
            var group = source + " " + method + " " + Group(path);
            var slow = elapsed >= SlowRequest;
            var failed = status == 0 || status >= 400;
            string? summary = null;

            lock (Gate)
            {
                if (!Counters.TryGetValue(group, out var counter))
                {
                    counter = new Counter();
                    Counters[group] = counter;
                }

                counter.Count++;
                counter.Total += elapsed;
                if (elapsed > counter.Max)
                {
                    counter.Max = elapsed;
                }

                _windowRequests++;
                _windowWaited += waited;
                if (failed)
                {
                    _windowFailed++;
                }

                if (!SessionCounters.TryGetValue(group, out var sessionCounter))
                {
                    sessionCounter = new Counter();
                    SessionCounters[group] = sessionCounter;
                }

                sessionCounter.Count++;
                sessionCounter.Total += elapsed;
                if (elapsed > sessionCounter.Max)
                {
                    sessionCounter.Max = elapsed;
                }

                if (failed)
                {
                    sessionCounter.Failed++;
                    _sessionFailed++;
                    FailureLog.Enqueue(new FailureRecord(
                        method,
                        group,
                        Shorten(path),
                        status,
                        elapsed,
                        DateTimeOffset.Now));
                    while (FailureLog.Count > MaxFailures)
                    {
                        FailureLog.Dequeue();
                    }
                }

                _sessionRequests++;
                _sessionQueued += waited;

                if (throttled)
                {
                    _windowThrottled++;
                    _sessionThrottled++;
                }

                if (DateTimeOffset.UtcNow - _windowStart >= Window)
                {
                    summary = FlushLocked();
                }
            }

            if (slow)
            {
                Write(
                    $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] slow {method} {Shorten(path)} " +
                    $"{elapsed.TotalMilliseconds:0}ms wait={waited.TotalMilliseconds:0}ms status={status}");
            }

            if (summary is not null)
            {
                Write(summary);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"request trace: {ex.Message}");
        }
    }

    /// <summary>The current window as one line, for a diagnostic or a test.</summary>
    public static string Snapshot()
    {
        lock (Gate)
        {
            return Describe(DateTimeOffset.UtcNow - _windowStart);
        }
    }

    /// <summary>One endpoint's numbers for the whole session, for the Settings page.</summary>
    internal readonly record struct EndpointStat(
        string Endpoint,
        int Count,
        int Failed,
        TimeSpan Average,
        TimeSpan Max);

    /// <summary>
    /// The endpoints whose single slowest request took longest. A request that sat ten
    /// seconds is what makes a page feel stuck, so it is ranked above one that answered
    /// quickly many times.
    /// </summary>
    internal static IReadOnlyList<EndpointStat> Slowest(int count = 8)
    {
        lock (Gate)
        {
            return SessionCounters
                .OrderByDescending(pair => pair.Value.Max)
                .ThenByDescending(pair => pair.Value.Count)
                .Take(Math.Max(1, count))
                .Select(pair => new EndpointStat(
                    pair.Key,
                    pair.Value.Count,
                    pair.Value.Failed,
                    pair.Value.Count == 0
                        ? TimeSpan.Zero
                        : TimeSpan.FromTicks(pair.Value.Total.Ticks / pair.Value.Count),
                    pair.Value.Max))
                .ToList();
        }
    }

    /// <summary>Whole-session totals as one short line for the Settings page.</summary>
    internal static string SessionSummary()
    {
        lock (Gate)
        {
            var text = new StringBuilder()
                .Append(_sessionRequests.ToString("N0"))
                .Append(" request(s) since ")
                .Append(_sessionStart.ToLocalTime().ToString("HH:mm"));
            if (_sessionFailed > 0)
            {
                text.Append(", ").Append(_sessionFailed).Append(" failed");
            }

            if (_sessionThrottled > 0)
            {
                text.Append(", ").Append(_sessionThrottled).Append(" throttled");
            }

            if (_sessionQueued > TimeSpan.Zero)
            {
                text.Append(", ").Append(_sessionQueued.TotalSeconds.ToString("0.0")).Append("s queued");
            }

            return text.ToString();
        }
    }

    /// <summary>The newest failed requests, newest first, for the Settings page.</summary>
    internal static IReadOnlyList<FailureRecord> Failures(int count = 12)
    {
        lock (Gate)
        {
            return FailureLog
                .Reverse()
                .Take(Math.Max(1, count))
                .ToList();
        }
    }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            Counters.Clear();
            SessionCounters.Clear();
            FailureLog.Clear();
            _sessionThrottled = 0;
            _windowStart = DateTimeOffset.UtcNow;
            _windowRequests = 0;
            _windowFailed = 0;
            _windowThrottled = 0;
            _windowWaited = TimeSpan.Zero;
            _sessionStart = DateTimeOffset.UtcNow;
            _sessionRequests = 0;
            _sessionFailed = 0;
            _sessionQueued = TimeSpan.Zero;
        }
    }

    /// <summary>
    /// The endpoint without its ids, so a page of twenty avatars reads as one group:
    /// "users/usr_123" is "users", "avatars/avtr_1" is "avatars", "auth/user" stays whole.
    /// </summary>
    internal static string Group(string path)
    {
        var clean = (path ?? string.Empty).Split('?')[0].Trim('/');
        if (clean.Length == 0)
        {
            return "?";
        }

        var parts = clean.Split('/');
        return parts[0] switch
        {
            "auth" when parts.Length > 1 => "auth/" + parts[1],
            _ => parts[0]
        };
    }

    private static string FlushLocked()
    {
        var summary = Describe(DateTimeOffset.UtcNow - _windowStart);
        Counters.Clear();
        _windowStart = DateTimeOffset.UtcNow;
        _windowRequests = 0;
        _windowFailed = 0;
        _windowThrottled = 0;
        _windowWaited = TimeSpan.Zero;
        return summary;
    }

    private static string Describe(TimeSpan window)
    {
        var text = new StringBuilder()
            .Append('[')
            .Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss"))
            .Append("] ")
            .Append(window.TotalSeconds.ToString("0"))
            .Append("s: ")
            .Append(_windowRequests)
            .Append(" request(s)");

        if (_windowFailed > 0)
        {
            text.Append(", ").Append(_windowFailed).Append(" failed");
        }

        if (_windowThrottled > 0)
        {
            text.Append(", ").Append(_windowThrottled).Append(" throttled");
        }

        if (_windowWaited > TimeSpan.Zero)
        {
            text.Append(", ").Append(_windowWaited.TotalMilliseconds.ToString("0")).Append("ms queued");
        }

        var top = Counters
            .OrderByDescending(pair => pair.Value.Count)
            .ThenByDescending(pair => pair.Value.Max)
            .Take(6)
            .ToList();
        if (top.Count > 0)
        {
            text.Append(" · ");
            text.Append(string.Join(
                " | ",
                top.Select(pair =>
                    $"{pair.Key} x{pair.Value.Count} avg {pair.Value.Total.TotalMilliseconds / pair.Value.Count:0}ms " +
                    $"max {pair.Value.Max.TotalMilliseconds:0}ms")));
        }

        return text.ToString();
    }

    private static string Shorten(string? path)
    {
        var text = (path ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length > 60 ? text[..60] : text;
    }

    private static void Write(string line)
    {
        lock (Gate)
        {
            var path = FilePath;
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
            {
                File.Delete(path);
            }

            File.AppendAllText(path, line + Environment.NewLine);
        }
    }

    private sealed class Counter
    {
        public int Count;
        public int Failed;
        public TimeSpan Total;
        public TimeSpan Max;
    }
}

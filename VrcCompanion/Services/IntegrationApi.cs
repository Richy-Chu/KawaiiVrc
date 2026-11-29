using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace VrcCompanion.Services;

public sealed record IntegrationPerson(
    string Id,
    string Name,
    string Status,
    string Location,
    string AvatarName);

public sealed record IntegrationSnapshot(
    string AccountId,
    string DisplayName,
    string Status,
    string StatusDescription,
    string Location,
    string WorldId,
    string WorldName,
    string AvatarId,
    string AvatarName,
    int PlayersInInstance,
    int FriendsInInstance,
    IReadOnlyList<IntegrationPerson> Friends,
    DateTimeOffset At);

public sealed record IntegrationResponse(int Status, string Body, string ContentType = "application/json");

/// <summary>
/// A small read-only HTTP server on 127.0.0.1 for streamer overlays and other
/// local tools. It serves the app's own snapshot and a bounded event ring;
/// nothing is written and nothing leaves the machine. A plain TcpListener is
/// used instead of HttpListener so no URL reservation or administrator right is
/// needed.
/// </summary>
public sealed class IntegrationApi : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ConcurrentQueue<string> _events = new();
    private readonly object _sync = new();
    private CancellationTokenSource? _cts;
    private TcpListener? _listener;
    private long _eventSequence;

    public bool IsRunning { get; private set; }

    public int Port { get; private set; }

    public string Address => IsRunning ? $"http://127.0.0.1:{Port}" : string.Empty;

    public string LastError { get; private set; } = string.Empty;

    public string Token { get; set; } = string.Empty;

    public Func<IntegrationSnapshot?>? SnapshotProvider { get; set; }

    public int EventCount => _events.Count;

    public void Start(int port, string token, Func<IntegrationSnapshot?> snapshotProvider)
    {
        Stop();
        SnapshotProvider = snapshotProvider;
        Token = token;
        Port = port;
        try
        {
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            _cts = new CancellationTokenSource();
            _ = AcceptLoopAsync(_listener, _cts.Token);
            IsRunning = true;
            LastError = string.Empty;
        }
        catch (Exception ex) when (ex is SocketException or InvalidOperationException)
        {
            IsRunning = false;
            LastError = ex.Message;
            _listener = null;
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            try
            {
                _cts?.Cancel();
                _listener?.Stop();
            }
            catch (SocketException)
            {
                // Already closed.
            }

            _cts?.Dispose();
            _cts = null;
            _listener = null;
            IsRunning = false;
        }
    }

    /// <summary>Adds one event to the ring the /events endpoint serves.</summary>
    public void Publish(string type, object payload)
    {
        var sequence = Interlocked.Increment(ref _eventSequence) - 1;
        var json = JsonSerializer.Serialize(new
        {
            seq = sequence,
            type,
            at = DateTimeOffset.UtcNow,
            data = payload
        }, JsonOptions);
        _events.Enqueue(json);
        while (_events.Count > 200 && _events.TryDequeue(out _))
        {
        }
    }

    /// <summary>
    /// The request handler, split out so a test can call it without a socket.
    /// </summary>
    public IntegrationResponse Handle(string method, string target, string? token, IntegrationSnapshot? snapshot)
    {
        if (!string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            return new IntegrationResponse(405, "{\"error\":\"GET only\"}");
        }

        var path = target;
        var query = string.Empty;
        var question = target.IndexOf('?');
        if (question >= 0)
        {
            path = target[..question];
            query = target[(question + 1)..];
        }

        var suppliedToken = token ?? QueryValue(query, "token");
        if (!string.IsNullOrWhiteSpace(Token) && !string.Equals(Token, suppliedToken, StringComparison.Ordinal))
        {
            return new IntegrationResponse(401, "{\"error\":\"token required\"}");
        }

        switch (path.TrimEnd('/').ToLowerInvariant())
        {
            case "":
            case "/health":
                return new IntegrationResponse(200, "{\"ok\":true,\"app\":\"KawaiiVrc\"}");
            case "/state":
            case "/instance":
                return new IntegrationResponse(200, JsonSerializer.Serialize(snapshot, JsonOptions));
            case "/friends":
                return new IntegrationResponse(
                    200,
                    JsonSerializer.Serialize(snapshot?.Friends ?? Array.Empty<IntegrationPerson>(), JsonOptions));
            case "/events":
                var since = 0;
                if (int.TryParse(QueryValue(query, "since"), out var parsed) && parsed > 0)
                {
                    since = parsed;
                }
                return new IntegrationResponse(200, "[" + string.Join(",", EventsSince(since)) + "]");
            default:
                return new IntegrationResponse(404, "{\"error\":\"not found\"}");
        }
    }

    private IEnumerable<string> EventsSince(int since)
    {
        foreach (var item in _events)
        {
            if (TryReadSequence(item) >= since)
            {
                yield return item;
            }
        }
    }

    private static int TryReadSequence(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("seq", out var seq) && seq.TryGetInt32(out var value) ? value : 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    private static string QueryValue(string query, string key)
    {
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=');
            var name = equals < 0 ? pair : pair[..equals];
            if (string.Equals(Uri.UnescapeDataString(name), key, StringComparison.OrdinalIgnoreCase))
            {
                return equals < 0 ? string.Empty : Uri.UnescapeDataString(pair[(equals + 1)..]);
            }
        }
        return string.Empty;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            _ = ServeAsync(client, token);
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken token)
    {
        try
        {
            using (client)
            {
                client.ReceiveTimeout = 3000;
                client.SendTimeout = 3000;
                var stream = client.GetStream();
                var buffer = new byte[4096];
                var read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
                if (read <= 0)
                {
                    return;
                }

                var request = Encoding.ASCII.GetString(buffer, 0, read);
                var firstLine = request.Split("\r\n", 2)[0];
                var parts = firstLine.Split(' ');
                var method = parts.Length > 0 ? parts[0] : "GET";
                var target = parts.Length > 1 ? parts[1] : "/";
                var header = request.Contains("Authorization: Bearer ", StringComparison.OrdinalIgnoreCase)
                    ? request[(request.IndexOf("Authorization: Bearer ", StringComparison.OrdinalIgnoreCase) + 22)..].Split("\r\n")[0].Trim()
                    : null;
                var response = Handle(method, target, header, SnapshotProvider?.Invoke());
                var body = Encoding.UTF8.GetBytes(response.Body);
                var head = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {response.Status} {(response.Status == 200 ? "OK" : "Error")}\r\n" +
                    $"Content-Type: {response.ContentType}; charset=utf-8\r\n" +
                    $"Content-Length: {body.Length}\r\n" +
                    "Cache-Control: no-store\r\n" +
                    "Access-Control-Allow-Origin: *\r\n" +
                    "Connection: close\r\n\r\n");
                await stream.WriteAsync(head, token).ConfigureAwait(false);
                await stream.WriteAsync(body, token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException)
        {
            Debug.WriteLine($"integration api: {ex.Message}");
        }
    }

    public void Dispose()
    {
        Stop();
        while (_events.TryDequeue(out _))
        {
        }
    }
}

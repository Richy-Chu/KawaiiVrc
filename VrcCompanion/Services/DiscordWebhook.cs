using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace VrcCompanion.Services;

/// <summary>
/// Posts alerts to a Discord webhook, on its own HttpClient and its own
/// background queue. It never touches the VRChat request gate, and a failing
/// webhook can only drop a line, never delay the app.
/// </summary>
public sealed class DiscordWebhook : IDisposable
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    private readonly object _sync = new();
    private readonly Queue<AlertMessage> _pending = new();
    private readonly System.Threading.Timer _timer;
    private bool _disposed;

    public DiscordWebhook()
    {
        _timer = new System.Threading.Timer(_ => _ = FlushAsync(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Set from settings on every change; empty disables the channel.</summary>
    public string Url { get; set; } = string.Empty;

    public string LastError { get; private set; } = string.Empty;

    public int SentCount { get; private set; }

    /// <summary>Queues one line. Bursts inside two seconds leave as one message.</summary>
    public void Enqueue(AlertMessage message)
    {
        if (string.IsNullOrWhiteSpace(Url))
        {
            return;
        }

        lock (_sync)
        {
            _pending.Enqueue(message);
            while (_pending.Count > 20)
            {
                _pending.Dequeue();
            }
        }

        _timer.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
    }

    public static string BuildPayload(IEnumerable<AlertMessage> messages)
    {
        var lines = messages
            .Select(message => $"**{Escape(message.Title)}**" + (string.IsNullOrWhiteSpace(message.Body) ? string.Empty : " · " + Escape(message.Body)))
            .Take(10)
            .ToList();

        var content = lines.Count == 0 ? "(nothing to report)" : string.Join("\n", lines);
        if (content.Length > 1900)
        {
            content = content[..1900] + "…";
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("content", content);
            writer.WriteStartObject("allowed_mentions");
            writer.WriteStartArray("parse");
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private async Task FlushAsync()
    {
        if (_disposed)
        {
            return;
        }

        List<AlertMessage> batch;
        lock (_sync)
        {
            if (_pending.Count == 0)
            {
                return;
            }

            batch = new List<AlertMessage>(_pending);
            _pending.Clear();
        }

        var url = Url;
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        try
        {
            using var content = new StringContent(BuildPayload(batch), Encoding.UTF8, "application/json");
            using var response = await Http.PostAsync(url, content).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                LastError = $"Discord answered {(int)response.StatusCode}.";
                return;
            }

            LastError = string.Empty;
            SentCount += batch.Count;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            LastError = ex.Message;
        }
    }

    /// <summary>
    /// Sends a screenshot to the same webhook as a file attachment. Discord
    /// accepts a multipart upload on a webhook, so no bot or token is needed.
    /// </summary>
    public async Task<bool> SendFileAsync(string path, string? caption = null)
    {
        var url = Url;
        if (string.IsNullOrWhiteSpace(url) || !File.Exists(path))
        {
            return false;
        }

        try
        {
            await using var stream = File.OpenRead(path);
            using var content = new MultipartFormDataContent();
            using var file = new StreamContent(stream);
            file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
            content.Add(file, "file", Path.GetFileName(path));
            if (!string.IsNullOrWhiteSpace(caption))
            {
                content.Add(new StringContent(BuildPayload(new[] { new AlertMessage(NotificationKind.Notification, caption, string.Empty) }), Encoding.UTF8, "application/json"), "payload_json");
            }

            using var response = await Http.PostAsync(url, content).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            LastError = ex.Message;
            return false;
        }
    }

    private static string Escape(string text)
        => text.Replace("`", "'", StringComparison.Ordinal);

    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
    }
}

using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Velopack.Sources;

namespace VrcCompanion.Services;

/// <summary>
/// Velopack's updater downloads a release asset over one HTTP connection. GitHub
/// serves those assets from a CDN that is happy to answer several ranged requests
/// at once, so a 96 MB full package took a long time on a connection that was
/// merely latency-bound. This downloader splits a large asset into a few ranges,
/// fetches them in parallel and joins them locally. Everything it cannot do safely
/// (a server without range support, an unknown length, a truncated range) falls
/// back to the ordinary single-stream download, so an update can only get faster,
/// never fail where it used to work.
/// </summary>
public sealed class ParallelFileDownloader : IFileDownloader
{
    /// <summary>Enough connections to hide latency without looking like a flood.</summary>
    private const int Connections = 4;

    /// <summary>Below this, the setup cost of ranges outweighs the gain.</summary>
    private const long MinimumParallelSize = 4L * 1024 * 1024;

    private const int BufferSize = 81920;

    private readonly HttpClient _http;

    public static ParallelFileDownloader Shared { get; } = new();

    public ParallelFileDownloader()
        : this(new HttpClient(new SocketsHttpHandler
        {
            // The payload is a zip/nupkg; transparent decompression would break it.
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = Connections * 2
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        })
    {
    }

    internal ParallelFileDownloader(HttpClient http)
    {
        _http = http;
    }

    /// <summary>The user agent Velopack sends; GitHub and its CDN accept it.</summary>
    public string UserAgent { get; set; } = "KawaiiVrc";

    public async Task DownloadFile(
        string url,
        string targetFile,
        Action<int> progress,
        IDictionary<string, string>? headers = null,
        double timeout = 60,
        CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(timeout <= 0 ? 60 : timeout));
        var token = deadline.Token;

        var directory = Path.GetDirectoryName(targetFile);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        try
        {
            if (await TryDownloadRangesAsync(url, targetFile, progress, headers, token).ConfigureAwait(false))
            {
                return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A range attempt is an optimisation; the plain download below is the
            // path that has always worked, so a failure here is not a failed update.
            Debug.WriteLine($"parallel update download fell back: {ex.Message}");
        }

        await DownloadSingleAsync(url, targetFile, progress, headers, token).ConfigureAwait(false);
    }

    private async Task DownloadSingleAsync(
        string url,
        string targetFile,
        Action<int> progress,
        IDictionary<string, string>? headers,
        CancellationToken token)
    {
        using var request = CreateRequest(url, headers, null);
        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var total = response.Content.Headers.ContentLength;
        var partial = targetFile + ".part";
        long written = 0;
        var lastReported = -1;

        await using (var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
        await using (var destination = new FileStream(
                         partial,
                         FileMode.Create,
                         FileAccess.Write,
                         FileShare.None,
                         BufferSize,
                         useAsync: true))
        {
            var buffer = new byte[BufferSize];
            int read;
            while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                written += read;
                if (total is > 0)
                {
                    var percent = (int)Math.Min(100, written * 100 / total.Value);
                    if (percent != lastReported)
                    {
                        lastReported = percent;
                        progress?.Invoke(percent);
                    }
                }
            }
        }

        if (total is > 0 && written != total.Value)
        {
            File.Delete(partial);
            throw new IOException($"The update download ended at {written} of {total.Value} bytes.");
        }

        File.Move(partial, targetFile, overwrite: true);
        progress?.Invoke(100);
    }

    /// <summary>True when the ranged download finished; false asks for the plain path.</summary>
    private async Task<bool> TryDownloadRangesAsync(
        string url,
        string targetFile,
        Action<int> progress,
        IDictionary<string, string>? headers,
        CancellationToken token)
    {
        var (length, acceptsRanges) = await ProbeAsync(url, headers, token).ConfigureAwait(false);
        if (!acceptsRanges || length is null || length.Value < MinimumParallelSize)
        {
            return false;
        }

        var total = length.Value;
        var parts = new (long Start, long End, string Path)[Connections];
        var chunk = total / Connections;
        for (var index = 0; index < Connections; index++)
        {
            var start = index * chunk;
            var end = index == Connections - 1 ? total - 1 : (start + chunk - 1);
            parts[index] = (start, end, $"{targetFile}.part{index}");
        }

        long received = 0;
        var lastReported = -1;
        void Report(int added)
        {
            var value = Interlocked.Add(ref received, added);
            var percent = (int)Math.Min(99, value * 100 / total);
            if (percent != lastReported && percent >= 0)
            {
                Interlocked.Exchange(ref lastReported, percent);
                progress?.Invoke(percent);
            }
        }

        try
        {
            await Task.WhenAll(parts.Select(part =>
                DownloadRangeAsync(url, part.Start, part.End, part.Path, headers, Report, token)))
                .ConfigureAwait(false);

            var joined = targetFile + ".joined";
            await using (var output = new FileStream(
                             joined,
                             FileMode.Create,
                             FileAccess.Write,
                             FileShare.None,
                             BufferSize,
                             useAsync: true))
            {
                foreach (var part in parts)
                {
                    await using var input = new FileStream(
                        part.Path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read,
                        BufferSize,
                        useAsync: true);
                    await input.CopyToAsync(output, token).ConfigureAwait(false);
                }
            }

            if (new FileInfo(joined).Length != total)
            {
                File.Delete(joined);
                return false;
            }

            File.Move(joined, targetFile, overwrite: true);
            progress?.Invoke(100);
            return true;
        }
        finally
        {
            foreach (var part in parts)
            {
                TryDelete(part.Path);
            }

            TryDelete(targetFile + ".joined");
        }
    }

    private async Task<(long? Length, bool AcceptsRanges)> ProbeAsync(
        string url,
        IDictionary<string, string>? headers,
        CancellationToken token)
    {
        // A one-byte GET reveals the length and whether ranges are honoured without
        // depending on a HEAD the CDN may not answer the same way.
        using var request = CreateRequest(url, headers, new RangeHeaderValue(0, 0));
        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.PartialContent)
        {
            return (response.Content.Headers.ContentLength, false);
        }

        var length = response.Content.Headers.ContentRange?.Length
                     ?? response.Content.Headers.ContentLength;
        var accepts = response.Headers.AcceptRanges.Contains("bytes") ||
                      response.Content.Headers.ContentRange is not null;
        return (length, accepts);
    }

    private async Task DownloadRangeAsync(
        string url,
        long start,
        long end,
        string path,
        IDictionary<string, string>? headers,
        Action<int> report,
        CancellationToken token)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var request = CreateRequest(url, headers, new RangeHeaderValue(start, end));
                using var response = await _http
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.PartialContent)
                {
                    throw new HttpRequestException(
                        $"Expected a ranged response, got {(int)response.StatusCode}.");
                }

                await using (var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
                await using (var destination = new FileStream(
                                 path,
                                 FileMode.Create,
                                 FileAccess.Write,
                                 FileShare.None,
                                 BufferSize,
                                 useAsync: true))
                {
                    var buffer = new byte[BufferSize];
                    int read;
                    while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                    {
                        await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                        report(read);
                    }
                }

                if (new FileInfo(path).Length != end - start + 1)
                {
                    throw new IOException("A ranged part came back short.");
                }

                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                last = ex;
                TryDelete(path);
            }
        }

        throw last ?? new IOException("The ranged download failed.");
    }

    private HttpRequestMessage CreateRequest(
        string url,
        IDictionary<string, string>? headers,
        RangeHeaderValue? range)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        request.Headers.UserAgent.ParseAdd(UserAgent);
        if (range is not null)
        {
            request.Headers.Range = range;
        }

        if (headers is not null)
        {
            foreach (var header in headers)
            {
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        return request;
    }

    public async Task<byte[]> DownloadBytes(
        string url,
        IDictionary<string, string>? headers = null,
        double timeout = 60)
    {
        using var deadline = new CancellationTokenSource(
            TimeSpan.FromMinutes(timeout <= 0 ? 60 : timeout));
        using var request = CreateRequest(url, headers, null);
        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, deadline.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false);
    }

    public async Task<string> DownloadString(
        string url,
        IDictionary<string, string>? headers = null,
        double timeout = 60)
    {
        using var deadline = new CancellationTokenSource(
            TimeSpan.FromMinutes(timeout <= 0 ? 60 : timeout));
        using var request = CreateRequest(url, headers, null);
        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseContentRead, deadline.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // A leftover part file is cleaned by the next update, not worth failing over.
        }
    }
}

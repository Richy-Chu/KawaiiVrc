using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using VrcCompanion.Services;
using Xunit;

namespace VrcCompanion.Tests;

/// <summary>
/// The updater's ranged download: a large asset is fetched in a few pieces and
/// joined, and anything a CDN will not range falls back to the single stream the
/// updater used before. A package with the wrong bytes would fail Velopack's
/// checksum, so the joined file has to match exactly.
/// </summary>
public sealed class ParallelDownloadTests
{
    [Fact]
    public async Task ARangedAssetIsJoinedByteForByte()
    {
        var payload = Payload(6 * 1024 * 1024);
        var handler = new RangeHandler(payload, supportsRanges: true);
        var downloader = new ParallelFileDownloader(new HttpClient(handler));
        var path = Path.Combine(Path.GetTempPath(), "vrc-update-" + Guid.NewGuid().ToString("N") + ".nupkg");

        try
        {
            await downloader.DownloadFile("https://example.test/update.nupkg", path, _ => { });
            Assert.Equal(payload, await File.ReadAllBytesAsync(path));
            Assert.True(handler.RangeRequests >= 4, $"only {handler.RangeRequests} ranged requests");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task AServerWithoutRangesFallsBackToOneStream()
    {
        var payload = Payload(5 * 1024 * 1024);
        var handler = new RangeHandler(payload, supportsRanges: false);
        var downloader = new ParallelFileDownloader(new HttpClient(handler));
        var path = Path.Combine(Path.GetTempPath(), "vrc-update-" + Guid.NewGuid().ToString("N") + ".nupkg");

        try
        {
            await downloader.DownloadFile("https://example.test/update.nupkg", path, _ => { });
            Assert.Equal(payload, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static byte[] Payload(int length)
    {
        var bytes = new byte[length];
        new Random(7).NextBytes(bytes);
        return bytes;
    }

    private sealed class RangeHandler : HttpMessageHandler
    {
        private readonly byte[] _payload;
        private readonly bool _supportsRanges;

        public RangeHandler(byte[] payload, bool supportsRanges)
        {
            _payload = payload;
            _supportsRanges = supportsRanges;
        }

        public int RangeRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            if (range is null)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(_payload)
                });
            }

            RangeRequests++;
            if (!_supportsRanges)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(_payload)
                });
            }

            var start = range.From ?? 0;
            var end = range.To ?? _payload.Length - 1;
            end = Math.Min(end, _payload.Length - 1);
            var length = (int)(end - start + 1);
            var slice = new byte[length];
            Array.Copy(_payload, start, slice, 0, length);

            var content = new ByteArrayContent(slice);
            content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, _payload.Length);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = content
            });
        }
    }
}

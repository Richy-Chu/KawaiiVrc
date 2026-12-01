using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using VrcCompanion.Services;
using VrcCompanion.ViewModels;
using Xunit;

namespace VrcCompanion.Tests;

/// <summary>
/// Feeds a real captured HTML body through the fetch methods themselves (not the
/// parse helper) and checks the status line names indexes that failed.
/// </summary>
[Collection(Seams.Collection)]
[ResetSeams]
public class FetchGuardTests
{
    private sealed class HtmlHandler : HttpMessageHandler
    {
        private readonly string _body;

        public HtmlHandler(string body) => _body = body;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(_body, Encoding.UTF8, "text/html")
            });
    }

    private static string CapturedHtml() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "avtrdb-html-response.html"));

    [Fact]
    public async Task VrcndbFetch_HtmlBody_ReturnsNothingAndMarksIndexFailed()
    {
        var html = CapturedHtml();
        Assert.Contains("<html", html, StringComparison.OrdinalIgnoreCase);

        TestHooks.UseCommunityHandler(new HtmlHandler(html));
        try
        {
            var api = new VrcApiClient();
            var results = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            var rows = await api.FetchVrcndbAsync("cat", 40, 1, CancellationToken.None, results);

            Assert.Empty(rows);
            Assert.True(results.TryGetValue("VRCNDb", out var outcome));
            Assert.Equal(-1, outcome);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task AvtrIcuFetch_HtmlBody_ReturnsNothingAndMarksIndexFailed()
    {
        var html = CapturedHtml();

        TestHooks.UseCommunityHandler(new HtmlHandler(html));
        try
        {
            var api = new VrcApiClient();
            var results = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            var rows = await api.FetchCommunityAsync(
                "search?search=cat&limit=25",
                CancellationToken.None,
                results);

            Assert.Empty(rows);
            Assert.True(results.TryGetValue("avtr.icu", out var outcome));
            Assert.Equal(-1, outcome);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task BrowseFetch_HtmlBody_ReturnsNothingAndMarksAviSeekFailed()
    {
        // Browse (the catalogue feed) must report the failing index too, not show "0".
        TestHooks.UseCommunityHandler(new HtmlHandler(CapturedHtml()));
        try
        {
            var api = new VrcApiClient();
            var results = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            var rows = await api.GetAviSeekRecentAsync(50, 0, results);

            Assert.Empty(rows);
            Assert.True(results.TryGetValue("AviSeek", out var outcome));
            Assert.Equal(-1, outcome);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task VrcxProviderFetch_HtmlBody_ReturnsNothingAndMarksIndexFailed()
    {
        var html = CapturedHtml();

        TestHooks.UseCommunityHandler(new HtmlHandler(html));
        try
        {
            var api = new VrcApiClient();
            var results = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            var rows = await api.FetchVrcxProviderAsync(
                "PAW",
                "https://paw-api.amelia.fun/vrcx_search?search=cat&n=40",
                40,
                CancellationToken.None,
                results);

            Assert.Empty(rows);
            Assert.True(results.TryGetValue("PAW", out var outcome));
            Assert.Equal(-1, outcome);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public void StatusLine_NamesFailedIndexesInsteadOfDroppingThem()
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["AviSeek"] = 12,
            ["VRChat"] = 3
        };

        var text = AvatarViewModel.FormatIndexStatus(counts, new[] { "PAW", "VRCNDb" }, 4);

        Assert.Contains("AviSeek 12", text);
        Assert.Contains("VRChat 3", text);
        Assert.Contains("PAW failed", text);
        Assert.Contains("VRCNDb failed", text);
        Assert.Contains("page 4", text);
    }

    [Fact]
    public void StatusLine_SaysRateLimitedWhenTheIndexIsSkippedForItsCooldown()
    {
        // A 403/429 is the index asking us to wait, not an outage. While the breaker is
        // skipping it, the line says so instead of calling the provider failed.
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["AviSeek"] = 12
        };

        var text = AvatarViewModel.FormatIndexStatus(
            counts,
            new[] { "AvatarRecovery", "PAW" },
            1,
            name => name.Equals("AvatarRecovery", StringComparison.OrdinalIgnoreCase) ? 48 : null);

        Assert.Contains("AviSeek 12", text);
        Assert.Contains("AvatarRecovery rate-limited (48s)", text);
        Assert.Contains("PAW failed", text);
        Assert.DoesNotContain("AvatarRecovery failed", text);
    }

    [Fact]
    public void StatusLine_SaysRateLimitedWhenTheIndexRefusedThisRequest()
    {
        // The breaker's window can be cleared by a later successful request to the same
        // index (a picture lookup, say), so the page has to remember that this request
        // was refused. Without that, a rate limit was printed as "failed".
        var text = AvatarViewModel.FormatIndexStatus(
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["PAW"] = 20 },
            new[] { "avtr.zip" },
            2,
            cooldownSeconds: null,
            refused: new[] { "avtr.zip" });

        Assert.Contains("PAW 20", text);
        Assert.Contains("avtr.zip rate-limited", text);
        Assert.DoesNotContain("avtr.zip failed", text);
    }

    [Fact]
    public void StatusLine_SaysRetryingWhileTheCooldownRefreshRuns()
    {
        // The ticker marks the indexes it is about to re-ask, so the line never flashes
        // a bare "failed" between the window ending and the fresh answer landing.
        var text = AvatarViewModel.FormatIndexStatus(
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
            new[] { "PAW" },
            1,
            _ => 0);

        Assert.Contains("PAW rate-limited (retrying…)", text);
        Assert.DoesNotContain("PAW failed", text);
    }

    [Fact]
    public void CachedProbe_DropsFailuresSoAStaleFailureIsNeverShown()
    {
        var stored = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["AviSeek"] = 0,
            ["PAW"] = -1,
            ["VRCNDb"] = -1
        };

        var restored = AvatarViewModel.HealthOnlyProbe(stored);

        Assert.False(restored.ContainsKey("PAW"));
        Assert.False(restored.ContainsKey("VRCNDb"));
        Assert.Equal(0, restored["AviSeek"]);

        var text = AvatarViewModel.FormatIndexStatus(
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["AviSeek"] = 12 },
            restored.Where(entry => entry.Value < 0).Select(entry => entry.Key),
            1);
        Assert.DoesNotContain("failed", text);
        Assert.Contains("AviSeek 12", text);
    }

    [Fact]
    public void FailedBrowse_IsNotTreatedAsLoadedSoItRetriesAndClears()
    {
        Assert.False(AvatarViewModel.BrowseFetchSucceeded(
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["AviSeek"] = -1 }));

        Assert.True(AvatarViewModel.BrowseFetchSucceeded(
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["AviSeek"] = 50 }));

        Assert.True(AvatarViewModel.BrowseFetchSucceeded(
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["AviSeek"] = 0 }));

        Assert.True(AvatarViewModel.BrowseFetchSucceeded(
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)));
    }

    [Fact]
    public void BrowseRefreshDuringSearch_DoesNotTakeOverTheStatusLine()
    {
        // RefreshBrowse passes publish:false while a query is active, so browse
        // numbers (or "avtr.icu failed") must never replace the search status.
        Assert.False(AvatarViewModel.ShouldReportBrowseIndexStatus("cat", publish: false));
        Assert.False(AvatarViewModel.ShouldReportBrowseIndexStatus("cat", publish: true));

        Assert.True(AvatarViewModel.ShouldReportBrowseIndexStatus(string.Empty, publish: true));
        Assert.True(AvatarViewModel.ShouldReportBrowseIndexStatus("   ", publish: true));
        Assert.False(AvatarViewModel.ShouldReportBrowseIndexStatus(string.Empty, publish: false));
    }

    [Fact]
    public void StatusLine_IsEmptyWhenNothingWasQueried()
    {
        Assert.Equal(
            string.Empty,
            AvatarViewModel.FormatIndexStatus(
                new Dictionary<string, int>(),
                Array.Empty<string>(),
                1));
    }
}

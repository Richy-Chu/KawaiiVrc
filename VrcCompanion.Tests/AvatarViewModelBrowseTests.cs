using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using VrcCompanion.Models;
using VrcCompanion.Services;
using VrcCompanion.ViewModels;
using Xunit;

namespace VrcCompanion.Tests;

/// <summary>
/// Drives AvatarViewModel through its real call paths with the fake community
/// handler installed, and asserts what the status line actually shows.
/// </summary>
[Collection(Seams.Collection)]
[ResetSeams]
public class AvatarViewModelBrowseTests
{
    private sealed class CapturingIndexHandler : HttpMessageHandler
    {
        public List<(string Host, string Path, string Query, string UserAgent, string VrcxId)> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add((
                request.RequestUri?.Host ?? string.Empty,
                request.RequestUri?.AbsolutePath ?? string.Empty,
                request.RequestUri?.Query ?? string.Empty,
                // The typed readback drops a value .NET could not parse into a product
                // token, so read the raw store; the wire probe test covers transmission.
                request.Headers.NonValidated.TryGetValues("User-Agent", out var agents)
                    ? string.Join(" ", agents)
                    : string.Empty,
                request.Headers.NonValidated.TryGetValues("VRCX-ID", out var ids)
                    ? string.Join(" ", ids)
                    : string.Empty));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class ToggleHandler : HttpMessageHandler
    {
        public bool Html { get; set; } = true;

        public int Requests;

        public string Json { get; set; } = AvatarJson;

        public static string AvatarJson { get; } = """
            [
              {
                "id": "avtr_test-1",
                "name": "Test Avatar One",
                "authorId": "usr_test",
                "authorName": "Tester",
                "releaseStatus": "public"
              },
              {
                "id": "avtr_test-2",
                "name": "Test Avatar Two",
                "authorId": "usr_test",
                "authorName": "Tester",
                "releaseStatus": "public"
              }
            ]
            """;

        public static string CapturedHtml { get; } =
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "avtrdb-html-response.html"));

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests++;
            // AviSeek's catalogue feed answers {avatars:[...]}; every VRCX-protocol index,
            // VRCNDb and avtr.icu included, answers with a bare array.
            var isAviSeekCatalog = request.RequestUri?.AbsolutePath.Contains("/api/avatars/all", StringComparison.Ordinal) == true;
            var body = Html
                ? CapturedHtml
                : isAviSeekCatalog ? "{\"avatars\":" + Json + "}" : Json;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(body, Encoding.UTF8, Html ? "text/html" : "application/json")
            });
        }
    }

    private sealed class AvatarDetailsHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {
                      "id": "avtr_search-detail",
                      "name": "Sofia",
                      "authorName": "Rhoost",
                      "description": "Full VRChat description",
                      "releaseStatus": "public",
                      "imageUrl": "https://api.vrchat.cloud/api/1/file/file_search/1/file",
                      "thumbnailImageUrl": "https://api.vrchat.cloud/api/1/image/file_search/1/256",
                      "created_at": "2026-08-22T12:00:00Z",
                      "updated_at": "2026-10-18T12:35:39Z",
                      "unityPackages": [
                        { "platform": "standalonewindows" },
                        { "platform": "android" },
                        { "platform": "ios" }
                      ]
                    }
                    """, Encoding.UTF8, "application/json")
            });
    }

    [Fact]
    public async Task Browse_FailureThenRecovery_ClearsFailedStatus()
    {
        var handler = new ToggleHandler { Html = true };
        TestHooks.UseCommunityHandler(handler);
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());

            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Contains("AviSeek failed", vm.CommunityStatusText);

            // Index recovers, then the refresh must replace the failure, not keep it.
            handler.Html = false;
            vm.RefreshBrowseCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Contains("AviSeek 2", vm.CommunityStatusText);
            Assert.DoesNotContain("failed", vm.CommunityStatusText);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task FailedBrowse_BacksOffInsteadOfRetryingOnEveryTabActivation()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var handler = new ToggleHandler { Html = true };
        TestHooks.UseCommunityHandler(handler);
        TestHooks.UtcNow = () => now;
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Contains("AviSeek failed", vm.CommunityStatusText);
            // Page 1 asks the one browse index.
            Assert.Equal(1, handler.Requests);

            // Inside the 30 s cooldown, opening the tab again must not hit the index.
            vm.BrowseCatalog();
            vm.BrowseCatalog();
            Assert.Equal(1, handler.Requests);

            // Once the cooldown passes, the next activation retries exactly once.
            now = now.AddSeconds(31);
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Equal(2, handler.Requests);
            Assert.Contains("AviSeek failed", vm.CommunityStatusText);

            // A second failure doubles the wait: 31 s is no longer enough, 61 s is.
            now = now.AddSeconds(31);
            vm.BrowseCatalog();
            Assert.Equal(2, handler.Requests);

            now = now.AddSeconds(30);
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Equal(3, handler.Requests);
        }
        finally
        {
            TestHooks.ResetClock();
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task FailedBrowse_StatusShowsRemainingCooldown()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var handler = new ToggleHandler { Html = true };
        TestHooks.UseCommunityHandler(handler);
        TestHooks.UtcNow = () => now;
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Contains("AviSeek failed", vm.CommunityStatusText);
            Assert.Contains("retrying in 30s", vm.CommunityStatusText);

            // The status reads the clock, so it counts down instead of freezing.
            now = now.AddSeconds(18);
            Assert.Contains("retrying in 12s", vm.CommunityStatusText);
            Assert.DoesNotContain("retrying in 30s", vm.CommunityStatusText);
        }
        finally
        {
            TestHooks.ResetClock();
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task FailedBrowse_CooldownStopsDoublingAtFiveMinuteCap()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var handler = new ToggleHandler { Html = true };
        TestHooks.UseCommunityHandler(handler);
        TestHooks.UtcNow = () => now;
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            // 30, 60, 120, 240, then 300 twice: the cap, not 480.
            foreach (var seconds in new[] { 30, 60, 120, 240, 300, 300 })
            {
                Assert.Contains($"retrying in {seconds}s", vm.CommunityStatusText);

                // One second short of the window: still cooling down, no request.
                var before = handler.Requests;
                now = now.AddSeconds(seconds - 1);
                vm.BrowseCatalog();
                Assert.Equal(before, handler.Requests);

                // At the deadline the next activation retries and fails again.
                now = now.AddSeconds(1);
                vm.BrowseCatalog();
                await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
                Assert.Equal(before + 1, handler.Requests);
            }

            // A seventh failure would have been 480 s without the cap.
            Assert.Contains("retrying in 300s", vm.CommunityStatusText);
        }
        finally
        {
            TestHooks.ResetClock();
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task FailedBrowse_RetriesItselfWhenCooldownExpires()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var handler = new ToggleHandler { Html = true };
        TestHooks.UseCommunityHandler(handler);
        TestHooks.UtcNow = () => now;
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Equal(1, handler.Requests);
            Assert.Contains("retrying in 30s", vm.CommunityStatusText);

            // No tab switch: the countdown reaching zero is what triggers the retry.
            now = now.AddSeconds(30);
            TestHooks.PumpBrowseBackoff(vm);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Equal(2, handler.Requests);
            Assert.Contains("AviSeek failed", vm.CommunityStatusText);
            Assert.Contains("retrying in 60s", vm.CommunityStatusText);
        }
        finally
        {
            TestHooks.ResetClock();
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task FailedBrowse_CooldownExpiryRetryRestoresTheGrid()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var handler = new ToggleHandler { Html = true };
        TestHooks.UseCommunityHandler(handler);
        TestHooks.UtcNow = () => now;
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Empty(vm.GlobalResults);

            handler.Html = false;
            now = now.AddSeconds(30);
            TestHooks.PumpBrowseBackoff(vm);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Equal(2, vm.GlobalResults.Count);
            Assert.Contains("AviSeek 2", vm.CommunityStatusText);
            Assert.DoesNotContain("retrying", vm.CommunityStatusText);
        }
        finally
        {
            TestHooks.ResetClock();
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task FailedBrowse_CooldownExpiryWaitsWhileSearchOwnsTheTab()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var handler = new ToggleHandler { Html = true };
        TestHooks.UseCommunityHandler(handler);
        TestHooks.UtcNow = () => now;
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Equal(1, handler.Requests);

            // Search owns the tab: a browse retry would replace its results.
            vm.GlobalSearchTerm = "cat";
            now = now.AddSeconds(30);
            TestHooks.PumpBrowseBackoff(vm);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Equal(1, handler.Requests);

            // Once the search is cleared the next tick catches up and retries.
            vm.GlobalSearchTerm = string.Empty;
            TestHooks.PumpBrowseBackoff(vm);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Equal(2, handler.Requests);
        }
        finally
        {
            TestHooks.ResetClock();
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task LoadMore_FailureRespectsCooldownInsteadOfRetryingEveryClick()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var handler = new ToggleHandler { Html = false, Json = IdsJson(Ids(50, "bulk")) };
        TestHooks.UseCommunityHandler(handler);
        TestHooks.UtcNow = () => now;
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            handler.Html = true;
            var afterFirstPage = handler.Requests;
            vm.NextGlobalPageCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Equal(afterFirstPage + 1, handler.Requests);
            Assert.Contains("AviSeek failed", vm.CommunityStatusText);
            Assert.Contains("retrying in 30s", vm.CommunityStatusText);

            // Clicks inside the cooldown explain the wait instead of refetching.
            vm.NextGlobalPageCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            vm.NextGlobalPageCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Equal(afterFirstPage + 1, handler.Requests);
            Assert.Contains("cooling down", vm.GlobalError);
            Assert.DoesNotContain("page 2", vm.CommunityStatusText);

            // After the window the next click fetches and advances normally.
            handler.Html = false;
            handler.Json = IdsJson(Ids(50, "more"));
            now = now.AddSeconds(31);
            vm.NextGlobalPageCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Equal(afterFirstPage + 2, handler.Requests);
            Assert.Contains("page 2", vm.CommunityStatusText);
            Assert.DoesNotContain("cooling down", vm.GlobalError);
        }
        finally
        {
            TestHooks.ResetClock();
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task LoadMore_RetriesItsFailedPageWhenCooldownExpires()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var handler = new ToggleHandler { Html = false, Json = IdsJson(Ids(50, "bulk")) };
        TestHooks.UseCommunityHandler(handler);
        TestHooks.UtcNow = () => now;
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            handler.Html = true;
            var afterPageOne = handler.Requests;
            vm.NextGlobalPageCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Equal(afterPageOne + 1, handler.Requests);
            Assert.Contains("retrying in 30s", vm.CommunityStatusText);

            // The expiry tick must fetch page 2 itself, with no click.
            handler.Html = false;
            handler.Json = IdsJson(Ids(50, "more"));
            now = now.AddSeconds(30);
            TestHooks.PumpBrowseBackoff(vm);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Equal(afterPageOne + 2, handler.Requests);
            Assert.Contains("page 2", vm.CommunityStatusText);
            Assert.DoesNotContain("retrying", vm.CommunityStatusText);
            Assert.Equal(string.Empty, vm.GlobalError);
            // The retry lands on the new page instead of restarting at page 1.
            Assert.Equal(50, vm.GlobalResults.Count);
        }
        finally
        {
            TestHooks.ResetClock();
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task Browse_AutoRetryShowsGenericLabelWhileFetching()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var handler = new ToggleHandler { Html = true };
        TestHooks.UseCommunityHandler(handler);
        TestHooks.UtcNow = () => now;
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Contains("retrying in 30s", vm.CommunityStatusText);

            // Hold the page-1 retry open: with no pages loaded there is no page
            // number to name, so the label must stay the generic one.
            var pending = new TaskCompletionSource<List<Avatar>>(TaskCreationOptions.RunContinuationsAsynchronously);
            TestHooks.UseBrowseFetch(vm, (_, _) => pending.Task);
            now = now.AddSeconds(30);
            TestHooks.PumpBrowseBackoff(vm);

            Assert.True(vm.IsGlobalBusy);
            Assert.Contains("retrying now", vm.CommunityStatusText);
            Assert.DoesNotContain("retrying page", vm.CommunityStatusText);
            Assert.DoesNotContain("reloading page", vm.CommunityStatusText);

            pending.SetResult(Enumerable.Range(1, 50)
                .Select(i => new Avatar { Id = $"avtr_retry-{i}", Name = $"retry-{i}", SourceName = "AviSeek" })
                .ToList());
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Contains("AviSeek 50", vm.CommunityStatusText);
            Assert.DoesNotContain("retrying now", vm.CommunityStatusText);
        }
        finally
        {
            TestHooks.ResetClock();
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task AutoRetry_WaitsWhileAnotherTabIsOpen()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var handler = new ToggleHandler { Html = false, Json = IdsJson(Ids(50, "bulk")) };
        TestHooks.UseCommunityHandler(handler);
        TestHooks.UtcNow = () => now;
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            handler.Html = true;
            vm.NextGlobalPageCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            var afterFailure = handler.Requests;

            // Leaving the tab before the cooldown expires must not retry behind it.
            vm.IsBrowseTabActive = false;
            now = now.AddSeconds(29);
            TestHooks.PumpBrowseBackoff(vm);
            await Task.Delay(30);

            Assert.False(vm.IsGlobalBusy);
            Assert.Equal(afterFailure, handler.Requests);
            Assert.Contains("retrying in", vm.CommunityStatusText);

            // Even with the window over, an inactive tab still defers the retry.
            now = now.AddSeconds(1);
            TestHooks.PumpBrowseBackoff(vm);
            await Task.Delay(30);
            Assert.Equal(afterFailure, handler.Requests);

            // Returning to the tab picks the retry up on the next tick.
            handler.Html = false;
            handler.Json = IdsJson(Ids(50, "more"));
            vm.IsBrowseTabActive = true;
            TestHooks.PumpBrowseBackoff(vm);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Equal(afterFailure + 1, handler.Requests);
            Assert.Contains("page 2", vm.CommunityStatusText);
        }
        finally
        {
            TestHooks.ResetClock();
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task BrowseAutoRetry_WaitsWhileAnotherTabIsOpenAndFiresOnReturn()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var handler = new ToggleHandler { Html = true };
        TestHooks.UseCommunityHandler(handler);
        TestHooks.UtcNow = () => now;
        try
        {
            // No pages loaded: this is the page-1 retry path, not load-more.
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            var afterFailure = handler.Requests;
            Assert.Contains("retrying in 30s", vm.CommunityStatusText);

            // The window expires while another tab is open.
            vm.IsBrowseTabActive = false;
            now = now.AddSeconds(30);
            TestHooks.PumpBrowseBackoff(vm);
            await Task.Delay(30);

            Assert.False(vm.IsGlobalBusy);
            Assert.Equal(afterFailure, handler.Requests);

            // Coming back to Avatar Search runs the page-1 retry by itself.
            vm.IsBrowseTabActive = true;
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Equal(afterFailure + 1, handler.Requests);
            Assert.Contains("retrying in 60s", vm.CommunityStatusText);
        }
        finally
        {
            TestHooks.ResetClock();
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task BackoffTickerStopsAwayFromTheTabAndResumesOnReturn()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var handler = new ToggleHandler { Html = true };
        TestHooks.UseCommunityHandler(handler);
        TestHooks.UtcNow = () => now;
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            var afterFailure = handler.Requests;
            Assert.True(vm.IsBrowseBackoffTickerRunning);

            // Leaving the tab stops the once-a-second work entirely.
            vm.IsBrowseTabActive = false;
            Assert.False(vm.IsBrowseBackoffTickerRunning);

            // Returning mid-window only restarts the countdown, not the fetch.
            now = now.AddSeconds(10);
            vm.IsBrowseTabActive = true;
            Assert.True(vm.IsBrowseBackoffTickerRunning);
            Assert.Equal(afterFailure, handler.Requests);
            Assert.Contains("retrying in", vm.CommunityStatusText);

            // Leaving again past the deadline fires nothing; returning retries at once.
            vm.IsBrowseTabActive = false;
            now = now.AddSeconds(30);
            Assert.Equal(afterFailure, handler.Requests);
            vm.IsBrowseTabActive = true;
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Equal(afterFailure + 1, handler.Requests);
            Assert.Contains("retrying in 60s", vm.CommunityStatusText);
        }
        finally
        {
            TestHooks.ResetClock();
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task LoadMore_AutoRetryShowsInProgressStateWhileFetching()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var handler = new ToggleHandler { Html = false, Json = IdsJson(Ids(50, "bulk")) };
        TestHooks.UseCommunityHandler(handler);
        TestHooks.UtcNow = () => now;
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            handler.Html = true;
            vm.NextGlobalPageCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Contains("retrying in 30s", vm.CommunityStatusText);

            // Hold the retry open so the in-progress status can be observed.
            var pending = new TaskCompletionSource<List<Avatar>>(TaskCreationOptions.RunContinuationsAsynchronously);
            TestHooks.UseBrowseFetch(vm, (_, _) => pending.Task);
            now = now.AddSeconds(30);
            TestHooks.PumpBrowseBackoff(vm);

            Assert.True(vm.IsGlobalBusy);
            Assert.Contains("retrying page 2", vm.CommunityStatusText);
            Assert.DoesNotContain("retrying now", vm.CommunityStatusText);
            Assert.DoesNotContain("retrying in", vm.CommunityStatusText);

            pending.SetResult(Enumerable.Range(1, 50)
                .Select(i => new Avatar { Id = $"avtr_more-{i}", Name = $"more-{i}", SourceName = "AviSeek" })
                .ToList());
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Contains("page 2", vm.CommunityStatusText);
            Assert.DoesNotContain("retrying now", vm.CommunityStatusText);
            Assert.DoesNotContain("retrying page 2", vm.CommunityStatusText);
        }
        finally
        {
            TestHooks.ResetClock();
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task LoadMore_AutoRetryNamesThePageAfterTwoLoadedPages()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var handler = new ToggleHandler { Html = false, Json = IdsJson(Ids(50, "bulk")) };
        TestHooks.UseCommunityHandler(handler);
        TestHooks.UtcNow = () => now;
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            handler.Json = IdsJson(Ids(50, "more"));
            vm.NextGlobalPageCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Contains("page 2", vm.CommunityStatusText);

            // Page 3 is the one that fails, so its retry must name page 3.
            handler.Html = true;
            vm.NextGlobalPageCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Contains("retrying in 30s", vm.CommunityStatusText);

            var pending = new TaskCompletionSource<List<Avatar>>(TaskCreationOptions.RunContinuationsAsynchronously);
            TestHooks.UseBrowseFetch(vm, (_, _) => pending.Task);
            now = now.AddSeconds(30);
            TestHooks.PumpBrowseBackoff(vm);

            Assert.Contains("retrying page 3", vm.CommunityStatusText);
            Assert.DoesNotContain("retrying page 2", vm.CommunityStatusText);
            Assert.DoesNotContain("retrying now", vm.CommunityStatusText);

            pending.SetResult(Enumerable.Range(1, 50)
                .Select(i => new Avatar { Id = $"avtr_third-{i}", Name = $"third-{i}", SourceName = "AviSeek" })
                .ToList());
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Contains("page 3", vm.CommunityStatusText);
            Assert.DoesNotContain("retrying page 3", vm.CommunityStatusText);
        }
        finally
        {
            TestHooks.ResetClock();
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task LoadMore_AutoRetryFallsBackToFirstPageAfterCap()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var handler = new ToggleHandler { Html = false, Json = IdsJson(Ids(50, "bulk")) };
        TestHooks.UseCommunityHandler(handler);
        TestHooks.UtcNow = () => now;
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            // Every later page fails; the offsets show what is being retried.
            var offsets = new List<int>();
            TestHooks.UseBrowseFetch(vm, (offset, _) =>
            {
                offsets.Add(offset);
                throw new HttpRequestException("still down");
            });

            vm.NextGlobalPageCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Equal(new[] { 50 }, offsets);

            // Three automatic attempts at page 2, each after the cooldown.
            for (var attempt = 0; attempt < 3; attempt++)
            {
                now = now.AddSeconds(600);
                TestHooks.PumpBrowseBackoff(vm);
                await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            }

            Assert.Equal(new[] { 50, 50, 50, 50 }, offsets);

            // The fourth expiry gives up on that page and asks for offset 0.
            // Hold that reload open so its dedicated status can be observed.
            var pending = new TaskCompletionSource<List<Avatar>>(TaskCreationOptions.RunContinuationsAsynchronously);
            TestHooks.UseBrowseFetch(vm, (offset, _) =>
            {
                offsets.Add(offset);
                return pending.Task;
            });
            now = now.AddSeconds(600);
            TestHooks.PumpBrowseBackoff(vm);

            Assert.True(vm.IsGlobalBusy);
            Assert.Contains("reloading page 1", vm.CommunityStatusText);
            Assert.DoesNotContain("retrying now", vm.CommunityStatusText);

            pending.SetException(new HttpRequestException("still down"));
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Equal(new[] { 50, 50, 50, 50, 0 }, offsets);
            Assert.DoesNotContain("reloading page 1", vm.CommunityStatusText);

            // When page 1 answers again it replaces the grid and drops the page suffix.
            TestHooks.UseBrowseFetch(vm, null);
            handler.Json = IdsJson(Ids(50, "fresh"));
            now = now.AddSeconds(600);
            TestHooks.PumpBrowseBackoff(vm);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Equal(50, vm.GlobalResults.Count);
            Assert.Contains("AviSeek 50", vm.CommunityStatusText);
            Assert.DoesNotContain("page 2", vm.CommunityStatusText);
        }
        finally
        {
            TestHooks.ResetClock();
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task FailedBrowse_ExplicitRefreshBypassesBackoffAndSuccessClearsIt()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var handler = new ToggleHandler { Html = true };
        TestHooks.UseCommunityHandler(handler);
        TestHooks.UtcNow = () => now;
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Equal(1, handler.Requests);

            // An explicit refresh is the user asking: it ignores the cooldown.
            vm.RefreshBrowseCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Equal(2, handler.Requests);

            handler.Html = false;
            vm.RefreshBrowseCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Contains("AviSeek 2", vm.CommunityStatusText);

            // Recovery cleared the backoff, so a tab activation serves the cache.
            vm.BrowseCatalog();
            Assert.Equal(3, handler.Requests);
            Assert.Contains("AviSeek 2", vm.CommunityStatusText);
        }
        finally
        {
            TestHooks.ResetClock();
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task Browse_ThrowingFetch_ReportsGlobalErrorAndRetriesAfterCooldown()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var handler = new ToggleHandler { Html = false };
        TestHooks.UseCommunityHandler(handler);
        TestHooks.UtcNow = () => now;
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            TestHooks.UseBrowseFetch(vm, (_, _) => throw new HttpRequestException("browse blew up"));

            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Equal("Could not reach the community avatar index.", vm.GlobalError);
            // No index answered, so the status is only the cooldown countdown.
            Assert.Equal("retrying in 30s", vm.CommunityStatusText);

            // A throw must not mark browse as loaded, but it also starts the
            // backoff, so the retry only happens once the cooldown has passed.
            TestHooks.UseBrowseFetch(vm, null);
            now = now.AddSeconds(31);
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Contains("AviSeek 2", vm.CommunityStatusText);
            Assert.Equal(string.Empty, vm.GlobalError);
        }
        finally
        {
            TestHooks.ResetClock();
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task LoadMore_ThrowingFetch_ReportsGlobalErrorAndKeepsPage()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var handler = new ToggleHandler { Html = false, Json = IdsJson(Ids(50, "bulk")) };
        TestHooks.UseCommunityHandler(handler);
        TestHooks.UtcNow = () => now;
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Contains("AviSeek 50", vm.CommunityStatusText);

            TestHooks.UseBrowseFetch(vm, (_, _) => throw new HttpRequestException("load more blew up"));
            vm.NextGlobalPageCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Equal("Could not load more community avatars.", vm.GlobalError);
            // The failed page must not advance the browse page counter.
            Assert.Contains("AviSeek 50", vm.CommunityStatusText);
            Assert.DoesNotContain("page 2", vm.CommunityStatusText);

            // The next attempt with a working index does advance and clears the
            // error, but only once the cooldown it started has passed.
            handler.Json = IdsJson(Ids(50, "more"));
            TestHooks.UseBrowseFetch(vm, null);
            now = now.AddSeconds(31);
            vm.NextGlobalPageCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Contains("page 2", vm.CommunityStatusText);
            Assert.Equal(string.Empty, vm.GlobalError);
        }
        finally
        {
            TestHooks.ResetClock();
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task LoadMore_HtmlBody_ShowsFailedIndexAndDoesNotAdvancePage()
    {
        var handler = new ToggleHandler { Html = false, Json = IdsJson(Ids(50, "bulk")) };
        TestHooks.UseCommunityHandler(handler);
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Contains("AviSeek 50", vm.CommunityStatusText);

            // Real fetch path (no seam): the index now answers with HTML.
            handler.Html = true;
            vm.NextGlobalPageCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Contains("AviSeek failed", vm.CommunityStatusText);
            Assert.DoesNotContain("page 2", vm.CommunityStatusText);
            Assert.Equal("Could not load more community avatars.", vm.GlobalError);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task LoadMore_DuplicateOnlyPage_DoesNotAdvanceOrReportZero()
    {
        var handler = new ToggleHandler { Html = false, Json = IdsJson(Ids(50, "bulk")) };
        TestHooks.UseCommunityHandler(handler);
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Contains("AviSeek 50", vm.CommunityStatusText);

            // Same 50 avatars again: nothing new, so no page advance and no "0".
            vm.NextGlobalPageCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Contains("AviSeek 50", vm.CommunityStatusText);
            Assert.DoesNotContain("AviSeek 0", vm.CommunityStatusText);
            Assert.DoesNotContain("page 2", vm.CommunityStatusText);
            Assert.Equal("No new public avatars on that page.", vm.GlobalError);

            // A genuinely new page still advances and counts only the new rows.
            handler.Json = IdsJson(Ids(50, "more"));
            vm.NextGlobalPageCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Contains("AviSeek 50", vm.CommunityStatusText);
            Assert.Contains("page 2", vm.CommunityStatusText);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task LoadMore_PartialOverlap_CountsOnlyNewAvatarsAndAddsToTotal()
    {
        // Mirrors the real AviSeek page 2: 50 rows, 21 of them already visible.
        var handler = new ToggleHandler { Html = false, Json = IdsJson(Ids(50, "bulk")) };
        TestHooks.UseCommunityHandler(handler);
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Contains("AviSeek 50", vm.CommunityStatusText);
            Assert.Equal(50, vm.GlobalResults.Count);

            handler.Json = IdsJson(Enumerable.Range(1, 50).Select(i => i <= 21 ? $"bulk-{i}" : $"more-{i}"));
            vm.NextGlobalPageCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            // Only the 29 genuinely new avatars count, and the grid shows just them.
            Assert.Contains("AviSeek 29", vm.CommunityStatusText);
            Assert.Contains("page 2", vm.CommunityStatusText);
            Assert.Equal(29, vm.GlobalResults.Count);
            Assert.Contains("Page 2", vm.GlobalSummaryText);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    /// <summary>JSON array for the given avatar ids: the only page builder the tests use.</summary>
    private static string IdsJson(IEnumerable<string> ids) =>
        "[" + string.Join(",", ids.Select(id =>
            $"{{\"id\":\"avtr_{id}\",\"name\":\"{id}\",\"releaseStatus\":\"public\"}}")) + "]";

    /// <summary>Ids for a contiguous generated page, e.g. bulk-1 … bulk-50.</summary>
    private static List<string> Ids(int count, string prefix) =>
        Enumerable.Range(1, count).Select(i => $"{prefix}-{i}").ToList();

    [Fact]
    public async Task Browse_TwoMorePages_AccumulatesNewCountsPerPageAndReachesPage3()
    {
        var page1 = Enumerable.Range(1, 50).Select(i => $"bulk-{i}").ToList();
        // Page 2 repeats 21 of page 1 and adds 29 new avatars.
        var page2 = page1.Take(21).Concat(Enumerable.Range(1, 29).Select(i => $"second-{i}")).ToList();
        // Page 3 repeats 30 already-visible avatars and adds 20 new ones.
        var page3 = page1.Take(10)
            .Concat(Enumerable.Range(1, 20).Select(i => $"second-{i}"))
            .Concat(Enumerable.Range(1, 20).Select(i => $"third-{i}"))
            .ToList();

        var handler = new ToggleHandler { Html = false, Json = IdsJson(page1) };
        TestHooks.UseCommunityHandler(handler);
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Equal(50, vm.GlobalResults.Count);

            handler.Json = IdsJson(page2);
            vm.NextGlobalPageCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Contains("AviSeek 29", vm.CommunityStatusText);
            Assert.Contains("page 2", vm.CommunityStatusText);
            Assert.Equal(29, vm.GlobalResults.Count);

            handler.Json = IdsJson(page3);
            vm.NextGlobalPageCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            // Each page contributes only its new avatars, and the suffix keeps up.
            Assert.Contains("AviSeek 20", vm.CommunityStatusText);
            Assert.Contains("page 3", vm.CommunityStatusText);
            Assert.Equal(20, vm.GlobalResults.Count);
            Assert.Contains("Page 3", vm.GlobalSummaryText);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task Browse_NextTwiceThenPrevious_StepsBackThroughLoadedPages()
    {
        var page1 = Ids(50, "bulk");
        var page2 = page1.Take(21).Concat(Ids(29, "second")).ToList();
        var page3 = page1.Take(10).Concat(Ids(20, "second")).Concat(Ids(20, "third")).ToList();

        var handler = new ToggleHandler { Html = false, Json = IdsJson(page1) };
        TestHooks.UseCommunityHandler(handler);
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.False(vm.HasPreviousGlobal);

            handler.Json = IdsJson(page2);
            vm.NextGlobalPageCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            handler.Json = IdsJson(page3);
            vm.NextGlobalPageCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.True(vm.HasPreviousGlobal);
            Assert.Contains("AviSeek 20", vm.CommunityStatusText);
            Assert.Contains("page 3", vm.CommunityStatusText);
            Assert.Equal(20, vm.GlobalResults.Count);
            var requestsAfterLoad = handler.Requests;
            var tokenAtPage3 = vm.ResultsPageToken;

            // Previous shows the already-loaded page 2 without fetching again.
            vm.PreviousGlobalPageCommand.Execute(null);
            Assert.Contains("AviSeek 29", vm.CommunityStatusText);
            Assert.Contains("page 2", vm.CommunityStatusText);
            Assert.Equal(29, vm.GlobalResults.Count);
            Assert.Equal(requestsAfterLoad, handler.Requests);
            Assert.True(vm.ResultsPageToken > tokenAtPage3);

            // Back on page 1, Previous is no longer offered.
            vm.PreviousGlobalPageCommand.Execute(null);
            Assert.Contains("AviSeek 50", vm.CommunityStatusText);
            Assert.DoesNotContain("page 2", vm.CommunityStatusText);
            Assert.Equal(50, vm.GlobalResults.Count);
            Assert.False(vm.HasPreviousGlobal);

            // Next forward again comes from the cache, not the index.
            var tokenAtPage1 = vm.ResultsPageToken;
            vm.NextGlobalPageCommand.Execute(null);
            Assert.Contains("page 2", vm.CommunityStatusText);
            Assert.Equal(29, vm.GlobalResults.Count);
            Assert.Equal(requestsAfterLoad, handler.Requests);

            // Every page change bumps the token the view scrolls on, browse or search.
            Assert.True(vm.ResultsPageToken > tokenAtPage1);

            // Search-result paging (cache restore) bumps the same token.
            var beforeSearch = vm.ResultsPageToken;
            vm.GlobalSearchTerm = "cat";
            TestHooks.SeedSearchCache(vm, new AvatarViewModel.CachedSearch
            {
                Pages = new List<List<Avatar>> { page1.Take(3).Select(id => new Avatar { Id = $"avtr_{id}", Name = id }).ToList() },
                FetchedAt = DateTime.UtcNow
            });
            vm.GlobalSearchCommand.Execute(null);
            Assert.True(vm.ResultsPageToken > beforeSearch);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task FederatedSearch_ConcurrentProviderWrites_KeepEveryIndexResult()
    {
        // Ten indexes answer concurrently through one results map. Plain Dictionary
        // writes would race here; the probe must end complete and consistent.
        var handler = new ToggleHandler { Html = false };
        TestHooks.UseCommunityHandler(handler);
        try
        {
            var api = new VrcApiClient();
            for (var attempt = 0; attempt < 10; attempt++)
            {
                var probe = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

                var partialRows = new List<Avatar>();
                var rows = await api.SearchAllCommunityAvatarsAsync(
                    "cat",
                    indexResults: probe,
                    onPartial: (_, partial) => partialRows.AddRange(partial));

                Assert.NotEmpty(rows);
                Assert.Equal(rows.Count, partialRows.Count);
                Assert.Equal(10, probe.Count); // eight VRCX providers + avtr.icu + VRCNDb
                Assert.All(probe.Values, value => Assert.True(value >= 0));
            }
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task FederatedSearch_ProviderSelectionLimitsRequestedIndexes()
    {
        var handler = new ToggleHandler { Html = false };
        TestHooks.UseCommunityHandler(handler);
        try
        {
            var api = new VrcApiClient();
            var probe = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var rows = await api.SearchAllCommunityAvatarsAsync(
                "cat",
                indexResults: probe,
                providers: new[] { "avtrDB" });

            Assert.Equal(new[] { "avtrDB" }, probe.Keys);
            Assert.All(rows, avatar => Assert.Equal("avtrDB", avatar.SourceName));
            Assert.NotEmpty(rows);

            var multiProbe = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var multi = await api.SearchAllCommunityAvatarsAsync(
                "cat",
                indexResults: multiProbe,
                providers: new[] { "avtrDB", "PAW" });

            Assert.Equal(2, multiProbe.Count);
            Assert.Contains("avtrDB", multiProbe.Keys);
            Assert.Contains("PAW", multiProbe.Keys);
            // Both fake providers return the same ids, so the merged grid keeps
            // the first copy while the probe records that both were queried.
            Assert.Contains(multi, avatar => avatar.SourceName == "avtrDB");

            var requestsBeforeNone = handler.Requests;
            var noneProbe = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var none = await api.SearchAllCommunityAvatarsAsync(
                "cat",
                indexResults: noneProbe,
                providers: Array.Empty<string>());

            Assert.Empty(none);
            Assert.Empty(noneProbe);
            Assert.Equal(requestsBeforeNone, handler.Requests);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task RepeatedNameLookupsAskTheIndexesOnceAndKeepTheirOwnProbe()
    {
        var handler = new ToggleHandler { Html = false };
        TestHooks.UseCommunityHandler(handler);
        try
        {
            var api = new VrcApiClient();

            var firstProbe = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var first = await api.SearchAllCommunityAvatarsAsync(
                "cat", limit: 50, providerLimit: 50, indexResults: firstProbe);
            Assert.NotEmpty(first);
            Assert.Equal(10, firstProbe.Count);
            var requestsAfterFirst = handler.Requests;

            // The same name for another row must not ask every index again: that
            // flood is what avtr.icu answered 429 to, and the browse reported it.
            var secondProbe = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var second = await api.SearchAllCommunityAvatarsAsync(
                "cat", limit: 50, providerLimit: 50, indexResults: secondProbe);

            Assert.Equal(requestsAfterFirst, handler.Requests);
            Assert.Equal(first.Select(avatar => avatar.Id), second.Select(avatar => avatar.Id));
            Assert.Equal(10, secondProbe.Count);

            // A different selection is a different question and is asked for real.
            var narrowedProbe = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var narrowed = await api.SearchAllCommunityAvatarsAsync(
                "cat",
                limit: 50,
                providerLimit: 50,
                indexResults: narrowedProbe,
                providers: new[] { "avtrDB" });

            Assert.True(handler.Requests > requestsAfterFirst);
            Assert.Equal(new[] { "avtrDB" }, narrowedProbe.Keys);
            Assert.All(narrowed, avatar => Assert.Equal("avtrDB", avatar.SourceName));
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task StreamingSearchesAlwaysAskTheIndexes()
    {
        // The Avatar Search page streams each source as it answers, so it must never
        // be served from the memory a repeated name lookup uses.
        var handler = new ToggleHandler { Html = false };
        TestHooks.UseCommunityHandler(handler);
        try
        {
            var api = new VrcApiClient();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var partialRows = new List<Avatar>();
                await api.SearchAllCommunityAvatarsAsync(
                    "cat",
                    onPartial: (_, partial) => partialRows.AddRange(partial));
                Assert.NotEmpty(partialRows);
            }

            Assert.Equal(20, handler.Requests);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task ThePictureResolverAsksEachIndexWithItsOwnIdentity()
    {
        // Measured 2026-11-30: on ?fileId=, avtrDB answers 403 "Please add proper contact
        // information" to the app's default agent and AvatarRecovery/WorldBalancer answer
        // the Cloudflare page without the VRCX token. The resolver returns null on any
        // refusal, so this was invisible: avtr.icu and NSVR answered and the picture
        // appeared, while the fastest index contributed nothing.
        var handler = new CapturingIndexHandler();
        TestHooks.UseCommunityHandler(handler);
        try
        {
            var api = new VrcApiClient();
            await api.ResolveCommunityAvatarByImageAsync(
                "https://api.vrchat.cloud/api/1/file/file_cd87d0a0-58ca-4b56-b4f7-82c439a445b9/1/file");

            var avtrdb = Assert.Single(handler.Requests.Where(
                r => r.Host == "api.avtrdb.com" && r.Query.Contains("fileId=")));
            Assert.Contains("github.com/Richy-Chu/KawaiiVrc", avtrdb.UserAgent);

            var recovery = Assert.Single(handler.Requests.Where(
                r => r.Host == "api.avatarrecovery.com" && r.Query.Contains("fileId=")));
            Assert.Contains(VrcApiClient.VrcxProtocolToken, recovery.UserAgent);

            var balancer = Assert.Single(handler.Requests.Where(
                r => r.Host.Contains("worldbalancer") && r.Query.Contains("fileId=")));
            Assert.Contains(VrcApiClient.VrcxProtocolToken, balancer.UserAgent);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    private sealed class RefusingIndexHandler : HttpMessageHandler
    {
        public int RecoveryRequests;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri?.Host == "api.avatarrecovery.com")
            {
                RecoveryRequests++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent(
                        "{\"error\":\"Access from this IP has been temporarily blocked.\"}",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("[]", Encoding.UTF8, "application/json")
            });
        }
    }

    [Fact]
    public async Task EveryIndexRequestCarriesTheVrcxInstallIdentity()
    {
        // The VRCX provider protocol identifies an installation with VRCX-ID, and
        // AvatarRecovery answers a request without one as an "invalid client" - a
        // refusal that reads as an outage. Search, author, picture, avtr.icu's search,
        // AviSeek's catalogue and VRCNDb must all send the same id.
        var handler = new CapturingIndexHandler();
        TestHooks.UseCommunityHandler(handler);
        try
        {
            var api = new VrcApiClient();
            await api.SearchAllCommunityAvatarsAsync("neko", providerLimit: 10);
            await api.SearchCommunityByAuthorAsync("usr_author", providerLimit: 5);
            await api.ResolveCommunityAvatarByImageAsync(
                "https://api.vrchat.cloud/api/1/file/file_cd87d0a0-58ca-4b56-b4f7-82c439a445b9/1/file");
            await api.GetAviSeekRecentAsync(limit: 5);

            Assert.NotEmpty(handler.Requests);
            Assert.All(handler.Requests, request =>
            {
                Assert.False(
                    string.IsNullOrWhiteSpace(request.VrcxId),
                    $"no VRCX-ID for {request.Host}{request.Path}");
                Assert.Equal(VrcApiClient.VrcxInstallId, request.VrcxId);
            });
            Assert.Contains(handler.Requests, request =>
                request.Host == "avtr.icu" && request.Path == "/search");
            Assert.Contains(handler.Requests, request => request.Host.Contains("amelia"));
            Assert.Contains(handler.Requests, request => request.Host == "db.vrcnext.com");
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task AResolvedPictureIsNotAskedOfEveryIndexAgain()
    {
        // The resolver runs for every profile that shows an unknown avatar. Once a
        // picture is known, asking all nine indexes again is a burst with no new answer.
        var handler = new CapturingIndexHandler();
        TestHooks.UseCommunityHandler(handler);
        AvatarLookupCache.Clear();
        try
        {
            const string url =
                "https://api.vrchat.cloud/api/1/file/file_cd87d0a0-58ca-4b56-b4f7-82c439a445b9/1/file";
            AvatarLookupCache.Remember(new Avatar
            {
                Id = "avtr_remembered",
                Name = "Remembered",
                ImageUrl = url
            });

            var resolved = await new VrcApiClient().ResolveCommunityAvatarByImageAsync(url);

            Assert.NotNull(resolved);
            Assert.Equal("avtr_remembered", resolved!.Id);
            Assert.Empty(handler.Requests);
        }
        finally
        {
            AvatarLookupCache.Clear();
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task AnIndexThatRefusesIsLeftAloneInsteadOfBeingAskedAgain()
    {
        // 429 and 403 are the index saying stop, not a transient error. The picture
        // resolver asks every index for every profile, so retrying immediately is what
        // kept a refused index refusing; the breaker leaves only that index alone.
        var handler = new RefusingIndexHandler();
        TestHooks.UseCommunityHandler(handler);
        try
        {
            var api = new VrcApiClient();
            var first = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            await api.SearchAllCommunityAvatarsAsync(
                "neko",
                providerLimit: 10,
                indexResults: first,
                providers: new[] { "AvatarRecovery", "WorldBalancer" });

            Assert.Equal(1, handler.RecoveryRequests);
            // A refusal has its own probe value now, so the line can say "rate-limited"
            // from this request's answer even if another request later clears the breaker.
            Assert.Equal(VrcApiClient.RefusedIndexResult, first["AvatarRecovery"]);
            Assert.Equal(0, first["WorldBalancer"]);

            // A new query, so the remembered answer cannot hide the request.
            var second = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            await api.SearchAllCommunityAvatarsAsync(
                "kitsune",
                providerLimit: 10,
                indexResults: second,
                providers: new[] { "AvatarRecovery", "WorldBalancer" });

            // A refusal is not retried, so the breaker is never asked again to refuse.
            Assert.Equal(1, handler.RecoveryRequests);
            Assert.Equal(VrcApiClient.RefusedIndexResult, second["AvatarRecovery"]);
            Assert.Equal(0, second["WorldBalancer"]);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    private sealed class FlakyIndexHandler : HttpMessageHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "[{\"id\":\"avtr_flaky1-0000-0000-0000-000000000001\",\"name\":\"Flaky\"}]",
                    Encoding.UTF8,
                    "application/json")
            });
        }
    }

    [Fact]
    public async Task AnIndexThatDidNotAnswerIsAskedOnceMoreBeforeItIsCalledFailed()
    {
        // A 500 or a dropped body is not an outage. One sequential retry keeps a
        // transient miss from being reported as a dead provider for the whole page.
        var handler = new FlakyIndexHandler();
        TestHooks.UseCommunityHandler(handler);
        try
        {
            var probe = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var rows = await new VrcApiClient().SearchAllCommunityAvatarsAsync(
                "flaky",
                providerLimit: 10,
                indexResults: probe,
                providers: new[] { "PAW" });

            Assert.Equal(2, handler.Calls);
            Assert.Contains("PAW", probe.Keys);
            Assert.True(probe["PAW"] > 0);
            Assert.Contains(rows, avatar => avatar.SourceName == "PAW");
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    private sealed class RefusingCatalogHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(
                    "{\"error\":\"You are being rate limited.\"}",
                    Encoding.UTF8,
                    "application/json")
            });
    }

    [Fact]
    public async Task ARefusedIndexReportsItsCooldownWindow()
    {
        // The status line can only say "rate-limited" while it can see the window, and
        // the window is the breaker's: it starts on the refusal and ends when the index
        // is asked again.
        var handler = new RefusingIndexHandler();
        TestHooks.UseCommunityHandler(handler);
        try
        {
            var api = new VrcApiClient();
            Assert.Null(api.ProviderCooldownSecondsRemaining("AvatarRecovery"));

            await api.SearchAllCommunityAvatarsAsync(
                "neko",
                providerLimit: 10,
                providers: new[] { "AvatarRecovery" });

            var remaining = api.ProviderCooldownSecondsRemaining("AvatarRecovery");
            Assert.NotNull(remaining);
            Assert.InRange(remaining!.Value, 1, 600);
            Assert.Null(api.ProviderCooldownSecondsRemaining("WorldBalancer"));
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task BrowseStatusSaysRateLimitedWhenTheIndexAskedUsToWait()
    {
        // A 429 is the index asking for a pause, not an outage: the tab must not call
        // the provider failed while the app is deliberately skipping it.
        var handler = new RefusingCatalogHandler();
        TestHooks.UseCommunityHandler(handler);
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Contains("AviSeek rate-limited", vm.CommunityStatusText);
            Assert.DoesNotContain("AviSeek failed", vm.CommunityStatusText);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task TheRateLimitedLineCountsDownWithTheWindow()
    {
        // The countdown reads the same clock the breaker does, so the line ticks down
        // without another search and never keeps a window that has already expired.
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        TestHooks.UtcNow = () => now;
        TestHooks.UseCommunityHandler(new RefusingCatalogHandler());
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Contains("AviSeek rate-limited (60s)", vm.CommunityStatusText);

            now = now.AddSeconds(20);
            vm.OnIndexCooldownTick();

            Assert.Contains("AviSeek rate-limited (40s)", vm.CommunityStatusText);

            // The window ends: browse asks the index again by itself. The second refusal
            // is a new, longer window, so the line counts that one instead of going stale.
            now = now.AddSeconds(41);
            vm.OnIndexCooldownTick();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The cooldown refresh stayed busy.");

            Assert.Contains("AviSeek rate-limited (120s)", vm.CommunityStatusText);
            Assert.DoesNotContain("(40s)", vm.CommunityStatusText);
            Assert.DoesNotContain("AviSeek failed", vm.CommunityStatusText);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public void ThePlatformFilterKeepsRowsThatDoNotReportPlatforms()
    {
        // avtrDB, VRCDB, PAW, NSVR, avtr.zip, WorldBalancer and VRCNDb do not report
        // platform bundles. A filter must not turn that silence into an exclusion, or
        // choosing "PC" would hide most indexes instead of narrowing their rows.
        var vm = new AvatarViewModel(new VrcApiClient());

        var pcOnly = new Avatar
        {
            Id = "avtr_pc",
            Name = "PC only",
            UnityPackages = new List<AvatarUnityPackage>
            {
                new() { Platform = "standalonewindows", PerformanceRating = "Good" }
            }
        };
        var questOnly = new Avatar
        {
            Id = "avtr_quest",
            Name = "Quest only",
            UnityPackages = new List<AvatarUnityPackage>
            {
                new() { Platform = "android", PerformanceRating = "Good" }
            }
        };
        var unknown = new Avatar { Id = "avtr_unknown", Name = "No bundles listed" };

        Assert.True(vm.MatchesPlatform(pcOnly));
        Assert.True(vm.MatchesPlatform(questOnly));

        vm.SelectedPlatform = "PC";
        Assert.True(vm.MatchesPlatform(pcOnly));
        Assert.False(vm.MatchesPlatform(questOnly));
        Assert.True(vm.MatchesPlatform(unknown));

        vm.SelectedPlatform = "Quest";
        Assert.False(vm.MatchesPlatform(pcOnly));
        Assert.True(vm.MatchesPlatform(questOnly));
        Assert.True(vm.MatchesPlatform(unknown));
    }

    [Fact]
    public async Task TheIndexesWithAnEdgeRuleAreAskedTheWayItAccepts()
    {
        // Measured 2026-11-30: WorldBalancer and AvatarRecovery answer 403 to a
        // product-only agent (Cloudflare page / "User-Agent is banned"), and VRCNDb's
        // signed /api/search route refuses everyone that is not VRCNext. The VRCX
        // identity and VRCNDb's unsigned /api/vrcx route are what make all three answer.
        var handler = new CapturingIndexHandler();
        TestHooks.UseCommunityHandler(handler);
        try
        {
            var api = new VrcApiClient();
            var probe = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            await api.SearchAllCommunityAvatarsAsync(
                "neko",
                limit: 25,
                providerLimit: 25,
                indexResults: probe,
                providers: new[] { "AvatarRecovery", "WorldBalancer", "VRCNDb", "PAW" });

            var recovery = Assert.Single(handler.Requests.Where(r => r.Host == "api.avatarrecovery.com"));
            Assert.Contains(VrcApiClient.VrcxProtocolToken, recovery.UserAgent);

            var balancer = Assert.Single(handler.Requests.Where(r => r.Host.Contains("worldbalancer")));
            Assert.Contains(VrcApiClient.VrcxProtocolToken, balancer.UserAgent);

            var vrcndb = Assert.Single(handler.Requests.Where(r => r.Host == "db.vrcnext.com"));
            Assert.Equal("/api/vrcx", vrcndb.Path);
            Assert.Contains(VrcApiClient.VrcxProtocolToken, vrcndb.UserAgent);
            Assert.Contains("search=neko", vrcndb.Query);

            // An index that never had an edge problem gets no VRCX identity: it keeps the
            // client's own agent (the fake pipeline has none, so nothing is sent here).
            var paw = Assert.Single(handler.Requests.Where(r => r.Host.Contains("amelia")));
            Assert.DoesNotContain(VrcApiClient.VrcxProtocolToken, paw.UserAgent);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public void ProviderFilter_DefaultsToAllAndSupportsSingleAndNone()
    {
        var vm = new AvatarViewModel(new VrcApiClient());

        Assert.Equal(10, vm.ProviderFilterOptions.Count);
        Assert.All(vm.ProviderFilterOptions, option => Assert.True(option.IsSelected));
        Assert.Equal("All providers (10)", vm.ProviderFilterLabel);

        vm.ProviderFilterOptions.Single(option => option.Name == "avtrDB").IsSelected = false;
        Assert.Equal("9 providers", vm.ProviderFilterLabel);

        vm.ProviderFilterOptions.Single(option => option.Name == "avtr.zip").IsSelected = false;
        vm.SelectNoProvidersCommand.Execute(null);
        Assert.Equal("No providers", vm.ProviderFilterLabel);
        Assert.Contains("only VRChat", vm.ProviderFilterSummary);

        vm.SelectAllProvidersCommand.Execute(null);
        Assert.All(vm.ProviderFilterOptions, option => Assert.True(option.IsSelected));
    }

    [Fact]
    public async Task Browse_PrivateFilteredPaging_StatusMatchesVisibleCardsPerPage()
    {
        static string Row(string id, bool isPrivate) =>
            $"{{\"id\":\"avtr_{id}\",\"name\":\"{id}\",\"releaseStatus\":\"{(isPrivate ? "private" : "public")}\"}}";

        // Page 1: 50 rows, the last two private, so the grid shows 48.
        var page1 = Enumerable.Range(1, 50)
            .Select(i => Row($"a-{i}", i > 48))
            .ToList();
        // Page 2: 20 repeats, 28 new public, 2 new private: 30 new rows, 28 visible.
        var page2 = Enumerable.Range(1, 20).Select(i => Row($"a-{i}", false))
            .Concat(Enumerable.Range(51, 28).Select(i => Row($"a-{i}", false)))
            .Concat(Enumerable.Range(1, 2).Select(i => Row($"x-{i}", true)))
            .ToList();

        // These rows are already JSON objects, so join them without re-wrapping ids.
        var handler = new ToggleHandler
        {
            Html = false,
            Json = "[" + string.Join(",", page1) + "]"
        };
        TestHooks.UseCommunityHandler(handler);
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Equal(48, vm.GlobalResults.Count);
            Assert.Contains("AviSeek 48", vm.CommunityStatusText);

            handler.Json = "[" + string.Join(",", page2) + "]";
            vm.NextGlobalPageCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            // 30 new rows arrived but only 28 are public, and the page is visible-only.
            Assert.Equal(28, vm.GlobalResults.Count);
            Assert.Contains("AviSeek 28", vm.CommunityStatusText);
            Assert.Contains("page 2", vm.CommunityStatusText);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task Browse_StatusCountMatchesGridWhenPrivateRowsAreFiltered()
    {
        // Public-only is the default, so one of these three rows never reaches the grid.
        var handler = new ToggleHandler
        {
            Html = false,
            Json = """
                [
                  {"id":"avtr_pub-1","name":"Public One","releaseStatus":"public"},
                  {"id":"avtr_pub-2","name":"Public Two","releaseStatus":"public"},
                  {"id":"avtr_priv-1","name":"Private One","releaseStatus":"private"}
                ]
                """
        };
        TestHooks.UseCommunityHandler(handler);
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());
            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            Assert.Equal(2, vm.GlobalResults.Count);
            Assert.Contains("AviSeek 2", vm.CommunityStatusText);
            Assert.DoesNotContain("AviSeek 3", vm.CommunityStatusText);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public async Task RefreshDuringActiveSearch_LeavesSearchStatusAlone()
    {
        var handler = new ToggleHandler { Html = false };
        TestHooks.UseCommunityHandler(handler);
        try
        {
            var vm = new AvatarViewModel(new VrcApiClient());

            vm.BrowseCatalog();
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            var browseStatus = vm.CommunityStatusText;
            Assert.Contains("AviSeek 2", browseStatus);

            // A search query owns the tab: a background browse refresh must not
            // rewrite the visible status, even when the index is failing.
            handler.Html = true;
            vm.GlobalSearchTerm = "cat";
            vm.RefreshBrowseCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Equal(browseStatus, vm.CommunityStatusText);

            // With no query owning the tab the same failure is reported.
            vm.GlobalSearchTerm = string.Empty;
            vm.RefreshBrowseCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");
            Assert.Contains("AviSeek failed", vm.CommunityStatusText);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }

    [Fact]
    public void CachedPage_RestoredThroughSearch_ShowsCountsWithoutStaleFailure()
    {
        var vm = new AvatarViewModel(new VrcApiClient());

        // Seed the cache exactly as a completed search would have stored it:
        // one page, with PAW recorded as failed at fetch time.
        var page = new List<Avatar>
        {
            new() { Id = "avtr_cached-1", Name = "Cached One", SourceName = "AviSeek" },
            new() { Id = "avtr_cached-2", Name = "Cached Two", SourceName = "VRChat" }
        };
        var probe = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["AviSeek"] = 1,
            ["VRChat"] = 1,
            ["PAW"] = -1
        };

        var cached = new AvatarViewModel.CachedSearch
        {
            Pages = new List<List<Avatar>> { page },
            FetchedAt = DateTime.UtcNow,
            PageProbes = new List<Dictionary<string, int>> { probe }
        };

        vm.GlobalSearchTerm = "cat";
        TestHooks.SeedSearchCache(vm, cached);
        vm.GlobalSearchCommand.Execute(null);

        Assert.Contains("AviSeek 1", vm.CommunityStatusText);
        Assert.Contains("VRChat 1", vm.CommunityStatusText);
        Assert.DoesNotContain("PAW", vm.CommunityStatusText);
        Assert.DoesNotContain("failed", vm.CommunityStatusText);
    }

    [Fact]
    public async Task SearchResultDetailIsCompletedFromVrchat()
    {
        var community = new ToggleHandler
        {
            Html = false,
            Json = """
                [
                  {
                    "id": "avtr_search-detail",
                    "name": "Sofia",
                    "authorName": "Rhoost",
                    "description": "Search index summary",
                    "releaseStatus": "public",
                    "platforms": ["standalonewindows"],
                    "updated_at": "2026-10-18T12:35:39Z"
                  }
                ]
                """
        };
        TestHooks.UseCommunityHandler(community);
        try
        {
            using var api = new VrcApiClient(null, new AvatarDetailsHandler());
            var vm = new AvatarViewModel(api);

            vm.GlobalSearchTerm = "Sofia";
            vm.GlobalSearchCommand.Execute(null);
            await Settle.UntilAsync(() => !vm.IsGlobalBusy, "The avatar view stayed busy.");

            var row = Assert.Single(vm.GlobalResults);
            Assert.Equal(default, row.CreatedAt);
            Assert.Equal("PC", row.PlatformsText);

            vm.OpenAvatarDetailsCommand.Execute(row.Id);
            await Settle.UntilAsync(() => row.CreatedAt != default);

            Assert.Same(row, vm.SelectedAvatar);
            Assert.Equal("Full VRChat description", row.Description);
            Assert.Equal(2026, row.CreatedAt.Year);
            Assert.Equal(10, row.UpdatedAt.Month);
            Assert.Equal("PC · Quest · iOS", row.PlatformsText);
        }
        finally
        {
            TestHooks.UseCommunityHandler(null);
        }
    }


}

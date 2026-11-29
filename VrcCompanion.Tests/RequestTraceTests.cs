using System;
using System.Collections.Generic;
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
/// The request log exists so "this page is slow" can be checked against what was requested.
/// Its grouping is what makes a page of twenty rows read as one endpoint instead of twenty
/// lines, so it is pinned here.
/// </summary>
public sealed class RequestTraceTests
{
    [Theory]
    [InlineData("users/usr_123", "users")]
    [InlineData("users?search=misu&n=10", "users")]
    [InlineData("avatars/avtr_123", "avatars")]
    [InlineData("avatars?user=me&n=100", "avatars")]
    [InlineData("profile/usr_123?withGroupsAndWorlds=true", "profile")]
    [InlineData("instances/wrld_1:2~region(us)", "instances")]
    [InlineData("auth/user", "auth/user")]
    [InlineData("auth/user/friends?n=100", "auth/user")]
    [InlineData("notifications", "notifications")]
    public void AnEndpointIsCountedWithoutItsIds(string path, string expected)
    {
        Assert.Equal(expected, RequestTrace.Group(path));
    }

    [Fact]
    public void AFailedRequestIsNamedInTheFailureList()
    {
        RequestTrace.ResetForTests();
        try
        {
            RequestTrace.Record("api", "GET", "avatars?user=me&n=100", 429, TimeSpan.Zero, TimeSpan.FromMilliseconds(80), throttled: true);

            var failure = Assert.Single(RequestTrace.Failures());
            Assert.Equal(429, failure.Status);
            Assert.Contains("avatars", failure.Endpoint);
            Assert.Contains("throttled", RequestTrace.SessionSummary());

            var row = new RequestStatsViewModel();
            Assert.True(row.HasFailures);
            Assert.Equal("429", row.Failures[0].StatusText);
            Assert.Contains("throttling", row.Failures[0].HintText);
        }
        finally
        {
            RequestTrace.ResetForTests();
        }
    }

    [Fact]
    public void AWindowCountsRequestsAndNamesTheBusiestEndpoint()
    {
        RequestTrace.ResetForTests();
        try
        {
            RequestTrace.Record("api", "GET", "users/usr_1", 200, TimeSpan.Zero, TimeSpan.FromMilliseconds(120));
            RequestTrace.Record("api", "GET", "users/usr_2", 200, TimeSpan.Zero, TimeSpan.FromMilliseconds(180));
            RequestTrace.Record("api", "GET", "instances/wrld_1:2", 429, TimeSpan.Zero, TimeSpan.FromMilliseconds(90), throttled: true);

            var snapshot = RequestTrace.Snapshot();

            Assert.Contains("3 request(s)", snapshot);
            Assert.Contains("1 failed", snapshot);
            Assert.Contains("1 throttled", snapshot);
            Assert.Contains("api GET users x2", snapshot);
            Assert.Contains("api GET instances x1", snapshot);
        }
        finally
        {
            RequestTrace.ResetForTests();
        }
    }

    [Fact]
    public void TheSessionNamesTheEndpointWhoseSingleRequestTookLongest()
    {
        RequestTrace.ResetForTests();
        try
        {
            RequestTrace.Record("api", "GET", "users/usr_1", 200, TimeSpan.Zero, TimeSpan.FromMilliseconds(120));
            RequestTrace.Record("api", "GET", "users/usr_2", 200, TimeSpan.Zero, TimeSpan.FromMilliseconds(180));
            RequestTrace.Record("api", "GET", "profile/usr_2?withGroupsAndWorlds=true", 200, TimeSpan.Zero, TimeSpan.FromMilliseconds(2400));
            RequestTrace.Record("api", "GET", "avatars?n=50&search=misu", 429, TimeSpan.Zero, TimeSpan.FromMilliseconds(6200), throttled: true);

            var slowest = RequestTrace.Slowest(2);

            // The single worst request, not the busiest endpoint: a 6.2 s read held the app
            // far longer than two 120 ms ones.
            Assert.Equal("api GET avatars", slowest[0].Endpoint);
            Assert.Equal(6200, slowest[0].Max.TotalMilliseconds, 0);
            Assert.Equal(1, slowest[0].Failed);
            Assert.Equal("api GET profile", slowest[1].Endpoint);

            var summary = RequestTrace.SessionSummary();
            Assert.Contains("4 request(s)", summary);
            Assert.Contains("1 failed", summary);
        }
        finally
        {
            RequestTrace.ResetForTests();
        }
    }

    [Fact]
    public async Task AThrottledAvatarSearchIsAskedOnceAndThenParked()
    {
        using var handler = new ThrottledSearchHandler();
        using var api = new VrcApiClient(null, handler);

        var refused = await Assert.ThrowsAsync<VrcApiException>(
            () => api.SearchAvatarsAsync(new AvatarFilter { SearchTerm = "misu" }));
        Assert.Equal(429, refused.StatusCode);

        // One attempt, no two-second and four-second retries holding the shared gate.
        Assert.Equal(1, handler.Requests);

        var parked = await api.SearchAvatarsAsync(new AvatarFilter { SearchTerm = "fnd" });
        Assert.Empty(parked.Avatars);
        Assert.Equal(1, handler.Requests);
    }

    private sealed class ThrottledSearchHandler : HttpMessageHandler
    {
        private int _requests;

        public int Requests => Volatile.Read(ref _requests);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(
                    "{\"error\":{\"message\":\"Too Fast\",\"status_code\":429}}",
                    Encoding.UTF8,
                    "application/json")
            });
        }
    }
}

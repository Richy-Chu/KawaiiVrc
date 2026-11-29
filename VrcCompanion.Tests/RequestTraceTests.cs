using VrcCompanion.Services;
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
}

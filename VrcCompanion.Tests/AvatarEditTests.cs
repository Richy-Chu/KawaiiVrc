using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using VrcCompanion.Services;
using Xunit;

namespace VrcCompanion.Tests;

/// <summary>
/// An uploaded avatar's record can be renamed, given a new picture and deleted. These are
/// the three calls the detail panel makes, and they must hit the avatar's own record.
/// </summary>
public sealed class AvatarEditTests
{
    private static VrcApiClient Api(
        Func<HttpRequestMessage, HttpResponseMessage> respond,
        Action<HttpRequestMessage, string?>? record = null)
    {
        var handler = new RecordingHandler(respond, record);
        return new VrcApiClient(
            new SessionStore(Path.Combine(Path.GetTempPath(), "vrc-avatar-edit-" + Guid.NewGuid().ToString("N"))),
            handler);
    }

    private static HttpResponseMessage Json(string body = "{}") =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

    [Fact]
    public void DeletingAnAvatarSendsADeleteToItsOwnRecord()
    {
        HttpRequestMessage? seen = null;
        using var api = Api(request =>
        {
            seen = request;
            return Json();
        });

        Assert.True(api.DeleteAvatarAsync("avtr_1").GetAwaiter().GetResult());

        Assert.Equal(HttpMethod.Delete, seen!.Method);
        Assert.EndsWith("/avatars/avtr_1", seen.RequestUri!.AbsolutePath, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAvatarThatIsAlreadyGoneCountsAsDeleted()
    {
        using var api = Api(_ => new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("{\"error\":{\"message\":\"Not Found\"}}", Encoding.UTF8, "application/json")
        });

        Assert.True(api.DeleteAvatarAsync("avtr_1").GetAwaiter().GetResult());
    }

    [Fact]
    public void AnEmptyAvatarIdIsRefusedWithoutARequest()
    {
        var calls = 0;
        using var api = Api(_ =>
        {
            calls++;
            return Json();
        });

        Assert.False(api.DeleteAvatarAsync(string.Empty).GetAwaiter().GetResult());
        Assert.Equal(0, calls);
    }

    [Fact]
    public void RenamingSendsTheNameUnderTheAvatarFieldsRules()
    {
        string? body = null;
        using var api = Api(
            _ => Json(),
            (_, sent) => body = sent);

        // A zero-width space is invisible in the box and would be invisible in VRChat too.
        Assert.True(api.UpdateAvatarAsync("avtr_1", name: "Neko\u200B  Maid").GetAwaiter().GetResult());

        Assert.Contains("\"name\":\"Neko Maid\"", body, StringComparison.Ordinal);
        Assert.DoesNotContain("\u200B", body, StringComparison.Ordinal);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        private readonly Action<HttpRequestMessage, string?>? _record;

        public RecordingHandler(
            Func<HttpRequestMessage, HttpResponseMessage> respond,
            Action<HttpRequestMessage, string?>? record)
        {
            _respond = respond;
            _record = record;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            // The client disposes the request after sending, so the body is read here.
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            _record?.Invoke(request, body);
            return _respond(request);
        }
    }
}

using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using VrcCompanion.Services;
using Xunit;

namespace VrcCompanion.Tests;

public class WireProbeTests
{
    /// <summary>
    /// .NET cannot parse "KawaiiVrc/x (VRCX/x)" into a typed product token and keeps it
    /// as a raw value, which the typed readback hides - so this sends a real request and
    /// checks the bytes. The avatar indexes with an edge rule depend on that token.
    /// </summary>
    [Fact]
    public async Task VrcxUserAgentOverrideReachesTheWire()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var read = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var buffer = new byte[8192];
            var count = await stream.ReadAsync(buffer);
            var head = Encoding.ASCII.GetString(buffer, 0, count);
            var reply = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\n[]");
            await stream.WriteAsync(reply);
            return head;
        });

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/probe");
        request.Headers.TryAddWithoutValidation("User-Agent", VrcApiClient.VrcxProviderUserAgent);
        using var response = await http.SendAsync(request);
        var head = await read;
        listener.Stop();

        Assert.Contains(VrcApiClient.VrcxProtocolToken, head);
    }
}

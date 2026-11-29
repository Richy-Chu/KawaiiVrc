using System.Net;
using VrcCompanion.Services;
using Xunit;

namespace VrcCompanion.Tests;

/// <summary>
/// A refused upload has to say what VRChat said. The same 403 covers a refused storage
/// part, a refused picture and a refused avatar record, so the window must never replace
/// the reason with a guess about the account.
/// </summary>
public sealed class VrcUploadFailureTests
{
    [Fact]
    public void EveryUploadIdentifiesTheAppWithAVersionAndAContact()
    {
        // VRChat's edge answers 403 "please identify yourself with a properly formatted
        // user-agent containing application name, version and contact information".
        Assert.Matches(
            "^KawaiiVrc/\\d+\\.\\d+\\.\\d+ \\(contact@[A-Za-z0-9.-]+\\)$",
            VrcApiClient.ProductUserAgent);
    }

    [Fact]
    public void TheUploadClientSendsThatUserAgent()
    {
        using var client = VrcApiClient.CreateUploadHttpClient();

        Assert.Equal(
            VrcApiClient.ProductUserAgent,
            string.Join(" ", client.DefaultRequestHeaders.GetValues("User-Agent")));
    }

    [Fact]
    public void AnAvatarsScanVerdictIsReadFromItsBundles()
    {
        // VRChat's client refuses to load an avatar whose bundle failed this server-side scan.
        const string json =
            "{\"id\":\"avtr_1\",\"unityPackages\":[{\"platform\":\"standalonewindows\"," +
            "\"scanStatus\":\"failed\"}]}";

        Assert.Equal("failed", VrcFileUpload.ScanStatus(json));
    }

    [Fact]
    public void AScanThatHasNotFinishedIsReportedAsSuch()
    {
        const string json = "{\"unityPackages\":[{\"scanStatus\":\"queued\"}]}";

        Assert.Equal("queued", VrcFileUpload.ScanStatus(json));
    }

    [Fact]
    public void ARecordWithoutAScanVerdictSaysNothing()
    {
        Assert.Null(VrcFileUpload.ScanStatus("{\"id\":\"avtr_1\",\"unityPackages\":[{}]}"));
        Assert.Null(VrcFileUpload.ScanStatus("{\"id\":\"avtr_1\"}"));
        Assert.Null(VrcFileUpload.ScanStatus("not json"));
    }

    [Fact]
    public void ARefusedStoragePartShowsTheStoragesOwnReason()
    {
        const string xml =
            "<Error><Code>SignatureDoesNotMatch</Code>" +
            "<Message>The request signature we calculated does not match the signature you provided.</Message>" +
            "<RequestId>ABC</RequestId></Error>";

        var ex = VrcApiClient.CreateApiException(HttpStatusCode.Forbidden, xml);

        Assert.Equal(403, ex.StatusCode);
        Assert.Contains("SignatureDoesNotMatch", ex.Message);
        Assert.Contains("does not match the signature", ex.Message);
    }

    [Fact]
    public void ARefusedUploadBodyIsNotReportedAsServerTrouble()
    {
        const string xml =
            "<Error><Code>NotImplemented</Code>" +
            "<Message>A header you provided implies functionality that is not implemented</Message>" +
            "<Header>Transfer-Encoding</Header></Error>";

        var ex = VrcApiClient.CreateApiException(HttpStatusCode.NotImplemented, xml);

        Assert.Contains("NotImplemented", ex.Message);
        Assert.Contains("not implemented", ex.Message);
        Assert.DoesNotContain("server trouble", ex.Message);
    }

    [Fact]
    public void AnAvatarRefusalKeepsVrchatsOwnMessage()
    {
        const string json = "{\"error\":{\"message\":\"You are not allowed to upload avatars\"}}";

        var ex = VrcApiClient.CreateApiException(HttpStatusCode.Forbidden, json);

        Assert.Equal("You are not allowed to upload avatars", ex.Message);
    }

    [Fact]
    public void ARefusalWithoutADetailDoesNotInventACause()
    {
        var ex = VrcApiClient.CreateApiException(HttpStatusCode.Forbidden, string.Empty);

        Assert.Equal(403, ex.StatusCode);
        Assert.Contains("refused", ex.Message);
        Assert.DoesNotContain("old enough", ex.Message);
    }
}

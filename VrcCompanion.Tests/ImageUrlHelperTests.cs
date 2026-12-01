using VrcCompanion.Models;
using VrcCompanion.Services;
using Xunit;

namespace VrcCompanion.Tests;

public class ImageUrlHelperTests
{
    [Fact]
    public void AvtrIcuProxyThumbnailUsesVrchatImageEndpoint()
    {
        var normalized = ImageUrlHelper.NormalizeCommunityImageUrl(
            "https://avtr.icu/proxy/file_027b3fb6-c9d2-4fce-9224-4cdac6676883/1/256");

        Assert.Equal(
            "https://api.vrchat.cloud/api/1/image/file_027b3fb6-c9d2-4fce-9224-4cdac6676883/1/256",
            normalized);
    }

    [Fact]
    public void AvtrIcuProxyFullImageUsesVrchatFileEndpoint()
    {
        var normalized = ImageUrlHelper.NormalizeCommunityImageUrl(
            "https://avtr.icu/proxy/file_d6b99b7b-da56-4c93-a951-209cec688e4a/1/file");

        Assert.Equal(
            "https://api.vrchat.cloud/api/1/file/file_d6b99b7b-da56-4c93-a951-209cec688e4a/1/file",
            normalized);
    }

    [Fact]
    public void FullVrchatFileUrlBecomesAnAbsoluteThumbnailUrl()
    {
        // WorldBalancer lists the raw /file/…/file URL and no thumbnail. The rewrite used
        // to drop the host and return a site-relative path, which the image loader could
        // not fetch, so every one of its cards showed a letter instead of the picture.
        var thumbnail = ImageUrlHelper.ToThumbnailUrl(
            "https://api.vrchat.cloud/api/1/file/file_7dcbec32-15d7-428b-9290-425dcf36afe3/1/file");

        Assert.Equal(
            "https://api.vrchat.cloud/api/1/image/file_7dcbec32-15d7-428b-9290-425dcf36afe3/1/256",
            thumbnail);
    }

    [Fact]
    public void AWorldBalancerRowGetsAUsableThumbnail()
    {
        var avatar = new Avatar
        {
            Id = "avtr_00000000-0000-0000-0000-000000000001",
            Name = "kamegirl",
            ImageUrl = "https://api.vrchat.cloud/api/1/file/file_abc123/3/file"
        };

        Assert.Equal(
            "https://api.vrchat.cloud/api/1/image/file_abc123/3/256",
            avatar.ThumbnailUrl);
    }

    [Fact]
    public void OrdinaryCommunityImageUrlsAreUnchanged()
    {
        const string url = "https://db.vrcnext.com/thumbs/9f/avtr_23a53f41-81a5-4c25-a7b5-2e4d0d901dcf.webp";

        Assert.Equal(url, ImageUrlHelper.NormalizeCommunityImageUrl(url));
    }

    [Fact]
    public void VrchatProxyQueryIsUnwrapped()
    {
        var normalized = ImageUrlHelper.NormalizeCommunityImageUrl(
            "https://paw-api.amelia.fun/proxy?url=https://api.vrchat.cloud/api/1/image/file_dc1d3976-a130-4127-8ee2-76b4bbdf6cf8/1/256");

        Assert.Equal(
            "https://api.vrchat.cloud/api/1/image/file_dc1d3976-a130-4127-8ee2-76b4bbdf6cf8/1/256",
            normalized);
    }

    [Fact]
    public void AvatarThumbnailAndDetailsUseTheNormalizedUrl()
    {
        var avatar = new Avatar
        {
            Id = "avtr_027b3fb6-c9d2-4fce-9224-4cdac6676883",
            Name = "Kawaii team leader",
            ImageUrl = "https://avtr.icu/proxy/file_027b3fb6-c9d2-4fce-9224-4cdac6676883/1/file",
            ThumbnailImageUrl = "https://avtr.icu/proxy/file_027b3fb6-c9d2-4fce-9224-4cdac6676883/1/256"
        };

        Assert.Equal(
            "https://api.vrchat.cloud/api/1/image/file_027b3fb6-c9d2-4fce-9224-4cdac6676883/1/256",
            avatar.ThumbnailUrl);
        Assert.Equal(
            "https://api.vrchat.cloud/api/1/file/file_027b3fb6-c9d2-4fce-9224-4cdac6676883/1/file",
            avatar.DisplayImageUrl);
    }

    [Theory]
    [InlineData("!~Cassidy~!", "ǃ~Cassidy~ǃ", true)]
    [InlineData("（米鲁） Miruu", "(米鲁) Miruu", true)]
    [InlineData("DAVINA!", "davina", true)]
    [InlineData("Summer V1", "Summer V2", false)]
    [InlineData("Summer V1", "Summer V1 (PC)", false)]
    [InlineData("Misu", "Misa", false)]
    [InlineData("", "davina", false)]
    public void SameAvatarNameIgnoresOnlyPunctuationWidthAndCase(
        string left,
        string right,
        bool same)
    {
        Assert.Equal(same, ImageUrlHelper.SameAvatarName(left, right));
        Assert.Equal(same, ImageUrlHelper.SameAvatarName(right, left));
    }
}

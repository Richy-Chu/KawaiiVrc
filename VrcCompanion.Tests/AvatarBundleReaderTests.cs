using System.IO;
using System.Text;
using VrcCompanion.Services;
using Xunit;

namespace VrcCompanion.Tests;

/// <summary>
/// A .vrca carries the id of the avatar it was built for, and a restored copy is a new
/// avatar, so VRChat's security check refuses a bundle that still names the old one.
/// The reader has to find that id in a bundle compressed with LZMA or LZ4.
/// </summary>
public sealed class AvatarBundleReaderTests
{
    private static string Fixture(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    [Fact]
    public void AnLzmaBundleNamesTheAvatarItWasBuiltFor()
    {
        var identity = AvatarBundleReader.Read(Fixture("avatar-bundle-lzma.vrca"));

        Assert.Equal("avtr_11111111-2222-3333-4444-555555555555", identity.AvatarId);
        Assert.Equal("2019.4.31f1", identity.UnityVersion);
        Assert.True(identity.KnowsAvatarId);
    }

    [Fact]
    public void AnLz4BundleNamesTheAvatarItWasBuiltFor()
    {
        var identity = AvatarBundleReader.Read(Fixture("avatar-bundle-lz4.vrca"));

        Assert.Equal("avtr_aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", identity.AvatarId);
    }

    [Fact]
    public void AFileThatIsNotABundleSaysSoInsteadOfGuessing()
    {
        var path = Path.Combine(Path.GetTempPath(), "kawaiivrc-" + Guid.NewGuid().ToString("N") + ".vrca");
        File.WriteAllText(path, "avtr_11111111-2222-3333-4444-555555555555");
        try
        {
            var identity = AvatarBundleReader.Read(path);

            Assert.Null(identity.AvatarId);
            Assert.False(identity.KnowsAvatarId);
            Assert.Contains("not a Unity asset bundle", identity.Note);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AMissingFileIsReportedWithoutThrowing()
    {
        var identity = AvatarBundleReader.Read(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".vrca"));

        Assert.Null(identity.AvatarId);
        Assert.Contains("gone", identity.Note);
    }

    [Fact]
    public void OnlyAWholeGuidAfterThePrefixCounts()
    {
        Assert.Null(AvatarBundleReader.FindAvatarId(Encoding.ASCII.GetBytes("avtr_not-an-avatar-id")));
        Assert.Null(AvatarBundleReader.FindAvatarId(Encoding.ASCII.GetBytes("no avatar id here")));
        Assert.Equal(
            "avtr_691cd191-a3dd-4f12-be2d-014f33bd4b40",
            AvatarBundleReader.FindAvatarId(Encoding.ASCII.GetBytes(
                "prefab\0avtr_691cd191-a3dd-4f12-be2d-014f33bd4b40\0")));
    }
}

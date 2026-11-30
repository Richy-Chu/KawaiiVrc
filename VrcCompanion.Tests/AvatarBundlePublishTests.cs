using System;
using System.IO;
using System.Linq;
using VrcCompanion.Services;
using VrcCompanion.ViewModels;
using Xunit;

namespace VrcCompanion.Tests;

/// <summary>
/// The restore helper only ever published a .vrca through a saved avatar, because that is
/// what carried the name and picture an avatar record needs. A bundle from a Unity project
/// or another computer has neither, so the helper has its own card for it.
/// </summary>
public sealed class AvatarBundlePublishTests
{
    [Fact]
    public void ASavedBundleFileNameSuggestsTheAvatarName()
    {
        Assert.Equal("Neko", MainViewModel.NameFromBundleFile(@"C:\backups\Neko (PC) - Kawaii.vrca"));
        Assert.Equal("Neko", MainViewModel.NameFromBundleFile(@"C:\backups\Neko (Quest) - Kawaii.vrca"));
        Assert.Equal("my avatar", MainViewModel.NameFromBundleFile(@"C:\builds\my avatar.vrca"));
        Assert.Equal("Neko", MainViewModel.NameFromBundleFile(@"C:\backups\Neko (quest) - Kawaii.VRCA"));
    }

    [Fact]
    public void ChoosingABundleFillsTheNameAndReadsThePlatformFromIt()
    {
        var folder = Path.Combine(Path.GetTempPath(), "kawaiivrc-publish-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var bundle = Path.Combine(folder, "Neko (Quest) - Kawaii.vrca");
            File.WriteAllBytes(bundle, new byte[] { 1, 2, 3, 4 });

            using var shell = new MainViewModel(new VrcApiClient(new SessionStore(Path.Combine(folder, "session"))));
            Assert.Empty(shell.PublishBundleName);

            shell.PublishBundlePicked(bundle);

            Assert.Equal(bundle, shell.PublishBundlePath);
            Assert.True(shell.HasPublishBundle);
            Assert.Equal("Neko", shell.PublishBundleName);
            Assert.True(shell.PublishBundleIsQuest);
            Assert.False(shell.PublishBundleIsPc);
            Assert.Contains("Quest (Android)", shell.PublishBundlePlatformText, StringComparison.Ordinal);
            Assert.Contains("Publishes as \"Neko\"", shell.PublishBundleSendNameText, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
        }
    }

    [Fact]
    public void PublishingNeedsABundleAPictureAndASignIn()
    {
        var folder = Path.Combine(Path.GetTempPath(), "kawaiivrc-publish-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var bundle = Path.Combine(folder, "myavatar.vrca");
            var picture = Path.Combine(folder, "myavatar.png");
            File.WriteAllBytes(bundle, new byte[] { 1, 2, 3, 4 });
            File.WriteAllBytes(picture, new byte[] { 5, 6, 7, 8 });

            using var shell = new MainViewModel(new VrcApiClient(new SessionStore(Path.Combine(folder, "session"))));
            Assert.False(shell.CanPublishBundle);

            shell.PublishBundlePicked(bundle);
            Assert.False(shell.CanPublishBundle);
            Assert.Contains("picture", shell.PublishBundlePictureText, StringComparison.OrdinalIgnoreCase);

            shell.PublishBundlePicturePicked(picture);
            Assert.True(shell.HasPublishBundlePicture);

            // Nothing is created on an account that is not signed in, so the button stays off.
            Assert.Null(shell.CurrentUser);
            Assert.False(shell.CanPublishBundle);
            Assert.False(shell.PublishBundleCommand.CanExecute(null));
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
        }
    }

    [Fact]
    public void EitherHalfOfAPairSavedSideBySideIsSentAsOneAvatar()
    {
        var folder = Path.Combine(Path.GetTempPath(), "kawaiivrc-publish-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var pc = Path.Combine(folder, "Neko (PC) - Kawaii.vrca");
            var quest = Path.Combine(folder, "Neko (Quest) - Kawaii.vrca");
            File.WriteAllBytes(pc, new byte[] { 1, 2, 3, 4 });
            File.WriteAllBytes(quest, new byte[] { 5, 6, 7, 8 });

            // Choosing the Quest half still sends the pair as one PC-primary avatar.
            var pickedQuest = VrcFileUpload.PairBundlePlatforms(quest, null, VrcFileUpload.AndroidPlatform);
            Assert.Equal(pc, pickedQuest.Bundle);
            Assert.Equal(quest, pickedQuest.QuestBundle);
            Assert.Equal(VrcFileUpload.PcPlatform, pickedQuest.Platform);

            // The PC half finds the same companion, and a backup entry's own pair is kept.
            var pickedPc = VrcFileUpload.PairBundlePlatforms(pc, null, VrcFileUpload.PcPlatform);
            Assert.Equal(pc, pickedPc.Bundle);
            Assert.Equal(quest, pickedPc.QuestBundle);
            Assert.Equal(quest, VrcFileUpload.PairBundlePlatforms(pc, quest, VrcFileUpload.PcPlatform).QuestBundle);
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
        }
    }

    [Fact]
    public void ALoneBundleIsUploadedAsItsOwnPlatformOnly()
    {
        var folder = Path.Combine(Path.GetTempPath(), "kawaiivrc-publish-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var lone = Path.Combine(folder, "myavatar.vrca");
            File.WriteAllBytes(lone, new byte[] { 1, 2, 3, 4 });
            var single = VrcFileUpload.PairBundlePlatforms(lone, null, VrcFileUpload.PcPlatform);
            Assert.Equal(lone, single.Bundle);
            Assert.Null(single.QuestBundle);
            Assert.Equal(VrcFileUpload.PcPlatform, single.Platform);

            // A Quest-only build stays a Quest avatar instead of being swapped to PC.
            var questOnly = Path.Combine(folder, "myavatar (Quest).vrca");
            File.WriteAllBytes(questOnly, new byte[] { 5, 6, 7, 8 });
            var quest = VrcFileUpload.PairBundlePlatforms(questOnly, null, VrcFileUpload.AndroidPlatform);
            Assert.Equal(questOnly, quest.Bundle);
            Assert.Null(quest.QuestBundle);
            Assert.Equal(VrcFileUpload.AndroidPlatform, quest.Platform);
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
        }
    }

    [Fact]
    public void EveryUploadFailureKeepsVRChatsOwnAnswer()
    {
        // A 403 says nothing on its own: it is also a storage signature refusal, so the
        // server's text is what the reader needs.
        Assert.Equal(
            "VRChat refused this upload (403): SignatureDoesNotMatch",
            VrcFileUpload.UploadFailureText(new VrcApiException(403, "SignatureDoesNotMatch")));
        Assert.Contains(
            "throttling",
            VrcFileUpload.UploadFailureText(new VrcApiException(429, "slow down")),
            StringComparison.Ordinal);
        Assert.Contains(
            "expired",
            VrcFileUpload.UploadFailureText(new VrcApiException(401, "unauthorized")),
            StringComparison.Ordinal);
        Assert.Equal(
            "Upload failed: the file is gone",
            VrcFileUpload.UploadFailureText(new FileNotFoundException("the file is gone")));
    }

    [Fact]
    public void ThePublishCardIsPartOfTheRestoreHelperAndAsksForNothingSaved()
    {
        var xaml = File.ReadAllText(SourceFile("VrcCompanion", "MainWindow.xaml"));
        var start = xaml.IndexOf("Publish a .vrca with no backup", StringComparison.Ordinal);
        Assert.True(start >= 0, "the publish card is not in MainWindow.xaml");
        var end = xaml.IndexOf("Step 1: which saved backup", start, StringComparison.Ordinal);
        Assert.True(end > start, "the publish card does not sit in front of step 1");
        var card = xaml[start..end];

        Assert.Contains("ChoosePublishBundleCommand", card, StringComparison.Ordinal);
        Assert.Contains("ChoosePublishBundlePictureCommand", card, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding PublishBundleCommand}\"", card, StringComparison.Ordinal);
        Assert.Contains("PublishBundleName", card, StringComparison.Ordinal);
        Assert.Contains("PublishBundleIsPc", card, StringComparison.Ordinal);
        Assert.Contains("PublishBundleIsQuest", card, StringComparison.Ordinal);

        // It must not borrow the selected backup's name or picture: that is the whole point.
        Assert.DoesNotContain("CurrentReupload", card, StringComparison.Ordinal);
    }

    private static string SourceFile(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(new[] { directory.FullName }.Concat(parts).ToArray());
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException("Could not find " + Path.Combine(parts));
    }
}

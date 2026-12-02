using System;
using System.IO;
using System.Linq;
using VrcCompanion;
using Xunit;

namespace VrcCompanion.Tests;

public class SectionCacheTests
{
    [Theory]
    // Every browser page is kept while it is being read in focus mode or is busy.
    // Discord used to be pinned for the whole session because evicting its view
    // disposes the WebView and a reload dropped a voice call; it now follows the
    // same rule as the other two, and only a call (or audio/download) holds it.
    [InlineData("discord", true, false, true)]
    [InlineData("discord", false, true, true)]
    [InlineData("discord", false, false, false)]
    [InlineData("brave", true, false, true)]
    [InlineData("brave", false, true, true)]
    [InlineData("brave", false, false, false)]
    [InlineData("resources", true, false, true)]
    [InlineData("resources", false, true, true)]
    [InlineData("resources", false, false, false)]
    // No other section is pinned, so the cache limit still applies to them.
    [InlineData("friends", true, true, false)]
    [InlineData("worlds", true, true, false)]
    public void OnlyABrowserSectionIsPinnedInTheSectionCache(
        string key,
        bool browserFocused,
        bool browserActive,
        bool expected)
    {
        Assert.Equal(
            expected,
            MainWindow.ShouldKeepSectionView(key, browserFocused, browserActive));
    }

    [Fact]
    public void LeavingTheDiscordSectionDropsItsWebView()
    {
        // The rule above only frees memory if the section host asks it. Brave and
        // Creator Resources are evicted as the reader leaves them, and Discord has
        // to be in that list or its page lives for the rest of the session.
        var code = File.ReadAllText(SourceFile("VrcCompanion", "MainWindow.xaml.cs"));

        Assert.Contains("EvictSectionView(\"discord\")", code, StringComparison.Ordinal);
        Assert.Contains("\"discord\" => (_viewModel.DiscordBrowserViewModel.IsFocusMode,", code);
    }

    private static string SourceFile(params string[] parts)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            var candidate = Path.Combine(new[] { directory.FullName }.Concat(parts).ToArray());
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException(
            $"Could not find {string.Join('/', parts)} above {AppContext.BaseDirectory}.");
    }
}

using System;
using System.IO;
using System.Linq;
using VrcCompanion.ViewModels;
using Xunit;

namespace VrcCompanion.Tests;

/// <summary>
/// Step 1 of the restore window lists every saved backup as a row with its own button. It was
/// a dropdown, and choosing the other account's backup in it left the first one on screen, so
/// the reader could not restore the backup they had just picked.
/// </summary>
public sealed class ReuploadBackupListTests
{
    [Fact]
    public void EverySavedBackupIsItsOwnRowWithItsOwnButton()
    {
        var xaml = File.ReadAllText(SourceFile("VrcCompanion", "MainWindow.xaml"));
        var step = Step(xaml, "1 · Restore from (backup)", "2 · Into (VRChat account)");

        Assert.Contains("ItemsSource=\"{Binding ReuploadSources}\"", step, StringComparison.Ordinal);
        Assert.Contains("UseReuploadSourceCommand", step, StringComparison.Ordinal);
        Assert.Contains("CommandParameter=\"{Binding}\"", step, StringComparison.Ordinal);

        // A dropdown is what could not be picked from: do not put one back here.
        Assert.DoesNotContain("ComboBox", step, StringComparison.Ordinal);
        Assert.DoesNotContain("SelectedItem=\"", step, StringComparison.Ordinal);
    }

    [Fact]
    public void TheBackupOnScreenSaysSoOnItsOwnRow()
    {
        var option = new ReuploadBackupOption("usr_1", "chebe", 20, 2, DateTimeOffset.UtcNow);
        Assert.Equal("Use this backup", option.ActionLabel);

        option.IsSelected = true;
        Assert.Equal("Showing this backup", option.ActionLabel);

        option.IsSelected = false;
        Assert.Equal("Use this backup", option.ActionLabel);
    }

    [Fact]
    public void ABackupRowSaysWhatIsInItAndWhenItWasSaved()
    {
        var saved = new DateTimeOffset(2026, 11, 29, 19, 28, 0, TimeSpan.Zero);
        var row = new ReuploadBackupOption("usr_1", "ЯichψTru", 526, 521, saved);

        Assert.Equal("ЯichψTru", row.DisplayName);
        Assert.Contains("526 avatar(s)", row.RowHint, StringComparison.Ordinal);
        Assert.Contains("521 with a bundle", row.RowHint, StringComparison.Ordinal);
        Assert.Contains("2026-11-29", row.RowHint, StringComparison.Ordinal);
    }

    [Fact]
    public void ABackupWithNoBundlesSaysThatInsteadOfNothing()
    {
        var row = new ReuploadBackupOption("usr_1", "chebe", 3, 0, DateTimeOffset.MinValue);

        Assert.Contains("none with a bundle", row.RowHint, StringComparison.Ordinal);
        Assert.DoesNotContain("saved", row.RowHint, StringComparison.Ordinal);
    }

    private static string Step(string xaml, string from, string to)
    {
        var start = xaml.IndexOf(from, StringComparison.Ordinal);
        Assert.True(start >= 0, $"'{from}' is not in MainWindow.xaml");
        var end = xaml.IndexOf(to, start, StringComparison.Ordinal);
        Assert.True(end > start, $"'{to}' does not follow '{from}' in MainWindow.xaml");
        return xaml[start..end];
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

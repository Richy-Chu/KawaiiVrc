using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace VrcCompanion.Tests;

/// <summary>
/// Run.Text binds two-way by default, so a get-only property in a Run is not a
/// cosmetic slip: WPF throws XamlParseException while loading MainWindow and the app
/// cannot open at all. 1.0.184 shipped exactly that with SocialViewModel.SessionWhenText.
/// This reads the XAML and refuses any Run binding that does not say Mode=OneWay.
/// </summary>
public sealed class BindingSafetyTests
{
    private static readonly Regex RunBinding = new(
        "<Run[^>]*Text=\"\\{Binding [^}]*\\}\"",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    [Fact]
    public void EveryRunTextBindingIsOneWay()
    {
        var xaml = File.ReadAllText(SourceFile("VrcCompanion", "MainWindow.xaml"));
        var offenders = RunBinding.Matches(xaml)
            .Select(match => match.Value)
            .Where(element => !element.Contains("Mode=OneWay", StringComparison.Ordinal))
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "These Run bindings would fail on a read-only property: " +
            string.Join(" | ", offenders.Select(text => text.Replace("\r", " ").Replace("\n", " "))));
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

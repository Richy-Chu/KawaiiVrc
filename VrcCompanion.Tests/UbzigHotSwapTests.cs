using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using VrcCompanion.Services;
using Xunit;

namespace VrcCompanion.Tests;

/// <summary>
/// A restore of an old avatar only passes VRChat's security check when the bundle itself is a
/// current build. That rebuild is UBZig's hot-swap, and it has to be called exactly as its own
/// usage line documents, or the tool refuses before it writes anything.
/// </summary>
public sealed class UbzigHotSwapTests
{
    [Fact]
    public void TheCommandIsTheOneUbzigDocuments()
    {
        var arguments = UbzigHotSwap.BuildArguments(
            @"C:\temp\in.vrca", "avtr_new", @"C:\temp\out.vrca", "55-_uwu");

        Assert.Equal(
            new[]
            {
                "--shader-handle-protocol", "P",
                "hot-swap",
                @"C:\temp\in.vrca",
                "avtr_new",
                "2022.3.22f1",
                "3.10.6",
                @"C:\temp\out.vrca",
                "55-_uwu"
            },
            arguments);
    }

    [Fact]
    public void AnEmptyNameIsLeftOutButTheShaderAnswerIsAlwaysThere()
    {
        var arguments = UbzigHotSwap.BuildArguments("in.vrca", "avtr_new", "out.vrca", "   ");

        Assert.Equal("out.vrca", arguments[^1]);
        // "U" would keep a risky source-schema shader; "P" promotes the rest of the bundle.
        Assert.Equal(new[] { "--shader-handle-protocol", "P" }, new[] { arguments[0], arguments[1] });
        Assert.DoesNotContain(string.Empty, arguments);
    }

    [Fact]
    public void TheRestoredBundleAlwaysTargetsACurrentBuild()
    {
        // VRChat's scan reads the bundle's own revision, so these two are not cosmetic.
        Assert.Equal("2022.3.22f1", UbzigHotSwap.TargetUnityVersion);
        Assert.Equal("3.10.6", UbzigHotSwap.TargetSdkVersion);
    }

    [Fact]
    public void APickedToolIsTheFirstPlaceLookedIn()
    {
        var picked = Path.Combine(Path.GetTempPath(), "somewhere", UbzigHotSwap.ExecutableName);

        Assert.Equal(picked, UbzigHotSwap.Candidates(picked)[0]);
    }

    [Fact]
    public void AMissingCopyIsSkippedInsteadOfFailingTheRestore()
    {
        var folder = Path.Combine(Path.GetTempPath(), "kawaiivrc-ubzig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var missing = Path.Combine(folder, UbzigHotSwap.ExecutableName);
            var real = Path.Combine(folder, "found-" + UbzigHotSwap.ExecutableName);
            File.WriteAllBytes(real, Array.Empty<byte>());

            Assert.Null(UbzigHotSwap.FirstExisting(new[] { missing }));
            Assert.Null(UbzigHotSwap.FirstExisting(Array.Empty<string>()));
            Assert.Equal(real, UbzigHotSwap.FirstExisting(new[] { missing, folder, real }));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void AFailedToolSaysWhatItPrinted()
    {
        var summary = UbzigHotSwap.Summarise("line one\nline two\n\n[error] hot-swap preflight failed [code: UBZ-1201]\n\n");

        Assert.Equal("line one line two [error] hot-swap preflight failed [code: UBZ-1201]", summary);
        Assert.Equal("It printed nothing.", UbzigHotSwap.Summarise("  \n\n"));
    }

    /// <summary>
    /// The end-to-end rebuild, run only where a real ubzig.exe and a real bundle are pointed at,
    /// because neither belongs in the repository:
    ///   KAWAIIVRC_UBZIG_TEST_EXE    path to ubzig.exe
    ///   KAWAIIVRC_UBZIG_TEST_BUNDLE path to a saved .vrca that names an older avatar
    /// </summary>
    [Fact]
    public async Task AnOptionalLiveRebuildNamesTheNewAvatar()
    {
        var executable = Environment.GetEnvironmentVariable("KAWAIIVRC_UBZIG_TEST_EXE");
        var bundle = Environment.GetEnvironmentVariable("KAWAIIVRC_UBZIG_TEST_BUNDLE");
        if (string.IsNullOrWhiteSpace(executable) || string.IsNullOrWhiteSpace(bundle) ||
            !File.Exists(executable) || !File.Exists(bundle))
        {
            return;
        }

        var avatarId = "avtr_" + Guid.NewGuid();
        var temporary = new List<string>();
        var previous = UbzigHotSwap.ConfiguredPath;
        UbzigHotSwap.ConfiguredPath = executable;
        try
        {
            var rebuilt = await UbzigHotSwap.TryRebuildAsync(
                bundle, avatarId, "Rebuilt", progress: null, temporary, CancellationToken.None);

            Assert.NotNull(rebuilt);
            Assert.True(new FileInfo(rebuilt!).Length > 0);
            Assert.Equal(avatarId, AvatarBundlePatcher.ReadAvatarId(rebuilt!));
            Assert.True(temporary.Contains(rebuilt!));
        }
        finally
        {
            UbzigHotSwap.ConfiguredPath = previous;
            foreach (var path in temporary)
            {
                UbzigHotSwap.TryDelete(path);
            }
        }
    }
}

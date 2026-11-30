using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace VrcCompanion.Services;

/// <summary>
/// Rebuilds a saved bundle into a current-SDK bundle, which is what a restore of an old avatar
/// actually needs.
///
/// VRChat's security check does not only look at the id baked into a .vrca: it also refuses a
/// bundle whose serialized files were built for an older Unity revision, whatever the record
/// claims. Our own rewrite (AvatarBundlePatcher) swaps the avtr_… strings and nothing else, so a
/// 2019.4.31f1 avatar restored through it comes back as "The security checks on this avatar have
/// failed". The reference uploader solves this by handing the bundle to UBZig, which rebuilds it
/// for Unity 2022.3.22f1 and VRCSDK 3.10.6 with the new avatar id:
///
///     ubzig hot-swap &lt;bundle&gt; &lt;new-id&gt; 2022.3.22f1 3.10.6 &lt;output&gt; [name]
///
/// That is exactly what this runs, for the PC bundle and the Quest bundle alike (the reference
/// only ever handles PC). When ubzig.exe cannot be found the caller keeps the old id-only
/// rewrite, which is all this app can do on its own.
/// </summary>
public static class UbzigHotSwap
{
    /// <summary>The Unity build a rebuilt bundle claims, and the record then sends.</summary>
    public const string TargetUnityVersion = "2022.3.22f1";

    /// <summary>The VRCSDK the rebuilt bundle carries; 1.4.0 of the reference uses the same.</summary>
    public const string TargetSdkVersion = "3.10.6";

    public const string ExecutableName = "ubzig.exe";

    /// <summary>Set from the saved setting, so a picked ubzig.exe is used from then on.</summary>
    public static string? ConfiguredPath { get; set; }

    /// <summary>The ubzig.exe this app would run, or null when there is none.</summary>
    public static string? FoundPath => Discover(ConfiguredPath);

    public static bool IsAvailable => FoundPath is not null;

    /// <summary>
    /// Where a ubzig.exe is looked for: the picked one first, then beside the app, then the
    /// copies this app keeps in its own folder.
    /// </summary>
    public static IReadOnlyList<string> Candidates(string? configured)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured))
        {
            list.Add(configured.Trim());
        }

        var baseDirectory = AppContext.BaseDirectory;
        if (!string.IsNullOrWhiteSpace(baseDirectory))
        {
            list.Add(Path.Combine(baseDirectory, ExecutableName));
            list.Add(Path.Combine(baseDirectory, "tools", ExecutableName));
        }

        // This app's own folder, where a picked copy is kept: everything it owns lives under
        // UserDataPaths, so a test never reads the real profile.
        list.Add(UserDataPaths.Combine("tools", ExecutableName));
        list.Add(UserDataPaths.Combine(ExecutableName));

        return list;
    }

    public static string? Discover(string? configured) => FirstExisting(Candidates(configured));

    /// <summary>The first candidate that is a file, so a test does not need this machine's layout.</summary>
    internal static string? FirstExisting(IEnumerable<string> candidates)
    {
        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // A path that cannot be read is not a usable ubzig.
            }
        }

        return null;
    }

    /// <summary>
    /// The argument list for one hot-swap, in the order UBZig documents. The shader protocol is
    /// supplied so an interactive prompt can never hang a run: "P" keeps the shader data while
    /// promoting the rest, which is the safe middle choice ("U" would keep a source-schema shader).
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(
        string bundlePath,
        string avatarId,
        string outputPath,
        string? avatarName)
    {
        var arguments = new List<string>
        {
            "--shader-handle-protocol",
            "P",
            "hot-swap",
            bundlePath,
            avatarId,
            TargetUnityVersion,
            TargetSdkVersion,
            outputPath
        };

        if (!string.IsNullOrWhiteSpace(avatarName))
        {
            arguments.Add(avatarName);
        }

        return arguments;
    }

    /// <summary>
    /// Rebuilds one bundle, returning the new file, or null when there is no ubzig.exe to run.
    /// A failure is thrown with UBZig's own last lines, because what it says (a refused shader,
    /// a bundle it cannot parse) is the only useful explanation.
    /// </summary>
    public static async Task<string?> TryRebuildAsync(
        string bundlePath,
        string avatarId,
        string avatarName,
        IProgress<string>? progress,
        List<string> temporary,
        CancellationToken cancellationToken)
    {
        var executable = FoundPath;
        if (executable is null)
        {
            return null;
        }

        if (!File.Exists(bundlePath))
        {
            return null;
        }

        var folder = Path.Combine(Path.GetTempPath(), "kawaiivrc-restore");
        Directory.CreateDirectory(folder);
        var suffix = Guid.NewGuid().ToString("N");
        var destination = Path.Combine(folder, avatarId + "-" + suffix + "-rebuilt.vrca");

        // A saved bundle is named after a person and their account ("55-_uwu (PC) - ЯichψTru"), and
        // ubzig's preflight refuses a path it cannot decode (UBZ-1201). The reference uploader
        // copies every bundle to a safe temporary name for the same reason; so does this.
        var input = Path.Combine(folder, "in-" + suffix + ".vrca");
        try
        {
            await CopyAsync(bundlePath, input, cancellationToken).ConfigureAwait(false);

            progress?.Report($"Rebuilding the bundle for Unity {TargetUnityVersion} and VRCSDK {TargetSdkVersion}…");

            var arguments = BuildArguments(input, avatarId, destination, avatarName);
            var output = await RunAsync(executable, arguments, cancellationToken).ConfigureAwait(false);

            if (output.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"ubzig could not rebuild this bundle (exit code {output.ExitCode}). {Summarise(output.Text)}");
            }
        }
        finally
        {
            TryDelete(input);
        }

        if (!File.Exists(destination))
        {
            throw new InvalidOperationException("ubzig finished without writing a bundle.");
        }

        temporary.Add(destination);
        progress?.Report($"Bundle rebuilt for {TargetUnityVersion} (SDK {TargetSdkVersion}), {new FileInfo(destination).Length / (1024 * 1024)} MB.");
        return destination;
    }

    private static async Task CopyAsync(string from, string to, CancellationToken cancellationToken)
    {
        await using var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        await using var target = new FileStream(to, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true);
        await source.CopyToAsync(target, 1 << 20, cancellationToken).ConfigureAwait(false);
    }

    internal static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The temp folder takes it on the next run.
        }
    }

    /// <summary>The last few lines UBZig printed, which is what says why it refused.</summary>
    internal static string Summarise(string text)
    {
        var lines = text.Split('\n');
        var tail = new List<string>();
        for (var i = lines.Length - 1; i >= 0 && tail.Count < 4; i--)
        {
            var line = lines[i].Trim();
            if (line.Length > 0)
            {
                tail.Insert(0, line);
            }
        }

        return tail.Count == 0 ? "It printed nothing." : string.Join(" ", tail);
    }

    /// <summary>
    /// Runs UBZig with its output captured. It can ask about a risky password lock on stdin;
    /// answering "C" there cancels that one avatar instead of waiting for a console that is not
    /// attached, which is the only behaviour that is safe inside a restore run.
    /// </summary>
    internal static async Task<(int ExitCode, string Text)> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = start };
        var text = new StringBuilder();
        var answered = 0;

        process.OutputDataReceived += (_, e) => Collect(e.Data);
        process.ErrorDataReceived += (_, e) => Collect(e.Data);

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Already gone.
            }

            throw;
        }
        finally
        {
            try
            {
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // The stream is already finished.
            }
        }

        return (process.ExitCode, text.ToString());

        void Collect(string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (text)
            {
                if (text.Length < 32_000)
                {
                    text.AppendLine(line);
                }
            }

            // A password prompt waits for a choice; there is no one to ask mid-run.
            if (line.Contains("Choice [C/P/U]:", StringComparison.Ordinal) ||
                line.Contains("[password]", StringComparison.OrdinalIgnoreCase))
            {
                if (Interlocked.Exchange(ref answered, 1) == 0)
                {
                    try
                    {
                        process.StandardInput.WriteLine("C");
                        process.StandardInput.Flush();
                    }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                    {
                        // It stopped reading; its exit code will say what happened.
                    }
                }
            }
        }
    }
}

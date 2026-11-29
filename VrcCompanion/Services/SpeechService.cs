using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace VrcCompanion.Services;

/// <summary>
/// Reads an alert out loud through Windows' own SAPI voice, late-bound so no
/// package or interop assembly is added. One sentence at a time: a burst of
/// alerts speaks the newest line instead of building a queue of stale ones.
/// </summary>
public sealed class SpeechService : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _cts;

    public bool IsAvailable { get; private set; } = true;

    public string LastError { get; private set; } = string.Empty;

    /// <summary>Set from settings; false stops new sentences immediately.</summary>
    public bool Enabled { get; set; }

    public void Speak(string text)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(text) || !IsAvailable)
        {
            return;
        }

        // A newer alert replaces the sentence being read.
        _cts?.Cancel();
        var cts = new CancellationTokenSource();
        _cts = cts;
        _ = Task.Run(() => SpeakAsync(text, cts.Token));
    }

    private async Task SpeakAsync(string text, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (token.IsCancellationRequested)
            {
                return;
            }

            var type = Type.GetTypeFromProgID("SAPI.SpVoice");
            if (type is null)
            {
                IsAvailable = false;
                LastError = "No speech voice is installed.";
                return;
            }

            object? voice = null;
            try
            {
                voice = Activator.CreateInstance(type);
                if (voice is null)
                {
                    return;
                }

                // 0 = synchronous, so the release below cannot cut the sentence off.
                type.InvokeMember(
                    "Speak",
                    BindingFlags.InvokeMethod,
                    binder: null,
                    target: voice,
                    args: new object?[] { text, 0 });
            }
            finally
            {
                if (voice is not null && Marshal.IsComObject(voice))
                {
                    Marshal.ReleaseComObject(voice);
                }
            }
        }
        catch (Exception ex) when (ex is COMException or TargetInvocationException or InvalidOperationException or MissingMethodException)
        {
            IsAvailable = false;
            LastError = ex.Message;
            Debug.WriteLine($"speech: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Stop()
    {
        _cts?.Cancel();
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _gate.Dispose();
    }
}

using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace VrcCompanion.Services;

/// <summary>
/// Starts the app with Windows through the per-user Run key. No administrator
/// right, no scheduled task, and turning it off removes exactly the value this
/// app wrote.
/// </summary>
public static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "KawaiiVrc";

    /// <summary>The command the key would hold, or empty when the app has no path.</summary>
    public static string CommandLine
    {
        get
        {
            var path = Environment.ProcessPath;
            return string.IsNullOrWhiteSpace(path) ? string.Empty : $"\"{path}\"";
        }
    }

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
            return key?.GetValue(ValueName) is string value && value.Length > 0;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    public static bool SetEnabled(bool enabled)
    {
        var command = CommandLine;
        if (enabled && string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (key is null)
            {
                return false;
            }

            if (enabled)
            {
                key.SetValue(ValueName, command, RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            Debug.WriteLine($"startup registration: {ex.Message}");
            return false;
        }
    }
}

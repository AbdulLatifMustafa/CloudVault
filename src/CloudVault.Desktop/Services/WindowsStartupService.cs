namespace CloudVault.Desktop.Services;

using CloudVault.Application.Services;
using CloudVault.Infrastructure.Persistence;
using Microsoft.Win32;

/// <summary>
/// Manages optional per-user Windows startup registration under HKCU\...\Run.
/// Never requires administrator privileges, avoids duplicate entries, and removes
/// invalid or outdated commands automatically.
/// </summary>
public sealed class WindowsStartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "CloudVault";
    private readonly AppFileLogger? _appLogger;

    public WindowsStartupService(AppFileLogger? appLogger = null)
    {
        _appLogger = appLogger;
    }

    public Task<bool> ApplyAsync(bool enabled, bool startMinimized)
        => Task.Run(() => ApplyInternal(enabled, startMinimized));

    public bool ApplyInternal(bool enabled, bool startMinimized)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null) return false;

            if (!enabled)
            {
                if (key.GetValue(ValueName) is not null)
                {
                    key.DeleteValue(ValueName, throwOnMissingValue: false);
                    _appLogger?.Write("INFO", "Startup", "Removed CloudVault Windows startup entry.");
                }
                return true;
            }

            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath)) return false;

            var desired = StartupCommandBuilder.BuildRunCommand(exePath, startMinimized);
            var existing = key.GetValue(ValueName) as string;

            // Remove stale or duplicate mismatched value before writing
            if (!string.Equals(existing, desired, StringComparison.Ordinal))
            {
                key.SetValue(ValueName, desired, RegistryValueKind.String);
                _appLogger?.Write("INFO", "Startup", "Updated CloudVault Windows startup entry.");
            }
            return true;
        }
        catch (Exception ex)
        {
            _appLogger?.Write("WARN", "Startup", "Failed to update Windows startup registration.", ex);
            return false;
        }
    }

    public bool IsRegisteredForCurrentExecutable()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var existing = key?.GetValue(ValueName) as string;
            var exePath = Environment.ProcessPath;
            return !string.IsNullOrWhiteSpace(exePath)
                && StartupCommandBuilder.IsEntryValidForExecutable(existing, exePath);
        }
        catch
        {
            return false;
        }
    }
}

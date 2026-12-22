namespace CloudVault.Application.Services;

using System.Collections.Concurrent;

public enum WindowCloseAction
{
    MinimizeToTray,
    HideToBackground,
    ExitApplication
}

/// <summary>
/// Pure, platform-independent policies for System Tray lifecycle, Windows startup command
/// formatting, and desktop notification deduplication.
/// </summary>
public static class CloseActionPolicy
{
    public static WindowCloseAction Evaluate(
        bool isExplicitExit,
        bool minimizeToTrayOnClose,
        bool keepRunningInBackground,
        bool isTrayIconAvailable)
    {
        if (isExplicitExit) return WindowCloseAction.ExitApplication;
        if (minimizeToTrayOnClose && isTrayIconAvailable) return WindowCloseAction.MinimizeToTray;
        if (keepRunningInBackground && isTrayIconAvailable) return WindowCloseAction.HideToBackground;
        return WindowCloseAction.ExitApplication;
    }
}

public static class StartupCommandBuilder
{
    public const string MinimizedArgument = "--minimized";

    public static string BuildRunCommand(string executablePath, bool startMinimized)
    {
        var clean = (executablePath ?? string.Empty).Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(clean))
            throw new ArgumentException("Executable path cannot be empty.", nameof(executablePath));

        return startMinimized
            ? $"\"{clean}\" {MinimizedArgument}"
            : $"\"{clean}\"";
    }

    public static bool HasMinimizedArgument(IReadOnlyList<string>? args)
        => args is not null && args.Any(a =>
            string.Equals(a?.Trim(), MinimizedArgument, StringComparison.OrdinalIgnoreCase));

    public static bool IsEntryValidForExecutable(string? existingCommand, string executablePath)
    {
        if (string.IsNullOrWhiteSpace(existingCommand) || string.IsNullOrWhiteSpace(executablePath))
            return false;

        var normalizedExisting = existingCommand.Trim();
        var cleanExe = executablePath.Trim().Trim('"');
        return normalizedExisting.StartsWith($"\"{cleanExe}\"", StringComparison.OrdinalIgnoreCase)
            || normalizedExisting.StartsWith(cleanExe, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Prevents duplicate or burst desktop notifications within a sliding cooldown window.
/// Thread-safe and allocation-light.
/// </summary>
public sealed class NotificationDeduplicator
{
    private readonly ConcurrentDictionary<string, long> _lastShownTicks = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan _cooldown;
    private readonly Func<DateTimeOffset> _clock;

    public NotificationDeduplicator(TimeSpan? cooldown = null, Func<DateTimeOffset>? clock = null)
    {
        _cooldown = cooldown ?? TimeSpan.FromSeconds(10);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public bool ShouldEmit(string category, string key)
    {
        var composite = $"{category}|{key}";
        var nowTicks = _clock().UtcTicks;
        var cooldownTicks = _cooldown.Ticks;

        while (true)
        {
            if (_lastShownTicks.TryGetValue(composite, out var prevTicks))
            {
                if (nowTicks - prevTicks < cooldownTicks)
                    return false;

                if (_lastShownTicks.TryUpdate(composite, nowTicks, prevTicks))
                {
                    TrimIfLarge(nowTicks, cooldownTicks);
                    return true;
                }
            }
            else if (_lastShownTicks.TryAdd(composite, nowTicks))
            {
                TrimIfLarge(nowTicks, cooldownTicks);
                return true;
            }
        }
    }

    public void Clear() => _lastShownTicks.Clear();

    private void TrimIfLarge(long nowTicks, long cooldownTicks)
    {
        if (_lastShownTicks.Count <= 128) return;
        foreach (var kv in _lastShownTicks)
        {
            if (nowTicks - kv.Value >= cooldownTicks)
                _lastShownTicks.TryRemove(kv.Key, out _);
        }
    }
}

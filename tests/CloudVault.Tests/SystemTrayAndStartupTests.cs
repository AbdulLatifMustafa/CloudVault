namespace CloudVault.Tests;

using System.Xml.Linq;
using CloudVault.Application.Services;

public sealed class SystemTrayAndStartupTests
{
    [Theory]
    [InlineData(true, true, true, true, WindowCloseAction.ExitApplication)]
    [InlineData(false, true, true, true, WindowCloseAction.MinimizeToTray)]
    [InlineData(false, false, true, true, WindowCloseAction.HideToBackground)]
    [InlineData(false, true, false, false, WindowCloseAction.ExitApplication)]
    [InlineData(false, false, false, true, WindowCloseAction.ExitApplication)]
    [InlineData(false, false, true, false, WindowCloseAction.ExitApplication)]
    public void CloseActionPolicy_Evaluates_Predictably(
        bool explicitExit,
        bool minimizeToTray,
        bool keepBackground,
        bool trayAvailable,
        WindowCloseAction expected)
    {
        var actual = CloseActionPolicy.Evaluate(explicitExit, minimizeToTray, keepBackground, trayAvailable);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void StartupCommandBuilder_Handles_Quotes_Minimized_Arg_And_Stale_Detection()
    {
        var exe = @"D:\Apps\CloudVault\CloudVault.Desktop.exe";

        var normal = StartupCommandBuilder.BuildRunCommand(exe, startMinimized: false);
        Assert.Equal($"\"{exe}\"", normal);
        Assert.True(StartupCommandBuilder.IsEntryValidForExecutable(normal, exe));

        var minimized = StartupCommandBuilder.BuildRunCommand(exe, startMinimized: true);
        Assert.Equal($"\"{exe}\" --minimized", minimized);
        Assert.True(StartupCommandBuilder.IsEntryValidForExecutable(minimized, exe));
        Assert.False(StartupCommandBuilder.IsEntryValidForExecutable(@"C:\Other\Old.exe", exe));
        Assert.False(StartupCommandBuilder.IsEntryValidForExecutable("", exe));

        Assert.True(StartupCommandBuilder.HasMinimizedArgument(["--minimized"]));
        Assert.True(StartupCommandBuilder.HasMinimizedArgument(["--MINIMIZED"]));
        Assert.False(StartupCommandBuilder.HasMinimizedArgument(["--normal"]));
        Assert.False(StartupCommandBuilder.HasMinimizedArgument(null));
    }

    [Fact]
    public void NotificationDeduplicator_Suppresses_Bursts_And_Allows_After_Cooldown()
    {
        var now = DateTimeOffset.UtcNow;
        var dedup = new NotificationDeduplicator(TimeSpan.FromSeconds(10), () => now);

        Assert.True(dedup.ShouldEmit("upload_ok", "file1.bin"));
        Assert.False(dedup.ShouldEmit("upload_ok", "file1.bin"));
        Assert.True(dedup.ShouldEmit("upload_ok", "file2.bin"));

        now = now.AddSeconds(5);
        Assert.False(dedup.ShouldEmit("upload_ok", "file1.bin"));

        now = now.AddSeconds(6);
        Assert.True(dedup.ShouldEmit("upload_ok", "file1.bin"));

        dedup.Clear();
        Assert.True(dedup.ShouldEmit("upload_ok", "file1.bin"));
    }

    [Fact]
    public void English_And_Arabic_Localization_Have_Exact_Key_Parity_And_No_Empty_Tray_Strings()
    {
        var root = FindDesktopRoot();
        var enDoc = XDocument.Load(Path.Combine(root, "Localization", "Strings.en-US.xaml"));
        var arDoc = XDocument.Load(Path.Combine(root, "Localization", "Strings.ar-EG.xaml"));

        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var enKeys = enDoc.Root!.Elements()
            .Select(e => (Key: e.Attribute(x + "Key")?.Value ?? "", Value: e.Value))
            .Where(kv => kv.Key.Length > 0)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        var arKeys = arDoc.Root!.Elements()
            .Select(e => (Key: e.Attribute(x + "Key")?.Value ?? "", Value: e.Value))
            .Where(kv => kv.Key.Length > 0)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

        var missingInAr = enKeys.Keys.Except(arKeys.Keys).ToList();
        var missingInEn = arKeys.Keys.Except(enKeys.Keys).ToList();
        Assert.Empty(missingInAr);
        Assert.Empty(missingInEn);

        var requiredTrayKeys = new[]
        {
            "Str_StartupTrayHeader",
            "Str_StartWithWindows",
            "Str_StartWithWindowsDesc",
            "Str_StartMinimizedToTray",
            "Str_StartMinimizedToTrayDesc",
            "Str_MinimizeToTrayOnClose",
            "Str_MinimizeToTrayOnCloseDesc",
            "Str_ShowTrayIcon",
            "Str_ShowTrayIconDesc",
            "Str_KeepRunningInBackground",
            "Str_KeepRunningInBackgroundDesc",
            "Str_TrayOpenCloudVault",
            "Str_TrayActivityIdle",
            "Str_TrayActivityFormat",
            "Str_TrayOpenSettings",
            "Str_TrayExit",
            "Str_TrayTooltipIdle",
            "Str_TrayTooltipActive",
            "Str_NotifUploadCompleteTitle",
            "Str_NotifDownloadCompleteTitle",
            "Str_NotifTransferFailedTitle",
            "Str_TrayStartupErrorTitle",
            "Str_TrayInitWarning"
        };

        foreach (var k in requiredTrayKeys)
        {
            Assert.True(enKeys.ContainsKey(k) && !string.IsNullOrWhiteSpace(enKeys[k]), $"Missing/empty EN key: {k}");
            Assert.True(arKeys.ContainsKey(k) && !string.IsNullOrWhiteSpace(arKeys[k]), $"Missing/empty AR key: {k}");
        }
    }

    private static string FindDesktopRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "CloudVault.Desktop");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate src/CloudVault.Desktop.");
    }
}

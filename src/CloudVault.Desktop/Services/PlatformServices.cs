namespace CloudVault.Desktop.Services;

using System.Globalization;
using System.Windows;
using CloudVault.Desktop.Models;

public interface ILocalizationService
{
    string CurrentLanguage { get; }
    event Action<string>? LanguageChanged;
    void SetLanguage(string cultureCode);
    string Get(string key);
    string Format(string key, params object[] args);
}

public interface ICultureService
{
    CultureInfo CurrentCulture { get; }
    void ApplyCulture(string cultureCode);
    string FormatDate(DateTimeOffset value);
    string FormatTime(DateTimeOffset value);
    string FormatNumber(long value);
    string FormatBytesLtr(long bytes);
    string IsolateLtr(string text);
}

public interface IFlowDirectionService
{
    FlowDirection CurrentDirection { get; }
    bool IsRightToLeft { get; }
    event Action<FlowDirection>? DirectionChanged;
    void ApplyForCulture(CultureInfo culture);
}

public interface IAdaptiveLayoutService
{
    LayoutProfile CurrentProfile { get; }
    SidebarDisplayMode SidebarMode { get; }
    double SidebarWidth { get; }
    int DashboardStatColumns { get; }
    int ExplorerGridColumnsHint { get; }
    bool ShouldCollapseInspector { get; }
    bool IsCompactToolbar { get; }
    event Action<LayoutProfile>? LayoutChanged;
    void UpdateForWidth(double availableWidth);
}

public interface IThemeService
{
    AppThemeMode CurrentMode { get; }
    bool IsDarkActive { get; }
    event Action<AppThemeMode, bool>? ThemeChanged;
    void Apply(AppThemeMode mode);
}

public interface IAccessibilityService
{
    bool IsHighContrast { get; }
    bool SystemPrefersReducedMotion { get; }
    bool EffectiveReducedMotion(bool userOverride);
}

public sealed class CultureService : ICultureService
{
    // Unicode Left-To-Right Isolate (U+2066) / Pop Directional Isolate (U+2069)
    // Ensures English filenames, extensions, numbers, and byte sizes never scramble in RTL Arabic!
    private const char Lri = '\u2066';
    private const char Pdi = '\u2069';

    public CultureInfo CurrentCulture { get; private set; } = new("en-US");

    public void ApplyCulture(string cultureCode)
    {
        var normalized = cultureCode.StartsWith("ar", StringComparison.OrdinalIgnoreCase) ? "ar-EG" : "en-US";
        var culture = new CultureInfo(normalized);
        CurrentCulture = culture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
    }

    public string FormatDate(DateTimeOffset value)
    {
        if (value == default) return "—";
        return value.ToLocalTime().ToString("MMM d, yyyy  HH:mm", CurrentCulture);
    }

    public string FormatTime(DateTimeOffset value)
        => value.ToLocalTime().ToString("HH:mm:ss", CurrentCulture);

    public string FormatNumber(long value)
        => value.ToString("N0", CurrentCulture);

    public string FormatBytesLtr(long bytes)
        => IsolateLtr(CloudVault.Domain.Entities.ByteFormatter.Format(bytes));

    public string IsolateLtr(string text)
        => string.IsNullOrEmpty(text) ? text : $"{Lri}{text}{Pdi}";
}

public sealed class FlowDirectionService : IFlowDirectionService
{
    public FlowDirection CurrentDirection { get; private set; } = FlowDirection.LeftToRight;
    public bool IsRightToLeft => CurrentDirection == FlowDirection.RightToLeft;

    public event Action<FlowDirection>? DirectionChanged;

    public void ApplyForCulture(CultureInfo culture)
    {
        var dir = culture.TextInfo.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        if (dir == CurrentDirection) return;
        CurrentDirection = dir;
        DirectionChanged?.Invoke(dir);
    }
}

public sealed class LocalizationService : ILocalizationService
{
    private readonly ICultureService _culture;
    private readonly IFlowDirectionService _flow;
    private readonly Dictionary<string, string> _enCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _arCache = new(StringComparer.Ordinal);

    public string CurrentLanguage { get; private set; } = "en-US";
    public event Action<string>? LanguageChanged;

    public LocalizationService(ICultureService culture, IFlowDirectionService flow)
    {
        _culture = culture;
        _flow = flow;
    }

    public void SetLanguage(string cultureCode)
    {
        var normalized = cultureCode.StartsWith("ar", StringComparison.OrdinalIgnoreCase) ? "ar-EG" : "en-US";
        CurrentLanguage = normalized;

        _culture.ApplyCulture(normalized);
        _flow.ApplyForCulture(_culture.CurrentCulture);

        // Swap WPF ResourceDictionary cleanly at runtime (no restart required)
        var targetUri = new Uri($"Localization/Strings.{normalized}.xaml", UriKind.Relative);
        var merged = Application.Current?.Resources.MergedDictionaries;
        if (merged is not null)
        {
            var existing = merged.FirstOrDefault(d =>
                d.Source is not null && d.Source.OriginalString.Contains("Localization/Strings.", StringComparison.OrdinalIgnoreCase));

            var nextDict = new ResourceDictionary { Source = targetUri };
            if (existing is not null)
            {
                var idx = merged.IndexOf(existing);
                merged[idx] = nextDict;
            }
            else
            {
                merged.Add(nextDict);
            }

            // Refresh cache for fast code/ViewModel lookup
            var cache = normalized == "ar-EG" ? _arCache : _enCache;
            cache.Clear();
            foreach (var key in nextDict.Keys)
            {
                if (key is string sk && nextDict[key] is string sv)
                {
                    cache[sk] = sv;
                }
            }
        }

        LanguageChanged?.Invoke(normalized);
    }

    public string Get(string key)
    {
        if (Application.Current?.TryFindResource(key) is string str)
        {
            return str;
        }
        var cache = CurrentLanguage == "ar-EG" ? _arCache : _enCache;
        return cache.TryGetValue(key, out var val) ? val : key;
    }

    public string Format(string key, params object[] args)
    {
        var template = Get(key);
        try
        {
            return string.Format(_culture.CurrentCulture, template, args);
        }
        catch
        {
            return template;
        }
    }
}

public sealed class AdaptiveLayoutService : IAdaptiveLayoutService
{
    public LayoutProfile CurrentProfile { get; private set; } = LayoutProfile.StandardDesktop;
    public SidebarDisplayMode SidebarMode { get; private set; } = SidebarDisplayMode.Expanded;
    public double SidebarWidth { get; private set; } = 236;
    public int DashboardStatColumns { get; private set; } = 4;
    public int ExplorerGridColumnsHint { get; private set; } = 5;
    public bool ShouldCollapseInspector { get; private set; }
    public bool IsCompactToolbar { get; private set; }

    public event Action<LayoutProfile>? LayoutChanged;

    public void UpdateForWidth(double availableWidth)
    {
        var profile = availableWidth switch
        {
            >= 1800 => LayoutProfile.LargeDesktop,
            >= 1280 => LayoutProfile.StandardDesktop,
            >= 960 => LayoutProfile.CompactDesktop,
            _ => LayoutProfile.SmallWindow
        };

        CurrentProfile = profile;

        switch (profile)
        {
            case LayoutProfile.LargeDesktop:
                SidebarMode = SidebarDisplayMode.Expanded;
                SidebarWidth = 240;
                DashboardStatColumns = 4;
                ExplorerGridColumnsHint = 6;
                ShouldCollapseInspector = false;
                IsCompactToolbar = false;
                break;
            case LayoutProfile.StandardDesktop:
                SidebarMode = SidebarDisplayMode.Expanded;
                SidebarWidth = 228;
                DashboardStatColumns = 4;
                ExplorerGridColumnsHint = 4;
                ShouldCollapseInspector = false;
                IsCompactToolbar = false;
                break;
            case LayoutProfile.CompactDesktop:
                SidebarMode = SidebarDisplayMode.Compact;
                SidebarWidth = 206;
                DashboardStatColumns = 2;
                ExplorerGridColumnsHint = 3;
                ShouldCollapseInspector = true;
                IsCompactToolbar = true;
                break;
            default:
                SidebarMode = SidebarDisplayMode.Rail;
                SidebarWidth = 62;
                DashboardStatColumns = 1;
                ExplorerGridColumnsHint = 2;
                ShouldCollapseInspector = true;
                IsCompactToolbar = true;
                break;
        }

        LayoutChanged?.Invoke(profile);
    }
}

public sealed class AccessibilityService : IAccessibilityService
{
    public bool IsHighContrast => SystemParameters.HighContrast;
    public bool SystemPrefersReducedMotion => !SystemParameters.ClientAreaAnimation;
    public bool EffectiveReducedMotion(bool userOverride) => userOverride || SystemPrefersReducedMotion;
}

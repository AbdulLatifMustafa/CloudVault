namespace CloudVault.Desktop.ViewModels;

using CloudVault.Desktop.Models;
using CloudVault.Domain.Entities;
using CommunityToolkit.Mvvm.Input;

public sealed partial class MainViewModel
{
    public IReadOnlyList<SpeedLimitPreset> SpeedPresets { get; } =
    [
        SpeedLimitPreset.Unlimited,
        SpeedLimitPreset.Kb128,
        SpeedLimitPreset.Kb256,
        SpeedLimitPreset.Kb512,
        SpeedLimitPreset.Mb1,
        SpeedLimitPreset.Mb2,
        SpeedLimitPreset.Mb5,
        SpeedLimitPreset.Mb10,
        SpeedLimitPreset.Custom
    ];

    public IReadOnlyList<TransferPriority> PriorityChoices { get; } =
    [
        TransferPriority.Critical,
        TransferPriority.High,
        TransferPriority.Normal,
        TransferPriority.Low,
        TransferPriority.Background
    ];

    // Live Metrics snapshot properties (throttled to 500ms timer)
    public string LiveUploadSpeedText { get; private set; } = "0 B/s";
    public string LiveDownloadSpeedText { get; private set; } = "0 B/s";
    public string LiveAverageSpeedText { get; private set; } = "0 B/s";
    public string LivePeakSpeedText { get; private set; } = "0 B/s";
    public string LiveTotalTransferredText { get; private set; } = "0 B";
    public string LiveEtaText { get; private set; } = "—";
    public bool IsUpstreamRateLimited { get; private set; }
    public string UpstreamRateLimitMessage { get; private set; } = "";

    // Adaptive Mode
    public AdaptiveTransferMode AdaptiveMode => _transferSettings.Settings.AdaptiveMode;
    public bool IsModePerformance => AdaptiveMode == AdaptiveTransferMode.Performance;
    public bool IsModeBalanced => AdaptiveMode == AdaptiveTransferMode.Balanced;
    public bool IsModeBackground => AdaptiveMode == AdaptiveTransferMode.Background;

    // Upload / Download presets & custom KB/s
    public SpeedLimitPreset UploadSpeedPreset
    {
        get => _transferSettings.Settings.UploadPreset;
        set => _transferSettings.ApplyPreset(TransferDirection.Upload, value);
    }

    public SpeedLimitPreset DownloadSpeedPreset
    {
        get => _transferSettings.Settings.DownloadPreset;
        set => _transferSettings.ApplyPreset(TransferDirection.Download, value);
    }

    public bool IsCustomUploadLimit => UploadSpeedPreset == SpeedLimitPreset.Custom;
    public bool IsCustomDownloadLimit => DownloadSpeedPreset == SpeedLimitPreset.Custom;

    public long CustomUploadKbps
    {
        get => _transferSettings.Settings.CustomUploadKbps;
        set => _transferSettings.SetCustomKbps(TransferDirection.Upload, value);
    }

    public long CustomDownloadKbps
    {
        get => _transferSettings.Settings.CustomDownloadKbps;
        set => _transferSettings.SetCustomKbps(TransferDirection.Download, value);
    }

    public string EffectiveUploadLimitLabel => _transferSettings.EffectiveUploadLimitBps <= 0
        ? _loc.Get("Str_Unlimited")
        : $"{ByteFormatter.Format(_transferSettings.EffectiveUploadLimitBps)}/s";

    public string EffectiveDownloadLimitLabel => _transferSettings.EffectiveDownloadLimitBps <= 0
        ? _loc.Get("Str_Unlimited")
        : $"{ByteFormatter.Format(_transferSettings.EffectiveDownloadLimitBps)}/s";

    // Concurrency Controls
    public int MaxSimultaneousUploads
    {
        get => _transferSettings.Settings.MaxSimultaneousUploads;
        set => _transferSettings.SetConcurrency(value, MaxSimultaneousDownloads, MaxConcurrentChunksPerFile, MaxTotalConcurrentTransfersBw);
    }

    public int MaxSimultaneousDownloads
    {
        get => _transferSettings.Settings.MaxSimultaneousDownloads;
        set => _transferSettings.SetConcurrency(MaxSimultaneousUploads, value, MaxConcurrentChunksPerFile, MaxTotalConcurrentTransfersBw);
    }

    public int MaxConcurrentChunksPerFile
    {
        get => _transferSettings.Settings.MaxConcurrentChunksPerFile;
        set => _transferSettings.SetConcurrency(MaxSimultaneousUploads, MaxSimultaneousDownloads, value, MaxTotalConcurrentTransfersBw);
    }

    public int MaxTotalConcurrentTransfersBw
    {
        get => _transferSettings.Settings.MaxTotalConcurrentTransfers;
        set => _transferSettings.SetConcurrency(MaxSimultaneousUploads, MaxSimultaneousDownloads, MaxConcurrentChunksPerFile, value);
    }

    [RelayCommand]
    private void SetAdaptiveTransferMode(AdaptiveTransferMode mode)
    {
        _transferSettings.SetAdaptiveMode(mode);
    }

    [RelayCommand]
    private void SetUploadPreset(SpeedLimitPreset preset)
    {
        _transferSettings.ApplyPreset(TransferDirection.Upload, preset);
    }

    [RelayCommand]
    private void SetDownloadPreset(SpeedLimitPreset preset)
    {
        _transferSettings.ApplyPreset(TransferDirection.Download, preset);
    }

    private void NotifyBandwidthChanged()
    {
        OnPropertyChanged(nameof(AdaptiveMode));
        OnPropertyChanged(nameof(IsModePerformance));
        OnPropertyChanged(nameof(IsModeBalanced));
        OnPropertyChanged(nameof(IsModeBackground));
        OnPropertyChanged(nameof(UploadSpeedPreset));
        OnPropertyChanged(nameof(DownloadSpeedPreset));
        OnPropertyChanged(nameof(IsCustomUploadLimit));
        OnPropertyChanged(nameof(IsCustomDownloadLimit));
        OnPropertyChanged(nameof(CustomUploadKbps));
        OnPropertyChanged(nameof(CustomDownloadKbps));
        OnPropertyChanged(nameof(EffectiveUploadLimitLabel));
        OnPropertyChanged(nameof(EffectiveDownloadLimitLabel));
        OnPropertyChanged(nameof(MaxSimultaneousUploads));
        OnPropertyChanged(nameof(MaxSimultaneousDownloads));
        OnPropertyChanged(nameof(MaxConcurrentChunksPerFile));
        OnPropertyChanged(nameof(MaxTotalConcurrentTransfersBw));
    }

    private void RefreshLiveMetrics()
    {
        var remaining = ActiveUploads.Concat(ActiveDownloads)
            .Where(t => t.IsActive)
            .Sum(t => Math.Max(0, t.TotalBytes - t.TransferredBytes));

        _metrics.RecordActiveCounts(ActiveUploadsCount, ActiveDownloadsCount, remaining);
        var snap = _metrics.GetSnapshot();

        LiveUploadSpeedText = $"{ByteFormatter.Format((long)snap.CurrentUploadBps)}/s";
        LiveDownloadSpeedText = $"{ByteFormatter.Format((long)snap.CurrentDownloadBps)}/s";
        LiveAverageSpeedText = $"{ByteFormatter.Format((long)snap.AverageSpeedBps)}/s";
        LivePeakSpeedText = $"{ByteFormatter.Format((long)snap.PeakSpeedBps)}/s";
        LiveTotalTransferredText = ByteFormatter.Format(snap.TotalTransferredBytes);
        LiveEtaText = snap.EstimatedRemaining;
        IsUpstreamRateLimited = snap.IsUpstreamRateLimited;
        UpstreamRateLimitMessage = snap.UpstreamLimitMessage ?? "";

        OnPropertyChanged(nameof(LiveUploadSpeedText));
        OnPropertyChanged(nameof(LiveDownloadSpeedText));
        OnPropertyChanged(nameof(LiveAverageSpeedText));
        OnPropertyChanged(nameof(LivePeakSpeedText));
        OnPropertyChanged(nameof(LiveTotalTransferredText));
        OnPropertyChanged(nameof(LiveEtaText));
        OnPropertyChanged(nameof(IsUpstreamRateLimited));
        OnPropertyChanged(nameof(UpstreamRateLimitMessage));
    }
}

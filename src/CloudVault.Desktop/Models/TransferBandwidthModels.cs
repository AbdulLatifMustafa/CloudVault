namespace CloudVault.Desktop.Models;

public enum AdaptiveTransferMode
{
    Performance,
    Balanced,
    Background
}

public enum TransferPriority
{
    Critical = 5,
    High = 4,
    Normal = 3,
    Low = 2,
    Background = 1
}

public enum SpeedLimitPreset
{
    Unlimited = 0,
    Kb128 = 128 * 1024,
    Kb256 = 256 * 1024,
    Kb512 = 512 * 1024,
    Mb1 = 1024 * 1024,
    Mb2 = 2 * 1024 * 1024,
    Mb5 = 5 * 1024 * 1024,
    Mb10 = 10 * 1024 * 1024,
    Custom = -1
}

public sealed class TransferBandwidthPreferences
{
    public AdaptiveTransferMode AdaptiveMode { get; set; } = AdaptiveTransferMode.Balanced;
    public SpeedLimitPreset UploadPreset { get; set; } = SpeedLimitPreset.Unlimited;
    public SpeedLimitPreset DownloadPreset { get; set; } = SpeedLimitPreset.Unlimited;
    public long CustomUploadKbps { get; set; } = 2048;
    public long CustomDownloadKbps { get; set; } = 4096;
    public int MaxSimultaneousUploads { get; set; } = 3;
    public int MaxSimultaneousDownloads { get; set; } = 3;
    public int MaxConcurrentChunksPerFile { get; set; } = 2;
    public int MaxTotalConcurrentTransfers { get; set; } = 4;
}

public sealed record TransferMetricsSnapshot(
    double CurrentUploadBps,
    double CurrentDownloadBps,
    double AverageSpeedBps,
    double PeakSpeedBps,
    int ActiveUploads,
    int ActiveDownloads,
    long TotalTransferredBytes,
    string EstimatedRemaining,
    bool IsUpstreamRateLimited,
    string? UpstreamLimitMessage);

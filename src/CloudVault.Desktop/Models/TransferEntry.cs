namespace CloudVault.Desktop.Models;

using CloudVault.Domain.Entities;
using CloudVault.Domain.ValueObjects;
using CommunityToolkit.Mvvm.ComponentModel;

public sealed partial class TransferEntry : ObservableObject
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public TransferDirection Direction { get; init; }
    public string FileName { get; init; } = "";
    public string LocalPath { get; init; } = "";
    public string TargetFolderPath { get; init; } = "/";
    public InternalFileId? RemoteFileId { get; set; }
    public long TotalBytes { get; set; }
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.Now;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressPercent))]
    [NotifyPropertyChangedFor(nameof(SizeProgressLabel))]
    private long _transferredBytes;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SpeedLabel))]
    private double _bytesPerSecond;

    [ObservableProperty]
    private string _etaLabel = "—";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPause))]
    [NotifyPropertyChangedFor(nameof(CanResume))]
    [NotifyPropertyChangedFor(nameof(CanCancel))]
    [NotifyPropertyChangedFor(nameof(CanRetry))]
    [NotifyPropertyChangedFor(nameof(IsActive))]
    [NotifyPropertyChangedFor(nameof(StatusLabel))]
    private TransferStatus _status = TransferStatus.Queued;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private TransferPriority _priority = TransferPriority.Normal;

    public CancellationTokenSource? Cts { get; set; }
    public bool IsPausedFlag { get; set; }

    public string IconKey => ExplorerItem.PickIconKey("", FileName);
    public string FileCategory => ClassifyCategory(FileName);
    public string ExtensionBadge => GetExtensionBadge(FileName);
    public string IconAccentHex => FileCategory switch
    {
        "image" => "#30D158",
        "text" => "#0A84FF",
        "video" => "#FF453A",
        "audio" => "#BF5AF2",
        "archive" => "#FF9F0A",
        "code" => "#64D2FF",
        _ => "#8E8E93"
    };
    public string CompletedTimeLabel => StartedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string FormattedTotalSize => ByteFormatter.Format(TotalBytes);
    public string DirectionIconKey => Direction == TransferDirection.Upload ? "IconUpload" : "IconDownload";
    public string DirectionLabel => Direction == TransferDirection.Upload ? "Upload" : "Download";
    public double ProgressPercent => TotalBytes <= 0 ? (Status == TransferStatus.Completed ? 100 : 0) : Math.Min(100.0, (double)TransferredBytes / TotalBytes * 100.0);
    public string SizeProgressLabel => $"{ByteFormatter.Format(TransferredBytes)} / {ByteFormatter.Format(TotalBytes)}";
    public string SpeedLabel => Status == TransferStatus.Running && BytesPerSecond > 0 ? $"{ByteFormatter.Format((long)BytesPerSecond)}/s" : "—";
    public string StatusLabel => Status.ToString();
    public bool IsActive => Status is TransferStatus.Queued or TransferStatus.Running or TransferStatus.Paused;
    public bool IsCompleted => Status == TransferStatus.Completed;
    public bool CanPause => Status == TransferStatus.Running;
    public bool CanResume => Status == TransferStatus.Paused;
    public bool CanCancel => Status is TransferStatus.Queued or TransferStatus.Running or TransferStatus.Paused;
    public bool CanRetry => Status is TransferStatus.Failed or TransferStatus.Canceled;

    public static string ClassifyCategory(string fileName) => CloudVault.Domain.Common.FileCategoryClassifier.Classify(fileName);

    public static string GetExtensionBadge(string fileName) => CloudVault.Domain.Common.FileCategoryClassifier.GetExtensionBadge(fileName);
}

public sealed record ActivityItem(
    string IconKey,
    string Title,
    string Detail,
    DateTimeOffset Timestamp,
    string Tone = "info")
{
    public string TimeLabel => Timestamp.ToLocalTime().ToString("HH:mm:ss");
    public string FullTimeLabel => Timestamp.ToLocalTime().ToString("MMM d, yyyy · HH:mm");
}

public sealed record DeletedSessionItem(
    string Name,
    string FolderPath,
    long SizeBytes,
    DateTimeOffset DeletedAt)
{
    public string FormattedSize => ByteFormatter.Format(SizeBytes);
    public string DeletedLabel => DeletedAt.ToLocalTime().ToString("MMM d, yyyy · HH:mm");
}

public sealed class ToastNotification
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Title { get; init; } = "";
    public string Message { get; init; } = "";
    public string Kind { get; init; } = "info"; // success | warning | error | info
    public string IconKey => Kind switch
    {
        "success" => "IconCheckCircle",
        "warning" => "IconAlertCircle",
        "error" => "IconAlertCircle",
        _ => "IconInfo"
    };
}

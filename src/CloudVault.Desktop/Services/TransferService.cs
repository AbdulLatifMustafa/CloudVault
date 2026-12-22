namespace CloudVault.Desktop.Services;

using System.IO;
using CloudVault.Application.Services;
using CloudVault.Desktop.Models;
using CloudVault.Domain.Common;
using CloudVault.Domain.Entities;
using CloudVault.Domain.ValueObjects;

/// <summary>
/// Executes local-first uploads and downloads directly against the Application layer
/// (TelegramStorageProvider behind IStorageProviderRouter).
/// Contains zero Laravel HTTP endpoints, zero ticket logic, and zero bot credentials.
/// </summary>
public sealed class TransferService
{
    private readonly FileManagerService _files;
    private readonly IBandwidthManager _bandwidth;
    private readonly ITransferMetricsService _metrics;

    public TransferService(
        FileManagerService files,
        IBandwidthManager bandwidth,
        ITransferMetricsService metrics)
    {
        _files = files;
        _bandwidth = bandwidth;
        _metrics = metrics;
    }

    public async Task<Result<CloudFileItem>> UploadWithProgressAsync(
        TransferEntry entry,
        Action<long, double, string> onProgress,
        CancellationToken ct)
    {
        try
        {
            if (!File.Exists(entry.LocalPath))
            {
                return Result<CloudFileItem>.Failure(ErrorKind.Validation, "Source file not found.");
            }

            var fi = new FileInfo(entry.LocalPath);
            entry.TotalBytes = fi.Length;
            long lastReported = 0;

            var progress = new Progress<UploadProgressSnapshot>(snap =>
            {
                var delta = Math.Max(0, snap.BytesTransferred - lastReported);
                if (delta > 0)
                {
                    lastReported = snap.BytesTransferred;
                    _metrics.RecordBytes(TransferDirection.Upload, delta);
                }

                var eta = FormatEta(Math.Max(0, entry.TotalBytes - snap.BytesTransferred), snap.BytesPerSecond);
                onProgress(snap.BytesTransferred, snap.BytesPerSecond, eta);
            });

            var result = await _files.UploadAsync(
                entry.LocalPath,
                string.IsNullOrWhiteSpace(entry.TargetFolderPath) ? "/" : entry.TargetFolderPath,
                providerKeyOverride: null,
                progress,
                ct);

            if (result.IsSuccess)
            {
                onProgress(entry.TotalBytes, 0, "Done");
            }
            return result;
        }
        catch (OperationCanceledException)
        {
            return Result<CloudFileItem>.Failure(ErrorKind.Cancelled, "Transfer canceled.");
        }
        catch (Exception ex)
        {
            return Result<CloudFileItem>.Failure(ErrorKind.Storage, ex.Message);
        }
    }

    public async Task<Result<long>> DownloadWithProgressAsync(
        TransferEntry entry,
        Action<long, double, string> onProgress,
        CancellationToken ct)
    {
        try
        {
            if (entry.RemoteFileId is null)
            {
                return Result<long>.Failure(ErrorKind.Validation, "Missing file identifier.");
            }

            long lastReported = 0;
            var progress = new Progress<UploadProgressSnapshot>(snap =>
            {
                var delta = Math.Max(0, snap.BytesTransferred - lastReported);
                if (delta > 0)
                {
                    lastReported = snap.BytesTransferred;
                    _metrics.RecordBytes(TransferDirection.Download, delta);
                }

                var eta = FormatEta(Math.Max(0, entry.TotalBytes - snap.BytesTransferred), snap.BytesPerSecond);
                onProgress(snap.BytesTransferred, snap.BytesPerSecond, eta);
            });

            var result = await _files.DownloadAsync(entry.RemoteFileId.Value, entry.LocalPath, progress, ct);
            if (result.IsSuccess)
            {
                onProgress(result.Value, 0, "Done");
            }
            return result;
        }
        catch (OperationCanceledException)
        {
            return Result<long>.Failure(ErrorKind.Cancelled, "Transfer canceled.");
        }
        catch (Exception ex)
        {
            return Result<long>.Failure(ErrorKind.Storage, ex.Message);
        }
    }

    public Task<Result<CloudFileItem>> MoveFileAsync(InternalFileId fileId, string targetFolderPath, CancellationToken ct = default)
        => _files.MoveAsync(fileId, targetFolderPath, ct);

    public static string FormatEta(long remainingBytes, double bytesPerSecond)
    {
        if (remainingBytes <= 0) return "Done";
        if (bytesPerSecond <= 1) return "Calculating…";
        var seconds = remainingBytes / bytesPerSecond;
        if (seconds < 60) return $"{Math.Max(1, (int)Math.Ceiling(seconds))}s left";
        if (seconds < 3600) return $"{(int)(seconds / 60)}m {(int)(seconds % 60)}s left";
        return $"{(int)(seconds / 3600)}h {(int)((seconds % 3600) / 60)}m left";
    }
}

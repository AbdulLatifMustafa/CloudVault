namespace CloudVault.Application.Services;

using CloudVault.Domain.Common;
using CloudVault.Domain.Contracts;
using CloudVault.Domain.Entities;
using CloudVault.Domain.ValueObjects;

/// <summary>
/// Application facade for file catalog, folder hierarchy, local sharing, usage, and transfer history.
/// Contains zero storage-provider or persistence details.
/// </summary>
public sealed class FileManagerService
{
    private readonly IFileCatalogService _catalog;
    private readonly ILocalAuthService _auth;

    public FileManagerService(IFileCatalogService catalog, ILocalAuthService auth)
    {
        _catalog = catalog;
        _auth = auth;
    }

    private Result<Guid> RequireUserId()
        => _auth.CurrentUser is { } user
            ? Result<Guid>.Success(user.Id)
            : Result<Guid>.Failure(ErrorKind.Unauthorized, "No local user is currently signed in.");

    public async Task<Result<IReadOnlyList<CloudFileItem>>> ListAsync(
        string? folderPath = null,
        string? search = null,
        bool includeTrashed = false,
        bool favoritesOnly = false,
        CancellationToken ct = default)
    {
        var uid = RequireUserId();
        if (!uid.IsSuccess) return Result<IReadOnlyList<CloudFileItem>>.Failure(uid.Error!.Kind, uid.Error.Message);
        return await _catalog.ListFilesAsync(uid.Value, folderPath, search, includeTrashed, favoritesOnly, ct);
    }

    public async Task<Result<CloudFileItem>> GetAsync(InternalFileId fileId, CancellationToken ct = default)
    {
        var uid = RequireUserId();
        if (!uid.IsSuccess) return Result<CloudFileItem>.Failure(uid.Error!.Kind, uid.Error.Message);
        return await _catalog.GetFileAsync(uid.Value, fileId, ct);
    }

    public async Task<Result<CloudFileItem>> UploadAsync(
        string localFilePath,
        string folderPath = "/",
        string? providerKeyOverride = null,
        IProgress<UploadProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        var uid = RequireUserId();
        if (!uid.IsSuccess) return Result<CloudFileItem>.Failure(uid.Error!.Kind, uid.Error.Message);
        if (string.IsNullOrWhiteSpace(localFilePath) || !File.Exists(localFilePath))
        {
            return Result<CloudFileItem>.Failure(ErrorKind.Validation, "Selected file does not exist.");
        }

        return await _catalog.UploadFileAsync(
            uid.Value,
            localFilePath,
            string.IsNullOrWhiteSpace(folderPath) ? "/" : folderPath,
            providerKeyOverride,
            progress,
            ct);
    }

    public async Task<Result<long>> DownloadAsync(
        InternalFileId fileId,
        string destinationPath,
        IProgress<UploadProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        var uid = RequireUserId();
        if (!uid.IsSuccess) return Result<long>.Failure(uid.Error!.Kind, uid.Error.Message);
        return await _catalog.DownloadFileAsync(uid.Value, fileId, destinationPath, progress, ct);
    }

    public async Task<Result<CloudFileItem>> RenameAsync(InternalFileId fileId, string newName, CancellationToken ct = default)
    {
        var uid = RequireUserId();
        if (!uid.IsSuccess) return Result<CloudFileItem>.Failure(uid.Error!.Kind, uid.Error.Message);
        if (string.IsNullOrWhiteSpace(newName))
        {
            return Result<CloudFileItem>.Failure(ErrorKind.Validation, "File name cannot be empty.");
        }

        return await _catalog.RenameFileAsync(uid.Value, fileId, newName.Trim(), ct);
    }

    public async Task<Result<CloudFileItem>> MoveAsync(InternalFileId fileId, string targetFolderPath, CancellationToken ct = default)
    {
        var uid = RequireUserId();
        if (!uid.IsSuccess) return Result<CloudFileItem>.Failure(uid.Error!.Kind, uid.Error.Message);
        return await _catalog.MoveFileAsync(uid.Value, fileId, string.IsNullOrWhiteSpace(targetFolderPath) ? "/" : targetFolderPath, ct);
    }

    public async Task<Result<CloudFileItem>> SetFavoriteAsync(InternalFileId fileId, bool isFavorite, CancellationToken ct = default)
    {
        var uid = RequireUserId();
        if (!uid.IsSuccess) return Result<CloudFileItem>.Failure(uid.Error!.Kind, uid.Error.Message);
        return await _catalog.SetFavoriteAsync(uid.Value, fileId, isFavorite, ct);
    }

    public async Task<Result> MoveToTrashAsync(InternalFileId fileId, CancellationToken ct = default)
    {
        var uid = RequireUserId();
        if (!uid.IsSuccess) return Result.Failure(uid.Error!.Kind, uid.Error.Message);
        return await _catalog.MoveToTrashAsync(uid.Value, fileId, ct);
    }

    public async Task<Result> RestoreFromTrashAsync(InternalFileId fileId, CancellationToken ct = default)
    {
        var uid = RequireUserId();
        if (!uid.IsSuccess) return Result.Failure(uid.Error!.Kind, uid.Error.Message);
        return await _catalog.RestoreFromTrashAsync(uid.Value, fileId, ct);
    }

    public async Task<Result> DeletePermanentlyAsync(InternalFileId fileId, CancellationToken ct = default)
    {
        var uid = RequireUserId();
        if (!uid.IsSuccess) return Result.Failure(uid.Error!.Kind, uid.Error.Message);
        return await _catalog.DeletePermanentlyAsync(uid.Value, fileId, ct);
    }

    public async Task<Result<int>> EmptyTrashAsync(CancellationToken ct = default)
    {
        var uid = RequireUserId();
        if (!uid.IsSuccess) return Result<int>.Failure(uid.Error!.Kind, uid.Error.Message);
        return await _catalog.EmptyTrashAsync(uid.Value, ct);
    }

    public async Task<Result<IReadOnlyList<FolderItem>>> ListFoldersAsync(CancellationToken ct = default)
    {
        var uid = RequireUserId();
        if (!uid.IsSuccess) return Result<IReadOnlyList<FolderItem>>.Failure(uid.Error!.Kind, uid.Error.Message);
        return await _catalog.ListFoldersAsync(uid.Value, ct);
    }

    public async Task<Result<FolderItem>> CreateFolderAsync(string folderPath, CancellationToken ct = default)
    {
        var uid = RequireUserId();
        if (!uid.IsSuccess) return Result<FolderItem>.Failure(uid.Error!.Kind, uid.Error.Message);
        return await _catalog.CreateFolderAsync(uid.Value, folderPath, ct);
    }

    public async Task<Result> DeleteFolderAsync(string folderPath, CancellationToken ct = default)
    {
        var uid = RequireUserId();
        if (!uid.IsSuccess) return Result.Failure(uid.Error!.Kind, uid.Error.Message);
        return await _catalog.DeleteFolderAsync(uid.Value, folderPath, ct);
    }

    public async Task<Result<StorageUsageSummary>> GetUsageAsync(CancellationToken ct = default)
    {
        var uid = RequireUserId();
        if (!uid.IsSuccess) return Result<StorageUsageSummary>.Failure(uid.Error!.Kind, uid.Error.Message);
        return await _catalog.GetStorageUsageAsync(uid.Value, ct);
    }

    public async Task<Result<IReadOnlyList<FileShareGrant>>> ListSharesAsync(InternalFileId fileId, CancellationToken ct = default)
    {
        var uid = RequireUserId();
        if (!uid.IsSuccess) return Result<IReadOnlyList<FileShareGrant>>.Failure(uid.Error!.Kind, uid.Error.Message);
        return await _catalog.ListSharesAsync(uid.Value, fileId, ct);
    }

    public async Task<Result<FileShareGrant>> ShareAsync(
        InternalFileId fileId,
        string granteeEmail,
        string permission = "read",
        DateTimeOffset? expiresAt = null,
        CancellationToken ct = default)
    {
        var uid = RequireUserId();
        if (!uid.IsSuccess) return Result<FileShareGrant>.Failure(uid.Error!.Kind, uid.Error.Message);
        if (string.IsNullOrWhiteSpace(granteeEmail))
        {
            return Result<FileShareGrant>.Failure(ErrorKind.Validation, "Recipient email is required.");
        }

        return await _catalog.ShareFileAsync(uid.Value, fileId, granteeEmail.Trim(), permission, expiresAt, ct);
    }

    public async Task<Result> RevokeShareAsync(InternalFileId fileId, Guid shareId, CancellationToken ct = default)
    {
        var uid = RequireUserId();
        if (!uid.IsSuccess) return Result.Failure(uid.Error!.Kind, uid.Error.Message);
        return await _catalog.RevokeShareAsync(uid.Value, fileId, shareId, ct);
    }

    public async Task<Result<IReadOnlyList<TransferHistoryItem>>> GetTransferHistoryAsync(int limit = 100, CancellationToken ct = default)
    {
        var uid = RequireUserId();
        if (!uid.IsSuccess) return Result<IReadOnlyList<TransferHistoryItem>>.Failure(uid.Error!.Kind, uid.Error.Message);
        return await _catalog.GetTransferHistoryAsync(uid.Value, limit, ct);
    }

    public async Task<Result<TransferPageResult>> QueryTransferHistoryPageAsync(TransferPageRequest request, CancellationToken ct = default)
    {
        var uid = RequireUserId();
        if (!uid.IsSuccess) return Result<TransferPageResult>.Failure(uid.Error!.Kind, uid.Error.Message);
        return await _catalog.QueryTransferHistoryPageAsync(uid.Value, request, ct);
    }

    public async Task<Result> DeleteTransferHistoryItemAsync(Guid entryId, CancellationToken ct = default)
    {
        var uid = RequireUserId();
        if (!uid.IsSuccess) return Result.Failure(uid.Error!.Kind, uid.Error.Message);
        return await _catalog.DeleteTransferHistoryItemAsync(uid.Value, entryId, ct);
    }

    public async Task<Result> ClearTransferHistoryAsync(string? direction = null, CancellationToken ct = default)
    {
        var uid = RequireUserId();
        if (!uid.IsSuccess) return Result.Failure(uid.Error!.Kind, uid.Error.Message);
        return await _catalog.ClearTransferHistoryAsync(uid.Value, direction, ct);
    }

    public async Task<Result<IReadOnlyList<AuditEventItem>>> GetAuditEventsAsync(int limit = 100, CancellationToken ct = default)
    {
        var uid = RequireUserId();
        if (!uid.IsSuccess) return Result<IReadOnlyList<AuditEventItem>>.Failure(uid.Error!.Kind, uid.Error.Message);
        return await _catalog.GetAuditEventsAsync(uid.Value, limit, ct);
    }
}

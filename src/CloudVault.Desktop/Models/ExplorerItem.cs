namespace CloudVault.Desktop.Models;

using CloudVault.Domain.Entities;
using CloudVault.Domain.ValueObjects;
using CommunityToolkit.Mvvm.ComponentModel;

public sealed partial class ExplorerItem : ObservableObject
{
    public bool IsFolder { get; init; }
    public string Name { get; init; } = "";
    public string FolderPath { get; init; } = "/";
    public string FullPath { get; init; } = "/";
    public long SizeBytes { get; init; }
    public string MimeType { get; init; } = "";
    public DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? DeletedAt { get; init; }
    public bool IsOwner { get; init; } = true;
    public string Status { get; init; } = "active";
    public int Version { get; init; } = 1;
    public string ProviderKey { get; init; } = StorageProviderKeys.RemoteRelay;
    public bool IsEncrypted { get; init; }
    public string ContentHash { get; init; } = "";
    public CloudFileItem? File { get; init; }
    public InternalFileId? FileId => File?.Id;

    [ObservableProperty]
    private bool _isFavorite;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isSharePending;

    public string FormattedSize => IsFolder ? "Folder" : ByteFormatter.Format(SizeBytes);
    public string OwnerLabel => IsFolder ? "Folder" : (IsEncrypted ? "Encrypted" : "Telegram");
    public string StorageLabel => IsFolder ? "Folder" : "Telegram Storage";
    public string ShortHash => string.IsNullOrWhiteSpace(ContentHash) ? "—" : ContentHash.Length > 16 ? $"{ContentHash[..16]}…" : ContentHash;
    public string FormattedDate => UpdatedAt == default ? "—" : UpdatedAt.ToLocalTime().ToString("MMM d, yyyy  HH:mm");
    public string FileTypeLabel => IsFolder ? "Folder" : FriendlyMimeType(MimeType, Name);
    public string ShortExtension => IsFolder ? "" : System.IO.Path.GetExtension(Name).TrimStart('.').ToUpperInvariant();

    public string IconKey => IsFolder ? "IconFolder" : PickIconKey(MimeType, Name);
    // macOS monochrome discipline: folders use system accent; ordinary files use restrained theme foregrounds.
    public string IconAccentHex => IsFolder ? "#0A84FF" : PickAccentHex(MimeType, Name);

    private static string FriendlyMimeType(string mime, string name)
    {
        var ext = System.IO.Path.GetExtension(name).TrimStart('.').ToUpperInvariant();
        if (!string.IsNullOrEmpty(ext)) return $"{ext} Document";
        if (mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return "Image";
        if (mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) return "Video";
        if (mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) return "Audio";
        if (mime.StartsWith("text/", StringComparison.OrdinalIgnoreCase)) return "Text Document";
        return "File";
    }

    public static string PickIconKey(string mime, string name)
    {
        var ext = System.IO.Path.GetExtension(name).ToLowerInvariant();
        if (mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) || ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".svg" or ".bmp")
            return "IconImage";
        if (mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase) || ext is ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm")
            return "IconFilm";
        if (mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || ext is ".mp3" or ".wav" or ".flac" or ".m4a" or ".ogg")
            return "IconMusic";
        if (ext is ".zip" or ".rar" or ".7z" or ".tar" or ".gz")
            return "IconArchive";
        if (ext is ".cs" or ".js" or ".ts" or ".py" or ".json" or ".xml" or ".html" or ".css" or ".sql" or ".xaml" or ".yml" or ".yaml")
            return "IconCode";
        if (mime.StartsWith("text/", StringComparison.OrdinalIgnoreCase) || ext is ".pdf" or ".doc" or ".docx" or ".txt" or ".md" or ".csv" or ".xlsx" or ".pptx")
            return "IconFileText";
        return "IconFile";
    }

    public static string PickAccentHex(string mime, string name)
    {
        var ext = System.IO.Path.GetExtension(name).ToLowerInvariant();
        if (ext is ".cs" or ".json" or ".xaml" or ".sql" or ".ts" or ".js" or ".py") return "#0A84FF";
        return "#8E8E93";
    }
}

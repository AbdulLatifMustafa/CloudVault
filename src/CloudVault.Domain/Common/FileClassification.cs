namespace CloudVault.Domain.Common;

/// <summary>
/// Canonical file-category and extension-badge classifier shared across Domain, Infrastructure, and Desktop.
/// </summary>
public static class FileCategoryClassifier
{
    public static string Classify(string? fileName)
    {
        var ext = Path.GetExtension(fileName ?? "").TrimStart('.').ToLowerInvariant();
        return ext switch
        {
            "jpg" or "jpeg" or "png" or "gif" or "webp" or "bmp" or "svg" or "ico" or "heic" or "tiff" => "image",
            "txt" or "md" or "pdf" or "doc" or "docx" or "rtf" or "odt" or "csv" or "xls" or "xlsx" or "ppt" or "pptx" or "log" => "text",
            "mp4" or "mkv" or "mov" or "avi" or "webm" or "flv" or "wmv" or "m4v" => "video",
            "mp3" or "wav" or "flac" or "aac" or "ogg" or "m4a" or "wma" => "audio",
            "zip" or "rar" or "7z" or "tar" or "gz" or "bz2" or "xz" => "archive",
            "cs" or "js" or "ts" or "tsx" or "jsx" or "py" or "json" or "xml" or "yaml" or "yml" or "html" or "css" or "xaml" or "sql" or "php" or "sh" or "ps1" or "go" or "rs" or "cpp" or "c" or "h" or "java" or "kt" => "code",
            _ => "other"
        };
    }

    public static string GetExtensionBadge(string? fileName)
    {
        var ext = Path.GetExtension(fileName ?? "").TrimStart('.').ToUpperInvariant();
        return string.IsNullOrWhiteSpace(ext) ? "FILE" : (ext.Length > 5 ? ext[..5] : ext);
    }
}

/// <summary>
/// Canonical MIME type resolver shared by streaming share server, remote media sharing, and file previews.
/// </summary>
public static class MimeTypeResolver
{
    public static string Resolve(string? fileName, string? fallback = null)
    {
        var ext = Path.GetExtension(fileName ?? "").ToLowerInvariant();
        return ext switch
        {
            ".mp4" or ".m4v" => "video/mp4",
            ".webm" => "video/webm",
            ".mov" => "video/quicktime",
            ".mkv" => "video/x-matroska",
            ".avi" => "video/x-msvideo",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".ogg" => "audio/ogg",
            ".m4a" => "audio/mp4",
            ".flac" => "audio/flac",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".svg" => "image/svg+xml",
            ".pdf" => "application/pdf",
            ".txt" or ".md" or ".log" or ".csv" or ".cs" or ".py" or ".js" or ".ts" or ".xaml" or ".sql" or ".css" or ".html" => "text/plain; charset=utf-8",
            ".json" => "application/json; charset=utf-8",
            ".xml" => "application/xml; charset=utf-8",
            _ => !string.IsNullOrWhiteSpace(fallback) ? fallback : "application/octet-stream"
        };
    }

    public static string ResolveMediaUploadMime(string? fileName)
    {
        var ext = Path.GetExtension(fileName ?? "").ToLowerInvariant();
        return ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".mp4" or ".m4v" => "video/mp4",
            ".mov" => "video/quicktime",
            ".webm" => "video/webm",
            ".mp3" => "audio/mpeg",
            ".m4a" => "audio/mp4",
            ".wav" => "audio/wav",
            ".ogg" => "audio/ogg",
            _ => "application/octet-stream"
        };
    }
}

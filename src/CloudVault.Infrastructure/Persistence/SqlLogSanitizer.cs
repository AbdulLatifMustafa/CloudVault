namespace CloudVault.Infrastructure.Persistence;

using System.Text.RegularExpressions;

/// <summary>
/// Sanitizes SQL diagnostic descriptions, command text, and exception messages
/// so passwords, bot tokens, DPAPI blobs, encryption keys, emails, and private
/// parameter values are never persisted to SQL/ or Log/ files.
/// </summary>
public static partial class SqlLogSanitizer
{
    public static string Sanitize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;

        var s = input.Replace("\r", " ").Replace("\n", " ").Trim();

        // Redact bot token patterns (e.g. 123456789:AA...)
        s = BotTokenRegex().Replace(s, "[REDACTED_TOKEN]");

        // Redact key=value / key: value secrets
        s = SecretKeyValueRegex().Replace(s, "$1=[REDACTED]");

        // Redact quoted literals in SQL statements so private values are never logged
        s = SqlSingleQuotedLiteralRegex().Replace(s, "'[REDACTED]'");

        // Redact email addresses
        s = EmailRegex().Replace(s, "[REDACTED_EMAIL]");

        // Redact long base64/hex blobs likely representing encrypted secrets or keys
        s = LongSecretBlobRegex().Replace(s, "[REDACTED_BLOB]");

        // Cap excessively long lines
        return s.Length > 1200 ? s[..1200] + "…" : s;
    }

    public static string SanitizeException(Exception ex)
        => $"{ex.GetType().Name}: {Sanitize(ex.Message)}";

    [GeneratedRegex(@"\b\d{6,14}:[A-Za-z0-9_-]{20,}\b")]
    private static partial Regex BotTokenRegex();

    [GeneratedRegex(@"(?i)\b(password|passwordhash|recoverykey|recoverykeyhash|token|tokenhash|secret|apikey|apihash|protectedcredential|protecteddestination|protectedapiid|protectedapihash|protectedrefjson|masterkey|passphrase|authorization|bearer)\s*[:=]\s*[^\s,;)]+")]
    private static partial Regex SecretKeyValueRegex();

    [GeneratedRegex(@"'(?:''|[^'])*'")]
    private static partial Regex SqlSingleQuotedLiteralRegex();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"[A-Za-z0-9+/=]{44,}")]
    private static partial Regex LongSecretBlobRegex();
}

namespace CloudVault.Infrastructure.Storage;

using System.Net;
using System.Text.Json;
using CloudVault.Domain.Common;
using CloudVault.Domain.Contracts;
using CloudVault.Domain.Entities;
using CloudVault.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Consolidated DPAPI configuration reader and shared Telegram Bot API utility helpers.
/// Eliminates duplicate StorageProviderConfigs queries, JSON error parsing, retry_after extraction,
/// and sendMessage boilerplate across Infrastructure services.
/// </summary>
public sealed record TelegramBotRuntimeConfig(
    bool Enabled,
    string EndpointUrl,
    string BotToken,
    string ChatId,
    bool EncryptUploads);

public static class TelegramBotSupport
{
    public const string DefaultEndpoint = "https://api.telegram.org";

    public static async Task<TelegramBotRuntimeConfig?> LoadRuntimeConfigAsync(
        ICloudVaultDbContextFactory dbFactory,
        ISecretProtector protector,
        CancellationToken ct = default)
    {
        await using var db = dbFactory.CreateDbContext();
        var entity = await db.StorageProviderConfigs.AsNoTracking()
            .FirstOrDefaultAsync(c => c.ProviderKey == StorageProviderKeys.RemoteRelay, ct);
        if (entity is null) return null;

        var token = !string.IsNullOrWhiteSpace(entity.ProtectedCredential)
            ? protector.UnprotectString(entity.ProtectedCredential) ?? ""
            : "";
        var chatId = !string.IsNullOrWhiteSpace(entity.ProtectedDestination)
            ? protector.UnprotectString(entity.ProtectedDestination) ?? ""
            : "";
        var endpoint = string.IsNullOrWhiteSpace(entity.EndpointUrl)
            ? DefaultEndpoint
            : entity.EndpointUrl.TrimEnd('/');

        return new TelegramBotRuntimeConfig(entity.IsEnabled, endpoint, token, chatId, entity.EncryptContent);
    }

    public static async Task<Result> SendMessageAsync(
        HttpClient http,
        string endpointUrl,
        string botToken,
        string chatId,
        string text,
        string? replyMarkupJson = null,
        CancellationToken ct = default)
    {
        var fields = new Dictionary<string, string>
        {
            ["chat_id"] = chatId,
            ["text"] = text,
            ["disable_web_page_preview"] = "true"
        };
        if (!string.IsNullOrWhiteSpace(replyMarkupJson))
            fields["reply_markup"] = replyMarkupJson;

        var url = $"{endpointUrl.TrimEnd('/')}/bot{botToken}/sendMessage";
        using var content = new FormUrlEncodedContent(fields);
        using var resp = await http.PostAsync(url, content, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (resp.StatusCode == HttpStatusCode.Unauthorized)
            return Result.Failure(ErrorKind.Unauthorized, "Invalid bot token (HTTP 401).");
        if (!resp.IsSuccessStatusCode)
            return Result.Failure(ErrorKind.Network, $"Telegram sendMessage failed (HTTP {(int)resp.StatusCode}).");

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
            return Result.Failure(ErrorKind.Storage, TryGetDescription(doc.RootElement) ?? "Telegram rejected sendMessage.");

        return Result.Success();
    }

    public static string? TryGetDescription(JsonElement root)
        => root.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;

    public static int ExtractRetryAfter(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("parameters", out var p)
                && p.TryGetProperty("retry_after", out var ra)
                && ra.TryGetInt32(out var secs)
                && secs > 0)
            {
                return Math.Min(secs, 60);
            }
        }
        catch { }
        return 3;
    }

    public static void SafeDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Communication.Integrations;
using Spokes_Server.Core.Services.Communication.Integrations;
using Spokes_Server.Core.Services.Storage;

namespace Spokes_Server.Controllers.Integrations;

/// <summary>
/// Drop-in Incoming Webhook adapter supporting:
/// - Discord Webhook API (<c>POST /api/webhooks/{id}/{token}</c>, <c>PATCH/DELETE .../messages/{messageId}</c>)
/// - Slack Incoming Webhook API (<c>POST /api/webhooks/{id}/{token}/slack</c>)
/// - GitHub &amp; Gitea Webhooks (<c>POST /api/webhooks/{id}/{token}/github</c>)
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/webhooks")]
public class IncomingWebhookController : ControllerBase
{
    private const int MaxPreSanitizeEmbeds = 20;
    private const int MaxPreSanitizeFieldsPerEmbed = 50;
    private const int MaxInvalidWebhookAttemptsPerMinutePerIp = 30;
    private const int MaxJsonPayloadBytes = 1_000_000;

    private readonly CompanyProfileRepository _companyProfile;
    private readonly IntegrationManagementService _management;
    private readonly IntegrationChatService _integrationChat;
    private readonly IFileService? _fileService;

    public IncomingWebhookController(
        CompanyProfileRepository companyProfile,
        IntegrationManagementService management,
        IntegrationChatService integrationChat,
        IFileService? fileService = null)
    {
        _companyProfile = companyProfile;
        _management = management;
        _integrationChat = integrationChat;
        _fileService = fileService;
    }

    // ───────────────────────── Discord-Compatible Webhook ─────────────────────────

    [HttpPost("{webhookId}/{token}")]
    [RequestSizeLimit(50_000_000)]
    public async Task<IActionResult> PostDiscordWebhook(
        string webhookId,
        string token,
        [FromQuery] bool wait = false,
        CancellationToken ct = default)
    {
        var (webhook, errorResult) = ValidateAndRateLimit(webhookId, token);
        if (errorResult != null) return errorResult;

        string? jsonBody = null;
        var uploadedAttachments = new List<ChatAttachment>();

        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync(ct);
            jsonBody = form["payload_json"].FirstOrDefault();

            // Support simple form fields if payload_json omitted
            if (string.IsNullOrWhiteSpace(jsonBody) && form.ContainsKey("content"))
            {
                jsonBody = JsonSerializer.Serialize(new
                {
                    content = form["content"].FirstOrDefault(),
                    username = form["username"].FirstOrDefault(),
                    avatar_url = form["avatar_url"].FirstOrDefault()
                });
            }

            foreach (var file in form.Files.Take(10))
            {
                if (file.Length <= 0) continue;
                await using var stream = file.OpenReadStream();
                var upload = await _integrationChat.UploadAttachmentForChannelAsync(
                    webhook!.ChannelId,
                    stream,
                    file.FileName,
                    file.ContentType,
                    ct);
                if (upload.IsSuccess && upload.Value != null)
                {
                    uploadedAttachments.Add(upload.Value);
                }
            }
        }
        else
        {
            if (Request.ContentLength > MaxJsonPayloadBytes)
            {
                return StatusCode(StatusCodes.Status413PayloadTooLarge, new { message = "Request body too large." });
            }

            var (boundedJson, tooLarge) = await ReadBoundedUtf8Async(Request.Body, MaxJsonPayloadBytes, ct);
            if (tooLarge)
            {
                return StatusCode(StatusCodes.Status413PayloadTooLarge, new { message = "Request body too large." });
            }

            jsonBody = boundedJson;
        }

        string? content = null;
        string? username = null;
        string? avatarUrl = null;
        List<ChatMessageEmbed> embeds = [];

        if (!string.IsNullOrWhiteSpace(jsonBody))
        {
            try
            {
                using var doc = JsonDocument.Parse(jsonBody);
                var root = doc.RootElement;
                content = GetString(root, "content");
                username = GetString(root, "username");
                avatarUrl = GetString(root, "avatar_url");
                embeds = ParseDiscordEmbeds(root);
            }
            catch (JsonException)
            {
                await CleanupUploadedAttachmentsAsync(uploadedAttachments);
                return BadRequest(new { message = "Invalid JSON payload.", code = 50109 });
            }
        }

        var result = await _integrationChat.SendWebhookMessageAsync(
            webhook!,
            content,
            embeds,
            uploadedAttachments,
            username,
            avatarUrl,
            ct);

        if (!result.IsSuccess || result.Value == null)
        {
            await CleanupUploadedAttachmentsAsync(uploadedAttachments);
            return MapIntegrationError(result.Code, result.ErrorMessage);
        }

        if (!wait)
        {
            return NoContent();
        }

        return Ok(ToDiscordMessageDto(result.Value));
    }

    [HttpPatch("{webhookId}/{token}/messages/{messageId}")]
    [RequestSizeLimit(1_000_000)]
    public async Task<IActionResult> EditDiscordWebhookMessage(
        string webhookId,
        string token,
        string messageId,
        CancellationToken ct = default)
    {
        var (webhook, errorResult) = ValidateAndRateLimit(webhookId, token);
        if (errorResult != null) return errorResult;

        using var reader = new System.IO.StreamReader(Request.Body, Encoding.UTF8);
        var jsonBody = await reader.ReadToEndAsync(ct);

        string? content = null;
        List<ChatMessageEmbed>? embeds = null;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(jsonBody) ? "{}" : jsonBody);
            var root = doc.RootElement;
            if (root.TryGetProperty("content", out var cProp))
            {
                content = cProp.ValueKind == JsonValueKind.String ? cProp.GetString() : string.Empty;
            }
            if (root.TryGetProperty("embeds", out _))
            {
                embeds = ParseDiscordEmbeds(root);
            }
        }
        catch (JsonException)
        {
            return BadRequest(new { message = "Invalid JSON payload." });
        }

        var result = await _integrationChat.EditIntegrationMessageAsync(
            IntegrationIdentityHelper.ToWebhookSenderId(webhook!.Id),
            webhook.ChannelId,
            messageId,
            content,
            embeds,
            ct);

        if (!result.IsSuccess || result.Value == null)
        {
            return MapIntegrationError(result.Code, result.ErrorMessage);
        }

        return Ok(ToDiscordMessageDto(result.Value));
    }

    [HttpDelete("{webhookId}/{token}/messages/{messageId}")]
    public async Task<IActionResult> DeleteDiscordWebhookMessage(
        string webhookId,
        string token,
        string messageId)
    {
        var (webhook, errorResult) = ValidateAndRateLimit(webhookId, token);
        if (errorResult != null) return errorResult;

        var result = await _integrationChat.DeleteIntegrationMessageAsync(
            IntegrationIdentityHelper.ToWebhookSenderId(webhook!.Id),
            webhook.ChannelId,
            messageId);

        if (!result.IsSuccess)
        {
            return MapIntegrationError(result.Code, result.ErrorMessage);
        }

        return NoContent();
    }

    // ───────────────────────── Slack-Compatible Webhook ─────────────────────────

    [HttpPost("{webhookId}/{token}/slack")]
    [RequestSizeLimit(1_000_000)]
    public async Task<IActionResult> PostSlackWebhook(
        string webhookId,
        string token,
        CancellationToken ct = default)
    {
        var (webhook, errorResult) = ValidateAndRateLimit(webhookId, token);
        if (errorResult != null) return errorResult;

        string jsonBody;
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync(ct);
            jsonBody = form["payload"].FirstOrDefault() ?? string.Empty;
        }
        else
        {
            if (Request.ContentLength > MaxJsonPayloadBytes)
            {
                return StatusCode(StatusCodes.Status413PayloadTooLarge, new { message = "Request body too large." });
            }

            var (boundedJson, tooLarge) = await ReadBoundedUtf8Async(Request.Body, MaxJsonPayloadBytes, ct);
            if (tooLarge)
            {
                return StatusCode(StatusCodes.Status413PayloadTooLarge, new { message = "Request body too large." });
            }

            jsonBody = boundedJson;
        }

        if (string.IsNullOrWhiteSpace(jsonBody))
        {
            return BadRequest("missing_payload");
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonBody);
            var root = doc.RootElement;

            var text = GetString(root, "text");
            var username = GetString(root, "username");
            var iconUrl = GetString(root, "icon_url");
            var (blockText, embeds) = ParseSlackPayload(root);

            var finalContent = !string.IsNullOrWhiteSpace(blockText)
                ? (string.IsNullOrWhiteSpace(text) ? blockText : $"{text}\n\n{blockText}")
                : text;

            var result = await _integrationChat.SendWebhookMessageAsync(
                webhook!,
                finalContent,
                embeds,
                attachments: null,
                usernameOverride: username,
                avatarUrlOverride: iconUrl,
                ct: ct);

            if (!result.IsSuccess)
            {
                return MapIntegrationError(result.Code, result.ErrorMessage);
            }

            return Content("ok", "text/plain");
        }
        catch (JsonException)
        {
            return BadRequest("invalid_payload");
        }
    }

    // ───────────────────────── GitHub / Gitea Webhook ─────────────────────────

    [HttpPost("{webhookId}/{token}/github")]
    [RequestSizeLimit(1_000_000)]
    public async Task<IActionResult> PostGitHubWebhook(
        string webhookId,
        string token,
        CancellationToken ct = default)
    {
        var (webhook, errorResult) = ValidateAndRateLimit(webhookId, token);
        if (errorResult != null) return errorResult;

        using var reader = new System.IO.StreamReader(Request.Body, Encoding.UTF8);
        var jsonBody = await reader.ReadToEndAsync(ct);
        if (string.IsNullOrWhiteSpace(jsonBody))
        {
            return BadRequest(new { message = "Empty webhook payload." });
        }

        var eventName = Request.Headers["X-GitHub-Event"].FirstOrDefault()
                        ?? Request.Headers["X-Gitea-Event"].FirstOrDefault()
                        ?? "event";

        try
        {
            using var doc = JsonDocument.Parse(jsonBody);
            var root = doc.RootElement;
            var (senderName, senderAvatar, embed) = BuildGitEventEmbed(eventName, root);

            var result = await _integrationChat.SendWebhookMessageAsync(
                webhook!,
                content: null,
                embeds: [embed],
                attachments: null,
                usernameOverride: senderName,
                avatarUrlOverride: senderAvatar,
                ct: ct);

            if (!result.IsSuccess)
            {
                return MapIntegrationError(result.Code, result.ErrorMessage);
            }

            return Ok(new { ok = true, message_id = result.Value?.Id });
        }
        catch (JsonException)
        {
            return BadRequest(new { message = "Invalid JSON payload." });
        }
    }

    // ───────────────────────── Helpers & Translators ─────────────────────────

    private async Task CleanupUploadedAttachmentsAsync(List<ChatAttachment> attachments)
    {
        if (_fileService == null || attachments.Count == 0) return;
        foreach (var att in attachments)
        {
            if (!string.IsNullOrWhiteSpace(att.FilePath))
            {
                try { await _fileService.DeleteAsync(att.FilePath); } catch { }
            }
        }
    }

    private (ChannelWebhook? Webhook, IActionResult? Error) ValidateAndRateLimit(string webhookId, string token)
    {
        var config = _companyProfile.Get().Integrations;
        if (!config.Enabled || !config.EnableIncomingWebhooks)
        {
            return (null, StatusCode(StatusCodes.Status403Forbidden, new { message = "Incoming webhooks are disabled on this server." }));
        }

        var webhook = _management.ValidateWebhookToken(webhookId, token);
        if (webhook == null)
        {
            var clientIp = HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? "__unknown__";
            var invalidRate = _integrationChat.CheckIpRateLimit($"webhook-invalid:{clientIp}", MaxInvalidWebhookAttemptsPerMinutePerIp);
            if (!invalidRate.Allowed)
            {
                Response.Headers["Retry-After"] = invalidRate.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
                return (null, StatusCode(StatusCodes.Status429TooManyRequests, new
                {
                    message = "Too many invalid webhook requests.",
                    retry_after = invalidRate.RetryAfterSeconds
                }));
            }
            return (null, Unauthorized(new { message = "Invalid webhook token.", code = 50027 }));
        }

        var rate = _integrationChat.CheckWebhookRateLimit(webhook);
        Response.Headers["X-RateLimit-Limit"] = rate.Limit.ToString(CultureInfo.InvariantCulture);
        Response.Headers["X-RateLimit-Remaining"] = rate.Remaining.ToString(CultureInfo.InvariantCulture);

        if (!rate.Allowed)
        {
            Response.Headers["Retry-After"] = rate.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            return (null, StatusCode(StatusCodes.Status429TooManyRequests, new
            {
                message = "You are being rate limited.",
                retry_after = rate.RetryAfterSeconds,
                global = false
            }));
        }

        return (webhook, null);
    }

    private IActionResult MapIntegrationError(string? code, string? message) => code switch
    {
        "NOT_FOUND" => NotFound(new { message }),
        "FORBIDDEN" or "ENCRYPTED_CHANNEL" or "MODERATION_BLOCKED" => StatusCode(StatusCodes.Status403Forbidden, new { message, code }),
        "EMPTY_MESSAGE" => BadRequest(new { message, code }),
        _ => StatusCode(StatusCodes.Status500InternalServerError, new { message, code })
    };

    private static object ToDiscordMessageDto(ChatMessage m) => new
    {
        id = m.Id,
        channel_id = m.ChannelId,
        content = m.Content,
        timestamp = m.SentAt.ToString("O"),
        edited_timestamp = m.EditedAt?.ToString("O"),
        author = new
        {
            id = m.SenderId,
            username = m.IntegrationSenderName ?? "Webhook",
            bot = true
        },
        embeds = m.Embeds.Select(e => new
        {
            title = e.Title,
            url = e.Url,
            description = e.Description,
            color = ParseHexToInt(e.ColorHex),
            timestamp = e.Timestamp?.ToString("O"),
            fields = e.Fields.Select(f => new { name = f.Name, value = f.Value, inline = f.Inline })
        }),
        attachments = m.Attachments.Select(a => new
        {
            id = a.Id,
            filename = a.FileName,
            size = a.FileSizeBytes,
            content_type = a.ContentType
        })
    };

    private static int? ParseHexToInt(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        var clean = hex.TrimStart('#');
        return int.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var val) ? val : null;
    }

    private static List<ChatMessageEmbed> ParseDiscordEmbeds(JsonElement root)
    {
        var result = new List<ChatMessageEmbed>();
        if (!root.TryGetProperty("embeds", out var embedsEl) || embedsEl.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in embedsEl.EnumerateArray())
        {
            if (result.Count >= MaxPreSanitizeEmbeds) break;
            if (item.ValueKind != JsonValueKind.Object) continue;

            string? colorHex = null;
            if (item.TryGetProperty("color", out var colorEl))
            {
                if (colorEl.ValueKind == JsonValueKind.Number && colorEl.TryGetInt32(out var intColor))
                {
                    colorHex = ChatEmbedSanitizer.FromDiscordIntColor(intColor);
                }
                else if (colorEl.ValueKind == JsonValueKind.String)
                {
                    colorHex = ChatEmbedSanitizer.NormalizeColorHex(colorEl.GetString());
                }
            }

            DateTime? timestamp = null;
            var tsRaw = GetString(item, "timestamp");
            if (!string.IsNullOrWhiteSpace(tsRaw) &&
                DateTime.TryParse(tsRaw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var parsedTs))
            {
                timestamp = parsedTs;
            }

            ChatEmbedAuthor? author = null;
            if (item.TryGetProperty("author", out var authorEl) && authorEl.ValueKind == JsonValueKind.Object)
            {
                var name = GetString(authorEl, "name");
                if (!string.IsNullOrWhiteSpace(name))
                {
                    author = new ChatEmbedAuthor
                    {
                        Name = name,
                        Url = GetString(authorEl, "url"),
                        IconUrl = GetString(authorEl, "icon_url")
                    };
                }
            }

            ChatEmbedFooter? footer = null;
            if (item.TryGetProperty("footer", out var footerEl) && footerEl.ValueKind == JsonValueKind.Object)
            {
                var text = GetString(footerEl, "text");
                if (!string.IsNullOrWhiteSpace(text))
                {
                    footer = new ChatEmbedFooter
                    {
                        Text = text,
                        IconUrl = GetString(footerEl, "icon_url")
                    };
                }
            }

            var fields = new List<ChatEmbedField>();
            if (item.TryGetProperty("fields", out var fieldsEl) && fieldsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in fieldsEl.EnumerateArray())
                {
                    if (fields.Count >= MaxPreSanitizeFieldsPerEmbed) break;
                    if (f.ValueKind != JsonValueKind.Object) continue;
                    fields.Add(new ChatEmbedField
                    {
                        Name = GetString(f, "name") ?? string.Empty,
                        Value = GetString(f, "value") ?? string.Empty,
                        Inline = f.TryGetProperty("inline", out var inl) && inl.ValueKind == JsonValueKind.True
                    });
                }
            }

            string? thumbnailUrl = item.TryGetProperty("thumbnail", out var thumbEl) && thumbEl.ValueKind == JsonValueKind.Object
                ? GetString(thumbEl, "url")
                : null;
            string? imageUrl = item.TryGetProperty("image", out var imgEl) && imgEl.ValueKind == JsonValueKind.Object
                ? GetString(imgEl, "url")
                : null;

            result.Add(new ChatMessageEmbed
            {
                Title = GetString(item, "title"),
                Url = GetString(item, "url"),
                Description = GetString(item, "description"),
                ColorHex = colorHex,
                Timestamp = timestamp,
                Author = author,
                Fields = fields,
                ThumbnailUrl = thumbnailUrl,
                ImageUrl = imageUrl,
                Footer = footer
            });
        }

        return result;
    }

    private static (string? BlockText, List<ChatMessageEmbed> Embeds) ParseSlackPayload(JsonElement root)
    {
        var embeds = new List<ChatMessageEmbed>();

        // 1. Slack legacy attachments[] -> Rich embeds
        if (root.TryGetProperty("attachments", out var attEl) && attEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in attEl.EnumerateArray())
            {
                if (embeds.Count >= MaxPreSanitizeEmbeds) break;
                if (a.ValueKind != JsonValueKind.Object) continue;

                var fields = new List<ChatEmbedField>();
                if (a.TryGetProperty("fields", out var fieldsEl) && fieldsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var f in fieldsEl.EnumerateArray())
                    {
                        if (fields.Count >= MaxPreSanitizeFieldsPerEmbed) break;
                        if (f.ValueKind != JsonValueKind.Object) continue;
                        fields.Add(new ChatEmbedField
                        {
                            Name = GetString(f, "title") ?? string.Empty,
                            Value = GetString(f, "value") ?? string.Empty,
                            Inline = f.TryGetProperty("short", out var s) && s.ValueKind == JsonValueKind.True
                        });
                    }
                }

                var authorName = GetString(a, "author_name");
                var footerText = GetString(a, "footer");
                DateTime? ts = null;
                if (a.TryGetProperty("ts", out var tsEl) && tsEl.ValueKind == JsonValueKind.Number && tsEl.TryGetInt64(out var unixTs))
                {
                    ts = DateTimeOffset.FromUnixTimeSeconds(unixTs).UtcDateTime;
                }

                embeds.Add(new ChatMessageEmbed
                {
                    Title = GetString(a, "title"),
                    Url = GetString(a, "title_link"),
                    Description = GetString(a, "text") ?? GetString(a, "fallback"),
                    ColorHex = ChatEmbedSanitizer.NormalizeColorHex(GetString(a, "color")),
                    Timestamp = ts,
                    Author = !string.IsNullOrWhiteSpace(authorName)
                        ? new ChatEmbedAuthor { Name = authorName, Url = GetString(a, "author_link"), IconUrl = GetString(a, "author_icon") }
                        : null,
                    Fields = fields,
                    ThumbnailUrl = GetString(a, "thumb_url"),
                    ImageUrl = GetString(a, "image_url"),
                    Footer = !string.IsNullOrWhiteSpace(footerText)
                        ? new ChatEmbedFooter { Text = footerText, IconUrl = GetString(a, "footer_icon") }
                        : null
                });
            }
        }

        // 2. Slack Block Kit blocks[] -> Markdown text (blank-line separated so '---' renders as <hr>, never a Setext <h2>)
        var blockChunks = new List<string>();
        if (root.TryGetProperty("blocks", out var blocksEl) && blocksEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var b in blocksEl.EnumerateArray())
            {
                if (b.ValueKind != JsonValueKind.Object) continue;
                var type = GetString(b, "type");
                if (type == "header" && b.TryGetProperty("text", out var ht))
                {
                    var t = GetString(ht, "text");
                    if (!string.IsNullOrWhiteSpace(t)) blockChunks.Add($"### {t.Trim()}");
                }
                else if (type == "section")
                {
                    var sectionLines = new List<string>();
                    if (b.TryGetProperty("text", out var st))
                    {
                        var t = GetString(st, "text");
                        if (!string.IsNullOrWhiteSpace(t)) sectionLines.Add(t.Trim());
                    }
                    if (b.TryGetProperty("fields", out var sf) && sf.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var f in sf.EnumerateArray())
                        {
                            var ft = GetString(f, "text");
                            if (!string.IsNullOrWhiteSpace(ft)) sectionLines.Add(ft.Trim());
                        }
                    }
                    if (sectionLines.Count > 0) blockChunks.Add(string.Join("\n", sectionLines));
                }
                else if (type == "context" && b.TryGetProperty("elements", out var ce) && ce.ValueKind == JsonValueKind.Array)
                {
                    var parts = new List<string>();
                    foreach (var el in ce.EnumerateArray())
                    {
                        var et = GetString(el, "text");
                        if (!string.IsNullOrWhiteSpace(et)) parts.Add(et.Trim());
                    }
                    if (parts.Count > 0) blockChunks.Add($"*{string.Join(" · ", parts)}*");
                }
                else if (type == "divider")
                {
                    blockChunks.Add("---");
                }
            }
        }

        return (blockChunks.Count > 0 ? string.Join("\n\n", blockChunks) : null, embeds);
    }

    private static (string? SenderName, string? SenderAvatar, ChatMessageEmbed Embed) BuildGitEventEmbed(string eventName, JsonElement root)
    {
        var repoName = root.TryGetProperty("repository", out var repoEl) && repoEl.ValueKind == JsonValueKind.Object
            ? GetString(repoEl, "full_name") ?? GetString(repoEl, "name") ?? "repository"
            : "repository";
        var repoUrl = root.TryGetProperty("repository", out var repoEl2) && repoEl2.ValueKind == JsonValueKind.Object
            ? GetString(repoEl2, "html_url")
            : null;

        string? actorLogin = null;
        string? actorAvatar = null;
        if (root.TryGetProperty("sender", out var senderEl) && senderEl.ValueKind == JsonValueKind.Object)
        {
            actorLogin = GetString(senderEl, "login") ?? GetString(senderEl, "username");
            actorAvatar = GetString(senderEl, "avatar_url");
        }

        var author = !string.IsNullOrWhiteSpace(actorLogin)
            ? new ChatEmbedAuthor { Name = actorLogin, IconUrl = actorAvatar }
            : null;

        switch (eventName.ToLowerInvariant())
        {
            case "ping":
                return (actorLogin, actorAvatar, new ChatMessageEmbed
                {
                    Title = $"[{repoName}] Webhook Connected",
                    Url = repoUrl,
                    Description = GetString(root, "zen") ?? "Git webhook ping received.",
                    ColorHex = "#2eb886",
                    Author = author,
                    Timestamp = DateTime.UtcNow
                });

            case "push":
            {
                var refName = (GetString(root, "ref") ?? string.Empty).Replace("refs/heads/", "", StringComparison.Ordinal);
                var compareUrl = GetString(root, "compare") ?? repoUrl;
                var lines = new List<string>();
                int commitCount = 0;
                if (root.TryGetProperty("commits", out var commitsEl) && commitsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in commitsEl.EnumerateArray())
                    {
                        commitCount++;
                        if (lines.Count >= 5) continue;
                        var sha = (GetString(c, "id") ?? "") is var s && s.Length > 7 ? s[..7] : s;
                        var msg = (GetString(c, "message") ?? "").Split('\n')[0];
                        var url = GetString(c, "url");
                        lines.Add(!string.IsNullOrWhiteSpace(url) ? $"[`{sha}`]({url}) {msg}" : $"`{sha}` {msg}");
                    }
                }
                if (commitCount > 5) lines.Add($"*...and {commitCount - 5} more commits*");

                return (actorLogin, actorAvatar, new ChatMessageEmbed
                {
                    Title = $"[{repoName}:{refName}] {commitCount} new commit{(commitCount == 1 ? "" : "s")}",
                    Url = compareUrl,
                    Description = lines.Count > 0 ? string.Join("\n", lines) : "Branch updated.",
                    ColorHex = "#5865f2",
                    Author = author,
                    Timestamp = DateTime.UtcNow
                });
            }

            case "pull_request":
            {
                var action = GetString(root, "action") ?? "updated";
                var pr = root.TryGetProperty("pull_request", out var prEl) && prEl.ValueKind == JsonValueKind.Object ? prEl : default;
                var title = pr.ValueKind == JsonValueKind.Object ? GetString(pr, "title") : null;
                var number = pr.ValueKind == JsonValueKind.Object && pr.TryGetProperty("number", out var nEl) ? nEl.ToString() : "";
                var url = pr.ValueKind == JsonValueKind.Object ? GetString(pr, "html_url") : repoUrl;
                var body = pr.ValueKind == JsonValueKind.Object ? GetString(pr, "body") : null;
                var merged = pr.ValueKind == JsonValueKind.Object && pr.TryGetProperty("merged", out var mEl) && mEl.ValueKind == JsonValueKind.True;
                if (action == "closed" && merged) action = "merged";

                return (actorLogin, actorAvatar, new ChatMessageEmbed
                {
                    Title = $"[{repoName}] PR #{number} {action}: {title}",
                    Url = url,
                    Description = body != null && body.Length > 400 ? body[..400] + "..." : body,
                    ColorHex = action == "merged" ? "#8957e5" : action == "closed" ? "#da3633" : "#238636",
                    Author = author,
                    Timestamp = DateTime.UtcNow
                });
            }

            case "issues":
            {
                var action = GetString(root, "action") ?? "updated";
                var issue = root.TryGetProperty("issue", out var iEl) && iEl.ValueKind == JsonValueKind.Object ? iEl : default;
                var title = issue.ValueKind == JsonValueKind.Object ? GetString(issue, "title") : null;
                var number = issue.ValueKind == JsonValueKind.Object && issue.TryGetProperty("number", out var nEl) ? nEl.ToString() : "";
                var url = issue.ValueKind == JsonValueKind.Object ? GetString(issue, "html_url") : repoUrl;
                return (actorLogin, actorAvatar, new ChatMessageEmbed
                {
                    Title = $"[{repoName}] Issue #{number} {action}: {title}",
                    Url = url,
                    ColorHex = action == "closed" ? "#8957e5" : "#e3b341",
                    Author = author,
                    Timestamp = DateTime.UtcNow
                });
            }

            case "release":
            {
                var action = GetString(root, "action") ?? "published";
                var rel = root.TryGetProperty("release", out var rEl) && rEl.ValueKind == JsonValueKind.Object ? rEl : default;
                var tag = rel.ValueKind == JsonValueKind.Object ? GetString(rel, "tag_name") : "";
                var name = rel.ValueKind == JsonValueKind.Object ? GetString(rel, "name") ?? tag : tag;
                var url = rel.ValueKind == JsonValueKind.Object ? GetString(rel, "html_url") : repoUrl;
                var body = rel.ValueKind == JsonValueKind.Object ? GetString(rel, "body") : null;
                return (actorLogin, actorAvatar, new ChatMessageEmbed
                {
                    Title = $"[{repoName}] Release {action}: {name}",
                    Url = url,
                    Description = body != null && body.Length > 500 ? body[..500] + "..." : body,
                    ColorHex = "#2eb886",
                    Author = author,
                    Timestamp = DateTime.UtcNow
                });
            }

            default:
            {
                var action = GetString(root, "action");
                return (actorLogin, actorAvatar, new ChatMessageEmbed
                {
                    Title = $"[{repoName}] {eventName}{(string.IsNullOrWhiteSpace(action) ? "" : $" ({action})")}",
                    Url = repoUrl,
                    ColorHex = "#5c6bc0",
                    Author = author,
                    Timestamp = DateTime.UtcNow
                });
            }
        }
    }

    private static async Task<(string Text, bool TooLarge)> ReadBoundedUtf8Async(
        System.IO.Stream stream,
        int maxBytes,
        CancellationToken ct)
    {
        using var ms = new System.IO.MemoryStream();
        var buffer = new byte[16 * 1024];
        int totalRead = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
        {
            totalRead += read;
            if (totalRead > maxBytes)
            {
                return (string.Empty, true);
            }
            ms.Write(buffer, 0, read);
        }

        return (Encoding.UTF8.GetString(ms.ToArray()), false);
    }

    private static string? GetString(JsonElement el, string propName) =>
        el.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
}

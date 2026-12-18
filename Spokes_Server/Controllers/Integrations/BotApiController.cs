using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Communication.Integrations;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Communication.Integrations;

namespace Spokes_Server.Controllers.Integrations;

public sealed class NativeBotSendMessageRequest
{
    public string? Content { get; set; }
    public string? ReplyToId { get; set; }
    public List<ChatMessageEmbed>? Embeds { get; set; }
    public List<ChatAttachment>? Attachments { get; set; }
}

public sealed class NativeBotEditMessageRequest
{
    public string? Content { get; set; }
    public List<ChatMessageEmbed>? Embeds { get; set; }
}

public sealed class NativeBotReactionRequest
{
    public string Emoji { get; set; } = string.Empty;
}

public sealed class NativeBotTypingRequest
{
    public bool Typing { get; set; } = true;
}

/// <summary>
/// First-party Native Spokes Bot REST + Server-Sent Events API (<c>/spokesapi/v1/bots/*</c>).
/// </summary>
[ApiController]
[Authorize(Policy = IntegrationAuthConstants.BotPolicy)]
[Route("spokesapi/v1/bots")]
public class BotApiController : ControllerBase
{
    private readonly CompanyProfileRepository _companyProfile;
    private readonly BotIntegrationRepository _bots;
    private readonly IntegrationChatService _integrationChat;
    private readonly IntegrationManagementService _management;
    private readonly IntegrationEventBus _eventBus;

    public BotApiController(
        CompanyProfileRepository companyProfile,
        BotIntegrationRepository bots,
        IntegrationChatService integrationChat,
        IntegrationManagementService management,
        IntegrationEventBus eventBus)
    {
        _companyProfile = companyProfile;
        _bots = bots;
        _integrationChat = integrationChat;
        _management = management;
        _eventBus = eventBus;
    }

    [HttpGet("me")]
    public IActionResult GetMe()
    {
        if (!TryGetBot(out var bot, out var err)) return err!;
        return Ok(new
        {
            bot!.Id,
            bot.Handle,
            bot.DisplayName,
            bot.Description,
            bot.ProfileColor,
            bot.AllowDirectMessages,
            bot.Scopes,
            matrixUserId = _management.FormatMatrixBotUserId(bot.Handle, $"{Request.Scheme}://{Request.Host}")
        });
    }

    [HttpGet("channels")]
    public IActionResult GetChannels()
    {
        if (!TryGetBot(out var bot, out var err)) return err!;
        var origin = $"{Request.Scheme}://{Request.Host}";
        var channels = _integrationChat.GetAccessibleChannelsForBot(bot!)
            .Select(c => new
            {
                c.Id,
                c.Name,
                c.ChannelType,
                c.IsBotDirectChannel,
                matrixRoomId = _management.FormatMatrixRoomId(c.Id, origin)
            })
            .ToList();
        return Ok(channels);
    }

    [HttpGet("channels/{channelId}/messages")]
    public IActionResult GetMessages(string channelId, [FromQuery] int limit = 50, [FromQuery] string? before = null)
    {
        if (!TryGetBot(out var bot, out var err)) return err!;
        if (!_integrationChat.CanBotAccessChannel(bot!, channelId, out _))
        {
            return Forbid();
        }

        var messages = _integrationChat.GetChannelMessagesForBot(bot!, channelId, limit, before)
            .Select(ToMessageDto)
            .ToList();
        return Ok(messages);
    }

    [HttpPost("channels/{channelId}/messages")]
    public async Task<IActionResult> SendMessage(string channelId, [FromBody] NativeBotSendMessageRequest request, CancellationToken ct = default)
    {
        if (!TryGetBot(out var bot, out var err)) return err!;
        if (!CheckRateLimit(bot!, out var rateErr)) return rateErr!;

        var result = await _integrationChat.SendBotMessageAsync(
            bot!,
            channelId,
            request?.Content,
            request?.Embeds,
            request?.Attachments,
            request?.ReplyToId,
            ct);

        if (!result.IsSuccess || result.Value == null)
        {
            return MapError(result.Code, result.ErrorMessage);
        }

        return Ok(ToMessageDto(result.Value));
    }

    [HttpPatch("channels/{channelId}/messages/{messageId}")]
    public async Task<IActionResult> EditMessage(string channelId, string messageId, [FromBody] NativeBotEditMessageRequest request, CancellationToken ct = default)
    {
        if (!TryGetBot(out var bot, out var err)) return err!;
        if (!CheckRateLimit(bot!, out var rateErr)) return rateErr!;

        var result = await _integrationChat.EditIntegrationMessageAsync(
            IntegrationIdentityHelper.ToBotSenderId(bot!.Id),
            channelId,
            messageId,
            request?.Content,
            request?.Embeds,
            ct);

        if (!result.IsSuccess || result.Value == null)
        {
            return MapError(result.Code, result.ErrorMessage);
        }

        return Ok(ToMessageDto(result.Value));
    }

    [HttpDelete("channels/{channelId}/messages/{messageId}")]
    public async Task<IActionResult> DeleteMessage(string channelId, string messageId)
    {
        if (!TryGetBot(out var bot, out var err)) return err!;
        if (!CheckRateLimit(bot!, out var rateErr)) return rateErr!;

        var result = await _integrationChat.DeleteIntegrationMessageAsync(
            IntegrationIdentityHelper.ToBotSenderId(bot!.Id),
            channelId,
            messageId);

        if (!result.IsSuccess) return MapError(result.Code, result.ErrorMessage);
        return NoContent();
    }

    [HttpPut("channels/{channelId}/messages/{messageId}/reactions")]
    public async Task<IActionResult> AddReaction(string channelId, string messageId, [FromBody] NativeBotReactionRequest request)
    {
        if (!TryGetBot(out var bot, out var err)) return err!;
        if (!CheckRateLimit(bot!, out var rateErr)) return rateErr!;

        var result = await _integrationChat.SetBotReactionAsync(bot!, channelId, messageId, request?.Emoji ?? string.Empty, add: true);
        if (!result.IsSuccess) return MapError(result.Code, result.ErrorMessage);
        return NoContent();
    }

    [HttpDelete("channels/{channelId}/messages/{messageId}/reactions")]
    public async Task<IActionResult> RemoveReaction(string channelId, string messageId, [FromQuery] string emoji)
    {
        if (!TryGetBot(out var bot, out var err)) return err!;
        if (!CheckRateLimit(bot!, out var rateErr)) return rateErr!;

        var result = await _integrationChat.SetBotReactionAsync(bot!, channelId, messageId, emoji ?? string.Empty, add: false);
        if (!result.IsSuccess) return MapError(result.Code, result.ErrorMessage);
        return NoContent();
    }

    [HttpPost("channels/{channelId}/typing")]
    public IActionResult SetTyping(string channelId, [FromBody] NativeBotTypingRequest? request)
    {
        if (!TryGetBot(out var bot, out var err)) return err!;
        if (!CheckRateLimit(bot!, out var rateErr)) return rateErr!;

        var result = _integrationChat.SetBotTyping(bot!, channelId, request?.Typing ?? true);
        if (!result.IsSuccess) return MapError(result.Code, result.ErrorMessage);
        return NoContent();
    }

    [HttpPost("channels/{channelId}/attachments")]
    [RequestSizeLimit(50_000_000)]
    public async Task<IActionResult> UploadAttachment(string channelId, IFormFile file, CancellationToken ct = default)
    {
        if (!TryGetBot(out var bot, out var err)) return err!;
        if (!CheckRateLimit(bot!, out var rateErr)) return rateErr!;
        if (!bot!.HasScope(IntegrationScopes.FilesUpload) || !_integrationChat.CanBotAccessChannel(bot, channelId, out _))
        {
            return Forbid();
        }
        if (file == null || file.Length == 0)
        {
            return BadRequest(new { error = "File is required." });
        }

        await using var stream = file.OpenReadStream();
        var result = await _integrationChat.UploadAttachmentForChannelAsync(channelId, stream, file.FileName, file.ContentType, ct);
        if (!result.IsSuccess || result.Value == null) return MapError(result.Code, result.ErrorMessage);
        return Ok(result.Value);
    }

    [HttpPost("dm/{employeeId}")]
    public IActionResult OpenDirectMessage(string employeeId)
    {
        if (!TryGetBot(out var bot, out var err)) return err!;
        var result = _integrationChat.GetOrCreateBotDirectChannel(bot!, employeeId);
        if (!result.IsSuccess || result.Value == null) return MapError(result.Code, result.ErrorMessage);
        return Ok(new
        {
            result.Value.Id,
            result.Value.Name,
            matrixRoomId = _management.FormatMatrixRoomId(result.Value.Id, $"{Request.Scheme}://{Request.Host}")
        });
    }

    [HttpGet("events")]
    public async Task StreamEvents(CancellationToken ct = default)
    {
        if (!TryGetBot(out var bot, out var err))
        {
            await err!.ExecuteResultAsync(ControllerContext);
            return;
        }

        if (!bot!.HasScope(IntegrationScopes.ChatRead))
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        long sinceSeq = 0;
        var lastEventHeader = Request.Headers["Last-Event-ID"].FirstOrDefault() ?? Request.Query["since"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(lastEventHeader))
        {
            long.TryParse(lastEventHeader.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out sinceSeq);
        }

        var botId = bot.Id;
        var botSenderId = IntegrationIdentityHelper.ToBotSenderId(botId);
        var presentedTokenHash = HttpContext.Items.TryGetValue(IntegrationAuthConstants.ItemBotTokenHash, out var hashObj) && hashObj is string h && !string.IsNullOrWhiteSpace(h)
            ? h
            : bot.TokenHash;

        bool TryResolveLiveAuthorizedBot(out BotIntegration? liveBot)
        {
            liveBot = null;
            var cfg = _companyProfile.Get().Integrations;
            if (!cfg.Enabled || !cfg.EnableNativeBotApi) return false;

            var candidate = _bots.GetById(botId);
            if (candidate == null ||
                !candidate.IsEnabled ||
                !candidate.HasScope(IntegrationScopes.ChatRead) ||
                (!string.IsNullOrWhiteSpace(presentedTokenHash) &&
                 !string.Equals(candidate.TokenHash, presentedTokenHash, StringComparison.Ordinal)))
            {
                return false;
            }

            liveBot = candidate;
            return true;
        }

        bool FilterForLiveBot(BotIntegration liveBot, IntegrationEventEnvelope ev)
        {
            if (!_integrationChat.CanBotAccessChannel(liveBot, ev.ChannelId, out _)) return false;
            if (string.Equals(ev.ActorId, botSenderId, StringComparison.Ordinal)) return false;
            if (ev.IsActorBotOrWebhook && !liveBot.ReceiveOtherBotMessages) return false;
            return true;
        }

        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";

        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var (subId, backlog, reader, revocationToken) = _eventBus.SubscribeForBot(
            sinceSeq,
            ev => TryResolveLiveAuthorizedBot(out var liveBot) && liveBot != null && FilterForLiveBot(liveBot, ev),
            botId,
            presentedTokenHash);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, revocationToken);
        var streamToken = linkedCts.Token;
        try
        {
            await Response.WriteAsync($": connected seq={_eventBus.CurrentSequence}\n\n", streamToken);
            await Response.Body.FlushAsync(streamToken);

            foreach (var ev in backlog)
            {
                if (!TryResolveLiveAuthorizedBot(out var liveBot) || liveBot == null)
                {
                    return;
                }
                if (FilterForLiveBot(liveBot, ev))
                {
                    await WriteSseEventAsync(ev, jsonOptions, streamToken);
                }
            }

            while (!streamToken.IsCancellationRequested)
            {
                using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(streamToken);
                heartbeatCts.CancelAfter(TimeSpan.FromSeconds(20));

                try
                {
                    if (!await reader.WaitToReadAsync(heartbeatCts.Token)) break;
                    while (reader.TryRead(out var ev))
                    {
                        if (!TryResolveLiveAuthorizedBot(out var liveBot) || liveBot == null)
                        {
                            return;
                        }
                        if (FilterForLiveBot(liveBot, ev))
                        {
                            await WriteSseEventAsync(ev, jsonOptions, streamToken);
                        }
                    }
                }
                catch (OperationCanceledException) when (!streamToken.IsCancellationRequested)
                {
                    if (!TryResolveLiveAuthorizedBot(out _))
                    {
                        return;
                    }
                    await Response.WriteAsync(": ping\n\n", streamToken);
                    await Response.Body.FlushAsync(streamToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Client disconnected or bot stream revoked cleanly
        }
        finally
        {
            _eventBus.UnsubscribeStream(subId);
        }
    }

    private async Task WriteSseEventAsync(IntegrationEventEnvelope ev, JsonSerializerOptions options, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            ev.SequenceId,
            ev.EventType,
            ev.ChannelId,
            ev.ActorId,
            ev.ActorDisplayName,
            ev.OccurredAtUtc,
            message = ev.Message != null ? ToMessageDto(ev.Message) : null,
            ev.MessageId,
            ev.ReactionEmoji,
            ev.CustomPayload
        }, options);

        await Response.WriteAsync($"id: {ev.SequenceId}\nevent: {ev.EventType}\ndata: {payload}\n\n", ct);
        await Response.Body.FlushAsync(ct);
    }

    private bool TryGetBot(out BotIntegration? bot, out IActionResult? error)
    {
        bot = null;
        error = null;
        var cfg = _companyProfile.Get().Integrations;
        if (!cfg.Enabled || !cfg.EnableNativeBotApi)
        {
            error = StatusCode(StatusCodes.Status403Forbidden, new { error = "Native Bot API is disabled on this server." });
            return false;
        }

        var botId = User.FindFirst(IntegrationAuthConstants.ClaimBotId)?.Value;
        bot = string.IsNullOrWhiteSpace(botId) ? null : _bots.GetById(botId);
        if (bot == null || !bot.IsEnabled)
        {
            error = Unauthorized(new { error = "Bot account not found or disabled." });
            return false;
        }

        return true;
    }

    private bool CheckRateLimit(BotIntegration bot, out IActionResult? error)
    {
        error = null;
        var rate = _integrationChat.CheckBotRateLimit(bot);
        Response.Headers["X-RateLimit-Limit"] = rate.Limit.ToString(CultureInfo.InvariantCulture);
        Response.Headers["X-RateLimit-Remaining"] = rate.Remaining.ToString(CultureInfo.InvariantCulture);
        if (!rate.Allowed)
        {
            Response.Headers["Retry-After"] = rate.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            error = StatusCode(StatusCodes.Status429TooManyRequests, new { error = "Rate limit exceeded.", retryAfterSeconds = rate.RetryAfterSeconds });
            return false;
        }
        return true;
    }

    private IActionResult MapError(string? code, string? message) => code switch
    {
        "NOT_FOUND" => NotFound(new { error = message, code }),
        "FORBIDDEN" or "ENCRYPTED_CHANNEL" or "MODERATION_BLOCKED" => StatusCode(StatusCodes.Status403Forbidden, new { error = message, code }),
        "EMPTY_MESSAGE" or "INVALID_EMOJI" or "EMPTY_FILE" => BadRequest(new { error = message, code }),
        "PAYLOAD_TOO_LARGE" => StatusCode(StatusCodes.Status413PayloadTooLarge, new { error = message, code }),
        _ => StatusCode(StatusCodes.Status500InternalServerError, new { error = message, code })
    };

    private static object ToMessageDto(ChatMessage m) => new
    {
        m.Id,
        m.ChannelId,
        m.SenderId,
        senderName = m.IntegrationSenderName ?? m.GuestSenderName,
        m.IsBotMessage,
        m.IsWebhookMessage,
        m.Content,
        m.ReplyToId,
        m.SentAt,
        m.EditedAt,
        m.Embeds,
        m.MentionedUserIds,
        m.MentionedBotIds,
        m.Reactions,
        attachments = m.Attachments.Select(a => new { a.Id, a.FileName, a.ContentType, a.FileSizeBytes })
    };
}

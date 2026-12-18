using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Communication.Integrations;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Communication.Integrations;
using Spokes_Server.Core.Services.Storage;

namespace Spokes_Server.Controllers.Integrations;

/// <summary>
/// Scoped Matrix Client-Server v3 (plus r0 aliases) Bot Profile adapter.
/// Enables self-hosted Matrix bots (Arr-Bot, Home Assistant, n8n, matrix-nio, maubot, simplematrixbotlib)
/// to connect directly to Spokes simply by setting <c>HOMESERVER_URL</c>.
/// </summary>
[ApiController]
public partial class MatrixClientController : ControllerBase
{
    private readonly CompanyProfileRepository _companyProfile;
    private readonly BotIntegrationRepository _bots;
    private readonly EmployeeRepository _employees;
    private readonly IntegrationManagementService _management;
    private readonly IntegrationChatService _integrationChat;
    private readonly IntegrationEventBus _eventBus;
    private readonly MatrixMediaStagingService _mediaStaging;
    private readonly IFileService _fileService;
    private readonly IChatAuthorizationService? _chatAuth;

    public MatrixClientController(
        CompanyProfileRepository companyProfile,
        BotIntegrationRepository bots,
        EmployeeRepository employees,
        IntegrationManagementService management,
        IntegrationChatService integrationChat,
        IntegrationEventBus eventBus,
        MatrixMediaStagingService mediaStaging,
        IFileService fileService,
        IChatAuthorizationService? chatAuth = null)
    {
        _companyProfile = companyProfile;
        _bots = bots;
        _employees = employees;
        _management = management;
        _integrationChat = integrationChat;
        _eventBus = eventBus;
        _mediaStaging = mediaStaging;
        _fileService = fileService;
        _chatAuth = chatAuth;
    }

    // ───────────────────────── Discovery & Login (Unauthenticated) ─────────────────────────

    [AllowAnonymous]
    [HttpGet("/.well-known/matrix/client")]
    public IActionResult GetWellKnown()
    {
        if (!IsMatrixEnabled()) return MatrixError(StatusCodes.Status403Forbidden, "M_FORBIDDEN", "Matrix Bot API is disabled.");
        var baseUrl = _management.ResolveServerBaseUrl(GetRequestOrigin());
        return Ok(new Dictionary<string, object>
        {
            ["m.homeserver"] = new Dictionary<string, string> { ["base_url"] = baseUrl }
        });
    }

    [AllowAnonymous]
    [HttpGet("/_matrix/client/versions")]
    public IActionResult GetVersions()
    {
        if (!IsMatrixEnabled()) return MatrixError(StatusCodes.Status403Forbidden, "M_FORBIDDEN", "Matrix Bot API is disabled.");
        return Ok(new
        {
            versions = new[] { "r0.6.1", "v1.1", "v1.6", "v1.11" },
            unstable_features = new Dictionary<string, bool>()
        });
    }

    [AllowAnonymous]
    [HttpGet("/_matrix/client/v3/login")]
    [HttpGet("/_matrix/client/r0/login")]
    public IActionResult GetLoginFlows()
    {
        if (!IsMatrixEnabled()) return MatrixError(StatusCodes.Status403Forbidden, "M_FORBIDDEN", "Matrix Bot API is disabled.");
        return Ok(new
        {
            flows = new[] { new { type = "m.login.password" } }
        });
    }

    [AllowAnonymous]
    [HttpPost("/_matrix/client/v3/login")]
    [HttpPost("/_matrix/client/r0/login")]
    public IActionResult Login([FromBody] JsonElement body)
    {
        if (!IsMatrixEnabled()) return MatrixError(StatusCodes.Status403Forbidden, "M_FORBIDDEN", "Matrix Bot API is disabled.");

        var clientIp = HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? "__unknown__";
        var loginRate = _integrationChat.CheckIpRateLimit($"matrix-login:{clientIp}", 20);
        if (!loginRate.Allowed)
        {
            return MatrixError(StatusCodes.Status429TooManyRequests, "M_LIMIT_EXCEEDED", "Too many login attempts.", loginRate.RetryAfterSeconds * 1000);
        }

        var type = GetString(body, "type");
        if (!string.Equals(type, "m.login.password", StringComparison.Ordinal))
        {
            return MatrixError(StatusCodes.Status400BadRequest, "M_UNKNOWN", "Only m.login.password is supported for bot login.");
        }

        string? user = GetString(body, "user");
        if (string.IsNullOrWhiteSpace(user) && body.TryGetProperty("identifier", out var idEl) && idEl.ValueKind == JsonValueKind.Object)
        {
            user = GetString(idEl, "user");
        }

        var password = GetString(body, "password");
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(password))
        {
            return MatrixError(StatusCodes.Status400BadRequest, "M_BAD_JSON", "user and password (bot access token) are required.");
        }

        var bot = _management.ValidateBotCredentials(user, password);
        if (bot == null)
        {
            return MatrixError(StatusCodes.Status403Forbidden, "M_FORBIDDEN", "Invalid bot handle or access token.");
        }

        var serverName = _management.ResolveMatrixServerName(GetRequestOrigin());
        return Ok(new
        {
            user_id = _management.FormatMatrixBotUserId(bot.Handle, GetRequestOrigin()),
            access_token = password.Trim(),
            home_server = serverName,
            device_id = $"SPOKES_BOT_{bot.Id[..Math.Min(8, bot.Id.Length)].ToUpperInvariant()}"
        });
    }

    // ───────────────────────── Authenticated Bot Identity & Sync ─────────────────────────

    [Authorize(Policy = IntegrationAuthConstants.BotPolicy)]
    [HttpGet("/_matrix/client/v3/account/whoami")]
    [HttpGet("/_matrix/client/r0/account/whoami")]
    public IActionResult WhoAmI()
    {
        if (!TryGetAuthorizedBot(out var bot, out var err)) return err!;
        return Ok(new
        {
            user_id = _management.FormatMatrixBotUserId(bot!.Handle, GetRequestOrigin()),
            device_id = $"SPOKES_BOT_{bot.Id[..Math.Min(8, bot.Id.Length)].ToUpperInvariant()}",
            is_guest = false
        });
    }

    [Authorize(Policy = IntegrationAuthConstants.BotPolicy)]
    [HttpGet("/_matrix/client/v3/sync")]
    [HttpGet("/_matrix/client/r0/sync")]
    public async Task<IActionResult> Sync(
        [FromQuery] string? since = null,
        [FromQuery] int timeout = 0,
        CancellationToken ct = default)
    {
        if (!TryGetAuthorizedBot(out var bot, out var err)) return err!;
        if (!bot!.HasScope(IntegrationScopes.ChatRead))
        {
            return MatrixError(StatusCodes.Status403Forbidden, "M_FORBIDDEN", "Bot lacks chat:read scope.");
        }

        var origin = GetRequestOrigin();
        var botSenderId = IntegrationIdentityHelper.ToBotSenderId(bot.Id);
        var accessibleChannels = _integrationChat.GetAccessibleChannelsForBot(bot);
        var accessibleIds = accessibleChannels.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);

        // Initial sync (no valid since token)
        if (!TryParseSinceToken(since, out var sinceSeq))
        {
            var currentSeq = _eventBus.CurrentSequence;
            var joinedRooms = new Dictionary<string, object>();

            foreach (var ch in accessibleChannels)
            {
                var roomId = _management.FormatMatrixRoomId(ch.Id, origin);
                var recent = _integrationChat.GetChannelMessagesForBot(bot, ch.Id, limit: 20);
                var timelineEvents = recent.Select(m => ToMatrixMessageEvent(m, origin)).ToList();

                joinedRooms[roomId] = new
                {
                    state = new { events = BuildRoomStateEvents(ch, bot, origin) },
                    timeline = new
                    {
                        events = timelineEvents,
                        limited = false,
                        prev_batch = $"s{currentSeq}"
                    },
                    ephemeral = new { events = Array.Empty<object>() },
                    account_data = new { events = Array.Empty<object>() }
                };
            }

            return Ok(new
            {
                next_batch = $"s{currentSeq}",
                rooms = new
                {
                    join = joinedRooms,
                    invite = new Dictionary<string, object>(),
                    leave = new Dictionary<string, object>()
                }
            });
        }

        // Incremental sync with long-polling
        var clampedTimeout = TimeSpan.FromMilliseconds(Math.Clamp(timeout, 0, 30000));
        bool EventFilter(IntegrationEventEnvelope ev)
        {
            if (!accessibleIds.Contains(ev.ChannelId)) return false;
            if (string.Equals(ev.ActorId, botSenderId, StringComparison.Ordinal)) return false;
            if (ev.IsActorBotOrWebhook && !bot.ReceiveOtherBotMessages) return false;
            return ev.EventType is IntegrationEventTypes.MessageCreated
                or IntegrationEventTypes.MessageEdited
                or IntegrationEventTypes.MessageDeleted
                or IntegrationEventTypes.ReactionAdded;
        }

        var (events, nextSeq) = await _eventBus.WaitForEventsAsync(sinceSeq, EventFilter, clampedTimeout, ct);
        var joinDelta = new Dictionary<string, object>();

        foreach (var group in events.GroupBy(e => e.ChannelId))
        {
            var roomId = _management.FormatMatrixRoomId(group.Key, origin);
            var timeline = new List<object>();

            foreach (var ev in group)
            {
                var matrixEv = ToMatrixEventFromEnvelope(ev, origin);
                if (matrixEv != null) timeline.Add(matrixEv);
            }

            if (timeline.Count > 0)
            {
                joinDelta[roomId] = new
                {
                    state = new { events = Array.Empty<object>() },
                    timeline = new
                    {
                        events = timeline,
                        limited = false,
                        prev_batch = $"s{sinceSeq}"
                    },
                    ephemeral = new { events = Array.Empty<object>() },
                    account_data = new { events = Array.Empty<object>() }
                };
            }
        }

        return Ok(new
        {
            next_batch = $"s{nextSeq}",
            rooms = new
            {
                join = joinDelta,
                invite = new Dictionary<string, object>(),
                leave = new Dictionary<string, object>()
            }
        });
    }

    // ───────────────────────── Rooms, State & History ─────────────────────────

    [Authorize(Policy = IntegrationAuthConstants.BotPolicy)]
    [HttpGet("/_matrix/client/v3/joined_rooms")]
    [HttpGet("/_matrix/client/r0/joined_rooms")]
    public IActionResult GetJoinedRooms()
    {
        if (!TryGetAuthorizedBot(out var bot, out var err)) return err!;
        var origin = GetRequestOrigin();
        var roomIds = _integrationChat.GetAccessibleChannelsForBot(bot!)
            .Select(c => _management.FormatMatrixRoomId(c.Id, origin))
            .ToArray();
        return Ok(new { joined_rooms = roomIds });
    }

    [Authorize(Policy = IntegrationAuthConstants.BotPolicy)]
    [HttpPost("/_matrix/client/v3/rooms/{roomId}/join")]
    [HttpPost("/_matrix/client/r0/rooms/{roomId}/join")]
    [HttpPost("/_matrix/client/v3/join/{roomId}")]
    [HttpPost("/_matrix/client/r0/join/{roomId}")]
    public IActionResult JoinRoom(string roomId)
    {
        if (!TryGetAuthorizedBot(out var bot, out var err)) return err!;
        if (!IntegrationManagementService.TryExtractChannelIdFromMatrixRoomId(roomId, out var channelId) ||
            !_integrationChat.CanBotAccessChannel(bot!, channelId, out _))
        {
            return MatrixError(StatusCodes.Status403Forbidden, "M_FORBIDDEN", "Bot is not authorized for this room. Assign the bot to this channel in Spokes.");
        }

        return Ok(new { room_id = _management.FormatMatrixRoomId(channelId, GetRequestOrigin()) });
    }

    [Authorize(Policy = IntegrationAuthConstants.BotPolicy)]
    [HttpGet("/_matrix/client/v3/rooms/{roomId}/joined_members")]
    [HttpGet("/_matrix/client/r0/rooms/{roomId}/joined_members")]
    public IActionResult GetJoinedMembers(string roomId)
    {
        if (!TryGetAuthorizedBot(out var bot, out var err)) return err!;
        if (!bot!.HasScope(IntegrationScopes.ChatRead))
        {
            return MatrixError(StatusCodes.Status403Forbidden, "M_FORBIDDEN", "Bot lacks chat:read scope.");
        }
        if (!IntegrationManagementService.TryExtractChannelIdFromMatrixRoomId(roomId, out var channelId) ||
            !_integrationChat.CanBotAccessChannel(bot, channelId, out var channel) ||
            channel == null)
        {
            return MatrixError(StatusCodes.Status403Forbidden, "M_FORBIDDEN", "Room not accessible to this bot.");
        }

        var origin = GetRequestOrigin();
        var members = new Dictionary<string, object>
        {
            [_management.FormatMatrixBotUserId(bot.Handle, origin)] = new { display_name = bot.DisplayName, avatar_url = (string?)null }
        };

        IEnumerable<Employee> authorizedMembers;
        if (_chatAuth != null)
        {
            authorizedMembers = _chatAuth.GetUsersForChannel(channel.Id)
                .Select(id => _employees.GetById(id))
                .Where(e => e is { IsActive: true, IsBanned: false, IsSystem: false })!;
        }
        else if (channel.ChannelType == ChatChannelType.Direct && channel.ParticipantIds != null)
        {
            authorizedMembers = channel.ParticipantIds
                .Select(id => _employees.GetById(id))
                .Where(e => e is { IsActive: true, IsBanned: false, IsSystem: false })!;
        }
        else
        {
            authorizedMembers = [];
        }

        foreach (var emp in authorizedMembers)
        {
            members[_management.FormatMatrixHumanUserId(emp.Id, origin)] = new
            {
                display_name = emp.FullName,
                avatar_url = (string?)null
            };
        }

        return Ok(new { joined = members });
    }

    [Authorize(Policy = IntegrationAuthConstants.BotPolicy)]
    [HttpGet("/_matrix/client/v3/rooms/{roomId}/state")]
    [HttpGet("/_matrix/client/r0/rooms/{roomId}/state")]
    public IActionResult GetRoomState(string roomId)
    {
        if (!TryGetAuthorizedBot(out var bot, out var err)) return err!;
        if (!IntegrationManagementService.TryExtractChannelIdFromMatrixRoomId(roomId, out var channelId) ||
            !_integrationChat.CanBotAccessChannel(bot!, channelId, out var channel))
        {
            return MatrixError(StatusCodes.Status403Forbidden, "M_FORBIDDEN", "Room not accessible to this bot.");
        }

        return Ok(BuildRoomStateEvents(channel!, bot!, GetRequestOrigin()));
    }

    [Authorize(Policy = IntegrationAuthConstants.BotPolicy)]
    [HttpGet("/_matrix/client/v3/rooms/{roomId}/messages")]
    [HttpGet("/_matrix/client/r0/rooms/{roomId}/messages")]
    public IActionResult GetRoomMessages(
        string roomId,
        [FromQuery] string? from = null,
        [FromQuery] int limit = 50)
    {
        if (!TryGetAuthorizedBot(out var bot, out var err)) return err!;
        if (!IntegrationManagementService.TryExtractChannelIdFromMatrixRoomId(roomId, out var channelId) ||
            !_integrationChat.CanBotAccessChannel(bot!, channelId, out _))
        {
            return MatrixError(StatusCodes.Status403Forbidden, "M_FORBIDDEN", "Room not accessible to this bot.");
        }

        string? beforeId = null;
        if (!string.IsNullOrWhiteSpace(from) && IntegrationManagementService.TryExtractMessageIdFromMatrixEventId(from, out var parsed))
        {
            beforeId = parsed;
        }

        var origin = GetRequestOrigin();
        var messages = _integrationChat.GetChannelMessagesForBot(bot!, channelId, limit, beforeId);
        var chunk = messages.AsEnumerable().Reverse().Select(m => ToMatrixMessageEvent(m, origin)).ToList();

        return Ok(new
        {
            start = from ?? string.Empty,
            end = messages.FirstOrDefault() is { } oldest ? $"${oldest.Id}" : string.Empty,
            chunk
        });
    }

    // ───────────────────────── Send, Edit, React, Redact, Typing & DM Creation ─────────────────────────

    [Authorize(Policy = IntegrationAuthConstants.BotPolicy)]
    [HttpPut("/_matrix/client/v3/rooms/{roomId}/send/{eventType}/{txnId}")]
    [HttpPut("/_matrix/client/r0/rooms/{roomId}/send/{eventType}/{txnId}")]
    public async Task<IActionResult> SendEvent(
        string roomId,
        string eventType,
        string txnId,
        [FromBody] JsonElement body,
        CancellationToken ct = default)
    {
        if (!TryGetAuthorizedBot(out var bot, out var err)) return err!;
        if (!IntegrationManagementService.TryExtractChannelIdFromMatrixRoomId(roomId, out var channelId) ||
            !_integrationChat.CanBotAccessChannel(bot!, channelId, out _))
        {
            return MatrixError(StatusCodes.Status403Forbidden, "M_FORBIDDEN", "Room not accessible to this bot.");
        }

        if (_mediaStaging.TryGetTxnEventId(bot!.Id, channelId, txnId, out var cachedEventId))
        {
            return Ok(new { event_id = cachedEventId });
        }

        var rate = _integrationChat.CheckBotRateLimit(bot);
        if (!rate.Allowed)
        {
            return MatrixError(StatusCodes.Status429TooManyRequests, "M_LIMIT_EXCEEDED", "Rate limit exceeded.", rate.RetryAfterSeconds * 1000);
        }

        if (string.Equals(eventType, "m.reaction", StringComparison.Ordinal))
        {
            if (body.TryGetProperty("m.relates_to", out var rel) && rel.ValueKind == JsonValueKind.Object)
            {
                var targetEventId = GetString(rel, "event_id");
                var key = GetString(rel, "key");
                if (IntegrationManagementService.TryExtractMessageIdFromMatrixEventId(targetEventId, out var targetMsgId) &&
                    !string.IsNullOrWhiteSpace(key))
                {
                    var reactRes = await _integrationChat.SetBotReactionAsync(bot, channelId, targetMsgId, key, add: true);
                    if (!reactRes.IsSuccess)
                    {
                        return MatrixError(StatusCodes.Status403Forbidden, "M_FORBIDDEN", reactRes.ErrorMessage ?? "Reaction failed.");
                    }
                    var reactionEventId = $"$react-{Guid.NewGuid():N}";
                    _mediaStaging.RememberTxnEventId(bot.Id, channelId, txnId, reactionEventId);
                    return Ok(new { event_id = reactionEventId });
                }
            }
            return MatrixError(StatusCodes.Status400BadRequest, "M_BAD_JSON", "Invalid m.reaction payload.");
        }

        if (!string.Equals(eventType, "m.room.message", StringComparison.Ordinal))
        {
            return MatrixError(StatusCodes.Status400BadRequest, "M_UNRECOGNIZED", $"Unsupported event type '{eventType}'.");
        }

        if (!bot.HasScope(IntegrationScopes.ChatWrite))
        {
            return MatrixError(StatusCodes.Status403Forbidden, "M_FORBIDDEN", "Bot lacks chat:write scope.");
        }

        // Check for m.replace edit relation
        if (body.TryGetProperty("m.relates_to", out var relatesEl) &&
            relatesEl.ValueKind == JsonValueKind.Object &&
            string.Equals(GetString(relatesEl, "rel_type"), "m.replace", StringComparison.Ordinal))
        {
            var targetEvent = GetString(relatesEl, "event_id");
            if (!IntegrationManagementService.TryExtractMessageIdFromMatrixEventId(targetEvent, out var targetMsgId))
            {
                return MatrixError(StatusCodes.Status400BadRequest, "M_BAD_JSON", "Invalid m.replace event_id.");
            }

            var contentSource = body.TryGetProperty("m.new_content", out var newContentEl) && newContentEl.ValueKind == JsonValueKind.Object
                ? newContentEl
                : body;
            var newText = ExtractMatrixMessageText(contentSource);

            var editRes = await _integrationChat.EditIntegrationMessageAsync(
                IntegrationIdentityHelper.ToBotSenderId(bot.Id),
                channelId,
                targetMsgId,
                newText,
                newEmbeds: null,
                ct);

            if (!editRes.IsSuccess || editRes.Value == null)
            {
                return MatrixError(StatusCodes.Status403Forbidden, "M_FORBIDDEN", editRes.ErrorMessage ?? "Edit failed.");
            }

            var editEventId = $"$edit-{editRes.Value.Id}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
            _mediaStaging.RememberTxnEventId(bot.Id, channelId, txnId, editEventId);
            return Ok(new { event_id = editEventId });
        }

        // Extract optional reply reference
        string? replyToId = null;
        if (body.TryGetProperty("m.relates_to", out var replyRel) &&
            replyRel.ValueKind == JsonValueKind.Object &&
            replyRel.TryGetProperty("m.in_reply_to", out var inReplyTo) &&
            inReplyTo.ValueKind == JsonValueKind.Object)
        {
            var parentEvId = GetString(inReplyTo, "event_id");
            if (IntegrationManagementService.TryExtractMessageIdFromMatrixEventId(parentEvId, out var parsedParent))
            {
                replyToId = parsedParent;
            }
        }

        var msgType = GetString(body, "msgtype") ?? "m.text";
        var text = ExtractMatrixMessageText(body);
        var attachments = new List<ChatAttachment>();

        if (msgType is "m.image" or "m.file" or "m.audio" or "m.video")
        {
            var mxcUrl = GetString(body, "url");
            var att = await TryMaterializeMxcMediaToChannelAsync(bot, channelId, mxcUrl, GetString(body, "body"), ct);
            if (att != null)
            {
                attachments.Add(att);
                // If body is merely the filename, don't duplicate it as noisy message text
                if (string.Equals(text?.Trim(), att.FileName, StringComparison.OrdinalIgnoreCase))
                {
                    text = string.Empty;
                }
            }
        }

        var sendRes = await _integrationChat.SendBotMessageAsync(bot, channelId, text, embeds: null, attachments, replyToId, ct);
        if (!sendRes.IsSuccess || sendRes.Value == null)
        {
            foreach (var att in attachments)
            {
                if (!string.IsNullOrWhiteSpace(att.FilePath))
                {
                    try { await _fileService.DeleteAsync(att.FilePath); } catch { }
                }
            }
            return MatrixError(StatusCodes.Status403Forbidden, "M_FORBIDDEN", sendRes.ErrorMessage ?? "Send failed.");
        }

        var eventId = $"${sendRes.Value.Id}";
        _mediaStaging.RememberTxnEventId(bot.Id, channelId, txnId, eventId);
        return Ok(new { event_id = eventId });
    }

    [Authorize(Policy = IntegrationAuthConstants.BotPolicy)]
    [HttpPut("/_matrix/client/v3/rooms/{roomId}/redact/{eventId}/{txnId}")]
    [HttpPut("/_matrix/client/r0/rooms/{roomId}/redact/{eventId}/{txnId}")]
    public async Task<IActionResult> RedactEvent(string roomId, string eventId, string txnId)
    {
        if (!TryGetAuthorizedBot(out var bot, out var err)) return err!;
        var rate = _integrationChat.CheckBotRateLimit(bot!);
        if (!rate.Allowed)
        {
            return MatrixError(StatusCodes.Status429TooManyRequests, "M_LIMIT_EXCEEDED", "Rate limit exceeded.", rate.RetryAfterSeconds * 1000);
        }
        if (!IntegrationManagementService.TryExtractChannelIdFromMatrixRoomId(roomId, out var channelId) ||
            !IntegrationManagementService.TryExtractMessageIdFromMatrixEventId(eventId, out var messageId))
        {
            return MatrixError(StatusCodes.Status400BadRequest, "M_BAD_JSON", "Invalid room or event ID.");
        }

        var delRes = await _integrationChat.DeleteIntegrationMessageAsync(
            IntegrationIdentityHelper.ToBotSenderId(bot!.Id),
            channelId,
            messageId);

        if (!delRes.IsSuccess)
        {
            return MatrixError(StatusCodes.Status403Forbidden, "M_FORBIDDEN", delRes.ErrorMessage ?? "Cannot redact message.");
        }

        return Ok(new { event_id = $"$redact-{messageId}" });
    }

    [Authorize(Policy = IntegrationAuthConstants.BotPolicy)]
    [HttpPut("/_matrix/client/v3/rooms/{roomId}/typing/{userId}")]
    [HttpPut("/_matrix/client/r0/rooms/{roomId}/typing/{userId}")]
    public IActionResult SetTyping(string roomId, string userId, [FromBody] JsonElement body)
    {
        if (!TryGetAuthorizedBot(out var bot, out var err)) return err!;
        var rate = _integrationChat.CheckBotRateLimit(bot!);
        if (!rate.Allowed)
        {
            return MatrixError(StatusCodes.Status429TooManyRequests, "M_LIMIT_EXCEEDED", "Rate limit exceeded.", rate.RetryAfterSeconds * 1000);
        }
        if (!IntegrationManagementService.TryExtractChannelIdFromMatrixRoomId(roomId, out var channelId))
        {
            return MatrixError(StatusCodes.Status403Forbidden, "M_FORBIDDEN", "Room not accessible.");
        }

        var isTyping = body.TryGetProperty("typing", out var tEl) && tEl.ValueKind == JsonValueKind.True;
        var res = _integrationChat.SetBotTyping(bot!, channelId, isTyping);
        if (!res.IsSuccess)
        {
            return MatrixError(StatusCodes.Status403Forbidden, "M_FORBIDDEN", res.ErrorMessage ?? "Room not accessible.");
        }

        return Ok(new { });
    }

    [Authorize(Policy = IntegrationAuthConstants.BotPolicy)]
    [HttpPost("/_matrix/client/v3/rooms/{roomId}/receipt/m.read/{eventId}")]
    [HttpPost("/_matrix/client/r0/rooms/{roomId}/receipt/m.read/{eventId}")]
    public IActionResult SendReadReceipt(string roomId, string eventId)
    {
        if (!TryGetAuthorizedBot(out _, out var err)) return err!;
        return Ok(new { });
    }

    [Authorize(Policy = IntegrationAuthConstants.BotPolicy)]
    [HttpPost("/_matrix/client/v3/createRoom")]
    [HttpPost("/_matrix/client/r0/createRoom")]
    public IActionResult CreateRoom([FromBody] JsonElement body)
    {
        if (!TryGetAuthorizedBot(out var bot, out var err)) return err!;
        var rate = _integrationChat.CheckBotRateLimit(bot!);
        if (!rate.Allowed)
        {
            return MatrixError(StatusCodes.Status429TooManyRequests, "M_LIMIT_EXCEEDED", "Rate limit exceeded.", rate.RetryAfterSeconds * 1000);
        }
        if (!bot!.AllowDirectMessages)
        {
            return MatrixError(StatusCodes.Status403Forbidden, "M_FORBIDDEN", "Direct messages are disabled for this bot.");
        }

        string? invitee = null;
        if (body.TryGetProperty("invite", out var invEl) && invEl.ValueKind == JsonValueKind.Array)
        {
            invitee = invEl.EnumerateArray().FirstOrDefault().GetString();
        }

        if (string.IsNullOrWhiteSpace(invitee))
        {
            return MatrixError(StatusCodes.Status400BadRequest, "M_BAD_JSON", "invite array with target Matrix user_id is required.");
        }

        var rawUserId = invitee.Trim().TrimStart('@');
        var colon = rawUserId.IndexOf(':');
        var employeeId = colon > 0 ? rawUserId[..colon] : rawUserId;

        var dmRes = _integrationChat.GetOrCreateBotDirectChannel(bot, employeeId);
        if (!dmRes.IsSuccess || dmRes.Value == null)
        {
            return MatrixError(StatusCodes.Status403Forbidden, "M_FORBIDDEN", dmRes.ErrorMessage ?? "Cannot create direct room.");
        }

        return Ok(new { room_id = _management.FormatMatrixRoomId(dmRes.Value.Id, GetRequestOrigin()) });
    }

    // ───────────────────────── Helpers & Mapping ─────────────────────────

    private bool IsMatrixEnabled()
    {
        var cfg = _companyProfile.Get().Integrations;
        return cfg.Enabled && cfg.EnableMatrixBotApi;
    }

    private bool TryGetAuthorizedBot(out BotIntegration? bot, out IActionResult? error)
    {
        bot = null;
        error = null;
        if (!IsMatrixEnabled())
        {
            error = MatrixError(StatusCodes.Status403Forbidden, "M_FORBIDDEN", "Matrix Bot API is disabled on this server.");
            return false;
        }

        var botId = User.FindFirst(IntegrationAuthConstants.ClaimBotId)?.Value;
        bot = string.IsNullOrWhiteSpace(botId) ? null : _bots.GetById(botId);
        if (bot == null || !bot.IsEnabled)
        {
            error = MatrixError(StatusCodes.Status401Unauthorized, "M_UNKNOWN_TOKEN", "Bot account not found or disabled.");
            return false;
        }

        return true;
    }

    private string GetRequestOrigin() => $"{Request.Scheme}://{Request.Host}";

    private IActionResult MatrixError(int statusCode, string errcode, string error, int? retryAfterMs = null)
    {
        if (retryAfterMs.HasValue)
        {
            return StatusCode(statusCode, new { errcode, error, retry_after_ms = retryAfterMs.Value });
        }
        return StatusCode(statusCode, new { errcode, error });
    }

    private List<object> BuildRoomStateEvents(ChatChannel channel, BotIntegration bot, string origin)
    {
        var botMatrixId = _management.FormatMatrixBotUserId(bot.Handle, origin);
        var ts = new DateTimeOffset(channel.CreatedAt, TimeSpan.Zero).ToUnixTimeMilliseconds();
        return
        [
            new
            {
                type = "m.room.name",
                state_key = "",
                sender = botMatrixId,
                origin_server_ts = ts,
                event_id = $"$state-name-{channel.Id}",
                content = new { name = channel.Name }
            },
            new
            {
                type = "m.room.member",
                state_key = botMatrixId,
                sender = botMatrixId,
                origin_server_ts = ts,
                event_id = $"$state-member-{channel.Id}-{bot.Id}",
                content = new { membership = "join", displayname = bot.DisplayName }
            }
        ];
    }

    private object? ToMatrixEventFromEnvelope(IntegrationEventEnvelope ev, string origin)
    {
        var ts = new DateTimeOffset(ev.OccurredAtUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var sender = FormatSenderMatrixId(ev.ActorId, origin);

        return ev.EventType switch
        {
            IntegrationEventTypes.MessageCreated when ev.Message != null => ToMatrixMessageEvent(ev.Message, origin),
            IntegrationEventTypes.MessageEdited when ev.Message != null => new
            {
                type = "m.room.message",
                event_id = $"$edit-{ev.Message.Id}-{ev.SequenceId}",
                sender = FormatSenderMatrixId(ev.Message.SenderId, origin),
                origin_server_ts = ts,
                content = new Dictionary<string, object?>
                {
                    ["msgtype"] = "m.text",
                    ["body"] = $"* {ev.Message.Content}",
                    ["m.new_content"] = new { msgtype = "m.text", body = ev.Message.Content },
                    ["m.relates_to"] = new { rel_type = "m.replace", event_id = $"${ev.Message.Id}" }
                }
            },
            IntegrationEventTypes.MessageDeleted when !string.IsNullOrWhiteSpace(ev.MessageId) => new
            {
                type = "m.room.redaction",
                event_id = $"$redact-{ev.MessageId}-{ev.SequenceId}",
                redacts = $"${ev.MessageId}",
                sender,
                origin_server_ts = ts,
                content = new { }
            },
            IntegrationEventTypes.ReactionAdded when !string.IsNullOrWhiteSpace(ev.MessageId) && !string.IsNullOrWhiteSpace(ev.ReactionEmoji) => new
            {
                type = "m.reaction",
                event_id = $"$react-{ev.SequenceId}",
                sender,
                origin_server_ts = ts,
                content = new Dictionary<string, object>
                {
                    ["m.relates_to"] = new
                    {
                        rel_type = "m.annotation",
                        event_id = $"${ev.MessageId}",
                        key = ev.ReactionEmoji
                    }
                }
            },
            _ => null
        };
    }

    private object ToMatrixMessageEvent(ChatMessage msg, string origin)
    {
        var content = new Dictionary<string, object?>
        {
            ["msgtype"] = "m.text",
            ["body"] = msg.Content ?? string.Empty
        };

        if (!string.IsNullOrWhiteSpace(msg.ReplyToId))
        {
            content["m.relates_to"] = new Dictionary<string, object>
            {
                ["m.in_reply_to"] = new { event_id = $"${msg.ReplyToId}" }
            };
        }

        if (msg.Attachments.Count > 0)
        {
            var first = msg.Attachments[0];
            var isImg = first.ContentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true;
            content["msgtype"] = isImg ? "m.image" : "m.file";
            if (string.IsNullOrWhiteSpace(msg.Content))
            {
                content["body"] = first.FileName;
            }
            var serverName = _management.ResolveMatrixServerName(origin);
            var safeFileName = System.IO.Path.GetFileName(first.FilePath);
            var mediaId = IntegrationManagementService.FormatMatrixChannelMediaId(msg.ChannelId, safeFileName);
            content["url"] = $"mxc://{serverName}/{mediaId}";
            content["info"] = new { mimetype = first.ContentType, size = first.FileSizeBytes };
        }

        return new
        {
            type = "m.room.message",
            event_id = $"${msg.Id}",
            sender = FormatSenderMatrixId(msg.SenderId, origin),
            origin_server_ts = new DateTimeOffset(msg.SentAt, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            content
        };
    }

    private string FormatSenderMatrixId(string? senderId, string origin)
    {
        if (string.IsNullOrWhiteSpace(senderId))
        {
            return $"@system:{_management.ResolveMatrixServerName(origin)}";
        }
        if (IntegrationIdentityHelper.IsBotIdentity(senderId))
        {
            var botId = IntegrationIdentityHelper.ExtractBotId(senderId);
            var b = botId != null ? _bots.GetById(botId) : null;
            return _management.FormatMatrixBotUserId(b?.Handle ?? senderId, origin);
        }
        return _management.FormatMatrixHumanUserId(senderId, origin);
    }

    private async Task<ChatAttachment?> TryMaterializeMxcMediaToChannelAsync(
        BotIntegration bot,
        string channelId,
        string? mxcUrl,
        string? fallbackName,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(mxcUrl) || !mxcUrl.StartsWith("mxc://", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var parts = mxcUrl["mxc://".Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        var mediaId = parts[1];

        if (!_mediaStaging.TryGetStagedMedia(mediaId, bot.Id, out var staged) || staged == null)
        {
            return null;
        }

        ChatAttachment? uploadedAttachment;
        await using (var sourceStream = _fileService.OpenRead("temp", staged.TempContextId, staged.FileName))
        {
            if (sourceStream == null) return null;

            var upload = await _integrationChat.UploadAttachmentForChannelAsync(
                channelId,
                sourceStream,
                !string.IsNullOrWhiteSpace(fallbackName) ? fallbackName : staged.FileName,
                staged.ContentType,
                ct);

            uploadedAttachment = upload.IsSuccess ? upload.Value : null;
        }

        if (uploadedAttachment != null)
        {
            _mediaStaging.RemoveStagedMedia(mediaId, bot.Id);
            try { await _fileService.DeleteFileAsync("temp", staged.TempContextId, staged.FileName); } catch { }
            return uploadedAttachment;
        }

        return null;
    }

    internal static string ExtractMatrixMessageText(JsonElement content)
    {
        var body = GetString(content, "body") ?? string.Empty;
        var format = GetString(content, "format");
        var formattedBody = GetString(content, "formatted_body");

        // Strip Matrix's redundant "> <@user> quote\n\n" reply fallback prefix if present
        if (body.StartsWith("> ", StringComparison.Ordinal))
        {
            var splitIdx = body.IndexOf("\n\n", StringComparison.Ordinal);
            if (splitIdx > 0 && splitIdx + 2 < body.Length)
            {
                body = body[(splitIdx + 2)..];
            }
        }

        if (string.Equals(format, "org.matrix.custom.html", StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(formattedBody))
        {
            // Bound input size and use NonBacktracking regexes to guarantee O(N) linear time (zero ReDoS)
            var input = formattedBody.Length > 65536 ? formattedBody[..65536] : formattedBody;
            var converted = MatrixReplyFallbackRegex().Replace(input, string.Empty);
            converted = ScriptBlockTagRegex().Replace(converted, string.Empty);
            converted = StyleBlockTagRegex().Replace(converted, string.Empty);
            converted = LineBreakTagRegex().Replace(converted, "\n");
            converted = ParagraphBreakRegex().Replace(converted, "\n\n");
            converted = StrongTagRegex().Replace(converted, "**$1**");
            converted = BoldTagRegex().Replace(converted, "**$1**");
            converted = EmTagRegex().Replace(converted, "*$1*");
            converted = ItalicTagRegex().Replace(converted, "*$1*");
            converted = CodeTagRegex().Replace(converted, "`$1`");
            converted = AnchorTagRegex().Replace(converted, "[$2]($1)");
            converted = AnyHtmlTagRegex().Replace(converted, string.Empty);
            converted = System.Net.WebUtility.HtmlDecode(converted).Trim();
            if (!string.IsNullOrWhiteSpace(converted))
            {
                return converted;
            }
        }

        return body;
    }

    private static bool TryParseSinceToken(string? since, out long sequence)
    {
        sequence = 0;
        if (string.IsNullOrWhiteSpace(since)) return false;
        var trimmed = since.Trim();
        if (trimmed.StartsWith('s')) trimmed = trimmed[1..];
        return long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out sequence) && sequence >= 0;
    }

    private static string? GetString(JsonElement el, string propName) =>
        el.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    [GeneratedRegex(@"<mx-reply>.*?</mx-reply>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking)]
    private static partial Regex MatrixReplyFallbackRegex();

    [GeneratedRegex(@"<script\b[^>]*>.*?</script\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking)]
    private static partial Regex ScriptBlockTagRegex();

    [GeneratedRegex(@"<style\b[^>]*>.*?</style\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking)]
    private static partial Regex StyleBlockTagRegex();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex LineBreakTagRegex();

    [GeneratedRegex(@"</p>\s*<p>", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking)]
    private static partial Regex ParagraphBreakRegex();

    [GeneratedRegex(@"<strong>(.*?)</strong>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking)]
    private static partial Regex StrongTagRegex();

    [GeneratedRegex(@"<b>(.*?)</b>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking)]
    private static partial Regex BoldTagRegex();

    [GeneratedRegex(@"<em>(.*?)</em>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking)]
    private static partial Regex EmTagRegex();

    [GeneratedRegex(@"<i>(.*?)</i>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking)]
    private static partial Regex ItalicTagRegex();

    [GeneratedRegex(@"<code>(.*?)</code>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking)]
    private static partial Regex CodeTagRegex();

    [GeneratedRegex(@"<a\s+[^>]*href=[""'](https?://[^""']+)[""'][^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking)]
    private static partial Regex AnchorTagRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.NonBacktracking)]
    private static partial Regex AnyHtmlTagRegex();
}

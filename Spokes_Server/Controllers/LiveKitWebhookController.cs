using System;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Livekit.Server.Sdk.Dotnet;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Communication.Voice;

namespace Spokes_Server.Controllers;

/// <summary>
/// Receives signed webhook callbacks from the local LiveKit SFU daemon so participant joins, leaves,
/// and track mute changes reconcile server-side voice state in near real time.
/// </summary>
[ApiController]
[Route("spokesapi/voice")]
[AllowAnonymous]
[AllowDuringSetup]
public class LiveKitWebhookController : SpokesControllerBase
{
    public const int MaxWebhookBodyBytes = 1024 * 1024; // 1 MB hard cap before heap string buffering

    private readonly VoiceChannelService _voiceChannelService;
    private readonly MeetingService? _meetingService;
    private readonly VoiceStateService? _voiceState;
    private readonly SystemConfigRepository _systemConfigs;
    private readonly ILogger<LiveKitWebhookController> _logger;

    public LiveKitWebhookController(
        VoiceChannelService voiceChannelService,
        SystemConfigRepository systemConfigs,
        ILogger<LiveKitWebhookController> logger,
        MeetingService? meetingService = null,
        VoiceStateService? voiceState = null)
    {
        _voiceChannelService = voiceChannelService ?? throw new ArgumentNullException(nameof(voiceChannelService));
        _systemConfigs = systemConfigs ?? throw new ArgumentNullException(nameof(systemConfigs));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _meetingService = meetingService;
        _voiceState = voiceState;
    }

    [HttpPost("livekit-webhook")]
    [RequestSizeLimit(MaxWebhookBodyBytes)]
    public async Task<IActionResult> HandleWebhookAsync(CancellationToken cancellationToken)
    {
        var config = _systemConfigs.Get();
        var apiKey = config.LiveKitApiKey;
        var apiSecret = config.LiveKitApiSecret;
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(apiSecret))
        {
            return StatusCodeError(503, "LiveKit webhook credentials are not configured.", "LIVEKIT_NOT_CONFIGURED");
        }

        var authHeader = Request.Headers.Authorization.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(authHeader))
        {
            return UnauthorizedError("Missing LiveKit webhook authorization header.");
        }

        // Verify the LiveKit JWT signature and claims BEFORE reading or buffering Request.Body
        if (!TryPreValidateWebhookJwt(authHeader, apiKey, apiSecret, out var preAuthError))
        {
            return preAuthError!;
        }

        if (Request.ContentLength > MaxWebhookBodyBytes)
        {
            return StatusCodeError(StatusCodes.Status413PayloadTooLarge, "LiveKit webhook payload exceeds 1 MB limit.", "PAYLOAD_TOO_LARGE");
        }

        var bodyRead = await ReadBoundedBodyUtf8Async(Request.Body, MaxWebhookBodyBytes, cancellationToken);
        if (bodyRead.ExceededLimit)
        {
            return StatusCodeError(StatusCodes.Status413PayloadTooLarge, "LiveKit webhook payload exceeds 1 MB limit.", "PAYLOAD_TOO_LARGE");
        }

        var body = bodyRead.Body;
        if (string.IsNullOrWhiteSpace(body))
        {
            return BadRequestError("Empty webhook body.", "INVALID_WEBHOOK_BODY");
        }

        WebhookEvent webhookEvent;
        try
        {
            var receiver = new WebhookReceiver(apiKey, apiSecret);
            webhookEvent = receiver.Receive(body, authHeader);
        }
        catch (SecurityTokenException ex)
        {
            _logger.LogWarning(ex, "[LiveKitWebhook] Rejected webhook with invalid JWT signature.");
            return UnauthorizedError("Invalid LiveKit webhook signature.");
        }
        catch (InvalidJsonException ex)
        {
            _logger.LogWarning(ex, "[LiveKitWebhook] Rejected malformed webhook JSON payload.");
            return BadRequestError("Malformed LiveKit webhook payload.", "INVALID_WEBHOOK_BODY");
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "[LiveKitWebhook] Unable to validate webhook due to LiveKit credential configuration.");
            return StatusCodeError(503, "LiveKit webhook verification unavailable.", "LIVEKIT_CONFIG_INVALID");
        }
        catch (Exception ex) when (ex.Message.Contains("Authorization", StringComparison.OrdinalIgnoreCase) ||
                                   ex.Message.Contains("sha256", StringComparison.OrdinalIgnoreCase) ||
                                   ex.Message.Contains("hash", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(ex, "[LiveKitWebhook] Rejected unauthorized webhook payload.");
            return UnauthorizedError("Invalid LiveKit webhook authorization.");
        }

        await _voiceChannelService.IngestWebhookEventAsync(webhookEvent, cancellationToken);
        if (_meetingService != null &&
            LiveKitService.TryExtractMeetingIdFromRoomName(webhookEvent.Room?.Name, out var meetingId))
        {
            var roomKey = LiveKitService.GetMeetingRoomName(meetingId);
            var count = _voiceState?.GetVoiceParticipants(roomKey).Count ?? 0;
            _meetingService.NotifyMeetingRoomOccupancyChanged(meetingId, count);
        }
        return Success();
    }

    private bool TryPreValidateWebhookJwt(string authHeader, string apiKey, string apiSecret, out IActionResult? errorResult)
    {
        errorResult = null;
        var rawJwt = authHeader.Trim();
        if (rawJwt.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            rawJwt = rawJwt["Bearer ".Length..].Trim();
        }

        var tokenHandler = new JwtSecurityTokenHandler();
        if (!tokenHandler.CanReadToken(rawJwt))
        {
            _logger.LogWarning("[LiveKitWebhook] Rejected malformed LiveKit webhook Authorization token before reading body.");
            errorResult = UnauthorizedError("Invalid LiveKit webhook signature.");
            return false;
        }

        try
        {
            var validationParams = new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(apiSecret)),
                ValidateIssuer = true,
                ValidIssuer = apiKey,
                ValidateAudience = false,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromMinutes(1)
            };
            tokenHandler.ValidateToken(rawJwt, validationParams, out _);
            return true;
        }
        catch (SecurityTokenException ex)
        {
            _logger.LogWarning(ex, "[LiveKitWebhook] Rejected webhook with invalid JWT signature before reading body.");
            errorResult = UnauthorizedError("Invalid LiveKit webhook signature.");
            return false;
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "[LiveKitWebhook] Unable to validate webhook due to LiveKit credential configuration.");
            errorResult = StatusCodeError(503, "LiveKit webhook verification unavailable.", "LIVEKIT_CONFIG_INVALID");
            return false;
        }
    }

    private static async Task<(bool ExceededLimit, string Body)> ReadBoundedBodyUtf8Async(
        Stream bodyStream,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[Math.Min(16384, maxBytes + 1)];
        int totalRead = 0;

        while (true)
        {
            int toRead = Math.Min(buffer.Length, (maxBytes + 1) - totalRead);
            int read = await bodyStream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
            if (totalRead > maxBytes)
            {
                return (true, string.Empty);
            }

            ms.Write(buffer, 0, read);
        }

        return (false, Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));
    }
}

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Communication.Integrations;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Communication.Integrations;
using Spokes_Server.Core.Services.Maintenance;
using Spokes_Server.Core.Services.Storage;

namespace Spokes_Server.Controllers.Integrations;

/// <summary>
/// Matrix Media upload and authenticated download adapter (<c>/_matrix/media/v3/*</c>, <c>/_matrix/client/v1/media/*</c>).
/// </summary>
[ApiController]
[Authorize(Policy = IntegrationAuthConstants.BotPolicy)]
public class MatrixMediaController : ControllerBase
{
    private readonly CompanyProfileRepository _companyProfile;
    private readonly BotIntegrationRepository _bots;
    private readonly IntegrationManagementService _management;
    private readonly IntegrationChatService _integrationChat;
    private readonly MatrixMediaStagingService _staging;
    private readonly IFileService _fileService;
    private readonly IStorageHealthService? _storageHealth;
    private readonly IConfiguration? _config;

    public MatrixMediaController(
        CompanyProfileRepository companyProfile,
        BotIntegrationRepository bots,
        IntegrationManagementService management,
        IntegrationChatService integrationChat,
        MatrixMediaStagingService staging,
        IFileService fileService,
        IStorageHealthService? storageHealth = null,
        IConfiguration? config = null)
    {
        _companyProfile = companyProfile;
        _bots = bots;
        _management = management;
        _integrationChat = integrationChat;
        _staging = staging;
        _fileService = fileService;
        _storageHealth = storageHealth;
        _config = config;
    }

    [HttpPost("/_matrix/media/v3/upload")]
    [HttpPost("/_matrix/media/r0/upload")]
    [RequestSizeLimit(50_000_000)]
    public async Task<IActionResult> UploadMedia(
        [FromQuery] string? filename = null,
        CancellationToken ct = default)
    {
        var cfg = _companyProfile.Get().Integrations;
        if (!cfg.Enabled || !cfg.EnableMatrixBotApi)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { errcode = "M_FORBIDDEN", error = "Matrix Bot API is disabled." });
        }

        if (_config?.GetValue<bool>("Spokes_DemoMode") == true)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { errcode = "M_FORBIDDEN", error = "Media uploads are disabled in demo mode." });
        }

        var botId = User.FindFirst(IntegrationAuthConstants.ClaimBotId)?.Value;
        var bot = string.IsNullOrWhiteSpace(botId) ? null : _bots.GetById(botId);
        if (bot == null || !bot.IsEnabled || !bot.HasScope(IntegrationScopes.FilesUpload))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { errcode = "M_FORBIDDEN", error = "Bot lacks files:upload scope." });
        }

        var rate = _integrationChat.CheckBotRateLimit(bot);
        if (!rate.Allowed)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { errcode = "M_LIMIT_EXCEEDED", error = "Rate limit exceeded.", retry_after_ms = rate.RetryAfterSeconds * 1000 });
        }

        if (_storageHealth != null && !_storageHealth.IsUploadAllowed)
        {
            return StatusCode(StatusCodes.Status507InsufficientStorage, new { errcode = "M_TOO_LARGE", error = "Server storage is critically full. Uploads are paused." });
        }

        if (!_staging.CanStageForBot(bot.Id, Request.ContentLength ?? 0, out var quotaError))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { errcode = "M_LIMIT_EXCEEDED", error = quotaError ?? "Bot staged media quota exceeded." });
        }

        var staged = await _integrationChat.StageStreamToTempFileWithQuotaAsync(Request.Body, "spokes_mx_up_", ct);
        if (!staged.IsSuccess || staged.Value == null)
        {
            return staged.Code switch
            {
                "INSUFFICIENT_STORAGE" => StatusCode(StatusCodes.Status507InsufficientStorage, new { errcode = "M_TOO_LARGE", error = staged.ErrorMessage ?? "Insufficient server disk space." }),
                "PAYLOAD_TOO_LARGE" => StatusCode(StatusCodes.Status413PayloadTooLarge, new { errcode = "M_TOO_LARGE", error = "Media exceeds server upload size limit." }),
                "EMPTY_FILE" => BadRequest(new { errcode = "M_BAD_JSON", error = "Empty media payload." }),
                _ => BadRequest(new { errcode = "M_UNKNOWN", error = staged.ErrorMessage ?? "Upload failed." })
            };
        }

        await using var tempFile = staged.Value.Stream;
        long totalBytes = staged.Value.TotalBytes;

        if (!_staging.CanStageForBot(bot.Id, totalBytes, out quotaError))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, new { errcode = "M_LIMIT_EXCEEDED", error = quotaError ?? "Bot staged media quota exceeded." });
        }

        var cleanName = FileHelper.SanitizeDisplayFileName(string.IsNullOrWhiteSpace(filename) ? "upload.bin" : filename);
        var mediaId = Guid.NewGuid().ToString("N");
        var tempContext = $"matrix-{bot.Id}";

        var storedUrl = await _fileService.UploadStreamAsync("temp", tempContext, tempFile, cleanName, encryptionKey: null);
        var storedFileName = Path.GetFileName(storedUrl);

        _staging.RegisterStagedMedia(new StagedMatrixMedia(
            MediaId: mediaId,
            BotId: bot.Id,
            TempContextId: tempContext,
            FileName: storedFileName,
            ContentType: string.IsNullOrWhiteSpace(Request.ContentType) ? _fileService.GetContentType(cleanName) : Request.ContentType,
            SizeBytes: totalBytes,
            CreatedAtUtc: DateTime.UtcNow));

        var serverName = _management.ResolveMatrixServerName($"{Request.Scheme}://{Request.Host}");
        return Ok(new { content_uri = $"mxc://{serverName}/{mediaId}" });
    }

    [HttpGet("/_matrix/media/v3/download/{serverName}/{mediaId}")]
    [HttpGet("/_matrix/media/r0/download/{serverName}/{mediaId}")]
    [HttpGet("/_matrix/client/v1/media/download/{serverName}/{mediaId}")]
    public IActionResult DownloadMedia(string serverName, string mediaId)
    {
        var cfg = _companyProfile.Get().Integrations;
        if (!cfg.Enabled || !cfg.EnableMatrixBotApi)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { errcode = "M_FORBIDDEN", error = "Matrix Bot API is disabled." });
        }

        var botId = User.FindFirst(IntegrationAuthConstants.ClaimBotId)?.Value;
        var bot = string.IsNullOrWhiteSpace(botId) ? null : _bots.GetById(botId);
        if (bot == null || !bot.IsEnabled || !bot.HasScope(IntegrationScopes.FilesRead))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { errcode = "M_FORBIDDEN", error = "Bot lacks files:read scope." });
        }

        // 1. Check staged upload owned by this bot
        if (_staging.TryGetStagedMedia(mediaId, bot.Id, out var staged) && staged != null)
        {
            var stream = _fileService.OpenRead("temp", staged.TempContextId, staged.FileName);
            if (stream != null)
            {
                return File(stream, staged.ContentType, staged.FileName);
            }
        }

        // 2. Check channel attachment encoded as ch.{base64url(channelId)}.{safeFileName}
        if (IntegrationManagementService.TryParseMatrixChannelMediaId(mediaId, out var channelId, out var fileName))
        {
            var scopedIdentifier = $"/spokesapi/files/chat/{channelId}/{fileName}";
            if (_integrationChat.CanBotAccessChannel(bot, channelId, out _) &&
                _fileService.TryResolveScopedFileName(scopedIdentifier, "chat", channelId, out var safeName))
            {
                var stream = _fileService.OpenRead("chat", channelId, safeName);
                if (stream != null)
                {
                    return File(stream, _fileService.GetContentType(safeName), safeName);
                }
            }
        }

        return NotFound(new { errcode = "M_NOT_FOUND", error = "Media not found or inaccessible." });
    }
}

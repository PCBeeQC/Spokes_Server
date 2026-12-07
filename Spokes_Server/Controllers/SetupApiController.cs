using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate;
using Spokes_Server.Core.Services.Maintenance;

namespace Spokes_Server.Controllers;

[Route("setup/api")]
[ApiController]
[AllowAnonymous]
[Spokes_Server.Core.Security.AllowDuringSetup]
public class SetupApiController : SpokesControllerBase
{
    private readonly Database _db;
    private readonly BackupRestoreUploadService _uploadService;
    private readonly ILogger<SetupApiController> _logger;

    public SetupApiController(
        Database db,
        BackupRestoreUploadService uploadService,
        ILogger<SetupApiController> logger)
    {
        _db = db;
        _uploadService = uploadService;
        _logger = logger;
    }

    private IActionResult? EnsureSetupIncomplete()
    {
        var config = _db.SystemConfigs.Get();
        if (config.IsSetupComplete)
        {
            return ForbiddenError("Setup is already complete.", "SETUP_ALREADY_COMPLETE");
        }

        return null;
    }

    [HttpPost("restore-upload/init")]
    public IActionResult InitRestoreUpload([FromBody] BackupUploadInitRequest? request)
    {
        var setupError = EnsureSetupIncomplete();
        if (setupError != null) return setupError;
        if (request == null) return BadRequestError("Upload initialization payload is required.");

        var result = _uploadService.InitSession(request.FileName, request.TotalBytes, request.ChunkSizeBytes, BackupUploadScope.Setup, null);
        if (!result.Success) return MapBackupUploadError(result.ErrorMessage, result.ErrorCode);

        return Ok(new BackupUploadInitResponse(result.UploadId, result.ChunkSizeBytes, result.TotalChunks));
    }

    [HttpPut("restore-upload/{uploadId}/chunks/{chunkIndex:int}")]
    [RequestSizeLimit(BackupRestoreUploadService.MaxChunkSizeBytes + 1024 * 1024)]
    public async Task<IActionResult> UploadRestoreChunk(string uploadId, int chunkIndex, CancellationToken ct)
    {
        var setupError = EnsureSetupIncomplete();
        if (setupError != null) return setupError;

        var result = await _uploadService.AppendChunkAsync(
            uploadId,
            chunkIndex,
            Request.Body,
            Request.ContentLength,
            BackupUploadScope.Setup,
            null,
            ct);

        if (!result.Success)
        {
            _logger.LogWarning("Setup chunked restore upload {UploadId} chunk {ChunkIndex} rejected: {Error}", uploadId, chunkIndex, result.ErrorMessage);
            return MapBackupUploadError(result.ErrorMessage, result.ErrorCode);
        }

        return Ok(new BackupUploadChunkResponse(result.ChunkIndex, result.BytesReceived, result.ExpectedTotalBytes));
    }

    [HttpPost("restore-upload/{uploadId}/complete")]
    public async Task<IActionResult> CompleteRestoreUpload(string uploadId, CancellationToken ct)
    {
        var setupError = EnsureSetupIncomplete();
        if (setupError != null) return setupError;

        var result = await _uploadService.CompleteSessionAsync(uploadId, BackupUploadScope.Setup, null, ct);
        if (!result.Success) return MapBackupUploadError(result.ErrorMessage, result.ErrorCode);

        return Ok(new BackupUploadCompleteResponse(result.UploadId, result.FileName, result.FileSizeBytes));
    }

    [HttpDelete("restore-upload/{uploadId}")]
    public async Task<IActionResult> CancelRestoreUpload(string uploadId)
    {
        var setupError = EnsureSetupIncomplete();
        if (setupError != null) return setupError;

        await _uploadService.CancelSessionAsync(uploadId, BackupUploadScope.Setup, null);
        return Ok();
    }
}

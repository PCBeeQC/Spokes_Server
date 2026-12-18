using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Spokes_Server.Controllers;
using Spokes_Server.Core.Extensions;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Services.Maintenance;
using Spokes_Server.Core.Services.Storage;

namespace Spokes_Server.Core.Filters;

/// <summary>
/// Shared pre-form-binding upload budget, storage health, Content-Length, and FormOptions
/// enforcement primitive used by both member and external-share upload guard filters.
/// </summary>
public static class UploadRequestLimitEnforcer
{
    public const long MultipartFramingOverheadBytes = 4L * 1024 * 1024;
    public const int MaxMultipartValueCount = 128;

    public static long ComputeEffectiveMaxBatchBodyBytes(
        CompanyProfile? profile,
        IStorageHealthService? storageHealth,
        int? maxFilesOverride = null)
    {
        long maxFileSize = Math.Max(1L, profile?.MaxFileUploadSizeBytes ?? WebUiExtensions.DefaultMaxFileUploadSizeBytes);
        int fileCount = maxFilesOverride is > 0
            ? Math.Min(maxFilesOverride.Value, FileController.MaxFilesPerUploadBatch)
            : FileController.MaxFilesPerUploadBatch;

        long configuredCap = maxFileSize > (long.MaxValue - MultipartFramingOverheadBytes) / fileCount
            ? long.MaxValue
            : (maxFileSize * fileCount) + MultipartFramingOverheadBytes;

        if (storageHealth is { IsUploadAllowed: true, TotalBytes: > 0, AvailableFreeBytes: > 0 })
        {
            long availableBudget = storageHealth.AvailableFreeBytes - StorageHealthService.CriticalThresholdBytes;
            if (availableBudget <= 0)
            {
                return 0;
            }
            if (availableBudget < configuredCap)
            {
                return availableBudget;
            }
        }

        return configuredCap;
    }

    public static IActionResult? ValidateStorageHealth(IStorageHealthService? storageHealth)
    {
        if (storageHealth != null && !storageHealth.IsUploadAllowed)
        {
            return new BadRequestObjectResult(SpokesResult.Failure(
                "Server storage is critically full (< 100 MB remaining). Uploads are temporarily paused to protect database integrity. Please free disk space on the server."));
        }

        return null;
    }

    public static IActionResult? ValidateContentLength(
        HttpContext httpContext,
        IStorageHealthService? storageHealth,
        long maxBatchBodyBytes)
    {
        if (httpContext.Request.ContentLength is long contentLength)
        {
            if (storageHealth is { IsUploadAllowed: true, TotalBytes: > 0, AvailableFreeBytes: > 0 })
            {
                long availableBudget = storageHealth.AvailableFreeBytes - StorageHealthService.CriticalThresholdBytes;
                if (contentLength > availableBudget)
                {
                    return new ObjectResult(SpokesResult.Failure("Insufficient server disk space to process this upload batch.", "INSUFFICIENT_STORAGE"))
                    {
                        StatusCode = StatusCodes.Status507InsufficientStorage
                    };
                }
            }

            if (contentLength > maxBatchBodyBytes)
            {
                return new ObjectResult(SpokesResult.Failure($"Upload request exceeds maximum batch limit of {maxBatchBodyBytes} bytes.", "PAYLOAD_TOO_LARGE"))
                {
                    StatusCode = StatusCodes.Status413PayloadTooLarge
                };
            }
        }

        return null;
    }

    public static void ApplyMultipartLimits(HttpContext httpContext, long maxBatchBodyBytes)
    {
        var bodySizeFeature = httpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodySizeFeature != null && !bodySizeFeature.IsReadOnly)
        {
            bodySizeFeature.MaxRequestBodySize = maxBatchBodyBytes;
        }

        httpContext.Features.Set<IFormFeature>(new FormFeature(
            httpContext.Request,
            new FormOptions
            {
                MultipartBodyLengthLimit = maxBatchBodyBytes,
                ValueCountLimit = MaxMultipartValueCount
            }));
    }

    public static IActionResult? TryApplyBatchLimits(
        HttpContext httpContext,
        CompanyProfile? profile,
        IStorageHealthService? storageHealth,
        int? maxFilesOverride = null)
    {
        long maxBatchBodyBytes = ComputeEffectiveMaxBatchBodyBytes(profile, storageHealth, maxFilesOverride);
        if (maxBatchBodyBytes <= 0)
        {
            return new ObjectResult(SpokesResult.Failure("Insufficient server disk space to process this upload batch.", "INSUFFICIENT_STORAGE"))
            {
                StatusCode = StatusCodes.Status507InsufficientStorage
            };
        }

        var lengthError = ValidateContentLength(httpContext, storageHealth, maxBatchBodyBytes);
        if (lengthError != null)
        {
            return lengthError;
        }

        ApplyMultipartLimits(httpContext, maxBatchBodyBytes);
        return null;
    }
}

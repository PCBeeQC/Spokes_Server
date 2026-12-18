using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Controllers;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Extensions;
using Spokes_Server.Core.Filters;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Services.Content;
using Spokes_Server.Core.Services.Maintenance;
using Spokes_Server.Core.Services.Storage;

namespace Spokes_Server.Core.Services.Security.ExternalShare;

/// <summary>
/// Single-source-of-truth Event Album media upload, thumbnailing, rate-limiting, pre-binding guard,
/// and byte-range streaming pipeline shared by both <see cref="PublicAlbumController"/> (isolated
/// external guest scheme) and <see cref="MemberEventAlbumController"/> (authenticated member scheme).
/// </summary>
public sealed class EventAlbumMediaService
{
    private const int MaxUploadRequestsPerMinutePerActor = 30;
    public const int MaxZipDownloadsPerMinutePerClient = 2;
    private static readonly TimeSpan ZipDownloadWindow = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ZipDownloadHandoffGraceWindow = TimeSpan.FromSeconds(3);
    private static readonly DateTimeOffset MinDosZipTimestamp = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset MaxDosZipTimestamp = new(2107, 12, 31, 23, 59, 58, TimeSpan.Zero);

    private static readonly JsonSerializerOptions MetadataJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly ConcurrentDictionary<string, List<DateTime>> _uploadRateByActor = new(StringComparer.Ordinal);
    private static readonly object _rateLock = new();

    private sealed class ZipDownloadClientState
    {
        public List<DateTime> Timestamps { get; } = [];
        public string? LastAttemptId { get; set; }
        public DateTime LastAttemptUtc { get; set; }
        public bool LastAttemptHandoffUsed { get; set; }
    }

    private static readonly Dictionary<string, ZipDownloadClientState> _zipDownloadRateByClient = new(StringComparer.Ordinal);
    private static readonly HashSet<string> _activeZipDownloadsByClient = new(StringComparer.Ordinal);
    private static readonly object _zipRateLock = new();

    private static readonly HashSet<string> AllowedEventImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".gif", ".heic", ".heif", ".avif"
    };

    private static readonly HashSet<string> AllowedEventVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".webm", ".m4v"
    };

    private readonly AlbumExternalShareProvider _albumShareProvider;
    private readonly AlbumRepository _albums;
    private readonly CompanyProfileRepository _companyProfiles;
    private readonly IFileService _fileService;
    private readonly ImageProcessingService _imageService;
    private readonly IServiceProvider _serviceProvider;
    private readonly IStorageHealthService? _storageHealth;
    private readonly IConfiguration? _config;
    private readonly ILogger<EventAlbumMediaService>? _logger;

    [ActivatorUtilitiesConstructor]
    public EventAlbumMediaService(
        AlbumExternalShareProvider albumShareProvider,
        CommunicationContext communicationContext,
        CoreContext coreContext,
        IFileService fileService,
        ImageProcessingService imageService,
        IServiceProvider serviceProvider,
        IStorageHealthService? storageHealth = null,
        IConfiguration? config = null,
        ILogger<EventAlbumMediaService>? logger = null)
    {
        _albumShareProvider = albumShareProvider ?? throw new ArgumentNullException(nameof(albumShareProvider));
        _albums = communicationContext?.Albums ?? throw new ArgumentNullException(nameof(communicationContext));
        _companyProfiles = coreContext?.CompanyProfile ?? throw new ArgumentNullException(nameof(coreContext));
        _fileService = fileService ?? throw new ArgumentNullException(nameof(fileService));
        _imageService = imageService ?? throw new ArgumentNullException(nameof(imageService));
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        _storageHealth = storageHealth;
        _config = config;
        _logger = logger;
    }

    /// <summary>
    /// Enforces demo-mode, actor rate limits, remaining upload quota, disk-health, and
    /// <see cref="UploadRequestLimitEnforcer"/> multipart limits BEFORE ASP.NET Core binds form streams.
    /// </summary>
    public static IActionResult? ValidateAndApplyUploadGuard(
        HttpContext httpContext,
        ExternalShareLink grant,
        string actorRateKey,
        CompanyProfileRepository companyProfiles,
        AlbumRepository? albums,
        IStorageHealthService? storageHealth,
        IConfiguration? config)
    {
        var settings = grant.GetSettings<AlbumShareSettings>();
        if (!grant.Capabilities.Contains(ExternalShareCapabilities.Album.Upload) || !settings.AllowsGuestUploads)
        {
            return new ObjectResult(SpokesResult.Failure("Uploads are currently closed for this album link.", "UPLOADS_CLOSED"))
            {
                StatusCode = StatusCodes.Status403Forbidden
            };
        }

        if (config?.GetValue<bool>("Spokes_DemoMode") == true)
        {
            return new ObjectResult(SpokesResult.Failure("Uploads are disabled in demo mode.", "DEMO_MODE"))
            {
                StatusCode = StatusCodes.Status403Forbidden
            };
        }

        if (IsUploadRateLimited(actorRateKey))
        {
            return new ObjectResult(SpokesResult.Failure("Too many upload requests. Please wait a moment and try again.", "RATE_LIMITED"))
            {
                StatusCode = StatusCodes.Status429TooManyRequests
            };
        }

        int? remainingQuota = null;
        if (settings.MaxGuestUploads is > 0 && albums != null)
        {
            var album = albums.GetById(grant.ResourceId);
            if (album == null)
            {
                return new NotFoundObjectResult(SpokesResult.Failure("Album not found.", "NOT_FOUND"));
            }

            int currentCount = album.Media.Count(m => string.Equals(m.AddedByShareLinkId, grant.Id, StringComparison.Ordinal));
            int remaining = settings.MaxGuestUploads.Value - currentCount;
            if (remaining <= 0)
            {
                return new ObjectResult(SpokesResult.Failure(
                    $"This event link has reached its maximum upload limit ({settings.MaxGuestUploads.Value}).",
                    "UPLOAD_LIMIT_REACHED"))
                {
                    StatusCode = StatusCodes.Status403Forbidden
                };
            }
            remainingQuota = remaining;
        }

        var storageError = UploadRequestLimitEnforcer.ValidateStorageHealth(storageHealth);
        if (storageError != null)
        {
            return storageError;
        }

        return UploadRequestLimitEnforcer.TryApplyBatchLimits(
            httpContext,
            companyProfiles.Get(),
            storageHealth,
            maxFilesOverride: remainingQuota);
    }

    public async Task<IActionResult> ProcessUploadBatchAsync(
        HttpContext? httpContext,
        ExternalShareLink grant,
        IFormFileCollection? files,
        string? metadataJson,
        string actorRateKey,
        string auditUserId,
        Func<Album, List<AlbumMedia>, string?, SpokesResult<List<AlbumMedia>>> commitMedia,
        Func<AlbumMedia, string> buildMediaUrl)
    {
        if (_config?.GetValue<bool>("Spokes_DemoMode") == true)
        {
            return ErrorResult(StatusCodes.Status403Forbidden, "Uploads are disabled in demo mode.", "DEMO_MODE");
        }

        if (IsUploadRateLimited(actorRateKey))
        {
            return ErrorResult(StatusCodes.Status429TooManyRequests, "Too many upload requests. Please wait a moment and try again.", "RATE_LIMITED");
        }

        if (files == null || files.Count == 0)
        {
            return ErrorResult(StatusCodes.Status400BadRequest, "No files uploaded.");
        }

        if (files.Count > FileController.MaxFilesPerUploadBatch)
        {
            return ErrorResult(StatusCodes.Status400BadRequest, $"Too many files in a single upload batch (max {FileController.MaxFilesPerUploadBatch}).");
        }

        if (_storageHealth != null && !_storageHealth.IsUploadAllowed)
        {
            return ErrorResult(StatusCodes.Status400BadRequest, "Server storage is critically full. Uploads are temporarily paused.");
        }

        var album = _albums.GetById(grant.ResourceId);
        if (album == null)
        {
            return ErrorResult(StatusCodes.Status404NotFound, "Album not found.", "NOT_FOUND");
        }

        var settings = grant.GetSettings<AlbumShareSettings>();
        if (!grant.Capabilities.Contains(ExternalShareCapabilities.Album.Upload) || !settings.AllowsGuestUploads)
        {
            return ErrorResult(StatusCodes.Status403Forbidden, "Uploads are currently closed for this album link.", "UPLOADS_CLOSED");
        }

        if (settings.MaxGuestUploads is > 0)
        {
            int currentCount = album.Media.Count(m => string.Equals(m.AddedByShareLinkId, grant.Id, StringComparison.Ordinal));
            if (currentCount + files.Count > settings.MaxGuestUploads.Value)
            {
                return ErrorResult(
                    StatusCodes.Status403Forbidden,
                    $"This event link has reached its maximum upload limit ({settings.MaxGuestUploads.Value}).",
                    "UPLOAD_LIMIT_REACHED");
            }
        }

        string? encryptionKey = null;
        if (album.IsEncrypted)
        {
            encryptionKey = _albumShareProvider.TryResolvePlainAlbumKey(album, grant);
            if (string.IsNullOrWhiteSpace(encryptionKey))
            {
                return ErrorResult(StatusCodes.Status503ServiceUnavailable, "Album encryption key is unavailable for this share link.", "ALBUM_KEY_UNAVAILABLE");
            }
        }

        var profile = _companyProfiles.Get();
        long maxFileSize = profile?.MaxFileUploadSizeBytes ?? WebUiExtensions.DefaultMaxFileUploadSizeBytes;

        long totalBatchBytes = 0;
        foreach (var file in files)
        {
            var sanitizedName = FileHelper.SanitizeDisplayFileName(file.FileName);
            if (file.Length <= 0)
            {
                return ErrorResult(StatusCodes.Status400BadRequest, $"File {sanitizedName} is empty.");
            }
            if (file.Length > maxFileSize)
            {
                return ErrorResult(StatusCodes.Status400BadRequest, $"File {sanitizedName} exceeds the max size of {maxFileSize} bytes.");
            }
            if (!IsAllowedEventMedia(file.ContentType, sanitizedName))
            {
                return ErrorResult(StatusCodes.Status400BadRequest, $"File {sanitizedName} is not a supported photo or video format.");
            }
            totalBatchBytes = totalBatchBytes <= long.MaxValue - file.Length
                ? totalBatchBytes + file.Length
                : long.MaxValue;
        }

        if (_storageHealth is { IsUploadAllowed: true, TotalBytes: > 0, AvailableFreeBytes: > 0 })
        {
            long availableBudget = _storageHealth.AvailableFreeBytes - StorageHealthService.CriticalThresholdBytes;
            if (totalBatchBytes > availableBudget)
            {
                return ErrorResult(StatusCodes.Status507InsufficientStorage, "Insufficient server disk space to process this upload batch.", "INSUFFICIENT_STORAGE");
            }
        }

        RecordUploadRequest(actorRateKey);

        List<AlbumMediaMetadata?>? extractedMetaList = null;
        if (!string.IsNullOrWhiteSpace(metadataJson))
        {
            try
            {
                extractedMetaList = JsonSerializer.Deserialize<List<AlbumMediaMetadata?>>(metadataJson, MetadataJsonOptions);
            }
            catch
            {
                // Ignore malformed client EXIF payload
            }
        }

        var fileController = CreateConfiguredFileController(httpContext);
        var (serverMaxDim, serverQuality) = fileController.ResolveUploadImageSettings("albums", bypassDownscaling: false, profile, album.Id);

        var uploadResults = new FileUploadResult[files.Count];
        Exception? processingException = null;

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 4)
        };

        await Parallel.ForEachAsync(
            Enumerable.Range(0, files.Count),
            parallelOptions,
            async (index, ct) =>
            {
                var file = files[index];
                try
                {
                    using var sourceStream = file.OpenReadStream();
                    uploadResults[index] = await fileController.ProcessAndUploadMediaFileAsync(
                        category: "albums",
                        contextId: album.Id,
                        sourceStream: sourceStream,
                        displayFileName: FileHelper.SanitizeDisplayFileName(file.FileName),
                        contentType: file.ContentType ?? _fileService.GetContentType(file.FileName),
                        sourceLength: file.Length,
                        serverMaxDim: serverMaxDim,
                        serverQuality: serverQuality,
                        encryptionKey: encryptionKey,
                        userId: auditUserId);
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref processingException, ex, null);
                }
            });

        if (processingException != null)
        {
            foreach (var written in uploadResults.Where(r => r != null && !string.IsNullOrWhiteSpace(r.FilePath)))
            {
                try { await _fileService.DeleteAsync(written.FilePath); } catch { }
            }
            return ErrorResult(StatusCodes.Status500InternalServerError, $"Failed to process file: {processingException.Message}", "UPLOAD_PROCESSING_FAILED");
        }

        var mediaItems = new List<AlbumMedia>(uploadResults.Length);
        for (int i = 0; i < uploadResults.Length; i++)
        {
            var r = uploadResults[i];
            var meta = extractedMetaList != null && i < extractedMetaList.Count ? extractedMetaList[i] : null;
            mediaItems.Add(new AlbumMedia
            {
                Id = Guid.NewGuid().ToString(),
                FileName = r.FileName,
                FilePath = r.FilePath,
                ContentType = r.ContentType,
                FileSizeBytes = r.FileSizeBytes,
                AddedAt = DateTime.UtcNow,
                HasServerThumbnail = r.HasThumbnail,
                ImageWidth = r.ImageWidth,
                ImageHeight = r.ImageHeight,
                DurationSeconds = r.DurationSeconds,
                Metadata = meta
            });
        }

        var addResult = commitMedia(album, mediaItems, encryptionKey);
        if (!addResult.IsSuccess || addResult.Value == null)
        {
            foreach (var written in uploadResults.Where(r => r != null && !string.IsNullOrWhiteSpace(r.FilePath)))
            {
                try { await _fileService.DeleteAsync(written.FilePath); } catch { }
            }

            if (string.Equals(addResult.Code, "UPLOAD_LIMIT_REACHED", StringComparison.Ordinal) ||
                string.Equals(addResult.Code, "UPLOADS_CLOSED", StringComparison.Ordinal) ||
                string.Equals(addResult.Code, "LINK_INVALID", StringComparison.Ordinal) ||
                string.Equals(addResult.Code, "FORBIDDEN", StringComparison.Ordinal))
            {
                return ErrorResult(StatusCodes.Status403Forbidden, addResult.ErrorMessage ?? "Upload is no longer allowed.", addResult.Code);
            }

            return ErrorResult(StatusCodes.Status400BadRequest, addResult.ErrorMessage ?? "Failed to save uploaded media.", addResult.Code);
        }

        var responseDtos = addResult.Value.Select(m => new PublicAlbumUploadResultDto
        {
            MediaId = m.Id,
            FileName = m.FileName,
            FilePath = buildMediaUrl(m),
            ContentType = m.ContentType,
            FileSizeBytes = m.FileSizeBytes,
            HasThumbnail = m.HasServerThumbnail,
            ImageWidth = m.ImageWidth,
            ImageHeight = m.ImageHeight,
            DurationSeconds = m.DurationSeconds,
            Category = "albums",
            ContextId = grant.Id
        }).ToList();

        return new OkObjectResult(responseDtos);
    }

    public async Task<IActionResult> ProcessVideoThumbnailAsync(
        ExternalShareLink grant,
        Album album,
        AlbumMedia media,
        IFormFile? file,
        Action markHasThumbnail)
    {
        if (file == null || file.Length == 0)
        {
            return ErrorResult(StatusCodes.Status400BadRequest, "No file uploaded.");
        }

        if (file.Length > 5 * 1024 * 1024)
        {
            return ErrorResult(StatusCodes.Status400BadRequest, "Thumbnail must be smaller than 5MB.");
        }

        if (!_fileService.TryResolveScopedFileName(media.FilePath, "albums", album.Id, out var safeName))
        {
            return new NotFoundResult();
        }

        string? encryptionKey = album.IsEncrypted
            ? _albumShareProvider.TryResolvePlainAlbumKey(album, grant)
            : null;
        if (album.IsEncrypted && string.IsNullOrWhiteSpace(encryptionKey))
        {
            return ErrorResult(StatusCodes.Status503ServiceUnavailable, "Album encryption key is unavailable.");
        }

        using var stream = file.OpenReadStream();
        using var memoryStream = new MemoryStream();
        await stream.CopyToAsync(memoryStream);
        memoryStream.Position = 0;

        if (!_imageService.TryGenerateThumbnail(memoryStream, out var thumbData) || thumbData == null)
        {
            return ErrorResult(StatusCodes.Status400BadRequest, "Invalid image format or dimensions too large.");
        }

        using (thumbData)
        {
            await _fileService.UploadThumbnailAsync("albums", album.Id, thumbData, safeName, encryptionKey);
        }

        markHasThumbnail();
        return new OkResult();
    }

    public async Task<IActionResult> ServeMediaAsync(
        HttpContext? httpContext,
        ExternalShareLink grant,
        Album album,
        AlbumMedia media,
        bool thumb,
        bool smallThumb,
        bool forceDownload,
        CancellationToken cancellationToken)
    {
        if (!_fileService.TryResolveScopedFileName(media.FilePath, "albums", album.Id, out var safeName))
        {
            return new NotFoundResult();
        }

        string? encryptionKey = album.IsEncrypted
            ? _albumShareProvider.TryResolvePlainAlbumKey(album, grant)
            : null;
        if (album.IsEncrypted && string.IsNullOrWhiteSpace(encryptionKey))
        {
            return new NotFoundResult();
        }

        var fileController = CreateConfiguredFileController(httpContext);
        return await fileController.ServePreAuthorizedFileAsync(
            category: "albums",
            contextId: album.Id,
            fileName: safeName,
            thumb: thumb,
            plainEncryptionKey: encryptionKey,
            displayFileName: media.FileName,
            smallThumb: smallThumb,
            forcePrivateNoStore: true,
            forceDownloadOverride: forceDownload,
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Streams all media files in a published Event Album directly into the HTTP response as an
    /// uncompressed (Store-mode) ZIP archive. Enforces fail-closed published status, encryption key
    /// resolution, per-client sliding-window rate limits (<see cref="MaxZipDownloadsPerMinutePerClient"/>
    /// per minute), and single-concurrent-download fencing per client.
    /// </summary>
    public async Task<IActionResult> StreamPublishedAlbumZipAsync(
        HttpContext httpContext,
        ExternalShareLink grant,
        string clientRateKey,
        CancellationToken cancellationToken,
        string? downloadAttemptId = null)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(grant);

        var settings = grant.GetSettings<AlbumShareSettings>();
        if (!settings.IsPublished)
        {
            // Strict fail-closed: return 404 (no existence oracle) while Collecting.
            return new NotFoundResult();
        }

        var album = _albums.GetById(grant.ResourceId);
        if (album == null)
        {
            return new NotFoundResult();
        }

        string? encryptionKey = album.IsEncrypted
            ? _albumShareProvider.TryResolvePlainAlbumKey(album, grant)
            : null;
        if (album.IsEncrypted && string.IsNullOrWhiteSpace(encryptionKey))
        {
            return ErrorResult(StatusCodes.Status503ServiceUnavailable, "Album encryption key is unavailable for this share link.", "ALBUM_KEY_UNAVAILABLE");
        }

        var resolvableEntries = new List<(AlbumMedia Media, string PhysicalPath)>();
        foreach (var media in album.Media.OrderBy(m => m.AddedAt))
        {
            if (!_fileService.TryResolveScopedFileName(media.FilePath, "albums", album.Id, out var safeName))
            {
                continue;
            }

            var physicalPath = _fileService.GetPhysicalPath("albums", album.Id, safeName);
            if (!File.Exists(physicalPath))
            {
                continue;
            }

            resolvableEntries.Add((media, physicalPath));
        }

        if (resolvableEntries.Count == 0)
        {
            return ErrorResult(StatusCodes.Status404NotFound, "This album has no downloadable files.", "ALBUM_EMPTY");
        }

        var slot = TryAcquireZipDownloadSlot(clientRateKey, downloadAttemptId: downloadAttemptId);
        if (!slot.Allowed)
        {
            _logger?.LogWarning(
                "[EventAlbumZip] Rate-limited ZIP download for album {AlbumId} (client={ClientKey}, inProgress={InProgress}, retryAfter={RetryAfter}s)",
                album.Id,
                clientRateKey,
                slot.AlreadyInProgress,
                slot.RetryAfterSeconds);

            if (slot.RetryAfterSeconds > 0)
            {
                httpContext.Response.Headers[HeaderNames.RetryAfter] = slot.RetryAfterSeconds.ToString();
            }

            string message = slot.AlreadyInProgress
                ? "An album download is already in progress. Please wait for it to finish."
                : $"Download limit reached ({MaxZipDownloadsPerMinutePerClient} per minute). Please wait {slot.RetryAfterSeconds} seconds and try again.";

            return ErrorResult(StatusCodes.Status429TooManyRequests, message, "RATE_LIMITED");
        }

        _logger?.LogInformation(
            "[EventAlbumZip] Streaming ZIP for album {AlbumId} ({EntryCount} files, client={ClientKey})",
            album.Id,
            resolvableEntries.Count,
            clientRateKey);

        try
        {
            var bodyControl = httpContext.Features.Get<IHttpBodyControlFeature>();
            if (bodyControl != null)
            {
                // System.IO.Compression.ZipArchive writes tiny ZIP headers and the central directory
                // synchronously on CreateEntry/Dispose; actual file payloads below stream via CopyToAsync.
                bodyControl.AllowSynchronousIO = true;
            }

            var zipFileName = BuildZipDownloadFileName(album.Title);
            var contentDisposition = new ContentDispositionHeaderValue("attachment");
            contentDisposition.SetHttpFileName(zipFileName);

            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.ContentType = "application/zip";
            httpContext.Response.Headers[HeaderNames.ContentDisposition] = contentDisposition.ToString();
            httpContext.Response.Headers[HeaderNames.CacheControl] = "private, no-store";
            httpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";

            var usedEntryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            using (var archive = new ZipArchive(httpContext.Response.Body, ZipArchiveMode.Create, leaveOpen: true))
            {
                int index = 0;
                foreach (var (media, physicalPath) in resolvableEntries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    index++;

                    Stream? sourceStream = null;
                    try
                    {
                        if (!File.Exists(physicalPath))
                        {
                            continue;
                        }

                        bool isEncryptedOnDisk = !string.IsNullOrEmpty(encryptionKey) &&
                                                 _fileService.IsFileEncrypted(physicalPath, encryptionKey);
                        sourceStream = isEncryptedOnDisk
                            ? _fileService.OpenDecryptedStream(physicalPath, encryptionKey!)
                            : new FileStream(
                                physicalPath,
                                FileMode.Open,
                                FileAccess.Read,
                                FileShare.Read,
                                bufferSize: 65536,
                                options: FileOptions.Asynchronous | FileOptions.SequentialScan);
                    }
                    catch (FileNotFoundException)
                    {
                        continue;
                    }
                    catch (DirectoryNotFoundException)
                    {
                        continue;
                    }

                    await using (sourceStream)
                    {
                        var entryName = BuildUniqueZipEntryName(media.FileName, index, usedEntryNames);
                        // Store mode (NoCompression): photos/videos are already compressed, avoiding
                        // heavy CPU usage on self-hosted servers while streaming at full I/O speed.
                        var entry = archive.CreateEntry(entryName, CompressionLevel.NoCompression);
                        entry.LastWriteTime = ClampDosZipTimestamp(media.AddedAt);

                        using var entryStream = entry.Open();
                        await sourceStream.CopyToAsync(entryStream, 65536, cancellationToken);
                    }
                }
            }

            await httpContext.Response.Body.FlushAsync(cancellationToken);
            return new EmptyResult();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Client aborted/cancelled the download mid-stream; avoid writing an error payload over a started ZIP response.
            return new EmptyResult();
        }
        finally
        {
            ReleaseActiveZipDownload(clientRateKey);
        }
    }

    public static string BuildZipDownloadFileName(string? albumTitle)
    {
        var sanitized = FileHelper.SanitizeDisplayFileName(albumTitle, "Event-Album");
        var collapsed = string.Join(' ', sanitized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Trim('.', ' ');

        if (string.IsNullOrWhiteSpace(collapsed))
        {
            collapsed = "Event-Album";
        }

        if (collapsed.Length > 80)
        {
            collapsed = collapsed[..80].Trim('.', ' ');
        }

        if (string.IsNullOrWhiteSpace(collapsed))
        {
            collapsed = "Event-Album";
        }

        return collapsed.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? collapsed
            : $"{collapsed}.zip";
    }

    public static string BuildUniqueZipEntryName(string? rawFileName, int fallbackIndex, HashSet<string> usedNames)
    {
        var sanitized = FileHelper.SanitizeDisplayFileName(rawFileName ?? string.Empty, $"item-{fallbackIndex}");
        sanitized = sanitized.Replace('/', '_').Replace('\\', '_').Trim().TrimStart('.');
        if (string.IsNullOrWhiteSpace(sanitized) || sanitized == "." || sanitized == "..")
        {
            sanitized = $"item-{fallbackIndex}";
        }

        var stem = Path.GetFileNameWithoutExtension(sanitized);
        var ext = Path.GetExtension(sanitized);
        if (string.IsNullOrWhiteSpace(stem))
        {
            stem = $"item-{fallbackIndex}";
        }

        var candidate = $"{stem}{ext}";
        int suffix = 2;
        while (!usedNames.Add(candidate))
        {
            candidate = $"{stem} ({suffix}){ext}";
            suffix++;
        }

        return candidate;
    }

    private static DateTimeOffset ClampDosZipTimestamp(DateTime utcTimestamp)
    {
        var normalized = utcTimestamp.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(utcTimestamp, DateTimeKind.Utc)
            : utcTimestamp.ToUniversalTime();
        var dto = new DateTimeOffset(normalized);
        if (dto < MinDosZipTimestamp) return MinDosZipTimestamp;
        if (dto > MaxDosZipTimestamp) return MaxDosZipTimestamp;
        return dto;
    }

    public readonly record struct ZipDownloadRateStatus(bool Allowed, int RetryAfterSeconds, bool AlreadyInProgress);

    public static ZipDownloadRateStatus GetZipDownloadRateStatus(string clientRateKey, DateTime? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(clientRateKey))
        {
            return new ZipDownloadRateStatus(Allowed: false, RetryAfterSeconds: 60, AlreadyInProgress: false);
        }

        var now = utcNow ?? DateTime.UtcNow;
        var cutoff = now - ZipDownloadWindow;

        lock (_zipRateLock)
        {
            if (_activeZipDownloadsByClient.Contains(clientRateKey))
            {
                return new ZipDownloadRateStatus(Allowed: false, RetryAfterSeconds: 5, AlreadyInProgress: true);
            }

            if (!_zipDownloadRateByClient.TryGetValue(clientRateKey, out var state))
            {
                return new ZipDownloadRateStatus(Allowed: true, RetryAfterSeconds: 0, AlreadyInProgress: false);
            }

            state.Timestamps.RemoveAll(t => t <= cutoff);
            if (state.Timestamps.Count == 0)
            {
                _zipDownloadRateByClient.Remove(clientRateKey);
                return new ZipDownloadRateStatus(Allowed: true, RetryAfterSeconds: 0, AlreadyInProgress: false);
            }

            if (state.Timestamps.Count < MaxZipDownloadsPerMinutePerClient)
            {
                return new ZipDownloadRateStatus(Allowed: true, RetryAfterSeconds: 0, AlreadyInProgress: false);
            }

            var oldest = state.Timestamps[0];
            int retryAfter = Math.Max(1, (int)Math.Ceiling((oldest + ZipDownloadWindow - now).TotalSeconds));
            return new ZipDownloadRateStatus(Allowed: false, RetryAfterSeconds: retryAfter, AlreadyInProgress: false);
        }
    }

    public static ZipDownloadRateStatus TryAcquireZipDownloadSlot(
        string clientRateKey,
        DateTime? utcNow = null,
        string? downloadAttemptId = null)
    {
        if (string.IsNullOrWhiteSpace(clientRateKey))
        {
            return new ZipDownloadRateStatus(Allowed: false, RetryAfterSeconds: 60, AlreadyInProgress: false);
        }

        var now = utcNow ?? DateTime.UtcNow;
        var cutoff = now - ZipDownloadWindow;
        var normalizedAttemptId = NormalizeDownloadAttemptId(downloadAttemptId);

        lock (_zipRateLock)
        {
            if (_activeZipDownloadsByClient.Contains(clientRateKey))
            {
                return new ZipDownloadRateStatus(Allowed: false, RetryAfterSeconds: 5, AlreadyInProgress: true);
            }

            if (!_zipDownloadRateByClient.TryGetValue(clientRateKey, out var state))
            {
                state = new ZipDownloadClientState();
                _zipDownloadRateByClient[clientRateKey] = state;
            }

            state.Timestamps.RemoveAll(t => t <= cutoff);

            // WebViews, Electron, and browser download managers frequently abort the initial navigation
            // GET after inspecting Content-Disposition: attachment and immediately re-request the exact
            // same URL in their download handler. Coalesce at most 1 handoff retry per click attempt
            // within 3 seconds so a single user click never double-charges the 2/min quota.
            if (normalizedAttemptId != null &&
                string.Equals(state.LastAttemptId, normalizedAttemptId, StringComparison.Ordinal) &&
                !state.LastAttemptHandoffUsed &&
                now >= state.LastAttemptUtc &&
                (now - state.LastAttemptUtc) <= ZipDownloadHandoffGraceWindow)
            {
                state.LastAttemptHandoffUsed = true;
                _activeZipDownloadsByClient.Add(clientRateKey);
                return new ZipDownloadRateStatus(Allowed: true, RetryAfterSeconds: 0, AlreadyInProgress: false);
            }

            if (state.Timestamps.Count >= MaxZipDownloadsPerMinutePerClient)
            {
                var oldest = state.Timestamps[0];
                int retryAfter = Math.Max(1, (int)Math.Ceiling((oldest + ZipDownloadWindow - now).TotalSeconds));
                return new ZipDownloadRateStatus(Allowed: false, RetryAfterSeconds: retryAfter, AlreadyInProgress: false);
            }

            state.Timestamps.Add(now);
            state.LastAttemptId = normalizedAttemptId;
            state.LastAttemptUtc = now;
            state.LastAttemptHandoffUsed = false;
            _activeZipDownloadsByClient.Add(clientRateKey);
            PruneStaleZipRateEntriesLocked(cutoff);
            return new ZipDownloadRateStatus(Allowed: true, RetryAfterSeconds: 0, AlreadyInProgress: false);
        }
    }

    private static string? NormalizeDownloadAttemptId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.Length is < 8 or > 64) return null;
        foreach (char c in trimmed)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_')
            {
                return null;
            }
        }
        return trimmed;
    }

    public static void ReleaseActiveZipDownload(string clientRateKey)
    {
        if (string.IsNullOrWhiteSpace(clientRateKey)) return;
        lock (_zipRateLock)
        {
            _activeZipDownloadsByClient.Remove(clientRateKey);
        }
    }

    private static void PruneStaleZipRateEntriesLocked(DateTime cutoff)
    {
        if (_zipDownloadRateByClient.Count < 256) return;

        var staleKeys = new List<string>();
        foreach (var kvp in _zipDownloadRateByClient)
        {
            kvp.Value.Timestamps.RemoveAll(t => t <= cutoff);
            if (kvp.Value.Timestamps.Count == 0 && !_activeZipDownloadsByClient.Contains(kvp.Key))
            {
                staleKeys.Add(kvp.Key);
            }
        }

        foreach (var key in staleKeys)
        {
            _zipDownloadRateByClient.Remove(key);
        }
    }

    private FileController CreateConfiguredFileController(HttpContext? httpContext)
    {
        var sp = httpContext?.RequestServices ?? _serviceProvider;
        var fileController = sp.GetService<FileController>()
            ?? ActivatorUtilities.CreateInstance<FileController>(sp);
        if (httpContext != null)
        {
            fileController.ControllerContext = new ControllerContext
            {
                HttpContext = httpContext
            };
        }
        return fileController;
    }

    private static ObjectResult ErrorResult(int statusCode, string message, string? code = null) =>
        new(SpokesResult.Failure(message, code)) { StatusCode = statusCode };

    public static bool IsAllowedEventMedia(string? contentType, string fileName)
    {
        var ext = Path.GetExtension(fileName ?? string.Empty);
        bool isAllowedImageExt = AllowedEventImageExtensions.Contains(ext);
        bool isAllowedVideoExt = AllowedEventVideoExtensions.Contains(ext);
        if (!isAllowedImageExt && !isAllowedVideoExt)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(contentType))
        {
            return true;
        }

        if (!MediaTypeHeaderValue.TryParse(contentType, out var parsed) ||
            !parsed.MediaType.HasValue)
        {
            return false;
        }

        var mediaType = parsed.MediaType.Value;
        if (mediaType.Contains("svg", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Contains("html", StringComparison.OrdinalIgnoreCase) ||
            mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mediaType, "application/pdf", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(mediaType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return isAllowedImageExt
            ? mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            : mediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsUploadRateLimited(string actorRateKey)
    {
        var cutoff = DateTime.UtcNow.AddMinutes(-1);
        lock (_rateLock)
        {
            if (!_uploadRateByActor.TryGetValue(actorRateKey, out var list)) return false;
            list.RemoveAll(t => t < cutoff);
            return list.Count >= MaxUploadRequestsPerMinutePerActor;
        }
    }

    public static void RecordUploadRequest(string actorRateKey)
    {
        var now = DateTime.UtcNow;
        var cutoff = now.AddMinutes(-1);
        lock (_rateLock)
        {
            var list = _uploadRateByActor.GetOrAdd(actorRateKey, _ => []);
            list.RemoveAll(t => t < cutoff);
            list.Add(now);
        }
    }
}

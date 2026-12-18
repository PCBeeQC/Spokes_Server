using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Middleware;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Modules;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Storage;

namespace Spokes_Server.Core.Services.Maintenance;

public class OrphanCleanupResult
{
    public int FilesScanned { get; set; }
    public int ActiveReferencesCount { get; set; }
    public int OrphansDeleted { get; set; }
    public long BytesReclaimed { get; set; }
    public List<string> Errors { get; set; } = [];
    public string FormattedBytesReclaimed => FileHelper.FormatBytes(BytesReclaimed);
}

/// <summary>
/// Scans storage directories and purges unreferenced orphaned files and stale device sessions.
/// Safe against in-flight uploads via configurable safety window.
/// </summary>
public partial class StorageMaintenanceService
{
    [GeneratedRegex(@"/spokesapi/files/(?:thumb/)?[^\s""'<>)]+", RegexOptions.IgnoreCase)]
    private static partial Regex EmbeddedFileUrlRegex();

    /// <summary>
    /// Extracts all embedded Spokes upload URLs (<c>/spokesapi/files/...</c>) from Markdown or HTML text.
    /// Shared canonical helper used by core storage maintenance and add-on module contributors.
    /// </summary>
    public static IEnumerable<string> ExtractEmbeddedFileUrls(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            yield break;
        }

        foreach (Match match in EmbeddedFileUrlRegex().Matches(text))
        {
            var value = match.Value.TrimEnd('.', ',', ';');
            if (!string.IsNullOrWhiteSpace(value))
            {
                yield return value;
            }
        }
    }

    private readonly Database _db;
    private readonly ILogger<StorageMaintenanceService> _logger;
    private readonly IReadOnlyList<IStorageMaintenanceContributor> _contributors;
    private readonly string _uploadsBasePath;
    private readonly string _pdfsBasePath;

    public StorageMaintenanceService(
        Database db,
        IConfiguration config,
        ILogger<StorageMaintenanceService> logger,
        IEnumerable<IStorageMaintenanceContributor>? contributors = null)
    {
        _db = db;
        _logger = logger;
        _contributors = contributors?.ToList() ?? [];

        var dataPath = config["DataPath"] ?? "Data";
        _uploadsBasePath = Path.Combine(dataPath, "Uploads");
        _pdfsBasePath = Path.Combine(dataPath, "PDFs");
    }

    /// <summary>
    /// Sweeps the Uploads directory and removes files not referenced by any database entity.
    /// Files modified within the safety window are preserved to avoid race conditions with active uploads.
    /// </summary>
    public virtual async Task<OrphanCleanupResult> PurgeOrphanedUploadsAsync(
        TimeSpan? safetyWindow = null,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(_uploadsBasePath))
        {
            _logger.LogInformation("[StorageMaintenance] Uploads directory does not exist at {Path}. Sweep complete.", _uploadsBasePath);
            return new OrphanCleanupResult();
        }

        return await Task.Run(() =>
        {
            var (activePaths, harvestErrors) = CollectAllActiveReferencedPaths();
            if (harvestErrors.Count > 0)
            {
                _logger.LogError(
                    "[StorageMaintenance] Aborting Uploads orphan sweep (fail-closed) due to {ErrorCount} reference harvest error(s). Zero files deleted.",
                    harvestErrors.Count);
                return new OrphanCleanupResult
                {
                    ActiveReferencesCount = activePaths.Count,
                    Errors = harvestErrors
                };
            }

            return SweepOrphanedDirectory(
                _uploadsBasePath,
                activePaths,
                safetyWindow ?? TimeSpan.FromMinutes(15),
                isSkipped: file =>
                {
                    var relativePath = Path.GetRelativePath(_uploadsBasePath, file.FullName);
                    return relativePath.StartsWith("temp", StringComparison.OrdinalIgnoreCase);
                },
                toLookupKey: file => NormalizeStoragePath(Path.GetRelativePath(_uploadsBasePath, file.FullName)),
                sweepName: "Uploads",
                cancellationToken);
        }, cancellationToken);
    }

    /// <summary>
    /// Sweeps the PDFs directory and removes rendered PDF files not referenced by any active document, quote, invoice, PO, report, or paystub.
    /// </summary>
    public virtual async Task<OrphanCleanupResult> PurgeOrphanedPdfsAsync(
        TimeSpan? safetyWindow = null,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(_pdfsBasePath))
        {
            return new OrphanCleanupResult();
        }

        return await Task.Run(() =>
        {
            var (activePdfPaths, harvestErrors) = CollectAllActivePdfRelativePaths();
            if (harvestErrors.Count > 0)
            {
                _logger.LogError(
                    "[StorageMaintenance] Aborting PDFs orphan sweep (fail-closed) due to {ErrorCount} reference harvest error(s). Zero files deleted.",
                    harvestErrors.Count);
                return new OrphanCleanupResult
                {
                    ActiveReferencesCount = activePdfPaths.Count,
                    Errors = harvestErrors
                };
            }

            return SweepOrphanedDirectory(
                _pdfsBasePath,
                activePdfPaths,
                safetyWindow ?? TimeSpan.FromMinutes(15),
                isSkipped: _ => false,
                toLookupKey: file => NormalizePdfRelativePath(Path.GetRelativePath(_pdfsBasePath, file.FullName)),
                sweepName: "PDFs",
                cancellationToken);
        }, cancellationToken);
    }

    /// <summary>
    /// Purges leaked/expired headless renderer sessions immediately and deletes stale user device sessions
    /// whose expiry or revocation exceeds <paramref name="revokedRetention"/> (default 30 days).
    /// </summary>
    public virtual int PurgeStaleDeviceSessions(TimeSpan? revokedRetention = null)
    {
        var sessionsRepo = _db.DeviceSessions;
        if (sessionsRepo == null) return 0;

        var now = DateTime.UtcNow;
        var retentionCutoff = now - (revokedRetention ?? TimeSpan.FromDays(30));
        var removedCount = 0;

        foreach (var session in sessionsRepo.GetAll().ToList())
        {
            var isLegacySystemRenderer = string.Equals(session.EmployeeId, SpokesInternalAuthConstants.SystemRendererId, StringComparison.OrdinalIgnoreCase);
            if (isLegacySystemRenderer)
            {
                sessionsRepo.Delete(session.Id);
                removedCount++;
                continue;
            }

            var isHeadlessRenderer = string.Equals(session.DeviceName, SpokesInternalAuthConstants.HeadlessRendererName, StringComparison.Ordinal);
            if (isHeadlessRenderer)
            {
                if (session.RevokedAt != null || session.ExpiresAt <= now)
                {
                    sessionsRepo.Delete(session.Id);
                    removedCount++;
                }
                continue;
            }

            var isExpiredPastRetention = session.ExpiresAt < retentionCutoff;

            if (session.RevokedAt == null && session.ExpiresAt < now && !isExpiredPastRetention)
            {
                session.RevokedAt = now;
                session.PushEndpoint = null;
                session.PushEnabled = false;
                session.PushP256dh = string.Empty;
                session.PushAuth = string.Empty;
                sessionsRepo.Save(session);
            }

            var isRevokedPastRetention = session.RevokedAt != null && session.RevokedAt < retentionCutoff;

            if (isRevokedPastRetention || isExpiredPastRetention)
            {
                sessionsRepo.Delete(session.Id);
                removedCount++;
            }
        }

        if (removedCount > 0)
        {
            _logger.LogInformation("[StorageMaintenance] Purged {Count} stale DeviceSessions.", removedCount);
        }

        return removedCount;
    }

    private OrphanCleanupResult SweepOrphanedDirectory(
        string rootDir,
        HashSet<string> activeKeys,
        TimeSpan effectiveSafetyWindow,
        Func<FileInfo, bool> isSkipped,
        Func<FileInfo, string> toLookupKey,
        string sweepName,
        CancellationToken cancellationToken)
    {
        var result = new OrphanCleanupResult { ActiveReferencesCount = activeKeys.Count };
        var cutoffTimeUtc = DateTime.UtcNow - effectiveSafetyWindow;

        _logger.LogInformation(
            "[StorageMaintenance] Starting {SweepName} orphan sweep with {Count} active references. Preserving files modified after {Cutoff:u}.",
            sweepName, activeKeys.Count, cutoffTimeUtc);

        FileInfo[] physicalFiles;
        try
        {
            physicalFiles = new DirectoryInfo(rootDir).GetFiles("*", SearchOption.AllDirectories);
        }
        catch (Exception ex)
        {
            result.Errors.Add($"Failed to enumerate files: {ex.Message}");
            _logger.LogError(ex, "[StorageMaintenance] Error enumerating files under {Path}", rootDir);
            return result;
        }

        result.FilesScanned = physicalFiles.Length;

        foreach (var file in physicalFiles)
        {
            if (cancellationToken.IsCancellationRequested) break;

            try
            {
                if (isSkipped(file)) continue;
                if (file.LastWriteTimeUtc >= cutoffTimeUtc) continue;

                var key = toLookupKey(file);
                if (!activeKeys.Contains(key))
                {
                    long fileSize = file.Length;
                    file.Delete();
                    result.OrphansDeleted++;
                    result.BytesReclaimed += fileSize;
                    _logger.LogDebug("[StorageMaintenance] Deleted {SweepName} orphan: {Key} ({Bytes} bytes)", sweepName, key, fileSize);
                }
            }
            catch (Exception ex)
            {
                result.Errors.Add($"{file.Name}: {ex.Message}");
                _logger.LogWarning(ex, "[StorageMaintenance] Failed to delete file {FullName}", file.FullName);
            }
        }

        PruneEmptyDirectories(rootDir);

        _logger.LogInformation(
            "[StorageMaintenance] {SweepName} orphan sweep finished: {Deleted} orphans deleted, {Bytes} reclaimed ({Errors} errors).",
            sweepName, result.OrphansDeleted, result.FormattedBytesReclaimed, result.Errors.Count);

        return result;
    }

    private (HashSet<string> ActivePaths, List<string> HarvestErrors) CollectAllActiveReferencedPaths()
    {
        var activePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var harvestErrors = new List<string>();

        void Register(string? rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) return;
            var normalized = NormalizeStoragePath(rawPath);
            if (!string.IsNullOrEmpty(normalized))
            {
                activePaths.Add(normalized);

                // Register companion thumbnails ({fileName}_thumb.jpg, {fileName}_thumb_sm.jpg) as well as legacy stripped-extension variant
                activePaths.Add(FileService.GetThumbnailFileName(normalized));
                activePaths.Add(FileService.GetThumbnailFileName(normalized, small: true));
                var ext = Path.GetExtension(normalized);
                if (!string.IsNullOrEmpty(ext))
                {
                    var legacyThumb = normalized[..^ext.Length] + "_thumb.jpg";
                    activePaths.Add(legacyThumb);
                }
            }
        }

        void Harvest(IHasAssociatedFiles? entity)
        {
            if (entity == null) return;
            try
            {
                foreach (var p in entity.GetAssociatedFilePaths())
                {
                    Register(p);
                }
            }
            catch (Exception ex)
            {
                harvestErrors.Add($"{entity.GetType().Name}: {ex.Message}");
                _logger.LogError(ex, "[StorageMaintenance] Error harvesting associated files from {Type}", entity.GetType().Name);
            }
        }

        void HarvestRepository<T>(string repositoryName, Func<IEnumerable<T>>? getAll) where T : IHasAssociatedFiles
        {
            if (getAll == null) return;
            try
            {
                foreach (var item in getAll())
                {
                    Harvest(item);
                }
            }
            catch (Exception ex)
            {
                harvestErrors.Add($"{repositoryName}: {ex.Message}");
                _logger.LogError(ex, "[StorageMaintenance] Error enumerating {Repository} for orphan sweep", repositoryName);
            }
        }

        // Chat Messages & Attachments
        if (_db.ChatMessages != null)
            HarvestRepository(nameof(_db.ChatMessages), () => _db.ChatMessages.GetAll());

        // Photo Albums & Media
        if (_db.Albums != null)
            HarvestRepository(nameof(_db.Albums), () => _db.Albums.GetAll());

        // Employees (Avatars)
        if (_db.Employees != null)
            HarvestRepository(nameof(_db.Employees), () => _db.Employees.GetAll());

        // Module-contributed file references (e.g. Business Projects, Quotes, Invoices, Bills, Bank Statements, Direct Transactions, Documents, PayRuns, Emails, Boards)
        foreach (var contributor in _contributors)
        {
            try
            {
                var modulePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                contributor.CollectReferencedFilePaths(modulePaths);
                foreach (var p in modulePaths)
                {
                    Register(p);
                }
            }
            catch (Exception ex)
            {
                harvestErrors.Add($"Module '{contributor.ModuleId}': {ex.Message}");
                _logger.LogError(ex, "[StorageMaintenance] Error harvesting module file paths from {ModuleId}", contributor.ModuleId);
            }
        }

        return (activePaths, harvestErrors);
    }

    private (HashSet<string> ActivePdfPaths, List<string> HarvestErrors) CollectAllActivePdfRelativePaths()
    {
        var activePdfPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var harvestErrors = new List<string>();

        foreach (var contributor in _contributors)
        {
            try
            {
                var rawPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                contributor.CollectActivePdfRelativePaths(rawPaths);
                foreach (var pdfPath in rawPaths)
                {
                    if (string.IsNullOrWhiteSpace(pdfPath)) continue;
                    var key = NormalizePdfRelativePath(pdfPath);
                    if (!string.IsNullOrEmpty(key))
                    {
                        activePdfPaths.Add(key);
                    }
                }
            }
            catch (Exception ex)
            {
                harvestErrors.Add($"Module '{contributor.ModuleId}' PDFs: {ex.Message}");
                _logger.LogError(ex, "[StorageMaintenance] Error harvesting module PDF paths from {ModuleId}", contributor.ModuleId);
            }
        }

        return (activePdfPaths, harvestErrors);
    }

    private static string NormalizePdfRelativePath(string path)
    {
        var unified = path.Trim().Replace('\\', '/');
        var marker = "/PDFs/";
        var idx = unified.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            unified = unified[(idx + marker.Length)..];
        }
        else if (unified.StartsWith("PDFs/", StringComparison.OrdinalIgnoreCase))
        {
            unified = unified["PDFs/".Length..];
        }

        return unified.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
    }

    internal static string NormalizeStoragePath(string path)
    {
        var clean = path.Trim();
        var qIdx = clean.IndexOf('?');
        if (qIdx >= 0) clean = clean[..qIdx];

        if (clean.StartsWith("/spokesapi/files/thumb/", StringComparison.OrdinalIgnoreCase))
        {
            clean = clean["/spokesapi/files/thumb/".Length..];
        }
        else if (clean.StartsWith("/spokesapi/files/", StringComparison.OrdinalIgnoreCase))
        {
            clean = clean["/spokesapi/files/".Length..];
        }
        else if (clean.StartsWith("Uploads/", StringComparison.OrdinalIgnoreCase))
        {
            clean = clean["Uploads/".Length..];
        }

        if (clean.Contains('%', StringComparison.Ordinal))
        {
            try
            {
                clean = Uri.UnescapeDataString(clean);
            }
            catch (UriFormatException)
            {
                // Preserve original literal string if '%' is not part of a valid escape sequence
            }
        }

        return clean.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
    }

    private static void PruneEmptyDirectories(string rootDir)
    {
        try
        {
            foreach (var dir in Directory.GetDirectories(rootDir, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
            {
                try
                {
                    if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        Directory.Delete(dir);
                    }
                }
                catch { /* Ignore directory deletion locks */ }
            }
        }
        catch { /* Ignore enumeration errors */ }
    }
}

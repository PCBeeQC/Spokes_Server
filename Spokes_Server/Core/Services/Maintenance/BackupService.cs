using System.IO.Compression;
using System.Security.Cryptography;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Services.Logging;
using Spokes_Server.Aggregate;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Services.Maintenance.Destinations;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Exceptions;
using Spokes_Server.Core.Helpers;

namespace Spokes_Server.Core.Services.Maintenance;

public class BackupService : BackgroundService
{
    private static readonly HashSet<string> PrimarySpokesRootMarkers = new(StringComparer.OrdinalIgnoreCase)
    {
        "Settings",
        "keys",
        "Global",
        "Employees",
        "Teams",
        "CalendarEvents",
        "DeviceSessions",
        "OpenIdAccounts",
        "PushSubscriptions",
        "Albums",
        "Polls",
        "chat",
        "chat-categories",
        "physical-voice-rooms",
        "Communication",
        "Uploads",
        "Attachments",
        "casdoor"
    };

    private readonly ILogger<BackupService> _logger;
    private readonly CompanyProfileRepository _companyProfiles;
    private readonly IConfiguration _config;
    private readonly string _dataPath;
    private readonly DiskPersistenceService? _persistence;
    private readonly Database? _db;
    private readonly IBackupEncryptionService _encryption;
    private readonly BackupDestinationCoordinator? _destinationCoordinator;
    private readonly ISystemLogService? _systemLog;
    private readonly IEnumerable<Spokes_Server.Core.Modules.IBackupScopeContributor> _backupScopeContributors;
    private readonly ICasdoorProcessController _casdoorProcessController;

    private int _isRunningState;

    public DateTime? LastBackupAt { get; private set; }
    public string LastBackupStatus { get; private set; } = "Never run";
    public bool IsRunning => Volatile.Read(ref _isRunningState) == 1;
    public bool IsLocalBackupInProgress { get; private set; }
    public LocalBackupProgress CurrentProgress { get; private set; } = LocalBackupProgress.Idle;

    public event Action? OnLocalBackupStateChanged;
    public event Action<LocalBackupProgress>? OnLocalBackupProgressChanged;

    private LocalBackupStage _lastReportStage = LocalBackupStage.Idle;
    private double _lastReportPct = -1.0;
    private DateTime _lastReportTime = DateTime.MinValue;

    private void ReportProgress(LocalBackupStage stage, long processed, long total, int filesDone, int totalFiles, string? fileName = null, string? error = null)
    {
        double pct;
        if (total > 0)
        {
            pct = Math.Clamp((double)processed / total * 100.0, 0, 100);
        }
        else if (totalFiles > 0)
        {
            pct = Math.Clamp((double)filesDone / totalFiles * 100.0, 0, 100);
        }
        else
        {
            pct = stage == LocalBackupStage.Completed ? 100.0 : 0.0;
        }

        var now = DateTime.UtcNow;

        bool shouldReport = stage != _lastReportStage ||
                            pct >= 100 ||
                            Math.Abs(pct - _lastReportPct) >= 1.0 ||
                            (now - _lastReportTime).TotalMilliseconds >= 150;

        if (shouldReport)
        {
            _lastReportStage = stage;
            _lastReportPct = pct;
            _lastReportTime = now;

            CurrentProgress = new LocalBackupProgress(stage, pct, processed, total, filesDone, totalFiles, fileName, error);
            OnLocalBackupProgressChanged?.Invoke(CurrentProgress);
            OnLocalBackupStateChanged?.Invoke();
        }
    }

    public BackupService(
        ILogger<BackupService> logger,
        CompanyProfileRepository companyProfiles,
        IConfiguration config,
        ISystemLogService? systemLog = null)
        : this(logger, companyProfiles, config, null, null, null, null, systemLog)
    {
    }

    public BackupService(
        ILogger<BackupService> logger,
        CompanyProfileRepository companyProfiles,
        IConfiguration config,
        DiskPersistenceService? persistence,
        Database? db,
        ISystemLogService? systemLog = null)
        : this(logger, companyProfiles, config, persistence, db, null, null, systemLog)
    {
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public BackupService(
        ILogger<BackupService> logger,
        CompanyProfileRepository companyProfiles,
        IConfiguration config,
        DiskPersistenceService? persistence,
        Database? db,
        IBackupEncryptionService? encryption,
        BackupDestinationCoordinator? destinationCoordinator,
        ISystemLogService? systemLog = null,
        IEnumerable<Spokes_Server.Core.Modules.IBackupScopeContributor>? backupScopeContributors = null,
        ICasdoorProcessController? casdoorProcessController = null)
    {
        _logger = logger;
        _companyProfiles = companyProfiles;
        _config = config;
        _dataPath = config?["DataPath"] ?? "Data";
        _persistence = persistence;
        _db = db;
        _encryption = encryption ?? new BackupEncryptionService();
        _destinationCoordinator = destinationCoordinator;
        _systemLog = systemLog;
        _backupScopeContributors = backupScopeContributors ?? [];
        _casdoorProcessController = casdoorProcessController ?? new SupervisorCasdoorProcessController(logger);

        PurgeLeftoverStaging();
    }

    private void PurgeLeftoverStaging()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_dataPath)) return;

            var backupDir = Path.Combine(_dataPath, "Backups");
            if (!Directory.Exists(backupDir)) return;

            var stagingBase = Path.Combine(backupDir, ".staging");
            if (Directory.Exists(stagingBase))
            {
                Directory.Delete(stagingBase, recursive: true);
            }

            foreach (var leftoverTmp in Directory.GetFiles(backupDir, "*.tmp.zip", SearchOption.TopDirectoryOnly))
            {
                try { File.Delete(leftoverTmp); } catch { }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to purge leftover backup staging directories on startup");
        }
    }

    internal string? ResolveMasterPasswordForValidation(string? explicitBackupPassword = null)
        => ResolveMasterPassword(_companyProfiles.Get(), explicitBackupPassword);

    private string? ResolveMasterPassword(CompanyProfile? profile, string? explicitBackupPassword = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitBackupPassword))
        {
            return explicitBackupPassword;
        }

        return _config["SPOKES_MASTER_PASSWORD"]
            ?? Environment.GetEnvironmentVariable("SPOKES_MASTER_PASSWORD")
            ?? profile?.PublicChannelMasterPassword;
    }

    private static bool IsCompletedBackupArchive(FileInfo f) =>
        BackupFileScanner.IsCompletedBackupArchiveFileName(f.Name);

    internal const int DefaultMaxRestoreArchiveEntries = 500_000;
    internal const long DefaultMaxRestoreUncompressedGb = 100L;
    private const long BytesPerGb = 1024L * 1024L * 1024L;
    private const long ZipBombRatioMinEntryBytes = 1024 * 1024; // Only enforce ratio check on entries > 1 MB
    private const double MaxCompressionRatio = 100.0;

    internal static (int MaxEntries, long MaxUncompressedBytes) ResolveRestoreLimits(IConfiguration? config)
    {
        int maxEntries = DefaultMaxRestoreArchiveEntries;
        var entriesRaw = config?["SPOKES_MAX_RESTORE_ENTRIES"]
            ?? config?["Backup:MaxRestoreArchiveEntries"]
            ?? Environment.GetEnvironmentVariable("SPOKES_MAX_RESTORE_ENTRIES");
        if (int.TryParse(entriesRaw, out var parsedEntries) && parsedEntries > 0)
        {
            maxEntries = parsedEntries;
        }

        long maxGb = DefaultMaxRestoreUncompressedGb;
        var gbRaw = config?["SPOKES_MAX_RESTORE_GB"]
            ?? config?["Backup:MaxRestoreUncompressedGb"]
            ?? Environment.GetEnvironmentVariable("SPOKES_MAX_RESTORE_GB");
        if (long.TryParse(gbRaw, out var parsedGb) && parsedGb > 0)
        {
            maxGb = parsedGb;
        }

        long maxBytes = maxGb >= long.MaxValue / BytesPerGb
            ? long.MaxValue
            : maxGb * BytesPerGb;

        return (maxEntries, maxBytes);
    }

    private static void CreateRestrictedStagingDirectory(string dirPath, ILogger logger)
    {
        Directory.CreateDirectory(dirPath);
        try
        {
            FileHelper.SetOwnerOnlyPermissions(dirPath, isDirectory: true);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to apply restrictive permissions on staging directory: {Dir}", dirPath);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var profile = _companyProfiles.Get();
                if (profile != null && profile.BackupsEnabled)
                {
                    var now = TimeZoneHelper.GetCompanyTime(_companyProfiles);
                    if (TimeOnly.TryParse(profile.BackupTimeLocal, out var scheduledTime))
                    {
                        var scheduledToday = new DateTime(now.Year, now.Month, now.Day,
                            scheduledTime.Hour, scheduledTime.Minute, 0, DateTimeKind.Local);

                        // Check if we're within the minute of the scheduled time and haven't run today
                        if (Math.Abs((now - scheduledToday).TotalSeconds) < 45 &&
                            (LastBackupAt == null || LastBackupAt.Value.Date != now.Date))
                        {
                            await RunBackupInternal(isManual: false);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in backup scheduler loop");
            }

            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        }
    }

    public Task<BackupResult> RunBackupNowAsync() => RunBackupInternal(isManual: true);

    private async Task<BackupResult> RunBackupInternal(bool isManual)
    {
        if (Interlocked.CompareExchange(ref _isRunningState, 1, 0) != 0)
            return BackupResult.Busy();

        try
        {
            IsLocalBackupInProgress = true;
            ReportProgress(LocalBackupStage.Preparing, 0, 0, 0, 0);

            if (_persistence != null)
            {
                await _persistence.FlushAllAsync();
            }

            var profile = _companyProfiles.Get();
            bool encrypt = profile?.Backup.EncryptBackupsWithMasterPassword ?? false;
            string? masterPassword = null;

            // Validate SPOKES_MASTER_PASSWORD BEFORE creating tempZipPath so no plaintext .tmp.zip is ever written when misconfigured
            if (encrypt)
            {
                masterPassword = ResolveMasterPassword(profile);
                if (string.IsNullOrWhiteSpace(masterPassword))
                {
                    throw new InvalidOperationException("Cannot encrypt backup: SPOKES_MASTER_PASSWORD is not configured in the server environment.");
                }
            }

            var backupDir = Path.Combine(_dataPath, "Backups");
            CreateRestrictedStagingDirectory(backupDir, _logger);

            var timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd_HHmmss");
            var prefix = isManual ? "Spokes_Backup_Manual_" : "Spokes_Backup_";

            var extension = encrypt ? ".spkbackup" : ".zip";
            var finalBackupPath = Path.Combine(backupDir, $"{prefix}{timestamp}{extension}");
            var tempZipPath = Path.Combine(backupDir, $"{prefix}{timestamp}.{Guid.NewGuid():N}.tmp.zip");

            // Scan candidate files to determine total bytes and file count
            var includeEmployeeEmails = _backupScopeContributors.Any(c => c.ShouldBackupEmployeeEmails());
            var (candidateFiles, totalUncompressedBytes) = BackupFileScanner.ScanCandidateFiles(
                _dataPath,
                includeEmployeeEmails,
                _backupScopeContributors);

            int totalFiles = candidateFiles.Count;
            ReportProgress(LocalBackupStage.Archiving, 0, totalUncompressedBytes, 0, totalFiles);

            try
            {
                // Create the zip, streaming entries and reporting progress
                await Task.Run(async () =>
                {
                    using (var createStream = new FileStream(tempZipPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                    {
                        FileHelper.SetOwnerOnlyPermissions(tempZipPath, isDirectory: false);
                        using var zip = new ZipArchive(createStream, ZipArchiveMode.Create, leaveOpen: false);
                        long bytesProcessed = 0;
                        int filesProcessed = 0;
                        var buffer = new byte[81920];

                        foreach (var (file, zipEntryName) in candidateFiles)
                        {
                            var entry = zip.CreateEntry(zipEntryName, CompressionLevel.Optimal);
                            try
                            {
                                using var fileStream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true);
                                using var entryStream = entry.Open();
                                int bytesRead;
                                while ((bytesRead = await fileStream.ReadAsync(buffer)) > 0)
                                {
                                    await entryStream.WriteAsync(buffer.AsMemory(0, bytesRead));
                                    bytesProcessed += bytesRead;
                                    ReportProgress(LocalBackupStage.Archiving, bytesProcessed, totalUncompressedBytes, filesProcessed, totalFiles, zipEntryName);
                                }
                            }
                            catch (FileNotFoundException)
                            {
                                // File was removed concurrently between pre-scan and zip, continue gracefully
                            }

                            filesProcessed++;
                            ReportProgress(LocalBackupStage.Archiving, bytesProcessed, totalUncompressedBytes, filesProcessed, totalFiles, zipEntryName);
                        }
                    }
                });

                if (encrypt)
                {
                    var zipFileInfo = new FileInfo(tempZipPath);
                    long totalZipBytes = zipFileInfo.Length;
                    ReportProgress(LocalBackupStage.Encrypting, 0, totalZipBytes, 0, 0);

                    var encProgress = new SynchronousProgress<long>(bytesEncrypted =>
                    {
                        ReportProgress(LocalBackupStage.Encrypting, bytesEncrypted, totalZipBytes, 0, 0);
                    });

                    await using (var input = File.OpenRead(tempZipPath))
                    await using (var output = new FileStream(finalBackupPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        FileHelper.SetOwnerOnlyPermissions(finalBackupPath, isDirectory: false);
                        await _encryption!.EncryptBackupAsync(input, output, masterPassword!, encProgress);
                    }
                }
                else
                {
                    // Atomic move
                    File.Move(tempZipPath, finalBackupPath, overwrite: true);
                    FileHelper.SetOwnerOnlyPermissions(finalBackupPath, isDirectory: false);
                }
            }
            catch
            {
                if (encrypt && File.Exists(finalBackupPath))
                {
                    try { File.Delete(finalBackupPath); } catch { }
                }
                throw;
            }
            finally
            {
                if (File.Exists(tempZipPath))
                {
                    try { File.Delete(tempZipPath); } catch { }
                }
            }

            var finalFileInfo = new FileInfo(finalBackupPath);
            long finalArchiveBytes = finalFileInfo.Exists ? finalFileInfo.Length : 0;

            ReportProgress(LocalBackupStage.Finalizing, finalArchiveBytes, finalArchiveBytes, totalFiles, totalFiles);

            // Prune old backups
            var retention = profile?.BackupRetentionCount ?? 5;
            PruneBackups(backupDir, retention);

            LastBackupAt = DateTime.UtcNow;
            LastBackupStatus = "Success";
            IsLocalBackupInProgress = false;
            ReportProgress(LocalBackupStage.Completed, finalArchiveBytes, finalArchiveBytes, totalFiles, totalFiles);
            _logger.LogInformation("Backup created successfully: {Path}", finalBackupPath);

            var sizeFormatted = FileHelper.FormatBytes(finalArchiveBytes);

            _systemLog?.LogInfo("Backup",
                $"Backup created successfully: {Path.GetFileName(finalBackupPath)}",
                $"Type: {(isManual ? "Manual" : "Scheduled")}\nFile: {Path.GetFileName(finalBackupPath)}\nPath: {finalBackupPath}\nSize: {sizeFormatted} ({finalFileInfo.Length:N0} bytes)");

            // Dispatch to remote destinations if configured
            if (_destinationCoordinator != null)
            {
                try
                {
                    var remoteResults = await _destinationCoordinator.DispatchUploadAsync(finalBackupPath, Path.GetFileName(finalBackupPath));
                    foreach (var (dest, res) in remoteResults)
                    {
                        if (res.Success)
                        {
                            _logger?.LogInformation("Remote backup uploaded to {Destination}: {File}", dest, Path.GetFileName(finalBackupPath));
                            _systemLog?.LogInfo("Backup", $"Remote backup uploaded to {dest}: {Path.GetFileName(finalBackupPath)}");
                        }
                        else
                        {
                            _logger?.LogWarning("Remote backup to {Destination} failed: {Error}", dest, res.ErrorMessage);
                            _systemLog?.LogError("Backup", $"Remote backup to {dest} failed: {res.ErrorMessage}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "Error uploading to remote backup destinations");
                }
            }

            return BackupResult.Succeeded(finalBackupPath);
        }
        catch (Exception ex)
        {
            IsLocalBackupInProgress = false;
            LastBackupStatus = $"Failed: {ex.Message}";
            ReportProgress(LocalBackupStage.Failed, 0, 0, 0, 0, error: ex.Message);
            _logger.LogError(ex, "Backup failed");
            _systemLog?.LogError("Backup", $"Backup failed: {ex.Message}", ex.ToString());
            return BackupResult.Failed(ex.Message);
        }
        finally
        {
            IsLocalBackupInProgress = false;
            Interlocked.Exchange(ref _isRunningState, 0);
            OnLocalBackupStateChanged?.Invoke();
        }
    }

    private void PruneBackups(string backupDir, int retentionCount)
    {
        try
        {
            var backups = new DirectoryInfo(backupDir)
                .GetFiles("Spokes_Backup_*.*", SearchOption.TopDirectoryOnly)
                .Where(f => !f.Name.Contains("_Manual_", StringComparison.OrdinalIgnoreCase))
                .Where(IsCompletedBackupArchive)
                .OrderByDescending(f => f.CreationTimeUtc)
                .ToList();

            if (backups.Count > retentionCount)
            {
                foreach (var old in backups.Skip(retentionCount))
                {
                    old.Delete();
                    _logger.LogInformation("Pruned old backup: {Name}", old.Name);
                    _systemLog?.LogInfo("Backup", $"Pruned old backup: {old.Name}");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to prune old backups");
            _systemLog?.LogError("Backup", $"Failed to prune old backups: {ex.Message}", ex.ToString());
        }
    }

    public List<BackupFileInfo> GetBackups()
    {
        var backupDir = Path.Combine(_dataPath, "Backups");
        if (!Directory.Exists(backupDir))
            return [];

        return new DirectoryInfo(backupDir)
            .GetFiles("Spokes_Backup_*.*", SearchOption.TopDirectoryOnly)
            .Where(IsCompletedBackupArchive)
            .OrderByDescending(f => f.CreationTimeUtc)
            .Select(f => new BackupFileInfo
            {
                FileName = f.Name,
                FilePath = f.FullName,
                SizeBytes = f.Length,
                CreatedAt = f.CreationTimeUtc
            })
            .ToList();
    }

    public void DeleteBackup(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;

        var backupDir = Path.GetFullPath(Path.Combine(_dataPath, "Backups"));
        if (!backupDir.EndsWith(Path.DirectorySeparatorChar)) backupDir += Path.DirectorySeparatorChar;
        var stagingDir = Path.Combine(backupDir, ".staging") + Path.DirectorySeparatorChar;

        var fullPath = Path.GetFullPath(filePath);
        if (File.Exists(fullPath) &&
            fullPath.StartsWith(backupDir, StringComparison.OrdinalIgnoreCase) &&
            !fullPath.StartsWith(stagingDir, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(fullPath);
            _systemLog?.LogInfo("Backup", $"Deleted backup: {Path.GetFileName(fullPath)}");
        }
    }

    public string CreateRestoreUploadStagingPath(string extension = ".spkbackup")
    {
        var stagingRootDir = Path.GetFullPath(Path.Combine(_dataPath, "Backups", ".staging"));
        CreateRestrictedStagingDirectory(stagingRootDir, _logger);
        var safeExt = string.IsNullOrWhiteSpace(extension) ? ".spkbackup" : (extension.StartsWith('.') ? extension : "." + extension);
        return Path.Combine(stagingRootDir, $"spokes_restore_{Guid.NewGuid():N}{safeExt}");
    }

    public virtual Task<BackupRestoreResult> RestoreBackupAsync(string filePath, ILogger? logger, CancellationToken cancellationToken)
        => RestoreBackupAsync(filePath, logger, cancellationToken, null, null);

    public virtual Task<BackupRestoreResult> RestoreBackupAsync(string filePath, ILogger? logger = null, CancellationToken cancellationToken = default, IProgress<BackupRestoreProgress>? progress = null)
        => RestoreBackupAsync(filePath, logger, cancellationToken, progress, null);

    public virtual async Task<BackupRestoreResult> RestoreBackupAsync(
        string filePath,
        ILogger? logger,
        CancellationToken cancellationToken,
        IProgress<BackupRestoreProgress>? progress,
        string? backupPassword)
    {
        var targetLogger = logger ?? _logger;

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            targetLogger.LogWarning("RestoreBackupAsync failed: backup file not found at '{Path}'", filePath);
            return BackupRestoreResult.Failed("Backup file not found.", exception: new FileNotFoundException("Backup file not found", filePath ?? string.Empty));
        }

        if (Interlocked.CompareExchange(ref _isRunningState, 1, 0) != 0)
        {
            return BackupRestoreResult.Failed("A backup or restore operation is already in progress. Please wait for it to finish.");
        }

        progress?.Report(new BackupRestoreProgress("Checking backup file...", 5));

        var fullFilePath = Path.GetFullPath(filePath);
        var fullDataPath = Path.GetFullPath(_dataPath);
        if (!fullDataPath.EndsWith(Path.DirectorySeparatorChar))
        {
            fullDataPath += Path.DirectorySeparatorChar;
        }

        var stagingRootDir = Path.GetFullPath(Path.Combine(_dataPath, "Backups", ".staging"));
        string effectiveZipPath = fullFilePath;
        string? tempDecryptedZip = null;

        try
        {
            // Detect if archive is encrypted (.spkbackup or SPKENC01 magic bytes)
            bool isEncrypted = _encryption.IsEncryptedFile(fullFilePath);

            if (isEncrypted)
            {
                var masterPassword = ResolveMasterPassword(_companyProfiles.Get(), backupPassword);
                if (string.IsNullOrWhiteSpace(masterPassword))
                {
                    return BackupRestoreResult.Failed("Cannot restore encrypted backup: SPOKES_MASTER_PASSWORD is not configured in the server environment.");
                }

                progress?.Report(new BackupRestoreProgress("Decrypting encrypted backup...", 15));

                CreateRestrictedStagingDirectory(stagingRootDir, targetLogger);
                tempDecryptedZip = Path.Combine(stagingRootDir, $"spokes_decrypted_{Guid.NewGuid():N}.zip");
                await using (var input = File.OpenRead(fullFilePath))
                await using (var output = new FileStream(tempDecryptedZip, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    FileHelper.SetOwnerOnlyPermissions(tempDecryptedZip, isDirectory: false);
                    await _encryption.DecryptBackupAsync(input, output, masterPassword, cancellationToken);
                }

                effectiveZipPath = tempDecryptedZip;
            }

            var (maxRestoreEntries, maxRestoreUncompressedBytes) = ResolveRestoreLimits(_config);

            // 1. Validate it's a valid zip and pre-validate all entries against Zip Slip path traversal
            // BEFORE deleting any existing database files to prevent data loss on invalid or malicious archives.
            progress?.Report(new BackupRestoreProgress("Validating archive integrity...", 20));
            try
            {
                using var zip = ZipFile.OpenRead(effectiveZipPath);
                if (zip.Entries.Count > maxRestoreEntries)
                {
                    targetLogger.LogError("RestoreBackupAsync failed: archive exceeds max entry count ({Count} > {Limit})", zip.Entries.Count, maxRestoreEntries);
                    return BackupRestoreResult.Failed("Backup archive exceeds maximum allowed entry count.", exception: new IOException("Backup archive exceeds maximum allowed entry count."));
                }

                long declaredTotalBytes = 0;
                foreach (var entry in zip.Entries)
                {
                    // Reject Unix symlink entries (S_IFLNK = 0xA000 in upper 16 bits of ExternalAttributes)
                    if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                    {
                        targetLogger.LogError("RestoreBackupAsync failed: zip entry '{Entry}' is a symbolic link", entry.FullName);
                        return BackupRestoreResult.Failed("Backup archive contains prohibited symbolic link entries.", exception: new IOException("Backup archive contains prohibited symbolic link entries."));
                    }

                    declaredTotalBytes += Math.Max(0L, entry.Length);
                    if (declaredTotalBytes > maxRestoreUncompressedBytes)
                    {
                        targetLogger.LogError("RestoreBackupAsync failed: archive declared uncompressed size exceeds safety cap");
                        return BackupRestoreResult.Failed("Backup archive exceeds maximum allowed uncompressed size.", exception: new IOException("Backup archive exceeds maximum allowed uncompressed size."));
                    }

                    if (entry.Length >= ZipBombRatioMinEntryBytes &&
                        entry.CompressedLength > 0 &&
                        (double)entry.Length / entry.CompressedLength > MaxCompressionRatio)
                    {
                        targetLogger.LogError("RestoreBackupAsync failed: zip entry '{Entry}' exceeded compression ratio safety limit", entry.FullName);
                        return BackupRestoreResult.Failed("Backup archive failed compression safety verification.", exception: new IOException("Backup archive failed compression safety verification."));
                    }

                    var safeEntryName = entry.FullName.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                    var destinationPath = Path.GetFullPath(Path.Combine(fullDataPath, safeEntryName));

                    if (!destinationPath.StartsWith(fullDataPath, StringComparison.OrdinalIgnoreCase))
                    {
                        targetLogger.LogError("RestoreBackupAsync failed: zip entry '{Entry}' resolves outside data directory", entry.FullName);
                        return BackupRestoreResult.Failed("Zip entry is outside of the target directory.", exception: new IOException("Zip entry is outside of the target directory."));
                    }
                }
            }
            catch (InvalidDataException ex)
            {
                targetLogger.LogError(ex, "RestoreBackupAsync failed: invalid backup file format");
                return BackupRestoreResult.Failed("Invalid backup file format.", exception: new InvalidDataException("Invalid backup file format.", ex));
            }
            catch (Exception ex)
            {
                targetLogger.LogError(ex, "RestoreBackupAsync pre-validation failed");
                return BackupRestoreResult.Failed(ex.Message, exception: ex);
            }

            CreateRestrictedStagingDirectory(stagingRootDir, targetLogger);
            var stagingDir = Path.Combine(stagingRootDir, Guid.NewGuid().ToString("N"));
            var fullStagingPath = Path.GetFullPath(stagingDir);
            if (!fullStagingPath.EndsWith(Path.DirectorySeparatorChar))
            {
                fullStagingPath += Path.DirectorySeparatorChar;
            }

            try
            {
                CreateRestrictedStagingDirectory(stagingDir, targetLogger);

                // 2. Extract backup entries into staging directory first
                using (var zip = ZipFile.OpenRead(effectiveZipPath))
                {
                    int totalEntries = zip.Entries.Count;
                    int extractedCount = 0;
                    long totalExtractedBytes = 0;
                    var copyBuffer = new byte[81920];

                    foreach (var entry in zip.Entries)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        var safeEntryName = entry.FullName.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                        var stagedEntryPath = Path.GetFullPath(Path.Combine(fullStagingPath, safeEntryName));

                        if (!stagedEntryPath.StartsWith(fullStagingPath, StringComparison.OrdinalIgnoreCase))
                        {
                            targetLogger.LogError("RestoreBackupAsync failed: zip entry '{Entry}' resolves outside staging directory", entry.FullName);
                            return BackupRestoreResult.Failed("Zip entry is outside of the target directory.", exception: new IOException("Zip entry is outside of the target directory."));
                        }

                        if (string.IsNullOrEmpty(entry.Name) || safeEntryName.EndsWith(Path.DirectorySeparatorChar))
                        {
                            Directory.CreateDirectory(stagedEntryPath);
                        }
                        else
                        {
                            var dir = Path.GetDirectoryName(stagedEntryPath);
                            if (!string.IsNullOrEmpty(dir))
                            {
                                Directory.CreateDirectory(dir);
                            }

                            long entryExtractedBytes = 0;
                            await using (var entryStream = entry.Open())
                            await using (var outputStream = new FileStream(stagedEntryPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                            {
                                int read;
                                while ((read = await entryStream.ReadAsync(copyBuffer, cancellationToken)) > 0)
                                {
                                    entryExtractedBytes += read;
                                    totalExtractedBytes += read;
                                    if (totalExtractedBytes > maxRestoreUncompressedBytes ||
                                        (entryExtractedBytes >= ZipBombRatioMinEntryBytes &&
                                         entry.CompressedLength > 0 &&
                                         (double)entryExtractedBytes / entry.CompressedLength > MaxCompressionRatio))
                                    {
                                        targetLogger.LogError("RestoreBackupAsync aborted: zip-bomb safety threshold exceeded during extraction of '{Entry}'", entry.FullName);
                                        return BackupRestoreResult.Failed("Backup archive exceeded safety extraction limits.", exception: new IOException("Backup archive exceeded safety extraction limits."));
                                    }
                                    await outputStream.WriteAsync(copyBuffer.AsMemory(0, read), cancellationToken);
                                }
                            }
                        }

                        extractedCount++;
                        int extractPct = 30 + (totalEntries > 0 ? (int)(extractedCount * 45.0 / totalEntries) : 35);
                        progress?.Report(new BackupRestoreProgress("Extracting backup files...", extractPct, safeEntryName));
                    }
                }

                // 2b. Unwrap GitHub zipball top-level directory (e.g. "owner-repo-sha/" + optional "TargetFolder/")
                var stagingRootWithoutTrailingSep = fullStagingPath.TrimEnd(Path.DirectorySeparatorChar);
                var configuredGitHubFolder = _companyProfiles.Get()?.Backup.GitHub.TargetFolder;
                var moduleRootMarkers = _backupScopeContributors.SelectMany(c => c.GetDataDirectoryNames());
                var effectiveStagingRoot = ResolveEffectiveBackupStagingRoot(stagingRootWithoutTrailingSep, configuredGitHubFolder, moduleRootMarkers);
                if (!effectiveStagingRoot.StartsWith(stagingRootWithoutTrailingSep, StringComparison.OrdinalIgnoreCase))
                {
                    effectiveStagingRoot = stagingRootWithoutTrailingSep;
                }

                if (!string.Equals(effectiveStagingRoot, stagingRootWithoutTrailingSep, StringComparison.OrdinalIgnoreCase))
                {
                    var bootstrapGitKeep = Path.Combine(effectiveStagingRoot, ".gitkeep");
                    if (File.Exists(bootstrapGitKeep))
                    {
                        try { File.Delete(bootstrapGitKeep); } catch { }
                    }
                }

                // Flush all pending writes to disk to prevent sharing violations during restore
                if (_persistence != null)
                {
                    await _persistence.FlushAllAsync();
                }

                progress?.Report(new BackupRestoreProgress("Restoring data files...", 85));

                // 3. Extraction succeeded; now clear current Data directory (except Backups and the backup archive itself)
                var dataDir = new DirectoryInfo(_dataPath);
                if (dataDir.Exists)
                {
                    foreach (var file in dataDir.GetFiles())
                    {
                        if (file.FullName.Equals(fullFilePath, StringComparison.OrdinalIgnoreCase)) continue;
                        if (file.Extension == ".tmp") continue;

                        try { file.Delete(); } catch (Exception ex) { targetLogger.LogWarning(ex, "Failed to delete file: {FileName}", file.Name); }
                    }

                    foreach (var dir in dataDir.GetDirectories())
                    {
                        if (dir.Name.Equals("Backups", StringComparison.OrdinalIgnoreCase)) continue;
                        try { dir.Delete(recursive: true); } catch (Exception ex) { targetLogger.LogWarning(ex, "Failed to delete directory: {DirName}", dir.Name); }
                    }
                }
                else
                {
                    Directory.CreateDirectory(_dataPath);
                }

                // 4. Copy staged files and directories to the destination data directory
                CopyExtractedDirectory(effectiveStagingRoot, fullDataPath, targetLogger);

                // 5. Reload Database
                progress?.Report(new BackupRestoreProgress("Reloading database & services...", 95));
                _db?.ReloadAll();

                targetLogger.LogInformation("Database restored from backup: {Path}", filePath);
                _systemLog?.LogInfo("Backup", $"Database restored from backup: {Path.GetFileName(filePath)}");

                bool casdoorRestarted = false;
                var restoredSysConfig = _db?.SystemConfigs.Get();
                if (restoredSysConfig?.ProviderType == IdpType.BuiltInCasdoor)
                {
                    casdoorRestarted = await SyncAndRestartRestoredCasdoorAsync(fullDataPath, restoredSysConfig, targetLogger, cancellationToken);
                }

                progress?.Report(new BackupRestoreProgress("Restore completed successfully!", 100));
                return BackupRestoreResult.Succeeded(casdoorRestarted, details: $"Restored from {Path.GetFileName(filePath)}");
            }
            finally
            {
                try
                {
                    if (Directory.Exists(fullStagingPath))
                    {
                        Directory.Delete(fullStagingPath, recursive: true);
                    }
                }
                catch (Exception cleanupEx)
                {
                    targetLogger.LogWarning(cleanupEx, "Failed to clean up staging directory: {Dir}", fullStagingPath);
                }
            }
        }
        catch (InvalidMasterPasswordException ex)
        {
            targetLogger.LogError(ex, "RestoreBackupAsync failed: master password mismatch");
            return BackupRestoreResult.Failed("Backup decryption failed: The server's SPOKES_MASTER_PASSWORD does not match the password used to encrypt this backup.", exception: ex);
        }
        catch (CryptographicException ex)
        {
            targetLogger.LogError(ex, "RestoreBackupAsync failed: backup decryption or integrity verification failed");
            return BackupRestoreResult.Failed("Invalid backup file format.", exception: ex);
        }
        catch (Exception ex)
        {
            targetLogger.LogError(ex, "Failed during backup restoration execution");
            _systemLog?.LogError("Backup", $"Failed during backup restoration: {ex.Message}", ex.ToString());
            return BackupRestoreResult.Failed(ex.Message, exception: ex);
        }
        finally
        {
            if (tempDecryptedZip != null && File.Exists(tempDecryptedZip))
            {
                try { File.Delete(tempDecryptedZip); } catch { }
            }

            try
            {
                if (Directory.Exists(stagingRootDir) && !Directory.EnumerateFileSystemEntries(stagingRootDir).Any())
                {
                    Directory.Delete(stagingRootDir, recursive: false);
                }
            }
            catch { }

            Interlocked.Exchange(ref _isRunningState, 0);
        }
    }

    internal static string ResolveEffectiveBackupStagingRoot(
        string stagingRoot,
        string? configuredGitHubTargetFolder = null,
        IEnumerable<string>? additionalRootMarkers = null)
    {
        var fullRoot = Path.GetFullPath(stagingRoot);
        if (!Directory.Exists(fullRoot))
        {
            return fullRoot;
        }

        HashSet<string> rootMarkers = PrimarySpokesRootMarkers;
        if (additionalRootMarkers != null)
        {
            var merged = new HashSet<string>(PrimarySpokesRootMarkers, StringComparer.OrdinalIgnoreCase);
            foreach (var marker in additionalRootMarkers)
            {
                if (!string.IsNullOrWhiteSpace(marker))
                {
                    merged.Add(marker);
                }
            }
            rootMarkers = merged;
        }

        // Standard backup archive: root already contains Spokes data folders or direct files
        if (HasPrimarySpokesMarkers(fullRoot, rootMarkers))
        {
            return fullRoot;
        }

        var rootFiles = Directory.GetFiles(fullRoot)
            .Where(f => !IsIgnorableWrapperFile(Path.GetFileName(f)))
            .ToArray();
        if (rootFiles.Length > 0)
        {
            return fullRoot;
        }

        var topDirs = Directory.GetDirectories(fullRoot);
        if (topDirs.Length != 1)
        {
            return fullRoot;
        }

        // Unwrap GitHub zipball top-level wrapper directory (e.g. "owner-repo-sha/")
        var repoRoot = topDirs[0];
        if (HasPrimarySpokesMarkers(repoRoot, rootMarkers))
        {
            return repoRoot;
        }

        // Check configured TargetFolder first if provided
        var cleanTargetFolder = GitHubBackupProvider.NormalizeTargetFolder(configuredGitHubTargetFolder);
        if (!string.IsNullOrEmpty(cleanTargetFolder))
        {
            var candidateTarget = Path.GetFullPath(Path.Combine(repoRoot, cleanTargetFolder.Replace('/', Path.DirectorySeparatorChar)));
            if (candidateTarget.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(candidateTarget))
            {
                return candidateTarget;
            }
        }

        // Walk down single-child TargetFolder chain (e.g. "spokes-backups/" or "backups/prod/")
        var current = repoRoot;
        for (int depth = 0; depth < 8; depth++)
        {
            if (HasPrimarySpokesMarkers(current, rootMarkers))
            {
                return current;
            }

            var files = Directory.GetFiles(current)
                .Where(f => !IsIgnorableWrapperFile(Path.GetFileName(f)))
                .ToArray();
            var subDirs = Directory.GetDirectories(current);

            if (files.Length > 0 || subDirs.Length != 1)
            {
                break;
            }

            var nextDir = subDirs[0];
            if (Path.GetFileName(nextDir).Equals("Data", StringComparison.OrdinalIgnoreCase) &&
                !HasPrimarySpokesMarkers(nextDir, rootMarkers))
            {
                break;
            }

            current = nextDir;
        }

        if (HasPrimarySpokesMarkers(current, rootMarkers))
        {
            return current;
        }

        // Fallback when repository also contains sibling files/folders (e.g. README.md) alongside TargetFolder:
        // locate a unique directory under repoRoot containing Spokes core markers (Settings/company.json, Settings/system_config.json, or keys/).
        var matchingRoots = FindCandidateSpokesRootsBreadthFirst(repoRoot, maxDepth: 5, rootMarkers);
        if (matchingRoots.Count == 1)
        {
            return matchingRoots[0];
        }

        return current;
    }

    private static List<string> FindCandidateSpokesRootsBreadthFirst(string startDir, int maxDepth, HashSet<string> rootMarkers)
    {
        var matches = new List<string>();
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((startDir, 0));

        while (queue.Count > 0)
        {
            var (dir, depth) = queue.Dequeue();
            if (depth > 0 && HasPrimarySpokesMarkers(dir, rootMarkers))
            {
                matches.Add(dir);
                continue; // Do not descend into an identified Spokes root
            }

            if (depth >= maxDepth) continue;

            foreach (var subDir in Directory.GetDirectories(dir))
            {
                queue.Enqueue((subDir, depth + 1));
            }
        }

        return matches;
    }

    private static bool HasPrimarySpokesMarkers(string dir, HashSet<string> rootMarkers)
    {
        if (File.Exists(Path.Combine(dir, "casdoor.enabled")))
        {
            return true;
        }

        foreach (var subDir in Directory.GetDirectories(dir))
        {
            var name = Path.GetFileName(subDir);
            if (rootMarkers.Contains(name))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsIgnorableWrapperFile(string fileName) =>
        fileName.Equals(".gitkeep", StringComparison.OrdinalIgnoreCase) ||
        fileName.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase);

    private async Task<bool> SyncAndRestartRestoredCasdoorAsync(
        string fullDataPath,
        SystemConfig restoredSysConfig,
        ILogger targetLogger,
        CancellationToken cancellationToken)
    {
        try
        {
            // 1. Ensure casdoor.enabled exists so entrypoint.sh autostarts Casdoor on future container restarts
            var enabledPath = Path.Combine(fullDataPath, "casdoor.enabled");
            if (!File.Exists(enabledPath))
            {
                await File.WriteAllTextAsync(enabledPath, "true", cancellationToken);
            }

            // 2. Sync persistent Casdoor configuration to /app/casdoor/conf/app.conf BEFORE restarting Casdoor.
            // On an unconfigured container, entrypoint.sh skipped copying /data/casdoor/conf/app.conf because
            // casdoor.enabled did not exist yet, leaving Casdoor's factory MySQL app.conf in /app/casdoor/conf/app.conf.
            var persistentConfDir = Path.Combine(fullDataPath, "casdoor", "conf");
            var persistentAppConf = Path.Combine(persistentConfDir, "app.conf");
            if (!File.Exists(persistentAppConf) && !string.IsNullOrWhiteSpace(restoredSysConfig.ServerPublicUrl))
            {
                Directory.CreateDirectory(persistentConfDir);
                var generator = new CasdoorConfigTemplateGenerator();
                var generatedConf = generator.GenerateAppConf(restoredSysConfig.ServerPublicUrl.TrimEnd('/'), _dataPath, "prod");
                await File.WriteAllTextAsync(persistentAppConf, generatedConf, cancellationToken);
            }

            try
            {
                const string ephemeralCasdoorDir = "/app/casdoor";
                var ephemeralConfDir = Path.Combine(ephemeralCasdoorDir, "conf");
                if (Directory.Exists(persistentConfDir))
                {
                    Directory.CreateDirectory(ephemeralConfDir);
                    foreach (var file in Directory.GetFiles(persistentConfDir))
                    {
                        var destFile = Path.Combine(ephemeralConfDir, Path.GetFileName(file));
                        File.Copy(file, destFile, overwrite: true);
                    }
                }

                var persistentInitData = Path.Combine(fullDataPath, "casdoor", "init_data.json");
                var ephemeralInitData = Path.Combine(ephemeralCasdoorDir, "init_data.json");
                if (File.Exists(persistentInitData))
                {
                    File.Copy(persistentInitData, ephemeralInitData, overwrite: true);
                }
                else if (File.Exists(ephemeralInitData))
                {
                    File.Delete(ephemeralInitData);
                }
            }
            catch (Exception syncEx)
            {
                targetLogger.LogWarning(syncEx, "Could not sync restored Casdoor configuration to /app/casdoor.");
            }

            // 3. Restart Casdoor via canonical ICasdoorProcessController and wait for OIDC readiness
            var casdoorStarted = await _casdoorProcessController.RestartAsync(cancellationToken);
            if (casdoorStarted)
            {
                await _casdoorProcessController.WaitForOidcReadyAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }

            return casdoorStarted;
        }
        catch (Exception ex)
        {
            targetLogger.LogError(ex, "Failed to restart builtin Casdoor after backup restore.");
            return false;
        }
    }

    private static void CopyExtractedDirectory(string sourceDir, string targetDir, ILogger logger)
    {
        foreach (var dirPath in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(sourceDir, dirPath);
            var destSubDir = Path.Combine(targetDir, relativePath);
            Directory.CreateDirectory(destSubDir);

            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                try
                {
                    File.SetUnixFileMode(destSubDir,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to set unix file mode on directory: {Dir}", destSubDir);
                }
            }
        }

        foreach (var filePath in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(sourceDir, filePath);
            var destFile = Path.Combine(targetDir, relativePath);
            var destFileDir = Path.GetDirectoryName(destFile);
            if (!string.IsNullOrEmpty(destFileDir))
            {
                Directory.CreateDirectory(destFileDir);
            }

            File.Copy(filePath, destFile, overwrite: true);

            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                try
                {
                    File.SetUnixFileMode(destFile,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to set unix file mode on file: {File}", destFile);
                }
            }
        }
    }
}

public class BackupFileInfo
{
    public string FileName { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public DateTime CreatedAt { get; set; }

    public bool IsManual => FileName.Contains("_Manual_", StringComparison.OrdinalIgnoreCase);
    public string BackupType => IsManual ? "Manual" : "Auto";
    public bool IsEncrypted => FileName.EndsWith(".spkbackup", StringComparison.OrdinalIgnoreCase);

    public string FormattedSize => FileHelper.FormatBytes(SizeBytes);
}

public record BackupResult(bool Success, string? ZipPath, string? ErrorMessage, bool IsBusy = false)
{
    public static BackupResult Succeeded(string zipPath) => new(true, zipPath, null, false);
    public static BackupResult Busy() => new(false, null, "A backup is already in progress", true);
    public static BackupResult Failed(string errorMessage) => new(false, null, errorMessage, false);
}

public record BackupRestoreResult(bool Success, string? Details = null, bool CasdoorRestarted = false, string? ErrorMessage = null, Exception? Exception = null)
{
    public static BackupRestoreResult Succeeded(bool casdoorRestarted = false, string? details = null) => new(true, details, casdoorRestarted, null, null);
    public static BackupRestoreResult Failed(string errorMessage, string? details = null, Exception? exception = null) => new(false, details, false, errorMessage, exception);
}

public record BackupRestoreProgress(string Stage, int Percentage, string? Detail = null);

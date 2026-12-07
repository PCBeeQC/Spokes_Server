using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Services.Storage;

namespace Spokes_Server.Core.Services.Migrations;

public class AvatarMigrationStep : IMigrationStep
{
    private readonly EmployeeRepository _employeeRepo;
    private readonly DiskPersistenceService? _persistence;
    private readonly IFileService? _fileService;
    private readonly string _dataPath;
    private readonly ILogger<AvatarMigrationStep>? _logger;

    public string MigrationKey => "20260103_AvatarFileCentric";
    public string Description => "Migrates inline Base64 employee avatars to disk files";
    public int Order => 30;

    [ActivatorUtilitiesConstructor]
    public AvatarMigrationStep(
        EmployeeRepository employeeRepo,
        IConfiguration config,
        ILogger<AvatarMigrationStep>? logger = null,
        DiskPersistenceService? persistence = null,
        IFileService? fileService = null)
    {
        _employeeRepo = employeeRepo;
        _dataPath = config["DataPath"] ?? "Data";
        _logger = logger;
        _persistence = persistence;
        _fileService = fileService;
    }

    public async Task ExecuteAsync(CancellationToken cancellationToken = default)
    {
        var allEmployees = _employeeRepo.GetAll();
        int migratedCount = 0;
        int failedCount = 0;

        foreach (var employee in allEmployees)
        {
            if (cancellationToken.IsCancellationRequested) break;

            if (!string.IsNullOrEmpty(employee.AvatarBase64))
            {
                try
                {
                    if (!DataUriHelper.TryParse(employee.AvatarBase64, out var bytes, out _))
                    {
                        throw new FormatException($"Invalid or corrupt base64 avatar data for employee {employee.Id}");
                    }

                    string filePath;
                    if (_fileService != null)
                    {
                        filePath = _fileService.GetAvatarPhysicalPath(employee.Id, "avatar.png");
                    }
                    else
                    {
                        if (!FileHelper.IsValidPathSegment(employee.Id))
                        {
                            throw new ArgumentException($"Invalid employee ID path segment: {employee.Id}");
                        }
                        filePath = Path.Combine(_dataPath, "Employees", employee.Id, "avatar.png");
                    }

                    if (_persistence != null)
                    {
                        _persistence.QueueWriteBytes(filePath, bytes);
                    }
                    else
                    {
                        DiskPersistenceService.WriteBytesAtomic(filePath, bytes);
                    }

                    employee.AvatarFile = "avatar.png";
                    employee.AvatarBase64 = null;
                    employee.AvatarVersion++;

                    _employeeRepo.Save(employee);
                    migratedCount++;
                }
                catch (Exception ex)
                {
                    failedCount++;
                    _logger?.LogError(ex, "Failed to migrate avatar for employee {EmployeeId}", employee.Id);
                }
            }
        }

        if (_persistence != null && migratedCount > 0)
        {
            await _persistence.FlushAllAsync().ConfigureAwait(false);
        }

        _logger?.LogInformation("[AvatarMigrationStep] Completed avatar migration. Migrated: {MigratedCount}, Failed: {FailedCount}.", migratedCount, failedCount);
    }
}

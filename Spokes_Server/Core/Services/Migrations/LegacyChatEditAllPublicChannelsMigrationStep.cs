using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Constants;

namespace Spokes_Server.Core.Services.Migrations;

/// <summary>
/// One-time idempotent migration that converts persisted <c>Chat.EditAllPublicChannels</c>
/// permission entries in <c>CompanyProfile.PermissionGroups</c> and <c>Employee.Permissions</c>
/// to <see cref="AppPermissions.Silos.ManageAll"/> and removes the obsolete permission string.
/// </summary>
public class LegacyChatEditAllPublicChannelsMigrationStep : IMigrationStep
{
    public const string LegacyEditAllPublicChannelsPermission = "Chat.EditAllPublicChannels";

    private readonly CoreContext _core;
    private readonly HrContext _hr;
    private readonly ILogger<LegacyChatEditAllPublicChannelsMigrationStep>? _logger;

    public string MigrationKey => "20261218_MigrateEditAllPublicChannelsToSilosManageAll";
    public string Description => "Migrates persisted Chat.EditAllPublicChannels permissions to Silos.ManageAll";
    public int Order => 140;

    [ActivatorUtilitiesConstructor]
    public LegacyChatEditAllPublicChannelsMigrationStep(
        CoreContext coreContext,
        HrContext hrContext,
        ILogger<LegacyChatEditAllPublicChannelsMigrationStep>? logger = null)
    {
        _core = coreContext ?? throw new ArgumentNullException(nameof(coreContext));
        _hr = hrContext ?? throw new ArgumentNullException(nameof(hrContext));
        _logger = logger;
    }

    public Task ExecuteAsync(CancellationToken cancellationToken = default)
    {
        int migratedGroups = 0;
        int migratedEmployees = 0;

        var profile = _core.CompanyProfile.Get();
        if (profile?.PermissionGroups is { Count: > 0 })
        {
            bool profileModified = false;
            foreach (var group in profile.PermissionGroups)
            {
                if (cancellationToken.IsCancellationRequested) break;
                if (group?.Permissions == null) continue;

                if (MigratePermissionList(group.Permissions))
                {
                    profileModified = true;
                    migratedGroups++;
                }
            }

            if (profileModified)
            {
                _core.CompanyProfile.Save(profile);
            }
        }

        foreach (var employee in _hr.Employees.GetAll())
        {
            if (cancellationToken.IsCancellationRequested) break;
            if (employee?.Permissions == null) continue;

            if (MigratePermissionList(employee.Permissions))
            {
                _hr.Employees.Save(employee);
                migratedEmployees++;
            }
        }

        if (migratedGroups > 0 || migratedEmployees > 0)
        {
            _logger?.LogInformation(
                "[Migration] Migrated legacy '{Legacy}' permission to '{Replacement}' across {GroupCount} permission group(s) and {EmployeeCount} employee(s).",
                LegacyEditAllPublicChannelsPermission,
                AppPermissions.Silos.ManageAll,
                migratedGroups,
                migratedEmployees);
        }

        return Task.CompletedTask;
    }

    private static bool MigratePermissionList(List<string> permissions)
    {
        int removed = permissions.RemoveAll(p =>
            string.Equals(p, LegacyEditAllPublicChannelsPermission, StringComparison.OrdinalIgnoreCase));

        if (removed == 0)
        {
            return false;
        }

        if (!permissions.Contains(AppPermissions.Silos.ManageAll, StringComparer.OrdinalIgnoreCase))
        {
            permissions.Add(AppPermissions.Silos.ManageAll);
        }

        return true;
    }
}

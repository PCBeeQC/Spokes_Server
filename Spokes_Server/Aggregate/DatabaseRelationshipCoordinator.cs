using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace Spokes_Server.Aggregate;

/// <summary>
/// Coordinates base cross-entity relationship maintenance (hydrating in-memory PermissionGroup
/// references on Employees whenever CompanyProfile or Employees change).
/// Business-specific relationship cascades (Projects, Email) live in BusinessRelationshipCoordinator.
/// </summary>
public class DatabaseRelationshipCoordinator : IHostedService
{
    private readonly Database _db;
    private bool _isRegistered;

    public DatabaseRelationshipCoordinator(Database db)
    {
        _db = db;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        RegisterSubscriptions();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void RegisterSubscriptions()
    {
        if (_isRegistered) return;
        _isRegistered = true;

        _db.OnInitialized += LinkEmployeePermissionGroups;
        LinkEmployeePermissionGroups();

        _db.CompanyProfile.OnSaved += profile =>
        {
            foreach (var employee in _db.Employees.GetAll())
            {
                HydrateEmployeePermissionGroups(employee, profile);
            }
        };

        _db.Employees.OnSaved += employee =>
        {
            var profile = _db.CompanyProfile.Get();
            HydrateEmployeePermissionGroups(employee, profile);
        };
    }

    private static void HydrateEmployeePermissionGroups(
        Spokes_Server.Core.Models.HR.Employee employee,
        Spokes_Server.Core.Models.Core.CompanyProfile? profile)
    {
        if (profile != null && employee.PermissionGroupIds.Count > 0)
        {
            employee.PermissionGroups = profile.PermissionGroups
                .Where(g => employee.PermissionGroupIds.Contains(g.Id))
                .ToList();
        }
        else
        {
            employee.PermissionGroups = [];
        }
    }

    public void LinkEmployeePermissionGroups()
    {
        var profile = _db.CompanyProfile?.Get();
        if (profile != null && _db.Employees != null)
        {
            foreach (var employee in _db.Employees.GetAll())
            {
                HydrateEmployeePermissionGroups(employee, profile);
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;

namespace Spokes_Server.Core.Services.Silos;

/// <summary>
/// Shared repository-backed authorization helper for Silo management and join/creation request review.
/// Acts as the single source of truth across <see cref="SiloService"/>, <see cref="SiloJoinService"/>,
/// notification routing, background queue validation, and UI components without introducing circular DI.
/// </summary>
public static class SiloAuthorizationHelper
{
    public static bool CanManageAllSilos(Employee? employee) =>
        employee is { IsActive: true, IsSuspended: false, IsBanned: false } &&
        (employee.IsEffectiveAdmin ||
         employee.HasEffectivePermission(AppPermissions.Admin.ManageSettings, allowSuspended: false) ||
         employee.HasEffectivePermission(AppPermissions.Silos.ManageAll, allowSuspended: false));

    public static bool CanManageSilo(Employee? employee, string? siloId, SiloRepository? silos)
    {
        if (employee is not { IsActive: true, IsSuspended: false, IsBanned: false } || silos == null)
        {
            return false;
        }

        bool hasGlobalManage = employee.IsEffectiveAdmin ||
                               employee.HasEffectivePermission(AppPermissions.Silos.ManageAll, allowSuspended: false);
        return silos.IsUserManagerOfSilo(siloId, employee.Id, hasGlobalManage);
    }

    public static bool HasActiveSiloManager(string? siloId, SiloRepository? silos, EmployeeRepository? employees)
    {
        if (string.IsNullOrWhiteSpace(siloId) || silos == null)
        {
            return false;
        }

        var silo = silos.GetById(siloId);
        if (silo == null || silo.ManagerIds.Count == 0)
        {
            return false;
        }

        if (employees == null)
        {
            return silo.ManagerIds.Count > 0;
        }

        return silo.ManagerIds.Any(id =>
        {
            var emp = employees.GetById(id);
            return emp is { IsActive: true, IsSuspended: false, IsBanned: false };
        });
    }

    public static string ResolveRequestEmail(SiloJoinRequest request, OpenIdAccountRepository? openIdAccounts)
    {
        if (!string.IsNullOrWhiteSpace(request.Email))
        {
            return request.Email.Trim();
        }

        if (!string.IsNullOrWhiteSpace(request.OpenIdAccountId) && openIdAccounts != null)
        {
            var oidc = openIdAccounts.GetById(request.OpenIdAccountId);
            if (!string.IsNullOrWhiteSpace(oidc?.Email))
            {
                return oidc.Email.Trim();
            }
        }

        return string.Empty;
    }

    public static List<Employee> FindEmployeesMatchingEmail(string? email, EmployeeRepository? employees)
    {
        if (string.IsNullOrWhiteSpace(email) || employees == null)
        {
            return [];
        }

        var normalized = email.Trim();
        return employees.GetAll()
            .Where(e => !e.IsSystem &&
                        !string.IsNullOrWhiteSpace(e.Email) &&
                        string.Equals(e.Email.Trim(), normalized, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.IsActive && !e.IsBanned && !e.IsSuspended)
            .ThenBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static bool IsPendingUnlinkedEmailConflict(
        SiloJoinRequest? request,
        EmployeeRepository? employees,
        OpenIdAccountRepository? openIdAccounts)
    {
        if (request == null ||
            !string.Equals(request.Status, SiloJoinRequestStatus.Pending, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrWhiteSpace(request.EmployeeId) ||
            string.IsNullOrWhiteSpace(request.OpenIdAccountId))
        {
            return false;
        }

        return FindEmployeesMatchingEmail(ResolveRequestEmail(request, openIdAccounts), employees).Count > 0;
    }

    public static bool CanReviewJoinRequest(
        Employee? actor,
        SiloJoinRequest? request,
        SiloRepository? silos,
        EmployeeRepository? employees,
        OpenIdAccountRepository? openIdAccounts = null)
    {
        if (actor is not { IsActive: true, IsSuspended: false, IsBanned: false } || request == null)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(request.SiloId))
        {
            return actor.IsEffectiveAdmin;
        }

        if (CanManageSilo(actor, request.SiloId, silos))
        {
            return true;
        }

        // Fallback: Global Admins can review requests for an unjoined silo when the silo has no active
        // Silo Manager, or when an unlinked request hits an email conflict that requires Admin-only linking.
        return actor.IsEffectiveAdmin &&
               (!HasActiveSiloManager(request.SiloId, silos, employees) ||
                IsPendingUnlinkedEmailConflict(request, employees, openIdAccounts));
    }
}

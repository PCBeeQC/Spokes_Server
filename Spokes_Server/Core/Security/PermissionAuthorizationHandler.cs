using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Modules;

namespace Spokes_Server.Core.Security;

public class PermissionRequirement : IAuthorizationRequirement
{
    public string Permission { get; }
    public PermissionRequirement(string permission)
    {
        Permission = permission;
    }
}

public class PermissionAuthorizationHandler : AuthorizationHandler<PermissionRequirement>
{
    private readonly EmployeeRepository _employees;
    private readonly TeamRepository? _teams;
    private readonly CompanyProfileRepository? _companyProfile;
    private readonly Spokes_Server.Core.Services.Security.SessionService? _sessionService;
    private readonly IPermissionCatalogService? _permissionCatalog;
    private readonly ISpokesModuleRegistry? _moduleRegistry;
    private readonly IReadOnlyList<IPermissionAuthorizationHook> _authHooks;
    private readonly IServiceProvider? _services;

    [ActivatorUtilitiesConstructor]
    public PermissionAuthorizationHandler(
        HrContext hrContext,
        CompanyProfileRepository? companyProfile = null,
        Spokes_Server.Core.Services.Security.SessionService? sessionService = null,
        IPermissionCatalogService? permissionCatalog = null,
        ISpokesModuleRegistry? moduleRegistry = null,
        IEnumerable<IPermissionAuthorizationHook>? authHooks = null,
        IServiceProvider? services = null)
    {
        _employees = hrContext.Employees;
        _teams = hrContext.Teams;
        _companyProfile = companyProfile;
        _sessionService = sessionService;
        _permissionCatalog = permissionCatalog;
        _moduleRegistry = moduleRegistry;
        _authHooks = authHooks?.ToList() ?? [];
        _services = services;
    }

    internal PermissionAuthorizationHandler(
        EmployeeRepository employees,
        TeamRepository? teams = null,
        CompanyProfileRepository? companyProfile = null,
        Spokes_Server.Core.Services.Security.SessionService? sessionService = null,
        IPermissionCatalogService? permissionCatalog = null,
        ISpokesModuleRegistry? moduleRegistry = null,
        IEnumerable<IPermissionAuthorizationHook>? authHooks = null,
        IServiceProvider? services = null)
    {
        _employees = employees;
        _teams = teams;
        _companyProfile = companyProfile;
        _sessionService = sessionService;
        _permissionCatalog = permissionCatalog;
        _moduleRegistry = moduleRegistry;
        _authHooks = authHooks?.ToList() ?? [];
        _services = services;
    }

    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, PermissionRequirement requirement)
    {
        var companyProfile = _companyProfile?.Get();

        // Reject module-owned permissions when the owning module is not active.
        var owningModuleId = _permissionCatalog?.GetOwningModuleId(requirement.Permission);
        if (!string.IsNullOrEmpty(owningModuleId))
        {
            if (_moduleRegistry == null || _services == null || !_moduleRegistry.IsModuleActive(owningModuleId, _services))
            {
                return Task.CompletedTask;
            }
        }

        if (!AppPermissions.IsPermissionFeatureEnabled(requirement.Permission, companyProfile))
        {
            return Task.CompletedTask;
        }

        var employeeIdClaim = context.User.FindFirst("EmployeeId");

        if (employeeIdClaim == null || string.IsNullOrWhiteSpace(employeeIdClaim.Value))
        {
            return Task.CompletedTask;
        }

        // Delegate synthetic/scoped principal validation (e.g. headless PDF export tokens) to active module hooks
        foreach (var hook in _authHooks)
        {
            if (_moduleRegistry != null && _services != null && !_moduleRegistry.IsModuleActive(hook.ModuleId, _services))
                continue;

            if (!hook.IsAllowedForPrincipal(context.User, requirement.Permission))
            {
                return Task.CompletedTask;
            }
        }

        var employeeId = employeeIdClaim.Value;
        var employee = _employees.GetById(employeeId);

        if (employee != null)
        {
            if (_sessionService != null && !_sessionService.IsPrincipalSessionValid(context.User, employee.Id))
            {
                return Task.CompletedTask;
            }

            if (!employee.IsActive || employee.IsBanned)
            {
                return Task.CompletedTask;
            }

            var allowSuspended = requirement.Permission != AppPermissions.Admin.RoleName &&
                                 (_permissionCatalog?.IsReadOnlyAllowed(requirement.Permission) ?? AppPermissions.IsReadOnlyAllowed(requirement.Permission));
            if (employee.IsSuspended && !allowSuspended)
            {
                return Task.CompletedTask;
            }

            var isAuthorized = requirement.Permission == AppPermissions.Admin.RoleName
                ? employee.IsEffectiveAdmin
                : employee.HasEffectivePermission(requirement.Permission, allowSuspended);

            if (!isAuthorized)
            {
                foreach (var hook in _authHooks)
                {
                    if (_moduleRegistry != null && _services != null && !_moduleRegistry.IsModuleActive(hook.ModuleId, _services))
                        continue;

                    if (hook.HasImpliedPermission(employee, requirement.Permission, allowSuspended))
                    {
                        isAuthorized = true;
                        break;
                    }
                }
            }

            if (isAuthorized)
            {
                context.Succeed(requirement);
            }
        }

        return Task.CompletedTask;
    }
}

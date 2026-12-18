using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Services.Security;

namespace Spokes_Server.Core.Security;

/// <summary>
/// Authorization policy satisfied by Server Admins, global Chat Moderators, or any active Silo Manager.
/// Gates the unified Moderation &amp; Silo Management hub (/admin/moderation).
/// </summary>
public class ModerationOrSiloManagerRequirement : IAuthorizationRequirement
{
    public const string PolicyName = "ModerationOrSiloManager";
}

public class ModerationOrSiloManagerAuthorizationHandler : AuthorizationHandler<ModerationOrSiloManagerRequirement>
{
    private readonly EmployeeRepository _employees;
    private readonly SiloRepository _silos;
    private readonly SessionService _sessionService;

    public ModerationOrSiloManagerAuthorizationHandler(
        EmployeeRepository employees,
        SiloRepository silos,
        SessionService sessionService)
    {
        _employees = employees;
        _silos = silos;
        _sessionService = sessionService;
    }

    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        ModerationOrSiloManagerRequirement requirement)
    {
        var employeeId = context.User.FindFirst("EmployeeId")?.Value;
        if (string.IsNullOrWhiteSpace(employeeId))
        {
            return Task.CompletedTask;
        }

        var employee = _employees.GetById(employeeId);
        if (employee is not { IsActive: true, IsSuspended: false, IsBanned: false })
        {
            return Task.CompletedTask;
        }

        if (!_sessionService.IsPrincipalSessionValid(context.User, employee.Id))
        {
            return Task.CompletedTask;
        }

        if (employee.IsEffectiveAdmin ||
            employee.HasEffectivePermission(AppPermissions.Chat.Moderator, allowSuspended: false) ||
            employee.HasEffectivePermission(AppPermissions.Silos.ManageAll, allowSuspended: false) ||
            _silos.IsAnySiloManager(employee.Id))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}

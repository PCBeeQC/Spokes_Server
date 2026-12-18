using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using System.Security.Claims;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Extensions;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Middleware;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.Communication.Voice;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Security.ExternalShare;

namespace Spokes_Server.Core.Services.Identity;


public sealed record OidcProvisionResult(OpenIdAccount Account, Employee? Employee, bool IsFirstTimeLogin);

public class UserService
{
    private static readonly object _authLock = new();

    private readonly AuthenticationStateProvider _authStateProvider;
    private readonly EmployeeRepository _employees;
    private readonly OpenIdAccountRepository _openIdAccounts;
    private readonly CompanyProfileRepository? _companyProfiles;
    private readonly SiloRepository? _silos;
    private readonly TeamRepository? _teams;
    private readonly SessionService? _sessionService;
    private readonly VoiceChannelService? _voiceChannelService;
    private readonly ExternalShareService? _externalShareService;
    private readonly ILogger<UserService>? _logger;

    // Cache the employee for the duration of the circuit/scope
    private Employee? _cachedEmployee;
    private string? _cachedSessionId;
    private string? _cachedAuthType;

    internal UserService(
        AuthenticationStateProvider authStateProvider,
        HrContext hrContext,
        CoreContext coreContext,
        SessionService? sessionService = null,
        VoiceChannelService? voiceChannelService = null)
        : this(false, authStateProvider, hrContext, coreContext, sessionService, voiceChannelService, null, null)
    {
    }

    [ActivatorUtilitiesConstructor]
    public UserService(
        AuthenticationStateProvider authStateProvider,
        HrContext hrContext,
        CoreContext coreContext,
        SessionService sessionService,
        VoiceChannelService voiceChannelService,
        ExternalShareService externalShareService,
        ILogger<UserService>? logger = null)
        : this(
            false,
            authStateProvider,
            hrContext,
            coreContext,
            sessionService ?? throw new ArgumentNullException(nameof(sessionService)),
            voiceChannelService ?? throw new ArgumentNullException(nameof(voiceChannelService)),
            externalShareService ?? throw new ArgumentNullException(nameof(externalShareService)),
            logger)
    {
    }

    private UserService(
        bool _,
        AuthenticationStateProvider authStateProvider,
        HrContext hrContext,
        CoreContext coreContext,
        SessionService? sessionService,
        VoiceChannelService? voiceChannelService,
        ExternalShareService? externalShareService,
        ILogger<UserService>? logger)
    {
        _authStateProvider = authStateProvider ?? throw new ArgumentNullException(nameof(authStateProvider));
        ArgumentNullException.ThrowIfNull(hrContext);
        ArgumentNullException.ThrowIfNull(coreContext);
        _employees = hrContext.Employees ?? throw new ArgumentNullException(nameof(hrContext));
        _openIdAccounts = coreContext.OpenIdAccounts ?? throw new ArgumentNullException(nameof(coreContext));
        _companyProfiles = coreContext.CompanyProfile;
        _silos = coreContext.Silos;
        _teams = hrContext.Teams;
        _sessionService = sessionService;
        _voiceChannelService = voiceChannelService;
        _externalShareService = externalShareService;
        _logger = logger;
    }


    public virtual async Task<Employee?> GetEmployeeAsync()
    {
        if (_cachedEmployee != null)
        {
            var refreshed = _employees.GetById(_cachedEmployee.Id);
            if (refreshed == null || !refreshed.IsActive ||
                !IsPrincipalSessionValid(_cachedSessionId, _cachedAuthType, refreshed.Id))
            {
                _cachedEmployee = null;
                _cachedSessionId = null;
                _cachedAuthType = null;
                return null;
            }
            _cachedEmployee = refreshed;
            return _cachedEmployee;
        }

        var authState = await _authStateProvider.GetAuthenticationStateAsync();
        var user = authState.User;

        if (user.Identity == null || !user.Identity.IsAuthenticated) return null;

        _cachedEmployee = GetEmployee(user);
        if (_cachedEmployee != null)
        {
            _cachedSessionId = user.FindFirst("SessionId")?.Value;
            _cachedAuthType = user.Identity?.AuthenticationType;
        }
        return _cachedEmployee;
    }

    public async Task<Employee?> GetEmployeeAsync(bool allowSuspended)
    {
        var employee = await GetEmployeeAsync();
        if (employee == null || !employee.IsActive || employee.IsBanned)
        {
            return null;
        }

        if (!allowSuspended && employee.IsSuspended)
        {
            return null;
        }

        return employee;
    }

    public async Task<string?> GetSessionIdAsync()
    {
        var authState = await _authStateProvider.GetAuthenticationStateAsync();
        var user = authState.User;
        if (user.Identity == null || !user.Identity.IsAuthenticated) return null;

        return user.FindFirst("SessionId")?.Value;
    }

    public Employee? GetEmployee(ClaimsPrincipal user)
    {
        if (user.Identity == null || !user.Identity.IsAuthenticated) return null;

        Employee? resolved = null;

        var employeeIdClaim = user.FindFirst("EmployeeId")?.Value;
        if (!string.IsNullOrEmpty(employeeIdClaim))
        {
            if (string.Equals(employeeIdClaim, SpokesInternalAuthConstants.SystemRendererId, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            resolved = _employees.GetById(employeeIdClaim);
        }

        if (resolved == null)
        {
            var sub = user.FindFirst("sub")?.Value
                      ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;

            if (!string.IsNullOrEmpty(sub))
            {
                if (string.Equals(sub, "headless-renderer", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                resolved = GetBySub(sub);
            }
        }

        if (resolved == null || !resolved.IsActive || resolved.IsSystem)
        {
            return null;
        }

        if (!IsPrincipalSessionValid(
                user.FindFirst("SessionId")?.Value,
                user.Identity?.AuthenticationType,
                resolved.Id))
        {
            return null;
        }

        return resolved;
    }

    private bool IsPrincipalSessionValid(string? sessionId, string? authenticationType, string employeeId) =>
        _sessionService == null || _sessionService.IsPrincipalSessionValid(sessionId, authenticationType, employeeId);

    /// <summary>
    /// Looks up an employee by their OIDC Subject (sub) via OpenID account linkages.
    /// This query is strictly read-only and does not mutate repository state.
    /// </summary>
    public Employee? GetBySub(string sub)
    {
        var openIdAccount = _openIdAccounts.GetBySub(sub);
        if (openIdAccount != null && !string.IsNullOrEmpty(openIdAccount.LinkedEmployeeId))
        {
            return _employees.GetById(openIdAccount.LinkedEmployeeId);
        }

        return null;
    }

    /// <summary>
    /// Synchronizes or auto-provisions an OpenID account and its corresponding employee profile
    /// during OIDC token validation or mobile exchange. Identity binding is strictly sub -> LinkedEmployeeId
    /// (never auto-linking to an existing Employee by email or display name).
    /// </summary>
    public OidcProvisionResult ProvisionOrSyncOidcUser(string sub, string name, string email, bool allowAutoCreate = true, string provider = "oidc")
    {
        if (string.IsNullOrEmpty(sub))
        {
            throw new ArgumentException("Subject (sub) cannot be null or empty.", nameof(sub));
        }

        var normalizedProvider = string.IsNullOrWhiteSpace(provider) ? "oidc" : provider.Trim().ToLowerInvariant();

        lock (_authLock)
        {
            var resolvedName = ResolveDisplayName(name, email);
            var openIdAccount = _openIdAccounts.GetBySub(sub);
            var isFirstTimeLogin = openIdAccount == null;

            if (openIdAccount == null)
            {
                openIdAccount = new OpenIdAccount
                {
                    Sub = sub,
                    Provider = normalizedProvider,
                    Name = resolvedName,
                    Email = email,
                    FirstSeenAt = DateTime.UtcNow,
                    LastLoginAt = DateTime.UtcNow
                };
                _openIdAccounts.Save(openIdAccount);
            }
            else
            {
                openIdAccount.LastLoginAt = DateTime.UtcNow;
                if (string.IsNullOrWhiteSpace(openIdAccount.Provider))
                {
                    openIdAccount.Provider = normalizedProvider;
                }
                if (!string.IsNullOrWhiteSpace(name))
                {
                    openIdAccount.Name = name.Trim();
                }
                else if (string.IsNullOrWhiteSpace(openIdAccount.Name))
                {
                    openIdAccount.Name = resolvedName;
                }
                if (!string.IsNullOrEmpty(email)) openIdAccount.Email = email;
                _openIdAccounts.Save(openIdAccount);
            }

            Employee? existingUser = null;
            if (!string.IsNullOrEmpty(openIdAccount.LinkedEmployeeId))
            {
                existingUser = _employees.GetById(openIdAccount.LinkedEmployeeId);
            }

            if (existingUser == null)
            {
                var profile = _companyProfiles?.Get();
                var autoCreate = allowAutoCreate && (profile?.AutoCreateEmployeeOnFirstLogin ?? true);

                if (autoCreate && isFirstTimeLogin)
                {
                    var parts = resolvedName.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                    var newEmp = new Employee
                    {
                        FirstName = parts.Length > 0 ? parts[0] : resolvedName,
                        LastName = parts.Length > 1 ? parts[1] : "",
                        Email = email,
                        IsActive = true,
                        IsAdmin = !_employees.GetAll().Any()
                    };

                    if (!newEmp.IsAdmin)
                    {
                        var defaultGroup = profile != null && !string.IsNullOrEmpty(profile.DefaultPermissionGroupId)
                            ? profile.PermissionGroups.FirstOrDefault(g => g.Id == profile.DefaultPermissionGroupId)
                            : null;

                        if (defaultGroup != null)
                        {
                            newEmp.PermissionGroupId = defaultGroup.Id;
                        }
                        else
                        {
                            newEmp.Permissions.Add(AppPermissions.Chat.Use);
                            newEmp.Permissions.Add(AppPermissions.Calendar.View);
                            newEmp.Permissions.Add(AppPermissions.Meetings.View);
                            newEmp.Permissions.Add(AppPermissions.Meetings.Create);
                        }
                    }

                    _employees.Save(newEmp);
                    existingUser = newEmp;

                    openIdAccount.LinkedEmployeeId = newEmp.Id;
                    _openIdAccounts.Save(openIdAccount);

                    // Add standard auto-provisioned users to the configured Default Silo (if any)
                    EnsureUserAssignedToDefaultSiloIfNone(newEmp.Id);
                }
            }
            else if (string.IsNullOrEmpty(existingUser.Email) && !string.IsNullOrEmpty(email))
            {
                existingUser.Email = email;
                _employees.Save(existingUser);
            }

            return new OidcProvisionResult(openIdAccount, existingUser, isFirstTimeLogin);
        }
    }

    /// <summary>
    /// Atomically links a verified relayed social identity (<c>relay:{provider}:{providerSub}</c>)
    /// to an active, unsuspended employee account. Rejects if already linked to a different user.
    /// </summary>
    public SpokesResult<OpenIdAccount> LinkSocialAccountToEmployee(
        string employeeId,
        string provider,
        string providerSub,
        string displayName,
        string email)
    {
        if (string.IsNullOrWhiteSpace(employeeId))
            return SpokesResult<OpenIdAccount>.Failure("Employee ID is required.", "INVALID_INPUT");
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(providerSub))
            return SpokesResult<OpenIdAccount>.Failure("Provider and subject are required.", "INVALID_INPUT");

        var normalizedProvider = provider.Trim().ToLowerInvariant();
        if (string.Equals(normalizedProvider, "oidc", StringComparison.OrdinalIgnoreCase))
            return SpokesResult<OpenIdAccount>.Failure("Primary OIDC accounts cannot be self-linked via social relay.", "INVALID_PROVIDER");

        var canonicalSub = SocialAuthService.BuildCanonicalSubject(normalizedProvider, providerSub);

        lock (_authLock)
        {
            var employee = _employees.GetById(employeeId);
            if (employee is not { IsActive: true, IsSuspended: false, IsBanned: false, IsSystem: false })
            {
                return SpokesResult<OpenIdAccount>.Failure("Your account is not eligible to link external sign-in providers.", "ACCESS_DENIED");
            }

            var resolvedName = ResolveDisplayName(displayName, email);
            var existing = _openIdAccounts.GetBySub(canonicalSub);
            if (existing != null)
            {
                if (!string.IsNullOrWhiteSpace(existing.LinkedEmployeeId) &&
                    !string.Equals(existing.LinkedEmployeeId, employee.Id, StringComparison.Ordinal))
                {
                    return SpokesResult<OpenIdAccount>.Failure("This social account is already linked to another user on this server.", "ALREADY_LINKED_OTHER_USER");
                }

                existing.LinkedEmployeeId = employee.Id;
                existing.Provider = normalizedProvider;
                if (!string.IsNullOrWhiteSpace(displayName)) existing.Name = displayName.Trim();
                else if (string.IsNullOrWhiteSpace(existing.Name)) existing.Name = resolvedName;
                if (!string.IsNullOrWhiteSpace(email)) existing.Email = email.Trim();
                existing.LastLoginAt = DateTime.UtcNow;
                _openIdAccounts.Save(existing);
                return SpokesResult<OpenIdAccount>.Success(existing);
            }

            var created = new OpenIdAccount
            {
                Sub = canonicalSub,
                Provider = normalizedProvider,
                Name = resolvedName,
                Email = email?.Trim() ?? string.Empty,
                LinkedEmployeeId = employee.Id,
                FirstSeenAt = DateTime.UtcNow,
                LastLoginAt = DateTime.UtcNow
            };
            _openIdAccounts.Save(created);
            return SpokesResult<OpenIdAccount>.Success(created);
        }
    }

    /// <summary>
    /// Atomically unlinks (removes) a relayed social <see cref="OpenIdAccount"/> owned by <paramref name="employeeId"/>.
    /// Keeps primary OIDC accounts strictly admin-managed and blocks removal of the user's last remaining sign-in method.
    /// </summary>
    public SpokesResult UnlinkSocialAccountFromEmployee(string employeeId, string openIdAccountId)
    {
        if (string.IsNullOrWhiteSpace(employeeId) || string.IsNullOrWhiteSpace(openIdAccountId))
            return SpokesResult.Failure("Account information is required.", "INVALID_INPUT");

        lock (_authLock)
        {
            var employee = _employees.GetById(employeeId);
            if (employee is not { IsActive: true, IsSuspended: false, IsBanned: false, IsSystem: false })
            {
                return SpokesResult.Failure("Your account is not eligible to unlink sign-in providers.", "ACCESS_DENIED");
            }

            var linkedAccounts = _openIdAccounts.GetByEmployeeId(employee.Id);
            var target = linkedAccounts.FirstOrDefault(a => string.Equals(a.Id, openIdAccountId.Trim(), StringComparison.Ordinal));
            if (target == null)
            {
                return SpokesResult.Failure("Connected sign-in account not found.", "NOT_FOUND");
            }

            if (string.IsNullOrWhiteSpace(target.Provider) ||
                string.Equals(target.Provider, "oidc", StringComparison.OrdinalIgnoreCase))
            {
                return SpokesResult.Failure("Primary SSO accounts are managed by your server administrator and cannot be unlinked here.", "CANNOT_UNLINK_PRIMARY_IDP");
            }

            if (linkedAccounts.Count <= 1)
            {
                return SpokesResult.Failure("You must keep at least one connected sign-in method to avoid locking yourself out.", "CANNOT_UNLINK_LAST_ACCOUNT");
            }

            _openIdAccounts.Delete(target.Id);
            return SpokesResult.Success();
        }
    }

    /// <summary>
    /// Updates the ban status of an employee and immediately quarantines all active device sessions
    /// and circuits to /banned when banned.
    /// </summary>
    public void SetUserBanState(string employeeId, bool isBanned)
    {
        var emp = _employees.GetById(employeeId);
        if (emp == null) return;

        emp.IsBanned = isBanned;
        _employees.Save(emp);

        if (isBanned)
        {
            _sessionService?.QuarantineUserSessionsForBan(employeeId);
            RevokeActiveChannelAndShareAccess(employeeId, "CreatorBanned");
        }
    }

    /// <summary>
    /// Updates the active status of an employee and immediately revokes all active device sessions,
    /// file tokens, and cached keystore state when deactivated.
    /// </summary>
    /// <summary>
    /// Ensures <paramref name="employeeId"/> belongs to the configured Default Silo when silos exist
    /// and the user is not currently a member of any silo. Respects an explicit "None" (<c>""</c>) default silo.
    /// </summary>
    private void EnsureUserAssignedToDefaultSiloIfNone(string employeeId)
    {
        if (_silos == null || string.IsNullOrWhiteSpace(employeeId) || !_silos.HasAnySilos())
        {
            return;
        }

        if (_silos.GetAll().Any(s => s.IsMember(employeeId)))
        {
            return;
        }

        var profile = _companyProfiles?.Get();
        Silo? defaultSilo = null;
        if (profile?.DefaultSiloId != null)
        {
            if (!string.IsNullOrWhiteSpace(profile.DefaultSiloId))
            {
                defaultSilo = _silos.GetById(profile.DefaultSiloId.Trim());
            }
        }
        else
        {
            defaultSilo = _silos.GetAll().FirstOrDefault(s => s.IsDefault)
                ?? _silos.GetById(SiloConstants.DefaultSiloId);
        }

        if (defaultSilo != null && !defaultSilo.IsMember(employeeId))
        {
            defaultSilo.MemberIds.Add(employeeId);
            defaultSilo.Normalize();
            _silos.Save(defaultSilo);
        }
    }

    public void SetUserActiveState(string employeeId, bool isActive)
    {
        var emp = _employees.GetById(employeeId);
        if (emp == null) return;

        if (!isActive && IsSoleActiveAdmin(_employees, employeeId))
        {
            throw new InvalidOperationException("Cannot deactivate the sole active administrator account.");
        }

        bool wasActive = emp.IsActive;
        emp.IsActive = isActive;
        _employees.Save(emp);

        if (!isActive)
        {
            _sessionService?.RevokeAllUserSessions(employeeId);
            RevokeActiveChannelAndShareAccess(employeeId, "CreatorDeactivated");
        }
        else if (!wasActive && !emp.IsBanned && !emp.IsSystem)
        {
            EnsureUserAssignedToDefaultSiloIfNone(employeeId);
        }
    }

    /// <summary>
    /// Returns true if <paramref name="targetEmployeeId"/> identifies the only active, non-banned,
    /// non-system global administrator account on the server.
    /// </summary>
    public static bool IsSoleActiveAdmin(EmployeeRepository? employees, string? targetEmployeeId)
    {
        if (employees == null || string.IsNullOrWhiteSpace(targetEmployeeId))
            return false;

        var target = employees.GetById(targetEmployeeId);
        if (target == null || !target.IsAdmin || !target.IsActive || target.IsBanned || target.IsSystem)
            return false;

        return !employees.GetAll().Any(e =>
            !string.Equals(e.Id, target.Id, StringComparison.Ordinal) &&
            e.IsAdmin &&
            e.IsActive &&
            !e.IsBanned &&
            !e.IsSuspended &&
            !e.IsSystem);
    }

    /// <summary>
    /// Verifies whether the caller is allowed to manage the target employee profile.
    /// Non-admin users with ManageUsers (or module-granted employee manager authority) cannot modify or deactivate Administrator accounts.
    /// Suspended, banned, or inactive callers cannot manage any employee target.
    /// </summary>
    public static bool CanManageEmployeeTarget(Employee? caller, Employee? target, bool hasModuleManageEmployeesAccess = false)
    {
        if (caller is not { IsActiveUnsuspended: true } || target == null) return false;
        if (caller.IsEffectiveAdmin) return true;
        if (!caller.HasPermission(AppPermissions.Admin.ManageUsers) && !hasModuleManageEmployeesAccess)
            return false;
        return !target.IsAdmin;
    }

    /// <summary>
    /// Updates the read-only suspension status of an employee, evicting active voice sessions when suspended
    /// and broadcasting the suspension transition to active circuits.
    /// </summary>
    public void SetUserSuspensionState(string employeeId, bool isSuspended)
    {
        var emp = _employees.GetById(employeeId);
        if (emp == null) return;

        bool changed = emp.IsSuspended != isSuspended;
        emp.IsSuspended = isSuspended;
        _employees.Save(emp);

        if (_cachedEmployee?.Id == employeeId)
        {
            _cachedEmployee = emp;
        }

        if (isSuspended)
        {
            RevokeActiveChannelAndShareAccess(employeeId, "CreatorSuspended");
        }

        if (changed)
        {
            _sessionService?.NotifyUserSuspensionChanged(employeeId, isSuspended);
        }
    }

    private void RevokeActiveChannelAndShareAccess(string employeeId, string externalShareReason)
    {
        ObserveBackgroundFailure(
            _voiceChannelService?.EvictUserFromAllVoiceChannelsAsync(employeeId),
            nameof(VoiceChannelService.EvictUserFromAllVoiceChannelsAsync),
            employeeId);
        ObserveBackgroundFailure(
            _externalShareService?.RevokeAllActiveGrantsForCreatorAsync(employeeId, externalShareReason),
            nameof(ExternalShareService.RevokeAllActiveGrantsForCreatorAsync),
            employeeId);
    }

    private void ObserveBackgroundFailure(Task? task, string operationName, string employeeId)
    {
        if (task == null) return;
        _ = task.ContinueWith(
            t => _logger?.LogWarning(t.Exception, "[UserService] Background {Operation} failed for employee {EmployeeId}", operationName, employeeId),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Returns true when the target account cannot be moderated (suspended/banned) by a non-admin
    /// <see cref="AppPermissions.Chat.Moderator"/>, including system accounts, global admins,
    /// peer moderators (even if currently suspended or banned), delegated administrators,
    /// global silo managers, and active silo managers.
    /// </summary>
    public static bool IsProtectedModerationTarget(Employee? target, SiloRepository? silos = null)
    {
        if (target == null || target.IsSystem || target.IsAdmin)
            return true;

        if (target.HasAssignedPermission(AppPermissions.Chat.Moderator) ||
            target.HasAssignedPermission(AppPermissions.Admin.ManageUsers) ||
            target.HasAssignedPermission(AppPermissions.Admin.ManageSettings) ||
            target.HasAssignedPermission(AppPermissions.Silos.ManageAll))
        {
            return true;
        }

        if (silos != null && silos.GetAll().Any(s => s.IsManager(target.Id)))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Verifies whether a moderator or administrator can apply chat moderation actions (suspend/ban)
    /// against the target user. Global admins can moderate non-admin accounts; non-admin moderators
    /// are barred from moderating system accounts, admins, delegated admins, silo managers, and peer moderators
    /// regardless of current suspension or ban state.
    /// </summary>
    public static bool CanModerateUserTarget(Employee? caller, Employee? target, SiloRepository? silos = null)
    {
        if (caller is not { IsActive: true, IsSuspended: false, IsBanned: false } || target == null || target.IsSystem)
            return false;

        if (!caller.IsAdmin && !caller.HasPermission(AppPermissions.Chat.Moderator))
            return false;

        if (caller.Id == target.Id)
            return false;

        return caller.IsAdmin ? !target.IsAdmin : !IsProtectedModerationTarget(target, silos);
    }

    /// <summary>
    /// Toggles the read-only suspension state of a target user on behalf of an authorized moderator/admin,
    /// enforcing live target and actor authorization checks before mutating state.
    /// </summary>
    public SpokesResult<bool> ToggleModerationSuspension(string actorEmployeeId, string targetEmployeeId)
    {
        if (!TryValidateModerationAction(actorEmployeeId, targetEmployeeId, "suspend", out var target, out var failure))
        {
            return failure!;
        }

        var newState = !target!.IsSuspended;
        SetUserSuspensionState(target.Id, newState);
        return SpokesResult<bool>.Success(newState);
    }

    /// <summary>
    /// Toggles the ban state of a target user on behalf of an authorized moderator/admin,
    /// quarantining all active sessions to /banned immediately when banned.
    /// </summary>
    public SpokesResult<bool> ToggleModerationBan(string actorEmployeeId, string targetEmployeeId)
    {
        if (!TryValidateModerationAction(actorEmployeeId, targetEmployeeId, "ban", out var target, out var failure))
        {
            return failure!;
        }

        var newState = !target!.IsBanned;
        SetUserBanState(target.Id, newState);
        return SpokesResult<bool>.Success(newState);
    }

    private bool TryValidateModerationAction(
        string actorEmployeeId,
        string targetEmployeeId,
        string actionVerb,
        out Employee? target,
        out SpokesResult<bool>? failure)
    {
        target = null;
        var actor = _employees.GetById(actorEmployeeId);
        if (actor is not { IsActive: true, IsSuspended: false, IsBanned: false } ||
            (!actor.IsAdmin && !actor.HasPermission(AppPermissions.Chat.Moderator)))
        {
            failure = SpokesResult<bool>.Failure("User is not authorized to perform moderation actions.", "ACCESS_DENIED");
            return false;
        }

        target = _employees.GetById(targetEmployeeId);
        if (target == null)
        {
            failure = SpokesResult<bool>.Failure("Target user not found.", "NOT_FOUND");
            return false;
        }

        if (!CanModerateUserTarget(actor, target, _silos))
        {
            failure = SpokesResult<bool>.Failure($"Cannot {actionVerb} another moderator or admin.", "FORBIDDEN_TARGET");
            return false;
        }

        failure = null;
        return true;
    }

    /// <summary>
    /// Returns the effective permission set held by the caller.
    /// </summary>
    public static HashSet<string> GetCallerEffectivePermissions(Employee? caller)
    {
        if (caller == null || !caller.IsActive || caller.IsBanned)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        if (caller.IsEffectiveAdmin)
        {
            return AppPermissions.GetAll()
                .SelectMany(g => g.Value)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        return caller.GetEffectivePermissionSet(allowSuspended: false);
    }

    /// <summary>
    /// Returns true for administrative permissions (<c>Admin.*</c>) that only Global Admins may
    /// newly grant or propagate into permission groups or other users.
    /// </summary>
    public static bool IsAdminDelegationRestrictedPermission(string? permission) =>
        !string.IsNullOrWhiteSpace(permission) &&
        permission.StartsWith("Admin.", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Filters a requested list of permissions so a non-admin caller cannot grant permissions
    /// they do not personally hold, and can never newly grant or propagate <c>Admin.*</c>
    /// permissions (while preserving non-elevated permissions the target already held).
    /// </summary>
    public static List<string> FilterAllowedPermissions(
        Employee? caller,
        IEnumerable<string>? requestedPermissions,
        IEnumerable<string>? existingTargetPermissions = null)
    {
        if (requestedPermissions == null) return [];
        if (caller?.IsEffectiveAdmin == true) return requestedPermissions.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var allowed = GetCallerEffectivePermissions(caller);
        allowed.RemoveWhere(IsAdminDelegationRestrictedPermission);
        if (existingTargetPermissions != null)
        {
            foreach (var existing in existingTargetPermissions)
            {
                allowed.Add(existing);
            }
        }

        return requestedPermissions
            .Where(p => allowed.Contains(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Checks whether the caller is allowed to assign the specified permission group.
    /// Non-admin delegates cannot assign groups containing any <c>Admin.*</c> permission
    /// or permissions they do not personally hold.
    /// </summary>
    public static bool CanAssignPermissionGroup(Employee? caller, PermissionGroup? group, string? currentTargetGroupId = null)
    {
        if (caller is not { IsActiveUnsuspended: true }) return false;
        if (caller.IsEffectiveAdmin || group == null) return true;
        if (!string.IsNullOrEmpty(currentTargetGroupId) && string.Equals(group.Id, currentTargetGroupId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var callerPerms = GetCallerEffectivePermissions(caller);
        return (group.Permissions ?? []).All(p => !IsAdminDelegationRestrictedPermission(p) && callerPerms.Contains(p));
    }

    /// <summary>
    /// Filters requested permission group IDs against the persisted company catalog and caller delegation rules.
    /// Non-admin delegates can add/remove groups they are allowed to assign, while any higher-privilege group
    /// already assigned to the target is preserved untouched.
    /// </summary>
    public static List<string> FilterAllowedPermissionGroups(
        Employee? caller,
        IEnumerable<string>? requestedGroupIds,
        IEnumerable<string>? existingTargetGroupIds,
        IReadOnlyList<PermissionGroup>? allGroups)
    {
        var groupList = allGroups ?? [];
        var groupById = new Dictionary<string, PermissionGroup>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groupList)
        {
            if (!string.IsNullOrWhiteSpace(group?.Id) && !groupById.ContainsKey(group.Id))
            {
                groupById[group.Id] = group;
            }
        }

        var requestedSet = new HashSet<string>(
            (requestedGroupIds ?? []).Where(id => !string.IsNullOrWhiteSpace(id)),
            StringComparer.OrdinalIgnoreCase);

        var result = new List<string>();
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddCanonical(string id)
        {
            if (groupById.TryGetValue(id, out var grp) && added.Add(grp.Id))
            {
                result.Add(grp.Id);
            }
        }

        if (caller?.IsEffectiveAdmin == true)
        {
            foreach (var id in requestedGroupIds ?? [])
            {
                if (!string.IsNullOrWhiteSpace(id))
                {
                    TryAddCanonical(id);
                }
            }
            return result;
        }

        // Preserve any already-assigned group the caller is not permitted to manage.
        foreach (var existingId in existingTargetGroupIds ?? [])
        {
            if (string.IsNullOrWhiteSpace(existingId)) continue;
            if (groupById.TryGetValue(existingId, out var existingGroup))
            {
                if (!CanAssignPermissionGroup(caller, existingGroup))
                {
                    TryAddCanonical(existingGroup.Id);
                }
            }
        }

        // Apply requested groups the caller is permitted to assign.
        foreach (var requestedId in requestedGroupIds ?? [])
        {
            if (string.IsNullOrWhiteSpace(requestedId)) continue;
            if (groupById.TryGetValue(requestedId, out var grp) && CanAssignPermissionGroup(caller, grp))
            {
                TryAddCanonical(grp.Id);
            }
        }

        return result;
    }

    /// <summary>
    /// Returns direct permissions on <paramref name="employee"/> that are not already granted
    /// by their assigned permission groups (empty for Global Administrators).
    /// </summary>
    public static List<string> GetCustomDirectPermissions(
        Employee? employee,
        IReadOnlyList<PermissionGroup>? companyGroups = null)
    {
        if (employee == null || employee.IsAdmin || employee.Permissions == null || employee.Permissions.Count == 0)
        {
            return [];
        }

        var inherited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (employee.PermissionGroupIds.Count > 0)
        {
            var groupIds = new HashSet<string>(employee.PermissionGroupIds, StringComparer.OrdinalIgnoreCase);
            IEnumerable<PermissionGroup> assignedGroups = companyGroups != null
                ? companyGroups.Where(g => g != null && groupIds.Contains(g.Id))
                : employee.PermissionGroups.Where(g => g != null && groupIds.Contains(g.Id));

            foreach (var group in assignedGroups)
            {
                if (group.Permissions == null) continue;
                foreach (var perm in group.Permissions)
                {
                    inherited.Add(perm);
                }
            }
        }

        return employee.Permissions
            .Where(p => !string.IsNullOrWhiteSpace(p) && !inherited.Contains(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Canonical entry point for directly updating a member's assigned permission groups (roles).
    /// Enforces caller authorization, anti-escalation rules, atomic merge persistence, and external share revocation.
    /// </summary>
    public async Task<SpokesResult<Employee>> UpdateEmployeePermissionGroupsAsync(
        Employee? caller,
        string targetEmployeeId,
        IReadOnlyCollection<string>? requestedGroupIds)
    {
        if (string.IsNullOrWhiteSpace(targetEmployeeId))
        {
            return SpokesResult<Employee>.Failure("Target user is required.", "INVALID_INPUT");
        }

        var liveCaller = caller != null ? _employees.GetById(caller.Id) : null;
        if (liveCaller is not { IsActiveUnsuspended: true } ||
            (!liveCaller.IsEffectiveAdmin && !liveCaller.HasPermission(AppPermissions.Admin.ManageUsers)))
        {
            return SpokesResult<Employee>.Failure("You do not have permission to manage user roles.", "ACCESS_DENIED");
        }

        var latestTarget = _employees.GetById(targetEmployeeId);
        if (latestTarget == null || latestTarget.IsSystem)
        {
            return SpokesResult<Employee>.Failure("User not found.", "NOT_FOUND");
        }

        if (!CanManageEmployeeTarget(liveCaller, latestTarget))
        {
            return SpokesResult<Employee>.Failure("You cannot modify or delete an Administrator account.", "FORBIDDEN_TARGET");
        }

        if (latestTarget.IsAdmin)
        {
            return SpokesResult<Employee>.Failure("Global Administrators automatically hold all permissions.", "ADMIN_TARGET");
        }

        var allGroups = _companyProfiles?.Get()?.PermissionGroups ?? [];
        var filteredGroupIds = FilterAllowedPermissionGroups(
            liveCaller,
            requestedGroupIds,
            latestTarget.PermissionGroupIds,
            allGroups);

        var baseSnapshot = latestTarget.DeepClone()!;
        var updated = latestTarget.DeepClone()!;
        updated.PermissionGroupIds = filteredGroupIds;

        _employees.SaveWithMerge(baseSnapshot, updated, out var empMerge, actorEmployeeId: liveCaller.Id);
        if (empMerge.SkippedDeleted)
        {
            return SpokesResult<Employee>.Failure("User was already deleted.", "NOT_FOUND");
        }

        var merged = empMerge.MergedEntity;
        HydratePermissionGroups(merged, allGroups);

        if (_externalShareService != null)
        {
            await _externalShareService.RevokeIneligibleActiveGrantsAsync("CreatorPermissionsChanged");
        }

        return SpokesResult<Employee>.Success(merged);
    }

    /// <summary>
    /// Canonical persistence pipeline for <c>EmployeeDialog</c> edits across the Members directory,
    /// Permission Groups settings, and Business Employee Dossier. Enforces live authorization,
    /// anti-escalation filtering, sole-active-admin protection, merge persistence, session/voice/share
    /// revocation, suspension notifications, and linked OpenID account updates.
    /// </summary>
    public async Task<SpokesResult<Employee>> SaveEmployeeDialogChangesAsync(
        Employee? caller,
        Employee baseSnapshot,
        Employee updatedEmployee,
        bool hasModuleManageEmployeesAccess = false,
        IEnumerable<OpenIdAccount>? updatedOpenIdAccounts = null)
    {
        ArgumentNullException.ThrowIfNull(baseSnapshot);
        ArgumentNullException.ThrowIfNull(updatedEmployee);

        var liveCaller = caller != null ? _employees.GetById(caller.Id) : null;
        var latestTarget = _employees.GetById(updatedEmployee.Id);
        if (latestTarget == null)
        {
            return SpokesResult<Employee>.Failure("User was already deleted.", "NOT_FOUND");
        }

        if (!CanManageEmployeeTarget(liveCaller, latestTarget, hasModuleManageEmployeesAccess))
        {
            return SpokesResult<Employee>.Failure("You cannot modify or delete an Administrator account.", "FORBIDDEN_TARGET");
        }

        var allGroups = _companyProfiles?.Get()?.PermissionGroups ?? [];
        bool callerCanManageAccess = liveCaller!.IsEffectiveAdmin || liveCaller.HasPermission(AppPermissions.Admin.ManageUsers);
        if (!callerCanManageAccess)
        {
            updatedEmployee.IsActive = latestTarget.IsActive;
            updatedEmployee.IsAdmin = latestTarget.IsAdmin;
            updatedEmployee.IsSuspended = latestTarget.IsSuspended;
            updatedEmployee.IsBanned = latestTarget.IsBanned;
            updatedEmployee.Permissions = latestTarget.Permissions.ToList();
            updatedEmployee.PermissionGroupIds = latestTarget.PermissionGroupIds.ToList();
        }
        else if (!liveCaller.IsEffectiveAdmin)
        {
            updatedEmployee.IsAdmin = false;
            updatedEmployee.Permissions = FilterAllowedPermissions(liveCaller, updatedEmployee.Permissions, latestTarget.Permissions);
            updatedEmployee.PermissionGroupIds = FilterAllowedPermissionGroups(
                liveCaller,
                updatedEmployee.PermissionGroupIds,
                latestTarget.PermissionGroupIds,
                allGroups);
        }

        if (updatedEmployee.IsAdmin)
        {
            updatedEmployee.IsSuspended = false;
        }

        if (IsSoleActiveAdmin(_employees, updatedEmployee.Id) && (!updatedEmployee.IsActive || !updatedEmployee.IsAdmin))
        {
            return SpokesResult<Employee>.Failure("Cannot deactivate or demote the sole active administrator account.", "SOLE_ACTIVE_ADMIN");
        }

        bool wasActive = latestTarget.IsActive;
        bool suspensionChanged = latestTarget.IsSuspended != updatedEmployee.IsSuspended;
        _employees.SaveWithMerge(baseSnapshot, updatedEmployee, out var empMerge, actorEmployeeId: liveCaller.Id);
        if (empMerge.SkippedDeleted)
        {
            return SpokesResult<Employee>.Failure("User was already deleted.", "NOT_FOUND");
        }

        var merged = empMerge.MergedEntity;
        HydratePermissionGroups(merged, allGroups);

        if (!wasActive && merged.IsActive && !merged.IsBanned && !merged.IsSystem)
        {
            EnsureUserAssignedToDefaultSiloIfNone(merged.Id);
        }

        if (!merged.IsActive)
        {
            _sessionService?.RevokeAllUserSessions(merged.Id);
            if (_voiceChannelService != null) await _voiceChannelService.EvictUserFromAllVoiceChannelsAsync(merged.Id);
            if (_externalShareService != null) await _externalShareService.RevokeAllActiveGrantsForCreatorAsync(merged.Id, "CreatorDeactivated");
        }
        else if (merged.IsBanned)
        {
            _sessionService?.QuarantineUserSessionsForBan(merged.Id);
            if (_voiceChannelService != null) await _voiceChannelService.EvictUserFromAllVoiceChannelsAsync(merged.Id);
            if (_externalShareService != null) await _externalShareService.RevokeAllActiveGrantsForCreatorAsync(merged.Id, "CreatorBanned");
        }
        else if (merged.IsSuspended)
        {
            if (_voiceChannelService != null) await _voiceChannelService.EvictUserFromAllVoiceChannelsAsync(merged.Id);
            if (_externalShareService != null) await _externalShareService.RevokeAllActiveGrantsForCreatorAsync(merged.Id, "CreatorSuspended");
        }
        else if (_externalShareService != null)
        {
            await _externalShareService.RevokeIneligibleActiveGrantsAsync("CreatorPermissionsChanged");
        }

        if (suspensionChanged)
        {
            _sessionService?.NotifyUserSuspensionChanged(merged.Id, merged.IsSuspended);
        }

        if (liveCaller.IsEffectiveAdmin && updatedOpenIdAccounts != null)
        {
            foreach (var account in updatedOpenIdAccounts)
            {
                _openIdAccounts.Save(account);
            }
        }

        return SpokesResult<Employee>.Success(merged);
    }

    private static void HydratePermissionGroups(Employee employee, IReadOnlyList<PermissionGroup> allGroups)
    {
        if (employee.PermissionGroupIds.Count == 0 || allGroups.Count == 0)
        {
            employee.PermissionGroups = [];
            return;
        }

        var idSet = new HashSet<string>(employee.PermissionGroupIds, StringComparer.OrdinalIgnoreCase);
        employee.PermissionGroups = allGroups.Where(g => idSet.Contains(g.Id)).ToList();
    }

    public async Task<bool> IsAdminAsync()
    {
        var employee = await GetEmployeeAsync();
        return employee != null && employee.IsActive && !employee.IsSuspended && !employee.IsBanned && employee.IsAdmin;
    }

    public TeamRepository? Teams => _teams;

    internal static string ResolveDisplayName(string? name, string? email)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            return name.Trim();
        }

        if (!string.IsNullOrWhiteSpace(email))
        {
            var atIndex = email.IndexOf('@');
            var localPart = (atIndex > 0 ? email[..atIndex] : email).Trim();
            if (!string.IsNullOrWhiteSpace(localPart))
            {
                return localPart;
            }
        }

        return "User";
    }

    public void ClearCache()
    {
        _cachedEmployee = null;
        _cachedSessionId = null;
        _cachedAuthType = null;
    }
}

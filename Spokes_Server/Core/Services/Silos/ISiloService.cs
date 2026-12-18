using System.Collections.Generic;
using System.Threading.Tasks;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;

namespace Spokes_Server.Core.Services.Silos;

public sealed record CreateSiloRequest(
    string Name,
    string Description = "",
    string? Icon = null,
    string? Color = null,
    List<string>? MemberIds = null,
    List<string>? ManagerIds = null,
    bool CreateDefaultChannel = false);

public sealed record UpdateSiloRequest(
    string Name,
    string Description = "",
    string? Icon = null,
    string? Color = null,
    List<string>? MemberIds = null,
    List<string>? ManagerIds = null);

public sealed record UpdateSiloAppearanceRequest(
    string Name,
    string Description = "",
    string? Icon = null,
    string? Color = null);

public interface ISiloService
{
    /// <summary>
    /// Idempotent startup bootstrap: ensures the Default Silo exists and performs
    /// one-time initial backfill of legacy unscoped users, channels, categories, and groups.
    /// </summary>
    void EnsureDefaultSiloAndMigrate();

    List<Silo> GetAllSilos();
    Silo? GetSilo(string? siloId);
    Silo GetDefaultSilo();

    /// <summary>
    /// Returns the configured default silo for new users, or <c>null</c> when the admin set it to None.
    /// </summary>
    Silo? GetDefaultNewUserSilo();

    /// <summary>
    /// Sets (or clears, when null/empty) the default silo for new users and syncs <see cref="Silo.IsDefault"/>.
    /// </summary>
    SpokesResult SetDefaultNewUserSilo(string? siloId, string actingUserId);

    /// <summary>
    /// Updates the server-wide default display order of silos. Optionally synchronizes global
    /// ChatCategory.DisplayOrder blocks so the Chat sidebar default order stays aligned.
    /// </summary>
    SpokesResult UpdateSiloOrders(Dictionary<string, int> siloOrders, string actingUserId, bool syncCategoryBlocks = true);

    List<Silo> GetUserSilos(string? employeeId);
    HashSet<string> GetUserSiloIds(string? employeeId);
    List<Silo> GetManagedSilos(Employee? employee);

    /// <summary>
    /// Returns silos the actor is permitted to assign users to: all silos for global admins,
    /// or managed silos only for non-admin Silo Managers.
    /// </summary>
    List<Silo> GetAssignableSilos(Employee? actor);

    bool IsMember(string? siloId, string? employeeId);
    bool IsUserSuspendedInSilo(string? siloId, string? employeeId);
    bool CanManageSilo(Employee? employee, string? siloId);
    bool IsAnySiloManager(Employee? employee);
    bool DoUsersShareSilo(string? employeeA, string? employeeB);
    bool HasActiveSiloManager(string? siloId);

    Task<SpokesResult<Silo>> CreateSiloAsync(CreateSiloRequest request, string actingUserId);
    SpokesResult<Silo> UpdateSilo(string siloId, UpdateSiloRequest request, string actingUserId);
    SpokesResult<Silo> UpdateSiloAppearance(string siloId, UpdateSiloAppearanceRequest request, string actingUserId);
    Task<SpokesResult> DeleteSiloAsync(string siloId, string actingUserId);

    bool CanCreateSilo(Employee? employee);
    bool CanRequestSilo(Employee? employee);
    bool CanManageAllSilos(Employee? employee);

    string GetFirstUnusedColor(string? excludeSiloId = null);
    string GetFirstUnusedIcon(string? excludeSiloId = null);

    SpokesResult AddMember(string siloId, string targetEmployeeId, string actingUserId, bool bypassDiscoveryCheck = false);
    SpokesResult RemoveMember(string siloId, string targetEmployeeId, string actingUserId);
    SpokesResult<bool> ToggleSiloMemberSuspension(string siloId, string targetEmployeeId, string actingUserId);
    SpokesResult SetManager(string siloId, string targetEmployeeId, bool isManager, string actingUserId);

    /// <summary>
    /// Allows a Server Admin to join or leave a Silo themselves from Admin Settings.
    /// </summary>
    SpokesResult SetAdminSelfMembership(string siloId, string adminUserId, bool join);

    /// <summary>
    /// Synchronizes a user's silo memberships within the silos the acting user is permitted to manage,
    /// leaving any unmanaged silo memberships untouched.
    /// </summary>
    SpokesResult SetUserSilos(string targetEmployeeId, IEnumerable<string>? desiredManagedSiloIds, string actingUserId);

    /// <summary>
    /// Removes a deleted/deactivated employee from all silos cleanly.
    /// </summary>
    void RemoveEmployeeFromAllSilos(string employeeId);
}

using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Modules;

namespace Spokes_Server.Core.Services.UI;

/// <summary>
/// Resolves optional module-contributed employee display metadata (e.g. job position in Business edition)
/// and elevated HR management capabilities without coupling Family components to Business modules.
/// </summary>
public class EmployeeDisplayService
{
    private readonly ISpokesModuleRegistry _moduleRegistry;
    private readonly IEnumerable<IEmployeeUiContributionProvider> _providers;
    private readonly IServiceProvider _services;

    public EmployeeDisplayService(
        ISpokesModuleRegistry moduleRegistry,
        IEnumerable<IEmployeeUiContributionProvider> providers,
        IServiceProvider services)
    {
        _moduleRegistry = moduleRegistry;
        _providers = providers;
        _services = services;
    }

    public string? GetSubtitle(Employee? employee)
    {
        if (employee == null || string.IsNullOrEmpty(employee.Id))
            return null;

        foreach (var provider in _providers)
        {
            if (!_moduleRegistry.IsModuleActive(provider.ModuleId, _services))
                continue;

            var subtitle = provider.GetEmployeeSubtitle(employee.Id);
            if (!string.IsNullOrWhiteSpace(subtitle))
                return subtitle;
        }

        return null;
    }

    public bool CanManageEmployeeDetails(Employee? caller)
    {
        if (caller == null)
            return false;

        if (caller.IsEffectiveAdmin || caller.HasPermission(AppPermissions.Admin.ManageUsers))
            return true;

        foreach (var provider in _providers)
        {
            if (!_moduleRegistry.IsModuleActive(provider.ModuleId, _services))
                continue;

            if (provider.CanManageEmployeeDetails(caller))
                return true;
        }

        return false;
    }
}

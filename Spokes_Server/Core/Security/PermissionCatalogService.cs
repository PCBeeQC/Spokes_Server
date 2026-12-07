using System;
using System.Collections.Generic;
using System.Linq;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Modules;

namespace Spokes_Server.Core.Security;

public interface IPermissionCatalogService
{
    Dictionary<string, List<string>> GetAllCategories(IServiceProvider? services = null, bool activeModulesOnly = false);
    IReadOnlyList<string> GetAllRegisteredPermissions();
    string? GetOwningModuleId(string? permission);
    string? GetCategoryOwningModuleId(string? categoryKey);
    string GetDescription(string permission);
    bool IsReadOnlyAllowed(string? permission);
    List<PermissionGroup> GetDefaultPermissionGroups(string editionKey);
    string GetDefaultPermissionGroupId(string editionKey);
}

public sealed class PermissionCatalogService : IPermissionCatalogService
{
    private readonly IReadOnlyList<IPermissionCatalogProvider> _providers;
    private readonly ISpokesModuleRegistry _moduleRegistry;
    private readonly Dictionary<string, string> _permissionToModule = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _categoryToModule = new(StringComparer.OrdinalIgnoreCase);

    public PermissionCatalogService(
        IEnumerable<IPermissionCatalogProvider> providers,
        ISpokesModuleRegistry moduleRegistry)
    {
        _providers = providers?.ToList() ?? [];
        _moduleRegistry = moduleRegistry ?? new SpokesModuleRegistry([]);

        foreach (var provider in _providers)
        {
            foreach (var (category, perms) in provider.GetPermissionCategories())
            {
                _categoryToModule.TryAdd(category, provider.ModuleId);
                foreach (var perm in perms)
                {
                    _permissionToModule.TryAdd(perm, provider.ModuleId);
                }
            }
        }
    }

    public Dictionary<string, List<string>> GetAllCategories(IServiceProvider? services = null, bool activeModulesOnly = false)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (cat, perms) in AppPermissions.GetAll())
        {
            result[cat] = [.. perms];
        }

        foreach (var provider in _providers)
        {
            if (activeModulesOnly && services != null && !_moduleRegistry.IsModuleActive(provider.ModuleId, services))
            {
                continue;
            }

            foreach (var (cat, perms) in provider.GetPermissionCategories())
            {
                if (!result.TryGetValue(cat, out var list))
                {
                    list = [];
                    result[cat] = list;
                }

                foreach (var perm in perms)
                {
                    if (!list.Contains(perm, StringComparer.Ordinal))
                    {
                        list.Add(perm);
                    }
                }
            }
        }

        return result;
    }

    public IReadOnlyList<string> GetAllRegisteredPermissions()
    {
        var all = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in AppPermissions.GetAll())
        {
            foreach (var p in kv.Value) all.Add(p);
        }

        foreach (var provider in _providers)
        {
            foreach (var kv in provider.GetPermissionCategories())
            {
                foreach (var p in kv.Value) all.Add(p);
            }
        }

        return [.. all];
    }

    public string? GetOwningModuleId(string? permission)
    {
        if (string.IsNullOrWhiteSpace(permission)) return null;
        return _permissionToModule.TryGetValue(permission, out var moduleId) ? moduleId : null;
    }

    public string? GetCategoryOwningModuleId(string? categoryKey)
    {
        if (string.IsNullOrWhiteSpace(categoryKey)) return null;
        return _categoryToModule.TryGetValue(categoryKey, out var moduleId) ? moduleId : null;
    }

    public string GetDescription(string permission)
    {
        foreach (var provider in _providers)
        {
            var desc = provider.GetDescription(permission);
            if (!string.IsNullOrEmpty(desc))
            {
                return desc;
            }
        }

        return AppPermissions.GetDescription(permission);
    }

    public bool IsReadOnlyAllowed(string? permission)
    {
        if (string.IsNullOrWhiteSpace(permission)) return false;
        if (AppPermissions.IsReadOnlyAllowed(permission)) return true;

        foreach (var provider in _providers)
        {
            if (provider.IsReadOnlyAllowed(permission))
            {
                return true;
            }
        }

        return false;
    }

    public List<PermissionGroup> GetDefaultPermissionGroups(string editionKey)
    {
        foreach (var provider in _providers)
        {
            var groups = provider.GetDefaultPermissionGroups(editionKey);
            if (groups != null && groups.Count > 0)
            {
                return [.. groups];
            }
        }

        return DefaultPermissionGroups.GetFriendDefaults();
    }

    public string GetDefaultPermissionGroupId(string editionKey)
    {
        foreach (var provider in _providers)
        {
            var defaultId = provider.GetDefaultPermissionGroupId(editionKey);
            if (!string.IsNullOrWhiteSpace(defaultId))
            {
                return defaultId;
            }
        }

        return "friend_member";
    }
}

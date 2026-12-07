using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Spokes_Server.Core.Modules;

public interface ISpokesModuleRegistry
{
    IReadOnlyList<ISpokesModule> Modules { get; }
    IReadOnlyList<Assembly> AdditionalComponentAssemblies { get; }
    IReadOnlyList<string> InstalledEditions { get; }

    bool IsModuleInstalled(string moduleId);
    bool IsModuleActive(string moduleId, IServiceProvider services);
    bool IsAnyModuleActive(IServiceProvider services);
    ISpokesModule? GetOwningModule(Type? pageOrComponentType);
    bool IsPageBlockedByInactiveModule(Type? pageType, IServiceProvider services);
    IReadOnlyList<string> FilterAvailableEditions(IEnumerable<string> licensedEditions);
}

public sealed class SpokesModuleRegistry : ISpokesModuleRegistry
{
    private readonly IReadOnlyList<ISpokesModule> _modules;
    private readonly Dictionary<string, ISpokesModule> _byId;
    private readonly Dictionary<Assembly, ISpokesModule> _byAssembly;
    private readonly IReadOnlyList<Assembly> _additionalAssemblies;
    private readonly IReadOnlyList<string> _installedEditions;

    public SpokesModuleRegistry(IEnumerable<ISpokesModule> modules)
    {
        _modules = modules?.ToList() ?? [];
        _byId = new Dictionary<string, ISpokesModule>(StringComparer.OrdinalIgnoreCase);
        _byAssembly = new Dictionary<Assembly, ISpokesModule>();

        var assemblies = new List<Assembly>();
        var editions = new List<string> { "Family" };

        foreach (var module in _modules)
        {
            _byId[module.ModuleId] = module;
            if (module.ComponentAssembly != null)
            {
                _byAssembly[module.ComponentAssembly] = module;
                if (!assemblies.Contains(module.ComponentAssembly))
                {
                    assemblies.Add(module.ComponentAssembly);
                }
            }

            if (!string.IsNullOrWhiteSpace(module.EditionKey) &&
                !editions.Contains(module.EditionKey, StringComparer.OrdinalIgnoreCase))
            {
                editions.Add(module.EditionKey);
            }
        }

        _additionalAssemblies = assemblies;
        _installedEditions = editions;
    }

    public IReadOnlyList<ISpokesModule> Modules => _modules;
    public IReadOnlyList<Assembly> AdditionalComponentAssemblies => _additionalAssemblies;
    public IReadOnlyList<string> InstalledEditions => _installedEditions;

    public bool IsModuleInstalled(string moduleId) =>
        !string.IsNullOrWhiteSpace(moduleId) && _byId.ContainsKey(moduleId);

    public bool IsModuleActive(string moduleId, IServiceProvider services)
    {
        if (string.IsNullOrWhiteSpace(moduleId) || !_byId.TryGetValue(moduleId, out var module))
        {
            return false;
        }

        return module.IsActive(services);
    }

    public bool IsAnyModuleActive(IServiceProvider services) =>
        _modules.Any(m => m.IsActive(services));

    public ISpokesModule? GetOwningModule(Type? pageOrComponentType)
    {
        if (pageOrComponentType == null)
        {
            return null;
        }

        var attr = pageOrComponentType.GetCustomAttribute<SpokesModuleRouteAttribute>(inherit: true);
        if (attr != null && _byId.TryGetValue(attr.ModuleId, out var byAttr))
        {
            return byAttr;
        }

        if (_byAssembly.TryGetValue(pageOrComponentType.Assembly, out var byAsm))
        {
            return byAsm;
        }

        return null;
    }

    public bool IsPageBlockedByInactiveModule(Type? pageType, IServiceProvider services)
    {
        if (pageType == null)
        {
            return false;
        }

        var attr = pageType.GetCustomAttribute<SpokesModuleRouteAttribute>(inherit: true);
        if (attr != null)
        {
            return !IsModuleActive(attr.ModuleId, services);
        }

        if (_byAssembly.TryGetValue(pageType.Assembly, out var module))
        {
            return !module.IsActive(services);
        }

        return false;
    }

    public IReadOnlyList<string> FilterAvailableEditions(IEnumerable<string> licensedEditions)
    {
        var result = new List<string>();
        foreach (var edition in licensedEditions ?? [])
        {
            if (string.IsNullOrWhiteSpace(edition)) continue;
            if (_installedEditions.Contains(edition, StringComparer.OrdinalIgnoreCase) &&
                !result.Contains(edition, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(edition);
            }
        }

        if (result.Count == 0)
        {
            result.Add("Family");
        }

        return result;
    }
}

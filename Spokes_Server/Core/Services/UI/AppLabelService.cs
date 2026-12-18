using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Localization;
using Spokes_Server.Core.Modules;
using Spokes_Server.Resources;

namespace Spokes_Server.Core.Services.UI;

public class AppLabelService
{
    private readonly IStringLocalizer<AppResources>? _loc;
    private readonly IReadOnlyList<IEditionLabelProvider> _labelProviders;
    private readonly ISpokesModuleRegistry? _moduleRegistry;
    private readonly IServiceProvider? _services;

    public AppLabelService(
        IStringLocalizer<AppResources>? loc = null,
        IEnumerable<IEditionLabelProvider>? labelProviders = null,
        ISpokesModuleRegistry? moduleRegistry = null,
        IServiceProvider? services = null)
    {
        _loc = loc;
        _labelProviders = labelProviders?.ToList() ?? [];
        _moduleRegistry = moduleRegistry;
        _services = services;
    }

    private IEditionLabelProvider? ActiveOverride
    {
        get
        {
            if (_labelProviders.Count == 0 || _moduleRegistry == null || _services == null)
                return null;

            foreach (var provider in _labelProviders)
            {
                if (_moduleRegistry.IsModuleActive(provider.ModuleId, _services))
                    return provider;
            }

            return null;
        }
    }

    /// <summary>
    /// True when a Business/edition module is active (which uses organizational Teams).
    /// Standalone Family Edition uses Silos instead of Team-based Groups.
    /// </summary>
    public bool SupportsTeams => ActiveOverride != null;

    public string Team => ActiveOverride?.Team ?? (_loc?["Group"].Value ?? "Group");
    public string Teams => ActiveOverride?.Teams ?? (_loc?["Groups"].Value ?? "Groups");
    public string Employee => ActiveOverride?.Employee ?? (_loc?["Member"].Value ?? "Member");
    public string Employees => ActiveOverride?.Employees ?? (_loc?["Members"].Value ?? "Members");
    public string Favorites => ActiveOverride?.Favorites ?? (_loc?["Menu"].Value ?? "Menu");
    public string Company => ActiveOverride?.Company ?? (_loc?["Server"].Value ?? "Server");
    public string Email => ActiveOverride?.Email ?? (_loc?["Email"].Value ?? "Email");
}

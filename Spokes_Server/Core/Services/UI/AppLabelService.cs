using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Localization;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Modules;
using Spokes_Server.Resources;

namespace Spokes_Server.Core.Services.UI;

public class AppLabelService
{
    private readonly CompanyProfileRepository _companyProfiles;
    private readonly IStringLocalizer<AppResources>? _loc;
    private readonly IReadOnlyList<IEditionLabelProvider> _labelProviders;
    private readonly ISpokesModuleRegistry? _moduleRegistry;
    private readonly IServiceProvider? _services;

    public AppLabelService(
        CompanyProfileRepository companyProfiles,
        IStringLocalizer<AppResources>? loc = null,
        IEnumerable<IEditionLabelProvider>? labelProviders = null,
        ISpokesModuleRegistry? moduleRegistry = null,
        IServiceProvider? services = null)
    {
        _companyProfiles = companyProfiles;
        _loc = loc;
        _labelProviders = labelProviders?.ToList() ?? [];
        _moduleRegistry = moduleRegistry;
        _services = services;
    }

    public AppLabelService(
        CoreContext coreContext,
        IStringLocalizer<AppResources>? loc = null,
        IEnumerable<IEditionLabelProvider>? labelProviders = null,
        ISpokesModuleRegistry? moduleRegistry = null,
        IServiceProvider? services = null)
        : this(coreContext.CompanyProfile, loc, labelProviders, moduleRegistry, services)
    {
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

    public string Team => ActiveOverride?.Team ?? (_loc?["Group"].Value ?? "Group");
    public string Teams => ActiveOverride?.Teams ?? (_loc?["Groups"].Value ?? "Groups");
    public string Employee => ActiveOverride?.Employee ?? (_loc?["Member"].Value ?? "Member");
    public string Employees => ActiveOverride?.Employees ?? (_loc?["Members"].Value ?? "Members");
    public string Favorites => ActiveOverride?.Favorites ?? (_loc?["Menu"].Value ?? "Menu");
    public string Company => ActiveOverride?.Company ?? (_loc?["Server"].Value ?? "Server");
    public string Email => ActiveOverride?.Email ?? (_loc?["Email"].Value ?? "Email");
}

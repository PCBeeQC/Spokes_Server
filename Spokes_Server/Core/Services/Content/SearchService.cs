using System;
using System.Collections.Generic;
using System.Linq;
using Spokes_Server.Aggregate;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Modules;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Security;

namespace Spokes_Server.Core.Services.Content;

public enum SearchResultCategory
{
    Project,
    Employee,
    Quote,
    Invoice,
    PurchaseOrder,
    ExpenseReport
}

public class SearchResult
{
    public SearchResultCategory Category { get; set; }
    public string Icon { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
}

public class SearchService
{
    private readonly EmployeeRepository _employees;
    private readonly IUserPrivacyService _privacy;
    private readonly UserService _userService;
    private readonly IReadOnlyList<ISearchProvider> _moduleSearchProviders;
    private readonly IReadOnlyList<IEmployeeUiContributionProvider> _employeeUiProviders;
    private readonly ISpokesModuleRegistry? _moduleRegistry;
    private readonly IServiceProvider? _services;

    public SearchService(
        Database db,
        IUserPrivacyService privacy,
        UserService userService,
        IEnumerable<ISearchProvider>? moduleSearchProviders = null,
        IEnumerable<IEmployeeUiContributionProvider>? employeeUiProviders = null,
        ISpokesModuleRegistry? moduleRegistry = null,
        IServiceProvider? services = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        _employees = db.Employees;
        _privacy = privacy;
        _userService = userService;
        _moduleSearchProviders = moduleSearchProviders?.ToList() ?? [];
        _employeeUiProviders = employeeUiProviders?.ToList() ?? [];
        _moduleRegistry = moduleRegistry;
        _services = services;
    }

    public List<SearchResult> Search(string query, int maxResults = 20)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length < 2)
            return [];

        var currentUser = _userService.GetEmployeeAsync(allowSuspended: true).GetAwaiter().GetResult();
        if (currentUser == null || !currentUser.IsActive || currentUser.IsBanned || currentUser.IsSystem)
            return [];

        List<SearchResult> results = [];
        var q = query.Trim();

        // 1. Module-contributed search results (e.g. Projects, Quotes, Invoices, POs, Expenses)
        foreach (var provider in _moduleSearchProviders)
        {
            if (_moduleRegistry != null && _services != null && !_moduleRegistry.IsModuleActive(provider.ModuleId, _services))
                continue;

            results.AddRange(provider.Search(q, currentUser));
        }

        // 2. Members / Employees (Filtered through UserPrivacyService and email visibility)
        if (_privacy.CanViewDirectory(currentUser))
        {
            var discoverable = _privacy.FilterDiscoverableEmployees(
                currentUser,
                _employees.GetAll().Where(e => e.IsActive && !e.IsBanned && !e.IsSystem));

            var activeEmployeeUi = _employeeUiProviders
                .FirstOrDefault(p => _moduleRegistry != null && _services != null && _moduleRegistry.IsModuleActive(p.ModuleId, _services));

            foreach (var e in discoverable)
            {
                bool canSeeEmail = _privacy.CanViewUserEmail(currentUser, e);
                string? roleSubtitle = activeEmployeeUi?.GetEmployeeSubtitle(e.Id);

                if (Matches(e.FullName, q) ||
                    (canSeeEmail && Matches(e.Email, q)) ||
                    Matches(roleSubtitle, q))
                {
                    string emailPart = canSeeEmail ? e.Email : string.Empty;
                    string subtitle = string.IsNullOrEmpty(roleSubtitle)
                        ? emailPart
                        : (string.IsNullOrEmpty(emailPart) ? roleSubtitle : $"{roleSubtitle} · {emailPart}");

                    results.Add(new SearchResult
                    {
                        Category = SearchResultCategory.Employee,
                        Icon = "Icons.Material.Filled.Person",
                        Title = e.FullName,
                        Subtitle = subtitle,
                        Url = "/organization"
                    });
                }
            }
        }

        return results.Take(maxResults).ToList();
    }

    public static bool Matches(string? text, string query) =>
        !string.IsNullOrEmpty(text) && text.Contains(query, StringComparison.OrdinalIgnoreCase);
}

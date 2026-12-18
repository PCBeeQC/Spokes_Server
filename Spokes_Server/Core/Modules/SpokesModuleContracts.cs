using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Notifications.Routing;
using Spokes_Server.Core.Services.Content;

namespace Spokes_Server.Core.Modules;

/// <summary>
/// Implemented by every bounded data context (both Family and optional modules)
/// so Database.Initialize() and Database.ReloadAll() bootstrap all contexts uniformly.
/// </summary>
public interface ISpokesDataContext
{
    void Initialize();
}

/// <summary>
/// Base marker for module-owned contributor services so Spokes_Server can gate them
/// by ISpokesModuleRegistry.IsModuleActive(ModuleId).
/// </summary>
public interface IModuleContributor
{
    string ModuleId { get; }
}

/// <summary>
/// Contributes fingerprinted static web assets (JS/CSS) into App.razor's bootConfigJson.
/// </summary>
public interface IModuleAssetProvider : IModuleContributor
{
    void ContributeAssets(IDictionary<string, string> assets, ResourceAssetCollection assetResolver);
}

/// <summary>
/// Allows an active module to override the default "/" landing page (Family defaults to Chat).
/// </summary>
public interface IHomePageOverride : IModuleContributor
{
    Type HomePageType { get; }
}

/// <summary>
/// Allows an active module to override dynamic edition terminology in AppLabelService.
/// </summary>
public interface IEditionLabelProvider : IModuleContributor
{
    string? Team { get; }
    string? Teams { get; }
    string? Employee { get; }
    string? Employees { get; }
    string? Favorites { get; }
    string? Company { get; }
    string? Email { get; }
}

/// <summary>
/// Contributes permission definitions, descriptions, read-only rules, and default permission groups.
/// </summary>
public interface IPermissionCatalogProvider : IModuleContributor
{
    IReadOnlyDictionary<string, IReadOnlyList<string>> GetPermissionCategories();
    string? GetDescription(string permission);
    bool IsReadOnlyAllowed(string permission);
    IReadOnlyList<PermissionGroup> GetDefaultPermissionGroups(string editionKey);
    string? GetDefaultPermissionGroupId(string editionKey);
}

/// <summary>
/// Allows an active module to participate in permission authorization (e.g., delegated headless
/// PDF export scopes or implied permissions like ManagePOs -> ViewPOs, Team Leader -> Timesheets.ViewReport).
/// </summary>
public interface IPermissionAuthorizationHook : IModuleContributor
{
    /// <summary>
    /// Returns false to deny a delegated/synthetic principal (e.g. headless PDF render token)
    /// from passing a permission outside its allowed scope; returns true otherwise.
    /// </summary>
    bool IsAllowedForPrincipal(ClaimsPrincipal principal, string permission) => true;

    /// <summary>
    /// Evaluates module-specific implied permissions when direct/group permission check returned false.
    /// </summary>
    bool HasImpliedPermission(Employee employee, string permission, bool allowSuspended) => false;
}

/// <summary>
/// Contributes layout-level Blazor components rendered inside MainLayout.razor via DynamicComponent.
/// </summary>
public interface ILayoutContributionProvider : IModuleContributor
{
    /// <summary>
    /// Background/listener components mounted once inside MainLayout (e.g. EmailNotificationListener).
    /// </summary>
    IReadOnlyList<Type> BackgroundComponents => [];

    /// <summary>
    /// Desktop left-toolbar widgets rendered after the server brand (e.g. QuickCreate menu, TimerButton).
    /// </summary>
    IReadOnlyList<Type> DesktopLeftToolbarComponents => [];

    /// <summary>
    /// Desktop center-toolbar widgets rendered between spacers (e.g. GlobalSearchBar).
    /// </summary>
    IReadOnlyList<Type> DesktopCenterToolbarComponents => [];

    /// <summary>
    /// Mobile top-bar indicator widgets rendered before the avatar (e.g. running timer indicator).
    /// </summary>
    IReadOnlyList<Type> MobileToolbarIndicatorComponents => [];

    /// <summary>
    /// Mobile overflow menu items rendered inside the MoreVert LazyMudMenu.
    /// </summary>
    IReadOnlyList<Type> MobileMenuComponents => [];
}

public sealed record NavLinkContribution(
    string PillarId,
    string Href,
    string Title,
    string Icon,
    NavLinkMatch Match = NavLinkMatch.Prefix,
    int Order = 100,
    Func<Employee?, IServiceProvider, bool>? IsVisible = null,
    Func<string, int>? GetBadgeCount = null);

public sealed record NavPillarContribution(
    string PillarId,
    string Title,
    string Icon,
    int Order = 100,
    bool ExpandedByDefault = false);

/// <summary>
/// Contributes declarative navigation pillars, links, favorites metadata, and live badge counts to NavMenu.razor.
/// </summary>
public interface INavContributionProvider : IModuleContributor
{
    event Action? OnNavStateChanged;
    IReadOnlyList<NavPillarContribution> GetPillars(IServiceProvider services);
    IReadOnlyList<NavLinkContribution> GetLinks(IServiceProvider services);
    bool SupportsCustomLandingPages => true;
}

public enum SettingsTabGroup
{
    Server,
    AccessAndSecurity,
    Features,
    System
}

public sealed record SettingsTabContribution(
    string TabKey,
    string Label,
    string Icon,
    SettingsTabGroup Group,
    Type ComponentType,
    int Order = 100,
    string? RequiredPermission = null,
    string? NavigateHref = null);

/// <summary>
/// Contributes tabs or navigation entries to CompanySettings.razor.
/// </summary>
public interface ISettingsTabProvider : IModuleContributor
{
    IReadOnlyList<SettingsTabContribution> GetTabs(IServiceProvider services);
}

public sealed record OrganizationTabContribution(
    string TabKey,
    string Label,
    string Icon,
    Type ComponentType,
    int Order = 100,
    string? RequiredPermission = null);

/// <summary>
/// Contributes tabs to Organization.razor (e.g. Org Chart).
/// </summary>
public interface IOrganizationTabProvider : IModuleContributor
{
    IReadOnlyList<OrganizationTabContribution> GetTabs(IServiceProvider services);
}

/// <summary>
/// Callback handle passed to contributed form sections inside EmployeeDialog / EditProfileDialog / UserSettingsDialog
/// so the host dialog can coordinate Save() across Family and Business repositories.
/// </summary>
public sealed class ModuleFormSaveContext
{
    private readonly List<Func<Task>> _saveHandlers = [];

    public void RegisterSaveHandler(Func<Task> handler)
    {
        if (handler != null) _saveHandlers.Add(handler);
    }

    public async Task ExecuteSaveHandlersAsync()
    {
        foreach (var handler in _saveHandlers)
        {
            await handler();
        }
    }
}

/// <summary>
/// Contributes module-owned profile/HR tabs and fields to EmployeeDialog, EditProfileDialog,
/// MemberProfileDialog, and UserSettingsDialog.
/// </summary>
public interface IEmployeeUiContributionProvider : IModuleContributor
{
    string? GetEmployeeSubtitle(string employeeId) => null;
    bool CanManageEmployeeDetails(Employee? currentUser) => false;

    Type? EmployeeDialogProfileFieldsComponent => null;
    Type? EmployeeDialogHrTabComponent => null;
    string? EmployeeDialogHrTabLabel => null;

    Type? EmployeeDossierDialogComponent => null;
    string? EmployeeDossierActionLabel => null;
    bool CanViewEmployeeDossier(Employee? currentUser) => false;

    Type? EditProfileSignatureComponent => null;
    Type? EditProfileProfessionalFieldsComponent => null;
    Type? EditProfilePersonalFieldsComponent => null;

    bool LockSelfServiceIdentityFields => false;
    Type? UserSettingsNotificationSectionComponent => null;
}

public sealed record ProjectLinkOption(string Id, string DisplayName);

public sealed record ProjectLinkUiLabels(
    string LinkedToProjectOption,
    string SelectProjectLabel,
    string AccessDeterminedByProjectHint,
    string LinkToProjectOptionalLabel,
    string NoProjectAccessError)
{
    public static ProjectLinkUiLabels Default { get; } = new(
        "Linked to Project",
        "Select Project",
        "Access will be determined by the Project's settings.",
        "Link to Project (Optional)",
        "You do not have access to the selected project.");
}

/// <summary>
/// Decouples ChatService, ChatAuthorizationService, ChatNotificationService, ChatSidebar,
/// CreateChannelDialog, and CalendarEventDialog from ProjectsContext.
/// </summary>
public interface IChatProjectAccessProvider : IModuleContributor
{
    event Action? OnProjectTopologyChanged;
    List<string> GetUserProjectIds(Employee employee);
    bool CanUserAccessProject(Employee employee, string projectId, IEnumerable<string>? userTeamIds = null);
    IReadOnlyList<ProjectLinkOption> GetAccessibleProjects(Employee employee);
    string? GetProjectDisplayName(string projectId);
    string GetProjectsCategoryLabel();
    ProjectLinkUiLabels GetUiLabels() => ProjectLinkUiLabels.Default;
}

/// <summary>
/// Contributes searchable items to SearchService.
/// </summary>
public interface ISearchProvider : IModuleContributor
{
    List<SearchResult> Search(string query, Employee currentUser);
}

/// <summary>
/// Contributes referenced file IDs and extra cleanup passes (e.g. rendered PDFs) to StorageMaintenanceService.
/// </summary>
public interface IStorageMaintenanceContributor : IModuleContributor
{
    void CollectReferencedFilePaths(HashSet<string> referencedPaths);
    void CollectActivePdfRelativePaths(HashSet<string> activePdfRelativePaths) { }
    Task<int> RunAdditionalCleanupAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
}

/// <summary>
/// Contributes module data folder names and path exclusion rules to BackupService and BackupFileScanner.
/// </summary>
public interface IBackupScopeContributor : IModuleContributor
{
    IReadOnlyList<string> GetDataDirectoryNames() => [];
    Func<string, bool> CreatePathExclusionFilter(bool includeEmployeeEmails) => static _ => false;
    bool ShouldBackupEmployeeEmails() => false;
}

/// <summary>
/// Contributes module cleanup and GDPR/privacy hooks to AccountDeletionService and UserPrivacyService.
/// </summary>
public interface IUserLifecycleHook : IModuleContributor
{
    Task OnUserDeletingAsync(Employee user, CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task OnUserAnonymizingAsync(Employee user, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

/// <summary>
/// Contributes badge counts (e.g. unseen unread emails) to NotificationRoutingService.
/// </summary>
public interface INotificationBadgeProvider : IModuleContributor
{
    int ContributeBadges(
        Employee user,
        bool includeDetails,
        Dictionary<string, int>? breakdown,
        Dictionary<string, int>? unreadByThread,
        Dictionary<string, DateTime>? readWatermarksUtc);
}

/// <summary>
/// Evaluates whether a delayed queued module notification (e.g. Email) should be dropped before delivery.
/// </summary>
public interface IQueuedNotificationFilter : IModuleContributor
{
    bool CanHandle(PushNotificationRequest request, string? delayedType);
    bool ShouldDrop(
        PushNotificationRequest request,
        Employee? employee,
        string? delayedType,
        string? delayedChannelId,
        string? delayedMessageId,
        DateTime sentOrQueuedAtUtc);
}

/// <summary>
/// Generic notification payload dispatched by optional modules (such as Email) through
/// INotificationRoutingService so Family routing logic never depends on EmailMessage.
/// </summary>
public sealed class ModuleNotificationDispatchRequest
{
    public required IReadOnlyList<string> RecipientEmployeeIds { get; init; }
    public required string Category { get; init; }
    public required string DelayedType { get; init; }
    public required string Title { get; init; }
    public required string Body { get; init; }
    public required string Url { get; init; }
    public required string ContextChannelId { get; init; }
    public required string SourceItemId { get; init; }
    public required Func<string, string> TagFactory { get; init; }
    public object[]? Actions { get; init; }
    public DateTime SentAtUtc { get; init; } = DateTime.UtcNow;
    public string? SourceEmailAccountId { get; init; }
    public string? SourceEmailFolderPath { get; init; }
    public string? SourceEmailMessageId { get; init; }
    public Func<Employee, bool>? RecipientFilter { get; init; }
}

/// <summary>
/// Business-agnostic contract allowing optional add-on modules to publish domain events
/// into the canonical Spokes IntegrationEventBus (consumed by bots and outgoing webhooks).
/// </summary>
public interface IIntegrationEventPublisher
{
    void PublishCustomEvent(string eventType, string channelId, object payload, string? actorId = null, string? actorDisplayName = null);
}

/// <summary>
/// Generic action contributed by an optional module into Chat message context menus.
/// </summary>
public sealed record ChatMessageActionItem(
    string Id,
    string Label,
    string Icon,
    Type DialogComponentType,
    string DialogTitle,
    Dictionary<string, object> Parameters);

/// <summary>
/// Allows optional add-on modules to contribute contextual actions on Chat messages
/// without Spokes_Server knowing about module-specific domains.
/// </summary>
public interface IChatMessageActionProvider : IModuleContributor
{
    IReadOnlyList<ChatMessageActionItem> GetMessageActions(
        string channelId,
        string channelName,
        string? linkedProjectId,
        string messageId,
        string senderName,
        string messageContent,
        Employee currentUser);
}

/// <summary>
/// Generic read-only overlay event rendered as an opt-in layer on Calendar.razor.
/// </summary>
public sealed record CalendarOverlayItem(
    string Id,
    string Title,
    DateTime StartLocal,
    DateTime EndLocal,
    string ColorHex,
    string TargetUrl,
    string LayerKey,
    string LayerLabel,
    string? Subtitle = null);

/// <summary>
/// Allows optional add-on modules to provide opt-in date overlay layers on the unified Calendar.
/// </summary>
public interface ICalendarOverlayProvider : IModuleContributor
{
    string LayerKey { get; }
    string LayerLabel { get; }
    bool CanView(Employee? user);
    IReadOnlyList<CalendarOverlayItem> GetOverlayItems(Employee user, DateTime rangeStartLocal, DateTime rangeEndLocal);
}

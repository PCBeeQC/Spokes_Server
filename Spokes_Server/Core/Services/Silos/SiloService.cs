using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Configuration;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Communication.Notifications.Routing;
using Spokes_Server.Core.Services.Communication.Voice;
using Spokes_Server.Core.Services.HR;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Security.ExternalShare;
using Spokes_Server.Core.Services.Storage;

namespace Spokes_Server.Core.Services.Silos;

public class SiloService : ISiloService
{
    private readonly SiloRepository _silos;
    private readonly SiloInviteLinkRepository? _inviteLinks;
    private readonly SiloJoinRequestRepository? _joinRequests;
    private readonly CompanyProfileRepository _companyProfile;
    private readonly EmployeeRepository _employees;
    private readonly TeamRepository _teams;
    private readonly CalendarEventRepository? _calendarEvents;
    private readonly ChatChannelRepository _channels;
    private readonly ChatCategoryRepository _categories;
    private readonly ChatMessageRepository? _messages;
    private readonly ChatReadStateRepository? _readStates;
    private readonly ChatPollRepository? _polls;
    private readonly ReportedMessageRepository? _reportedMessages;
    private readonly SiloStateService _siloState;
    private readonly ChatStateService? _chatState;
    private readonly IUserPrivacyService? _privacyService;
    private readonly VoiceChannelService? _voiceChannelService;
    private readonly FileTokenService? _fileTokenService;
    private readonly NotificationQueueService? _notificationQueue;
    private readonly IFileService? _fileService;
    private readonly AlbumService? _albumService;
    private readonly PollService? _pollService;
    private readonly CalendarService? _calendarService;
    private readonly ExternalShareService? _externalShareService;
    private readonly ChatSecurityService? _chatSecurityService;
    private readonly IChatAuthorizationService? _chatAuth;
    private readonly ILogger<SiloService>? _logger;
    private readonly object _lifecycleLock = new();

    public SiloService(
        CoreContext coreContext,
        HrContext hrContext,
        CommunicationContext communicationContext,
        SiloStateService? siloState = null,
        ChatStateService? chatState = null,
        IUserPrivacyService? privacyService = null,
        VoiceChannelService? voiceChannelService = null,
        FileTokenService? fileTokenService = null,
        NotificationQueueService? notificationQueue = null,
        IFileService? fileService = null,
        AlbumService? albumService = null,
        PollService? pollService = null,
        CalendarService? calendarService = null,
        ILogger<SiloService>? logger = null,
        ExternalShareService? externalShareService = null,
        ChatSecurityService? chatSecurityService = null,
        IChatAuthorizationService? chatAuth = null)
    {
        ArgumentNullException.ThrowIfNull(coreContext);
        ArgumentNullException.ThrowIfNull(hrContext);
        ArgumentNullException.ThrowIfNull(communicationContext);

        _silos = coreContext.Silos ?? throw new ArgumentNullException(nameof(coreContext));
        _inviteLinks = coreContext.SiloInviteLinks;
        _joinRequests = coreContext.SiloJoinRequests;
        _companyProfile = coreContext.CompanyProfile ?? throw new ArgumentNullException(nameof(coreContext));
        _employees = hrContext.Employees ?? throw new ArgumentNullException(nameof(hrContext));
        _teams = hrContext.Teams ?? throw new ArgumentNullException(nameof(hrContext));
        _calendarEvents = hrContext.CalendarEvents;
        _channels = communicationContext.ChatChannels ?? throw new ArgumentNullException(nameof(communicationContext));
        _categories = communicationContext.ChatCategories ?? throw new ArgumentNullException(nameof(communicationContext));
        _messages = communicationContext.ChatMessages;
        _readStates = communicationContext.ChatReadStates;
        _polls = communicationContext.ChatPolls;
        _reportedMessages = communicationContext.ReportedMessages;
        _siloState = siloState ?? new SiloStateService();
        _chatState = chatState;
        _privacyService = privacyService;
        _voiceChannelService = voiceChannelService;
        _fileTokenService = fileTokenService;
        _notificationQueue = notificationQueue;
        _fileService = fileService;
        _albumService = albumService;
        _pollService = pollService;
        _calendarService = calendarService;
        _externalShareService = externalShareService;
        _chatSecurityService = chatSecurityService;
        _chatAuth = chatAuth;
        _logger = logger;
    }

    public void EnsureDefaultSiloAndMigrate()
    {
        lock (_lifecycleLock)
        {
            bool isInitialBootstrap = !_silos.HasAnySilos();
            var profile = _companyProfile.Get();
            var defaultName = !string.IsNullOrWhiteSpace(profile?.CompanyName)
                ? profile.CompanyName.Trim()
                : "General";

            var allEmployees = _employees.GetAll().Where(e => !e.IsSystem).ToList();
            var eligibleEmployees = allEmployees.Where(e => !e.IsBanned).ToList();
            var eligibleEmployeeIds = eligibleEmployees
                .Select(e => e.Id)
                .ToHashSet(StringComparer.Ordinal);

            // Always sync legacy Employee.TeamId into Team.MemberIds before deciding silo bootstrap
            // membership so team-based isolation migrations see every team's full roster.
            var allTeams = _teams.GetAll().ToList();
            foreach (var team in allTeams)
            {
                bool teamRosterChanged = false;
                team.MemberIds ??= [];
                foreach (var emp in allEmployees)
                {
                    if (string.Equals(emp.TeamId, team.Id, StringComparison.OrdinalIgnoreCase) &&
                        !team.MemberIds.Contains(emp.Id, StringComparer.Ordinal))
                    {
                        team.MemberIds.Add(emp.Id);
                        teamRosterChanged = true;
                    }
                }

                if (teamRosterChanged)
                {
                    _teams.Save(team);
                }
            }

            var bootstrapSilo = _silos.GetById(SiloConstants.DefaultSiloId);
            if (isInitialBootstrap)
            {
                // Normalize legacy isolated presets (pre-Silo TeamSilo / TeamAndExactDiscovery) whose
                // company.json lacked AllowCrossSiloSharedContent so they stay matched to their isolated preset.
                if (profile?.Privacy != null &&
                    profile.Privacy.Preset is PrivacyPreset.SiloIsolated or PrivacyPreset.SiloAndExactDiscovery &&
                    profile.Privacy.AllowCrossSiloSharedContent)
                {
                    profile.Privacy.AllowCrossSiloSharedContent = false;
                    _companyProfile.Save(profile);
                }

                bool promoteTeamsToSilos = profile?.Privacy?.BaseScope == NetworkScope.SameSilo && allTeams.Count > 0;
                List<string> defaultSiloMemberIds;

                if (promoteTeamsToSilos)
                {
                    var assignedToTeamSilo = new HashSet<string>(StringComparer.Ordinal);
                    var orderedTeams = allTeams
                        .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(t => t.Id, StringComparer.Ordinal)
                        .ToList();

                    var teamChannelsByTeamId = _channels.GetAll()
                        .Where(ch => ch.ChannelType == ChatChannelType.Team &&
                                     !string.IsNullOrWhiteSpace(ch.LinkedEntityId) &&
                                     string.IsNullOrWhiteSpace(ch.SiloId))
                        .GroupBy(ch => ch.LinkedEntityId!, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

                    for (int i = 0; i < orderedTeams.Count; i++)
                    {
                        var team = orderedTeams[i];
                        var teamSiloId = !string.IsNullOrWhiteSpace(team.Id)
                            ? $"silo_team_{team.Id.Trim()}"
                            : Guid.NewGuid().ToString();
                        if (_silos.GetById(teamSiloId) != null)
                        {
                            teamSiloId = Guid.NewGuid().ToString();
                        }

                        var teamMemberIds = (team.MemberIds ?? [])
                            .Where(id => eligibleEmployeeIds.Contains(id))
                            .Distinct(StringComparer.Ordinal)
                            .ToList();

                        foreach (var memberId in teamMemberIds)
                        {
                            assignedToTeamSilo.Add(memberId);
                        }

                        var teamSilo = new Silo
                        {
                            Id = teamSiloId,
                            Name = !string.IsNullOrWhiteSpace(team.Name) ? team.Name.Trim() : $"Team {i + 1}",
                            Description = team.Description ?? string.Empty,
                            Icon = SiloConstants.SuggestedIcons[(i + 1) % SiloConstants.SuggestedIcons.Count],
                            Color = SiloConstants.ColorPalette[(i + 1) % SiloConstants.ColorPalette.Count],
                            IsDefault = false,
                            DefaultCategoryId = SiloConstants.GetDefaultCategoryId(teamSiloId),
                            DisplayOrder = i + 1,
                            MemberIds = teamMemberIds,
                            ManagerIds = [],
                            CreatedAtUtc = DateTime.UtcNow
                        };
                        teamSilo.Normalize();
                        _silos.Save(teamSilo);

                        team.SiloId = teamSilo.Id;
                        _teams.Save(team);

                        if (teamChannelsByTeamId.TryGetValue(team.Id, out var teamChannels))
                        {
                            foreach (var ch in teamChannels)
                            {
                                ch.SiloId = teamSilo.Id;
                                _channels.Save(ch);
                            }
                        }
                    }

                    // Keep only unassigned non-banned users in the default silo so cross-team users never share it.
                    defaultSiloMemberIds = eligibleEmployees
                        .Where(e => !assignedToTeamSilo.Contains(e.Id))
                        .Select(e => e.Id)
                        .ToList();

                    _logger?.LogInformation(
                        "[Silos] Promoted {TeamCount} legacy isolated teams into dedicated silos during initial upgrade.",
                        orderedTeams.Count);
                }
                else
                {
                    defaultSiloMemberIds = eligibleEmployees
                        .Select(e => e.Id)
                        .ToList();
                }

                bootstrapSilo = new Silo
                {
                    Id = SiloConstants.DefaultSiloId,
                    Name = defaultName,
                    Description = string.Empty,
                    Color = SiloConstants.DefaultColor,
                    IsDefault = true,
                    DefaultCategoryId = SiloConstants.DefaultSiloCategoryId,
                    DisplayOrder = 0,
                    MemberIds = defaultSiloMemberIds,
                    ManagerIds = [],
                    CreatedAtUtc = DateTime.UtcNow
                };

                _silos.Save(bootstrapSilo);
                _logger?.LogInformation("[Silos] Bootstrapped default silo '{Name}' with {MemberCount} members.", bootstrapSilo.Name, bootstrapSilo.MemberIds.Count);
            }
            else if (bootstrapSilo != null && string.IsNullOrWhiteSpace(bootstrapSilo.DefaultCategoryId))
            {
                bootstrapSilo.DefaultCategoryId = SiloConstants.GetDefaultCategoryId(bootstrapSilo.Id);
                _silos.Save(bootstrapSilo);
            }

            // Anchor legacy "sys_public" category to the bootstrap "default" silo if it exists
            // (never re-parent sys_public when the admin changes the Default New User Silo setting).
            var legacyTargetSilo = bootstrapSilo ?? _silos.GetOrdered().FirstOrDefault();
            var publicCat = _categories.GetById(SiloConstants.DefaultSiloCategoryId);
            if (bootstrapSilo != null && publicCat != null &&
                (!string.Equals(publicCat.SiloId, bootstrapSilo.Id, StringComparison.Ordinal) || !publicCat.IsSiloDefault))
            {
                publicCat.SiloId = bootstrapSilo.Id;
                publicCat.IsSiloDefault = true;
                _categories.Save(publicCat);
            }

            // Backfill legacy custom categories without SiloId -> legacy anchor silo
            if (legacyTargetSilo != null)
            {
                foreach (var cat in _categories.GetAll())
                {
                    if (!cat.IsSystem && string.IsNullOrWhiteSpace(cat.SiloId))
                    {
                        cat.SiloId = legacyTargetSilo.Id;
                        _categories.Save(cat);
                    }
                }

                // Backfill legacy General / Team channels without SiloId -> legacy anchor silo
                foreach (var ch in _channels.GetAll())
                {
                    if ((ch.ChannelType == ChatChannelType.General || ch.ChannelType == ChatChannelType.Team) &&
                        string.IsNullOrWhiteSpace(ch.SiloId))
                    {
                        ch.SiloId = legacyTargetSilo.Id;
                        _channels.Save(ch);
                    }
                }
            }

            // Backfill any remaining legacy Teams (Groups) without SiloId -> legacy anchor silo
            foreach (var team in allTeams)
            {
                if (legacyTargetSilo != null && string.IsNullOrWhiteSpace(team.SiloId))
                {
                    team.SiloId = legacyTargetSilo.Id;
                    _teams.Save(team);
                }
            }

            // Synchronize Silo.IsDefault flags with CompanyProfile.DefaultSiloId when explicitly configured
            if (profile != null && profile.DefaultSiloId != null)
            {
                var configuredDefaultId = profile.DefaultSiloId.Trim();
                foreach (var silo in _silos.GetAll())
                {
                    bool shouldBeDefault = !string.IsNullOrEmpty(configuredDefaultId) &&
                                           string.Equals(silo.Id, configuredDefaultId, StringComparison.Ordinal);
                    if (silo.IsDefault != shouldBeDefault)
                    {
                        silo.IsDefault = shouldBeDefault;
                        _silos.Save(silo);
                    }
                }
            }

            // Ensure every silo has its default category persisted
            foreach (var silo in _silos.GetAll())
            {
                EnsureSiloDefaultCategory(silo);
            }

            // First-boot / fresh Demo seed recovery: if an empty single default silo exists before
            // DefaultSiloId has been configured as None and only admins exist with zero silo memberships,
            // seed those initial admins into the default silo without ever sweeping intentionally silo-less users.
            if (!isInitialBootstrap &&
                bootstrapSilo != null &&
                bootstrapSilo.MemberIds.Count == 0 &&
                _silos.GetAll().Count == 1 &&
                profile?.DefaultSiloId == null)
            {
                var activeUsers = allEmployees.Where(e => e.IsActive && !e.IsBanned).ToList();
                var activeAdmins = activeUsers.Where(e => e.IsAdmin).Select(e => e.Id).ToList();
                if (activeAdmins.Count > 0 && activeAdmins.Count == activeUsers.Count)
                {
                    bootstrapSilo.MemberIds.AddRange(activeAdmins);
                    _silos.Save(bootstrapSilo);
                }
            }
        }
    }

    private ChatCategory EnsureSiloDefaultCategory(Silo silo)
    {
        var catId = string.IsNullOrWhiteSpace(silo.DefaultCategoryId)
            ? SiloConstants.GetDefaultCategoryId(silo.Id)
            : silo.DefaultCategoryId;

        var existing = _categories.GetById(catId);
        if (existing != null)
        {
            if (!string.Equals(existing.SiloId, silo.Id, StringComparison.Ordinal) || !existing.IsSiloDefault)
            {
                existing.SiloId = silo.Id;
                existing.IsSiloDefault = true;
                _categories.Save(existing);
            }
            return existing;
        }

        // Place new silo default categories right after existing silo categories without colliding
        // with global buckets (works for both legacy negative slots and modern 0..N orders).
        var allCats = _categories.GetAll()
            .OrderBy(c => string.Equals(c.Id, SidebarOrderHelper.ArchiveCategoryId, StringComparison.Ordinal)
                ? SidebarOrderHelper.ArchiveDisplayOrder
                : c.DisplayOrder)
            .ToList();

        var existingSiloCats = allCats
            .Where(c => !string.Equals(c.Id, SidebarOrderHelper.ArchiveCategoryId, StringComparison.Ordinal) &&
                        !string.IsNullOrWhiteSpace(c.SiloId))
            .ToList();

        int newOrder;
        if (existingSiloCats.Count > 0)
        {
            newOrder = existingSiloCats.Max(c => c.DisplayOrder) + 1;
        }
        else
        {
            var firstGlobal = allCats.FirstOrDefault(c =>
                !string.Equals(c.Id, SidebarOrderHelper.ArchiveCategoryId, StringComparison.Ordinal));
            newOrder = firstGlobal != null ? firstGlobal.DisplayOrder - 1 : -600;
        }

        foreach (var c in allCats.Where(c =>
                     !string.Equals(c.Id, SidebarOrderHelper.ArchiveCategoryId, StringComparison.Ordinal) &&
                     c.DisplayOrder >= newOrder))
        {
            c.DisplayOrder++;
            _categories.Save(c);
        }

        var category = new ChatCategory
        {
            Id = catId,
            Name = "Public",
            DisplayOrder = newOrder,
            IsSystem = true,
            SiloId = silo.Id,
            IsSiloDefault = true
        };
        _categories.Save(category);
        return category;
    }

    public List<Silo> GetAllSilos() => _silos.GetOrdered();

    public Silo? GetSilo(string? siloId) =>
        string.IsNullOrWhiteSpace(siloId) ? null : _silos.GetById(siloId);

    public Silo GetDefaultSilo()
    {
        var existing = _silos.GetDefaultSilo();
        if (existing != null) return existing;
        EnsureDefaultSiloAndMigrate();
        return _silos.GetDefaultSilo()!;
    }

    public Silo? GetDefaultNewUserSilo()
    {
        var profile = _companyProfile.Get();
        if (profile?.DefaultSiloId != null)
        {
            if (string.IsNullOrWhiteSpace(profile.DefaultSiloId))
            {
                return null;
            }
            return _silos.GetById(profile.DefaultSiloId.Trim());
        }

        // Legacy/unconfigured server: preserve existing default silo behavior
        return _silos.GetAll().FirstOrDefault(s => s.IsDefault)
            ?? _silos.GetById(SiloConstants.DefaultSiloId);
    }

    public SpokesResult SetDefaultNewUserSilo(string? siloId, string actingUserId)
    {
        var actor = ResolveAdminOrSettingsActor(actingUserId);
        if (actor == null)
        {
            return SpokesResult.Failure("Only server administrators can change the default silo.", "ACCESS_DENIED");
        }

        var normalizedId = string.IsNullOrWhiteSpace(siloId) ? string.Empty : siloId.Trim();
        var touchedSilos = new List<Silo>();

        lock (_lifecycleLock)
        {
            if (!string.IsNullOrEmpty(normalizedId) && _silos.GetById(normalizedId) == null)
            {
                return SpokesResult.Failure("Silo not found.", "NOT_FOUND");
            }

            var profile = _companyProfile.Get() ?? new CompanyProfile();
            profile.DefaultSiloId = normalizedId;
            _companyProfile.Save(profile);

            foreach (var silo in _silos.GetAll())
            {
                bool shouldBeDefault = !string.IsNullOrEmpty(normalizedId) &&
                                       string.Equals(silo.Id, normalizedId, StringComparison.Ordinal);
                if (silo.IsDefault != shouldBeDefault)
                {
                    silo.IsDefault = shouldBeDefault;
                    _silos.Save(silo);
                    touchedSilos.Add(silo);
                }
            }
        }

        foreach (var silo in touchedSilos)
        {
            _siloState.NotifySiloChanged(silo);
        }

        return SpokesResult.Success();
    }

    public SpokesResult UpdateSiloOrders(Dictionary<string, int> siloOrders, string actingUserId, bool syncCategoryBlocks = true)
    {
        if (siloOrders == null)
        {
            return SpokesResult.Failure("Silo orders are required.", "INVALID_INPUT");
        }

        var actor = ResolveAdminOrSettingsActor(actingUserId);
        if (actor == null)
        {
            return SpokesResult.Failure("Only server administrators can reorder default silos.", "ACCESS_DENIED");
        }

        lock (_lifecycleLock)
        {
            foreach (var kvp in siloOrders)
            {
                var silo = _silos.GetById(kvp.Key);
                if (silo == null) continue;
                if (silo.DisplayOrder != kvp.Value)
                {
                    silo.DisplayOrder = kvp.Value;
                    _silos.Save(silo);
                }
            }

            if (syncCategoryBlocks)
            {
                var reorderedSilos = _silos.GetOrdered();
                var currentCategories = _categories.GetAll()
                    .OrderBy(c => string.Equals(c.Id, SidebarOrderHelper.ArchiveCategoryId, StringComparison.Ordinal)
                        ? SidebarOrderHelper.ArchiveDisplayOrder
                        : c.DisplayOrder)
                    .ToList();

                var syncedCategoryOrders = SidebarOrderHelper.BuildCategoryOrdersForSiloReorder(currentCategories, reorderedSilos);
                foreach (var kvp in syncedCategoryOrders)
                {
                    var cat = _categories.GetById(kvp.Key);
                    if (cat == null) continue;
                    var nextOrder = string.Equals(cat.Id, SidebarOrderHelper.ArchiveCategoryId, StringComparison.Ordinal)
                        ? SidebarOrderHelper.ArchiveDisplayOrder
                        : kvp.Value;
                    if (cat.DisplayOrder != nextOrder)
                    {
                        cat.DisplayOrder = nextOrder;
                        _categories.Save(cat);
                    }
                }
            }
        }

        _siloState.NotifySiloOrdersChanged();
        if (syncCategoryBlocks)
        {
            _chatState?.NotifySidebarOrderChanged(null);
        }

        return SpokesResult.Success();
    }

    public List<Silo> GetUserSilos(string? employeeId)
    {
        var silos = _silos.GetSilosForUser(employeeId);
        if (silos.Count <= 1 || string.IsNullOrWhiteSpace(employeeId))
        {
            return silos;
        }

        var employee = _employees.GetById(employeeId);
        return SidebarOrderHelper.OrderSilos(silos, employee?.CustomSiloOrder);
    }

    public HashSet<string> GetUserSiloIds(string? employeeId) => _silos.GetUserSiloIds(employeeId);

    public bool CanManageAllSilos(Employee? employee) =>
        SiloAuthorizationHelper.CanManageAllSilos(employee);

    public bool CanCreateSilo(Employee? employee) =>
        employee is { IsActive: true, IsSuspended: false, IsBanned: false } &&
        (CanManageAllSilos(employee) ||
         employee.HasEffectivePermission(AppPermissions.Silos.Create, allowSuspended: false));

    public bool CanRequestSilo(Employee? employee) =>
        employee is { IsActive: true, IsSuspended: false, IsBanned: false } &&
        (CanCreateSilo(employee) ||
         employee.HasEffectivePermission(AppPermissions.Silos.Request, allowSuspended: false));

    public List<Silo> GetManagedSilos(Employee? employee)
    {
        if (employee is not { IsActive: true, IsSuspended: false, IsBanned: false }) return [];
        bool hasGlobalManage = employee.IsEffectiveAdmin ||
                               employee.HasEffectivePermission(AppPermissions.Silos.ManageAll, allowSuspended: false);
        var managed = _silos.GetManagedSilos(employee.Id, hasGlobalManage);
        return SidebarOrderHelper.OrderSilos(managed, employee.CustomSiloOrder);
    }

    public List<Silo> GetAssignableSilos(Employee? actor)
    {
        if (actor is not { IsActive: true, IsSuspended: false, IsBanned: false }) return [];
        return CanManageAllSilos(actor) ? GetAllSilos() : GetManagedSilos(actor);
    }

    public bool IsMember(string? siloId, string? employeeId) => _silos.IsUserInSilo(siloId, employeeId);

    public bool IsUserSuspendedInSilo(string? siloId, string? employeeId) => _silos.IsUserSuspendedInSilo(siloId, employeeId);

    public bool CanManageSilo(Employee? employee, string? siloId) =>
        SiloAuthorizationHelper.CanManageSilo(employee, siloId, _silos);

    public bool IsAnySiloManager(Employee? employee)
    {
        if (employee is not { IsActive: true, IsSuspended: false, IsBanned: false }) return false;
        return _silos.IsAnySiloManager(employee.Id);
    }

    public bool DoUsersShareSilo(string? employeeA, string? employeeB) =>
        _silos.DoUsersShareSilo(employeeA, employeeB);

    public bool HasActiveSiloManager(string? siloId) =>
        SiloAuthorizationHelper.HasActiveSiloManager(siloId, _silos, _employees);

    public Task<SpokesResult<Silo>> CreateSiloAsync(CreateSiloRequest request, string actingUserId)
    {
        ArgumentNullException.ThrowIfNull(request);

        var actor = ResolveSiloCreatorActor(actingUserId);
        if (actor == null)
        {
            return Task.FromResult(SpokesResult<Silo>.Failure("You do not have permission to create silos.", "ACCESS_DENIED"));
        }

        bool isGlobalAdmin = CanManageAllSilos(actor);

        var trimmedName = request.Name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedName))
        {
            return Task.FromResult(SpokesResult<Silo>.Failure("Silo name is required.", "INVALID_INPUT"));
        }

        var existingSilos = _silos.GetAll();
        if (existingSilos.Any(s => string.Equals(s.Name.Trim(), trimmedName, StringComparison.OrdinalIgnoreCase)))
        {
            return Task.FromResult(SpokesResult<Silo>.Failure("A silo with this name already exists.", "DUPLICATE_NAME"));
        }

        if (!TryResolveAppearance(request.Color, request.Icon, GetFirstUnusedColor(), GetFirstUnusedIcon(), out var resolvedColor, out var resolvedIcon, out var appearErr, out var appearCode))
        {
            return Task.FromResult(SpokesResult<Silo>.Failure(appearErr, appearCode));
        }

        if (existingSilos.Any(s => string.Equals(SiloConstants.ResolveColor(s.Color), resolvedColor, StringComparison.OrdinalIgnoreCase)))
        {
            return Task.FromResult(SpokesResult<Silo>.Failure("Another silo is already using this color. Choose a unique color.", "DUPLICATE_COLOR"));
        }

        if (existingSilos.Any(s => string.Equals(SiloConstants.ResolveIcon(s.Icon), resolvedIcon, StringComparison.Ordinal)))
        {
            return Task.FromResult(SpokesResult<Silo>.Failure("Another silo is already using this icon. Choose a unique icon.", "DUPLICATE_ICON"));
        }

        Silo created;
        ChatChannel? generalChannel = null;

        lock (_lifecycleLock)
        {
            EnsureDefaultSiloAndMigrate();

            var siloId = Guid.NewGuid().ToString("N")[..12];
            var validMembers = FilterValidEmployeeIds(request.MemberIds);
            var validManagers = FilterValidEmployeeIds(request.ManagerIds);
            if (!CanActorAddMembers(actor, validMembers.Concat(validManagers)))
            {
                return Task.FromResult(SpokesResult<Silo>.Failure(
                    "You can only add users you can discover. Use a Silo Invite Link to invite others.",
                    "ACCESS_DENIED"));
            }

            if (!isGlobalAdmin)
            {
                // Users with Silos.Create automatically become manager + member of silos they create
                if (!validManagers.Contains(actor.Id, StringComparer.Ordinal))
                {
                    validManagers.Add(actor.Id);
                }
                if (!validMembers.Contains(actor.Id, StringComparer.Ordinal))
                {
                    validMembers.Add(actor.Id);
                }
            }

            created = new Silo
            {
                Id = siloId,
                Name = trimmedName,
                Description = request.Description?.Trim() ?? string.Empty,
                Icon = resolvedIcon,
                Color = resolvedColor,
                IsDefault = false,
                DefaultCategoryId = SiloConstants.GetDefaultCategoryId(siloId),
                DisplayOrder = _silos.GetAll().Count > 0 ? _silos.GetAll().Max(s => s.DisplayOrder) + 1 : 1,
                MemberIds = validMembers,
                ManagerIds = validManagers,
                CreatedAtUtc = DateTime.UtcNow,
                CreatedById = actor.Id
            };
            created.Normalize();

            // Persist Silo and its default category; only auto-create #general when explicitly opted in
            _silos.Save(created);
            var defaultCat = EnsureSiloDefaultCategory(created);

            if (request.CreateDefaultChannel)
            {
                generalChannel = new ChatChannel
                {
                    Id = $"silo_{siloId}_general",
                    Name = "General",
                    Description = string.Empty,
                    ChannelType = ChatChannelType.General,
                    SiloId = created.Id,
                    CategoryId = defaultCat.Id,
                    IsDefaultGeneral = false,
                    DisplayOrder = 0,
                    CreatedAt = DateTime.UtcNow,
                    LastActivityAt = DateTime.UtcNow,
                    CreatedById = actor.Id
                };
                _channels.Save(generalChannel);
            }
        }

        _siloState.NotifySiloChanged(created);
        if (generalChannel != null)
        {
            _chatState?.NotifyChannelCreated(generalChannel);
        }
        return Task.FromResult(SpokesResult<Silo>.Success(created));
    }

    public SpokesResult<Silo> UpdateSilo(string siloId, UpdateSiloRequest request, string actingUserId)
    {
        ArgumentNullException.ThrowIfNull(request);

        var actor = ResolveAdminOrSettingsActor(actingUserId);
        if (actor == null)
        {
            return SpokesResult<Silo>.Failure("Only server administrators can update silo settings.", "ACCESS_DENIED");
        }

        var silo = _silos.GetById(siloId);
        if (silo == null)
        {
            return SpokesResult<Silo>.Failure("Silo not found.", "NOT_FOUND");
        }

        if (!TryValidateAndResolveSiloMetadata(request.Name, request.Color, request.Icon, silo, out var trimmedName, out var nextColor, out var nextIcon, out var metaFailure))
        {
            return metaFailure!;
        }

        List<string> removedMemberIds = [];
        List<string> addedMemberIds = [];

        lock (_lifecycleLock)
        {
            var previousMembers = new HashSet<string>(silo.MemberIds, StringComparer.Ordinal);
            var candidateMembers = request.MemberIds != null ? FilterValidEmployeeIds(request.MemberIds) : [.. silo.MemberIds];
            var candidateManagers = request.ManagerIds != null ? FilterValidEmployeeIds(request.ManagerIds) : [.. silo.ManagerIds];
            var candidateMemberSet = new HashSet<string>(candidateMembers.Concat(candidateManagers), StringComparer.Ordinal);

            if (!actor.IsEffectiveAdmin)
            {
                if (previousMembers.Any(id => !candidateMemberSet.Contains(id) && !string.Equals(actor.Id, id, StringComparison.Ordinal) && _employees.GetById(id) is { IsEffectiveAdmin: true }))
                {
                    return SpokesResult<Silo>.Failure("Only a global administrator can remove a server administrator from a silo.", "FORBIDDEN");
                }
                if (!CanActorAddMembers(actor, candidateMemberSet.Where(id => !previousMembers.Contains(id))))
                {
                    return SpokesResult<Silo>.Failure(
                        "You can only add users you can discover. Use a Silo Invite Link to invite others.",
                        "ACCESS_DENIED");
                }
            }

            silo.Name = trimmedName;
            silo.Description = request.Description?.Trim() ?? string.Empty;
            silo.Icon = nextIcon;
            silo.Color = nextColor;

            if (request.MemberIds != null)
            {
                silo.MemberIds = candidateMembers;
            }

            if (request.ManagerIds != null)
            {
                silo.ManagerIds = candidateManagers;
            }

            silo.Normalize();
            _silos.Save(silo);

            var currentMembers = new HashSet<string>(silo.MemberIds, StringComparer.Ordinal);
            removedMemberIds = previousMembers.Where(id => !currentMembers.Contains(id)).ToList();
            addedMemberIds = currentMembers.Where(id => !previousMembers.Contains(id)).ToList();
        }

        foreach (var removedId in removedMemberIds)
        {
            CascadeRemoveMemberFromSiloResources(silo.Id, removedId);
            _siloState.NotifyMembershipChanged(silo.Id, removedId);
        }

        foreach (var addedId in addedMemberIds)
        {
            _siloState.NotifyMembershipChanged(silo.Id, addedId);
        }

        _siloState.NotifySiloChanged(silo);
        return SpokesResult<Silo>.Success(silo);
    }

    public SpokesResult<Silo> UpdateSiloAppearance(string siloId, UpdateSiloAppearanceRequest request, string actingUserId)
    {
        ArgumentNullException.ThrowIfNull(request);

        var actor = _employees.GetById(actingUserId);
        if (actor is not { IsActive: true, IsSuspended: false, IsBanned: false } ||
            (!CanManageAllSilos(actor) && !CanManageSilo(actor, siloId)))
        {
            return SpokesResult<Silo>.Failure("Only managers of this silo can update its appearance.", "ACCESS_DENIED");
        }

        var silo = _silos.GetById(siloId);
        if (silo == null)
        {
            return SpokesResult<Silo>.Failure("Silo not found.", "NOT_FOUND");
        }

        if (!TryValidateAndResolveSiloMetadata(request.Name, request.Color, request.Icon, silo, out var trimmedName, out var nextColor, out var nextIcon, out var metaFailure))
        {
            return metaFailure!;
        }

        lock (_lifecycleLock)
        {
            silo.Name = trimmedName;
            silo.Description = request.Description?.Trim() ?? string.Empty;
            silo.Color = nextColor;
            silo.Icon = nextIcon;
            silo.Normalize();
            _silos.Save(silo);
        }

        _siloState.NotifySiloChanged(silo);
        return SpokesResult<Silo>.Success(silo);
    }

    private bool TryValidateAndResolveSiloMetadata(
        string? rawName,
        string? rawColor,
        string? rawIcon,
        Silo existingSilo,
        out string trimmedName,
        out string nextColor,
        out string nextIcon,
        out SpokesResult<Silo>? failure)
    {
        trimmedName = string.Empty;
        nextColor = string.Empty;
        nextIcon = string.Empty;
        failure = null;

        var name = rawName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            failure = SpokesResult<Silo>.Failure("Silo name is required.", "INVALID_INPUT");
            return false;
        }

        var otherSilos = _silos.GetAll()
            .Where(s => !string.Equals(s.Id, existingSilo.Id, StringComparison.Ordinal))
            .ToList();

        if (otherSilos.Any(s => string.Equals(s.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)))
        {
            failure = SpokesResult<Silo>.Failure("A silo with this name already exists.", "DUPLICATE_NAME");
            return false;
        }

        var currentResolvedColor = SiloConstants.ResolveColor(existingSilo.Color);
        var currentResolvedIcon = SiloConstants.ResolveIcon(existingSilo.Icon);
        if (!TryResolveAppearance(rawColor, rawIcon, currentResolvedColor, currentResolvedIcon, out var resolvedColor, out var resolvedIcon, out var appearErr, out var appearCode))
        {
            failure = SpokesResult<Silo>.Failure(appearErr, appearCode);
            return false;
        }

        if (!string.Equals(resolvedColor, currentResolvedColor, StringComparison.OrdinalIgnoreCase) &&
            otherSilos.Any(s => string.Equals(SiloConstants.ResolveColor(s.Color), resolvedColor, StringComparison.OrdinalIgnoreCase)))
        {
            failure = SpokesResult<Silo>.Failure("Another silo is already using this color. Choose a unique color.", "DUPLICATE_COLOR");
            return false;
        }

        if (!string.Equals(resolvedIcon, currentResolvedIcon, StringComparison.Ordinal) &&
            otherSilos.Any(s => string.Equals(SiloConstants.ResolveIcon(s.Icon), resolvedIcon, StringComparison.Ordinal)))
        {
            failure = SpokesResult<Silo>.Failure("Another silo is already using this icon. Choose a unique icon.", "DUPLICATE_ICON");
            return false;
        }

        trimmedName = name;
        nextColor = resolvedColor;
        nextIcon = resolvedIcon;
        return true;
    }

    private static bool TryResolveAppearance(
        string? rawColor,
        string? rawIcon,
        string fallbackColor,
        string fallbackIcon,
        out string color,
        out string icon,
        out string error,
        out string code)
    {
        color = fallbackColor;
        icon = fallbackIcon;
        error = string.Empty;
        code = string.Empty;

        if (!string.IsNullOrWhiteSpace(rawColor) && !HexColorHelper.TryNormalizeHex(rawColor, out color))
        {
            error = "Invalid color format. Use a hex color like #7E6FFF.";
            code = "INVALID_COLOR";
            return false;
        }
        if (!string.IsNullOrWhiteSpace(rawIcon))
        {
            if (!SvgIconValidator.IsValidIconSvg(rawIcon))
            {
                error = "Invalid silo icon.";
                code = "INVALID_ICON";
                return false;
            }
            icon = rawIcon.Trim();
        }
        return true;
    }

    private bool CanActorAddMembers(Employee actor, IEnumerable<string> targetIds)
    {
        if (actor.IsEffectiveAdmin || _privacyService == null) return true;
        foreach (var targetId in targetIds.Distinct(StringComparer.Ordinal))
        {
            if (string.Equals(targetId, actor.Id, StringComparison.Ordinal)) continue;
            var targetEmp = _employees.GetById(targetId);
            if (targetEmp == null || !_privacyService.CanDiscoverUser(actor, targetEmp)) return false;
        }
        return true;
    }

    public string GetFirstUnusedColor(string? excludeSiloId = null)
    {
        var used = _silos.GetAll()
            .Where(s => string.IsNullOrWhiteSpace(excludeSiloId) || !string.Equals(s.Id, excludeSiloId, StringComparison.Ordinal))
            .Select(s => SiloConstants.ResolveColor(s.Color))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var swatch in SiloConstants.ColorPalette)
        {
            if (!used.Contains(swatch))
            {
                return swatch;
            }
        }

        return SiloConstants.DefaultColor;
    }

    public string GetFirstUnusedIcon(string? excludeSiloId = null)
    {
        var used = _silos.GetAll()
            .Where(s => string.IsNullOrWhiteSpace(excludeSiloId) || !string.Equals(s.Id, excludeSiloId, StringComparison.Ordinal))
            .Select(s => SiloConstants.ResolveIcon(s.Icon))
            .ToHashSet(StringComparer.Ordinal);

        foreach (var icon in SiloConstants.SuggestedIcons)
        {
            if (!used.Contains(icon))
            {
                return icon;
            }
        }

        return SiloConstants.DefaultIcon;
    }

    public Task<SpokesResult> DeleteSiloAsync(string siloId, string actingUserId)
    {
        var actor = ResolveAdminOrSettingsActor(actingUserId);
        if (actor == null)
        {
            return Task.FromResult(SpokesResult.Failure("Only server administrators can delete silos.", "ACCESS_DENIED"));
        }

        var silo = _silos.GetById(siloId);
        if (silo == null)
        {
            return Task.FromResult(SpokesResult.Failure("Silo not found.", "NOT_FOUND"));
        }

        if (silo.IsDefault)
        {
            return Task.FromResult(SpokesResult.Failure("Change the Default Silo for New Users in Settings before deleting this silo.", "FORBIDDEN"));
        }

        if (_silos.GetAll().Count <= 1)
        {
            return Task.FromResult(SpokesResult.Failure("The last remaining silo cannot be deleted.", "FORBIDDEN"));
        }

        List<string> impactedMemberIds;
        List<ChatChannel> siloChannels;

        lock (_lifecycleLock)
        {
            impactedMemberIds = [.. silo.MemberIds];

            // 1. Delete all channels belonging to this silo
            siloChannels = _channels.GetAll()
                .Where(c => string.Equals(c.SiloId, silo.Id, StringComparison.Ordinal))
                .ToList();

            foreach (var ch in siloChannels)
            {
                ChatService.PurgeChannelCascade(
                    ch.Id,
                    _channels,
                    _messages,
                    _readStates,
                    _polls,
                    _reportedMessages,
                    _albumService,
                    albumsFallback: null,
                    _fileTokenService,
                    _notificationQueue,
                    deleteAttachmentFile: (filePath, _) =>
                    {
                        try { _fileService?.DeleteAsync(filePath).GetAwaiter().GetResult(); }
                        catch (Exception ex) { _logger?.LogWarning(ex, "[Silos] Failed to delete attachment {FilePath} during silo deletion", filePath); }
                    },
                    pollService: _pollService,
                    calendarService: _calendarService,
                    calendarEventsFallback: _calendarEvents);

                if (_voiceChannelService != null)
                {
                    foreach (var memberId in impactedMemberIds)
                    {
                        _ = _voiceChannelService.LeaveVoiceAsync(ch.Id, memberId, evictFromLiveKit: true);
                    }
                }
            }

            // 2. Delete all categories owned by this silo (except sys_public)
            var siloCategories = _categories.GetAll()
                .Where(c => string.Equals(c.SiloId, silo.Id, StringComparison.Ordinal) &&
                            !string.Equals(c.Id, SiloConstants.DefaultSiloCategoryId, StringComparison.Ordinal))
                .ToList();
            foreach (var cat in siloCategories)
            {
                _categories.Delete(cat.Id);
            }

            // 3. Delete all Groups (Teams) scoped to this silo and clear Employee.TeamId pointers
            var siloTeams = _teams.GetAll()
                .Where(t => string.Equals(t.SiloId, silo.Id, StringComparison.Ordinal))
                .ToList();
            var deletedTeamIds = siloTeams.Select(t => t.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var team in siloTeams)
            {
                _teams.Delete(team.Id);
            }
            if (deletedTeamIds.Count > 0)
            {
                foreach (var emp in _employees.GetAll())
                {
                    if (!string.IsNullOrWhiteSpace(emp.TeamId) && deletedTeamIds.Contains(emp.TeamId))
                    {
                        emp.TeamId = string.Empty;
                        _employees.Save(emp);
                    }
                }
            }

            // 4. Delete invite links & join requests for this silo
            if (_inviteLinks != null)
            {
                foreach (var link in _inviteLinks.GetBySilo(silo.Id))
                {
                    _inviteLinks.Delete(link.Id);
                }
            }
            if (_joinRequests != null)
            {
                foreach (var req in _joinRequests.GetBySilo(silo.Id))
                {
                    _joinRequests.Delete(req.Id);
                }
            }

            // 5. Delete Silo-scoped all-member calendar events (or clear SiloId on personal events)
            if (_calendarEvents != null)
            {
                foreach (var evt in _calendarEvents.GetAll().Where(e => string.Equals(e.SiloId, silo.Id, StringComparison.Ordinal)).ToList())
                {
                    evt.SiloId = null;
                    evt.IsCompanyWide = false;
                    _calendarEvents.Save(evt);
                }
            }

            _silos.Delete(silo.Id);
        }

        foreach (var ch in siloChannels)
        {
            _chatState?.NotifyChannelCreated(ch);
        }
        foreach (var memberId in impactedMemberIds)
        {
            _siloState.NotifyMembershipChanged(silo.Id, memberId);
        }
        _siloState.NotifySiloDeleted(silo.Id);

        return Task.FromResult(SpokesResult.Success());
    }

    private bool TryAuthorizeSiloMemberMutation(
        string siloId,
        string targetEmployeeId,
        string actingUserId,
        string deniedMessage,
        out Employee? actor,
        out Silo? silo,
        out bool isGlobalAdmin,
        out SpokesResult? failure)
    {
        actor = null;
        silo = null;
        isGlobalAdmin = false;
        failure = null;

        if (string.IsNullOrWhiteSpace(siloId) || string.IsNullOrWhiteSpace(targetEmployeeId))
        {
            failure = SpokesResult.Failure("Silo ID and user ID are required.", "INVALID_INPUT");
            return false;
        }

        actor = _employees.GetById(actingUserId);
        if (actor is not { IsActive: true, IsSuspended: false, IsBanned: false })
        {
            failure = SpokesResult.Failure("Acting user is not authorized.", "ACCESS_DENIED");
            return false;
        }

        isGlobalAdmin = actor.IsEffectiveAdmin || actor.HasPermission(AppPermissions.Admin.ManageSettings);
        if (!isGlobalAdmin && !CanManageSilo(actor, siloId))
        {
            failure = SpokesResult.Failure(deniedMessage, "ACCESS_DENIED");
            return false;
        }

        silo = _silos.GetById(siloId);
        if (silo == null)
        {
            failure = SpokesResult.Failure("Silo not found.", "NOT_FOUND");
            return false;
        }

        return true;
    }

    public SpokesResult AddMember(string siloId, string targetEmployeeId, string actingUserId, bool bypassDiscoveryCheck = false)
    {
        if (!TryAuthorizeSiloMemberMutation(
            siloId,
            targetEmployeeId,
            actingUserId,
            "You do not have permission to manage members of this silo.",
            out var actor,
            out var silo,
            out var isGlobalAdmin,
            out var failure))
        {
            return failure!;
        }

        var target = _employees.GetById(targetEmployeeId);
        if (target == null || target.IsSystem || !target.IsActive || target.IsBanned)
        {
            return SpokesResult.Failure("Target user is not eligible to join this silo.", "NOT_FOUND");
        }

        // Non-admin Silo Managers adding someone manually (not via an invite join request) must be able to discover them
        if (!isGlobalAdmin && !bypassDiscoveryCheck && _privacyService != null && !_privacyService.CanDiscoverUser(actor!, target))
        {
            return SpokesResult.Failure("You can only add users you can discover. Use a Silo Invite Link to invite others.", "ACCESS_DENIED");
        }

        lock (_lifecycleLock)
        {
            if (silo!.IsMember(target.Id))
            {
                return SpokesResult.Success();
            }

            silo.MemberIds.Add(target.Id);
            silo.Normalize();
            _silos.Save(silo);
        }

        _siloState.NotifyMembershipChanged(silo!.Id, target.Id);
        _siloState.NotifySiloChanged(silo);
        return SpokesResult.Success();
    }

    public SpokesResult RemoveMember(string siloId, string targetEmployeeId, string actingUserId)
    {
        if (!TryAuthorizeSiloMemberMutation(
            siloId,
            targetEmployeeId,
            actingUserId,
            "You do not have permission to remove members from this silo.",
            out var actor,
            out var silo,
            out var isGlobalAdmin,
            out var failure))
        {
            return failure!;
        }

        var target = _employees.GetById(targetEmployeeId);
        // Only an effective Global Admin may evict another Global Admin from a silo (preventing delegated
        // Admin.ManageSettings / Silos.ManageAll / Silo Managers from kicking Global Admins and wiping their E2EE keys).
        if (!actor!.IsEffectiveAdmin && target is { IsEffectiveAdmin: true } && !string.Equals(actor.Id, target.Id, StringComparison.Ordinal))
        {
            return SpokesResult.Failure("Only a global administrator can remove a server administrator from a silo.", "FORBIDDEN");
        }
        // Non-admin Silo Managers cannot kick a peer Silo Manager from the silo
        if (!isGlobalAdmin && target != null)
        {
            if (silo!.IsManager(target.Id) && !string.Equals(actor.Id, target.Id, StringComparison.Ordinal))
            {
                return SpokesResult.Failure("Silo managers cannot remove another manager of the same silo.", "FORBIDDEN");
            }
        }

        bool changed = false;
        lock (_lifecycleLock)
        {
            if (silo!.MemberIds.RemoveAll(id => string.Equals(id, targetEmployeeId, StringComparison.Ordinal)) > 0)
            {
                changed = true;
            }
            if (silo.ManagerIds.RemoveAll(id => string.Equals(id, targetEmployeeId, StringComparison.Ordinal)) > 0)
            {
                changed = true;
            }

            if (changed)
            {
                silo.Normalize();
                _silos.Save(silo);
            }
        }

        if (changed)
        {
            CascadeRemoveMemberFromSiloResources(silo.Id, targetEmployeeId);
            _siloState.NotifyMembershipChanged(silo.Id, targetEmployeeId);
            _siloState.NotifySiloChanged(silo);
        }

        return SpokesResult.Success();
    }

    public SpokesResult<bool> ToggleSiloMemberSuspension(string siloId, string targetEmployeeId, string actingUserId)
    {
        if (!TryAuthorizeSiloMemberMutation(
            siloId,
            targetEmployeeId,
            actingUserId,
            "You do not have permission to suspend members in this silo.",
            out var actor,
            out var silo,
            out var isGlobalAdmin,
            out var failure))
        {
            return SpokesResult<bool>.Failure(failure!.ErrorMessage!, failure.Code);
        }

        if (string.Equals(actor!.Id, targetEmployeeId, StringComparison.Ordinal))
        {
            return SpokesResult<bool>.Failure("Cannot suspend yourself in a silo.", "FORBIDDEN_TARGET");
        }

        var target = _employees.GetById(targetEmployeeId);
        if (target == null || target.IsSystem)
        {
            return SpokesResult<bool>.Failure("Target user not found.", "NOT_FOUND");
        }

        if (!silo!.IsMember(target.Id))
        {
            return SpokesResult<bool>.Failure("User is not a member of this silo.", "NOT_FOUND");
        }

        if (target.IsEffectiveAdmin ||
            silo.IsManager(target.Id) ||
            (!isGlobalAdmin &&
             (target.HasAssignedPermission(AppPermissions.Admin.ManageSettings) ||
              target.HasAssignedPermission(AppPermissions.Silos.ManageAll))))
        {
            return SpokesResult<bool>.Failure("Cannot suspend a silo manager or server administrator.", "FORBIDDEN_TARGET");
        }

        bool isNowSuspended;
        lock (_lifecycleLock)
        {
            if (silo.IsSuspendedMember(target.Id))
            {
                silo.SuspendedMemberIds.RemoveAll(id => string.Equals(id, target.Id, StringComparison.Ordinal));
                isNowSuspended = false;
            }
            else
            {
                silo.SuspendedMemberIds.Add(target.Id);
                isNowSuspended = true;
            }

            silo.Normalize();
            _silos.Save(silo);
        }

        _siloState.NotifyMembershipChanged(silo.Id, target.Id);
        _siloState.NotifySiloChanged(silo);
        return SpokesResult<bool>.Success(isNowSuspended);
    }

    public SpokesResult SetManager(string siloId, string targetEmployeeId, bool isManager, string actingUserId)
    {
        var actor = ResolveAdminOrSettingsActor(actingUserId);
        if (actor == null)
        {
            return SpokesResult.Failure("Only server administrators can assign or remove silo managers.", "ACCESS_DENIED");
        }

        var silo = _silos.GetById(siloId);
        if (silo == null)
        {
            return SpokesResult.Failure("Silo not found.", "NOT_FOUND");
        }

        var target = _employees.GetById(targetEmployeeId);
        if (isManager && (target == null || target.IsSystem || !target.IsActive || target.IsBanned))
        {
            return SpokesResult.Failure("Target user is not eligible to be a silo manager.", "NOT_FOUND");
        }

        lock (_lifecycleLock)
        {
            if (isManager)
            {
                if (!silo.ManagerIds.Contains(targetEmployeeId, StringComparer.Ordinal))
                {
                    silo.ManagerIds.Add(targetEmployeeId);
                }
                if (!silo.MemberIds.Contains(targetEmployeeId, StringComparer.Ordinal))
                {
                    silo.MemberIds.Add(targetEmployeeId);
                }
            }
            else
            {
                silo.ManagerIds.RemoveAll(id => string.Equals(id, targetEmployeeId, StringComparison.Ordinal));
            }

            silo.Normalize();
            _silos.Save(silo);
        }

        _siloState.NotifyMembershipChanged(silo.Id, targetEmployeeId);
        _siloState.NotifySiloChanged(silo);
        return SpokesResult.Success();
    }

    public SpokesResult SetAdminSelfMembership(string siloId, string adminUserId, bool join)
    {
        var actor = ResolveAdminOrSettingsActor(adminUserId);
        if (actor == null)
        {
            return SpokesResult.Failure("Only server administrators can toggle admin silo membership.", "ACCESS_DENIED");
        }

        return join
            ? AddMember(siloId, actor.Id, actor.Id, bypassDiscoveryCheck: true)
            : RemoveMember(siloId, actor.Id, actor.Id);
    }

    public SpokesResult SetUserSilos(string targetEmployeeId, IEnumerable<string>? desiredManagedSiloIds, string actingUserId)
    {
        if (string.IsNullOrWhiteSpace(targetEmployeeId))
        {
            return SpokesResult.Failure("User ID is required.", "INVALID_INPUT");
        }

        var actor = _employees.GetById(actingUserId);
        if (actor is not { IsActive: true, IsSuspended: false, IsBanned: false })
        {
            return SpokesResult.Failure("Acting user is not authorized.", "ACCESS_DENIED");
        }

        var target = _employees.GetById(targetEmployeeId);
        if (target == null || target.IsSystem || !target.IsActive || target.IsBanned)
        {
            return SpokesResult.Failure("Target user is not eligible for silo membership changes.", "NOT_FOUND");
        }

        bool isGlobalAdmin = CanManageAllSilos(actor);
        var editableSilos = isGlobalAdmin ? GetAllSilos() : GetManagedSilos(actor);
        if (editableSilos.Count == 0)
        {
            return SpokesResult.Failure("You do not have permission to assign silos.", "ACCESS_DENIED");
        }

        var editableMap = editableSilos.ToDictionary(s => s.Id, s => s, StringComparer.Ordinal);
        var desiredSet = new HashSet<string>(StringComparer.Ordinal);
        if (desiredManagedSiloIds != null)
        {
            foreach (var rawId in desiredManagedSiloIds)
            {
                if (string.IsNullOrWhiteSpace(rawId)) continue;
                var id = rawId.Trim();
                if (!editableMap.ContainsKey(id))
                {
                    var existingSilo = _silos.GetById(id);
                    if (existingSilo == null)
                    {
                        return SpokesResult.Failure("One or more selected silos no longer exist.", "NOT_FOUND");
                    }
                    // Allow passing through an unmanaged silo the target is already in, reject unauthorized grants
                    if (!existingSilo.IsMember(target.Id))
                    {
                        return SpokesResult.Failure("You can only assign users to silos you manage.", "ACCESS_DENIED");
                    }
                    continue;
                }
                desiredSet.Add(id);
            }
        }

        var addedSilos = new List<Silo>();
        var removedSilos = new List<Silo>();

        lock (_lifecycleLock)
        {
            var toAdd = new List<Silo>();
            var toRemove = new List<Silo>();

            foreach (var siloId in editableMap.Keys)
            {
                var silo = _silos.GetById(siloId);
                if (silo == null) continue;

                bool shouldBeMember = desiredSet.Contains(silo.Id);
                bool currentlyMember = silo.IsMember(target.Id);

                if (shouldBeMember && !currentlyMember)
                {
                    toAdd.Add(silo);
                }
                else if (!shouldBeMember && currentlyMember)
                {
                    if (!actor.IsEffectiveAdmin && target.IsEffectiveAdmin && !string.Equals(actor.Id, target.Id, StringComparison.Ordinal))
                    {
                        return SpokesResult.Failure("Only a global administrator can remove a server administrator from a silo.", "FORBIDDEN");
                    }
                    if (!isGlobalAdmin)
                    {
                        if (silo.IsManager(target.Id) && !string.Equals(actor.Id, target.Id, StringComparison.Ordinal))
                        {
                            return SpokesResult.Failure("Silo managers cannot remove another manager of the same silo.", "FORBIDDEN");
                        }
                    }
                    toRemove.Add(silo);
                }
            }

            foreach (var silo in toAdd)
            {
                silo.MemberIds.Add(target.Id);
                silo.Normalize();
                _silos.Save(silo);
                addedSilos.Add(silo);
            }

            foreach (var silo in toRemove)
            {
                silo.MemberIds.RemoveAll(id => string.Equals(id, target.Id, StringComparison.Ordinal));
                silo.ManagerIds.RemoveAll(id => string.Equals(id, target.Id, StringComparison.Ordinal));
                silo.Normalize();
                _silos.Save(silo);
                removedSilos.Add(silo);
            }
        }

        foreach (var silo in removedSilos)
        {
            CascadeRemoveMemberFromSiloResources(silo.Id, target.Id);
            _siloState.NotifyMembershipChanged(silo.Id, target.Id);
            _siloState.NotifySiloChanged(silo);
        }

        foreach (var silo in addedSilos)
        {
            _siloState.NotifyMembershipChanged(silo.Id, target.Id);
            _siloState.NotifySiloChanged(silo);
        }

        return SpokesResult.Success();
    }

    public void RemoveEmployeeFromAllSilos(string employeeId)
    {
        if (string.IsNullOrWhiteSpace(employeeId)) return;

        var touchedSilos = new List<Silo>();
        lock (_lifecycleLock)
        {
            foreach (var silo in _silos.GetAll())
            {
                bool changed = silo.MemberIds.RemoveAll(id => string.Equals(id, employeeId, StringComparison.Ordinal)) > 0;
                if (silo.ManagerIds.RemoveAll(id => string.Equals(id, employeeId, StringComparison.Ordinal)) > 0)
                {
                    changed = true;
                }
                if (changed)
                {
                    silo.Normalize();
                    _silos.Save(silo);
                    touchedSilos.Add(silo);
                }
            }
        }

        foreach (var silo in touchedSilos)
        {
            CascadeRemoveMemberFromSiloResources(silo.Id, employeeId);
            _siloState.NotifyMembershipChanged(silo.Id, employeeId);
            _siloState.NotifySiloChanged(silo);
        }
    }

    private void CascadeRemoveMemberFromSiloResources(string siloId, string userId)
    {
        // 1. Remove from all Groups (Teams) belonging to this Silo
        var siloTeams = _teams.GetAll()
            .Where(t => string.Equals(SiloConstants.NormalizeSiloId(t.SiloId), siloId, StringComparison.Ordinal))
            .ToList();
        var siloTeamIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var team in siloTeams)
        {
            siloTeamIds.Add(team.Id);
            bool teamChanged = false;
            if (team.MemberIds != null && team.MemberIds.RemoveAll(id => string.Equals(id, userId, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                teamChanged = true;
            }
            if (string.Equals(team.LeaderId, userId, StringComparison.OrdinalIgnoreCase))
            {
                team.LeaderId = string.Empty;
                teamChanged = true;
            }
            if (teamChanged)
            {
                _teams.Save(team);
            }
        }

        if (siloTeamIds.Count > 0)
        {
            var emp = _employees.GetById(userId);
            if (emp != null && !string.IsNullOrWhiteSpace(emp.TeamId) && siloTeamIds.Contains(emp.TeamId))
            {
                // Re-point primary TeamId to another remaining team if any, else clear
                var nextTeam = _teams.GetAll().FirstOrDefault(t =>
                    !siloTeamIds.Contains(t.Id) &&
                    ((t.MemberIds != null && t.MemberIds.Contains(userId, StringComparer.OrdinalIgnoreCase)) ||
                     string.Equals(t.LeaderId, userId, StringComparison.OrdinalIgnoreCase)));
                emp.TeamId = nextTeam?.Id ?? string.Empty;
                _employees.Save(emp);
            }
        }

        // 2. Evict from Silo channels: explicit participant lists, encrypted channel keys, voice rooms, file tokens, queued notifications
        var siloChannels = _channels.GetAll()
            .Where(c => (c.ChannelType == ChatChannelType.General || c.ChannelType == ChatChannelType.Team) &&
                        string.Equals(SiloConstants.NormalizeSiloId(c.SiloId), siloId, StringComparison.Ordinal))
            .ToList();

        foreach (var channel in siloChannels)
        {
            bool channelChanged = false;
            if (channel.ParticipantIds != null && channel.ParticipantIds.RemoveAll(id => string.Equals(id, userId, StringComparison.Ordinal)) > 0)
            {
                channelChanged = true;
            }
            if (channel.AllowedPostUserIds != null && channel.AllowedPostUserIds.RemoveAll(id => string.Equals(id, userId, StringComparison.Ordinal)) > 0)
            {
                channelChanged = true;
            }
            bool hadKey = channel.RemoveUserKeysFromAllEpochs(userId);
            if (hadKey)
            {
                channelChanged = true;
            }
            if (channel.IsEncrypted && _chatSecurityService != null)
            {
                var remainingAuthorized = _chatAuth != null
                    ? _chatAuth.GetUsersForChannel(channel.Id)
                        .Where(id => !string.Equals(id, userId, StringComparison.Ordinal))
                        .Select(id => _employees.GetById(id))
                        .Where(e => e != null)
                        .Cast<Employee>()
                        .ToList()
                    : _employees.GetAll()
                        .Where(e => !e.IsSystem && e.IsActive && !e.IsBanned &&
                                    !string.Equals(e.Id, userId, StringComparison.Ordinal) &&
                                    _silos.IsUserInSilo(siloId, e.Id))
                        .ToList();
                if (_chatSecurityService.RotateChannelKeyOnEviction(channel, [userId], remainingAuthorized))
                {
                    channelChanged = true;
                }
            }
            if (channelChanged)
            {
                _channels.Save(channel);
            }

            _fileTokenService?.InvalidateContextTokens("chat", channel.Id);
            _fileTokenService?.InvalidateUserEncryptedTokens(userId);
            _notificationQueue?.PurgeForChannel(channel.Id, userId);
            if (_voiceChannelService != null)
            {
                _ = _voiceChannelService.LeaveVoiceAsync(channel.Id, userId, evictFromLiveKit: true);
            }
            if (_externalShareService != null)
            {
                _ = _externalShareService.RevokeIneligibleGrantsForResourceAsync(ExternalShareCapabilities.ResourceTypeMeeting, channel.Id);
            }
        }

        // 3. Scrub evicted user from silo-scoped calendar event attendees & personal reminder preferences
        if (_calendarEvents != null)
        {
            var remainingUserSilos = _silos.GetUserSiloIds(userId);
            foreach (var evt in _calendarEvents.GetAll().ToList())
            {
                var effectiveSilos = evt.GetEffectiveSiloIds();
                if (effectiveSilos.Count == 0 || !effectiveSilos.Contains(siloId))
                {
                    continue;
                }
                if (string.Equals(evt.EmployeeId, userId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (effectiveSilos.Any(id => remainingUserSilos.Contains(id)))
                {
                    continue;
                }

                bool eventChanged = evt.Attendees != null &&
                                    evt.Attendees.RemoveAll(id => string.Equals(id, userId, StringComparison.OrdinalIgnoreCase)) > 0;
                if (evt.UserReminderPreferences != null && evt.UserReminderPreferences.Remove(userId))
                {
                    eventChanged = true;
                }

                if (eventChanged)
                {
                    _calendarEvents.Save(evt);
                    _chatState?.NotifyCalendarEventUpdated(evt);
                    _notificationQueue?.PurgeForCalendarEvent(evt.Id, userId);
                }
            }
        }

        if (_externalShareService != null)
        {
            _ = _externalShareService.RevokeIneligibleActiveGrantsAsync("SiloMembershipChanged");
        }
    }

    private Employee? ResolveAdminOrSettingsActor(string? actingUserId)
    {
        if (string.IsNullOrWhiteSpace(actingUserId)) return null;
        var emp = _employees.GetById(actingUserId);
        return CanManageAllSilos(emp) ? emp : null;
    }

    private Employee? ResolveSiloCreatorActor(string? actingUserId)
    {
        if (string.IsNullOrWhiteSpace(actingUserId)) return null;
        var emp = _employees.GetById(actingUserId);
        return CanCreateSilo(emp) ? emp : null;
    }

    private List<string> FilterValidEmployeeIds(IEnumerable<string>? ids)
    {
        if (ids == null) return [];
        var valid = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawId in ids)
        {
            if (string.IsNullOrWhiteSpace(rawId) || !seen.Add(rawId)) continue;
            var emp = _employees.GetById(rawId);
            if (emp != null && !emp.IsSystem)
            {
                valid.Add(emp.Id);
            }
        }
        return valid;
    }
}

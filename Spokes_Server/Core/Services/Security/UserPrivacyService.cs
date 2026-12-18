using System.Collections.Concurrent;
using Spokes_Server.Core.Configuration;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Silos;
using Spokes_Server.Core.Services.UI;

namespace Spokes_Server.Core.Services.Security;

public class UserPrivacyService : IUserPrivacyService
{
    private readonly CompanyProfileRepository _companyProfiles;
    private readonly EmployeeRepository _employees;
    private readonly TeamRepository _teams;
    private readonly SiloRepository? _silos;
    private readonly ChatChannelRepository? _channels;
    private readonly EmployeeDisplayService? _employeeDisplay;

    // Rate limiter tracking: callerId -> list of lookup timestamps within window
    private readonly ConcurrentDictionary<string, List<DateTimeOffset>> _lookupTimestamps = new();
    private static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(5);
    private const int MaxLookupsPerWindow = 10;

    public UserPrivacyService(
        CompanyProfileRepository companyProfiles,
        EmployeeRepository employees,
        TeamRepository teams,
        EmployeeDisplayService? employeeDisplay = null,
        SiloRepository? silos = null,
        ChatChannelRepository? channels = null)
    {
        _companyProfiles = companyProfiles ?? throw new ArgumentNullException(nameof(companyProfiles));
        _employees = employees ?? throw new ArgumentNullException(nameof(employees));
        _teams = teams ?? throw new ArgumentNullException(nameof(teams));
        _employeeDisplay = employeeDisplay;
        _silos = silos;
        _channels = channels;
    }

    public PrivacyConfig GetPrivacyConfig() =>
        _companyProfiles.Get()?.Privacy ?? new PrivacyConfig();

    public bool CanViewDirectory(Employee? caller)
    {
        if (caller == null) return false;
        var liveCaller = _employees.GetById(caller.Id) ?? caller;
        if (!liveCaller.IsActive || liveCaller.IsBanned || liveCaller.IsSystem) return false;
        if (IsAdmin(liveCaller) || IsUserManager(liveCaller)) return true;

        var config = GetPrivacyConfig();
        return config.AllowDirectoryBrowsing;
    }

    public bool CanDiscoverUser(Employee? caller, Employee target)
    {
        if (target == null) return false;
        if (target.IsSystem || target.Id == AccountDeletionService.SystemDeletedUserId) return false;
        if (caller == null) return false;
        var liveCaller = _employees.GetById(caller.Id) ?? caller;
        if (!liveCaller.IsActive || liveCaller.IsBanned || liveCaller.IsSystem) return false;
        if (IsAdmin(liveCaller)) return true;
        if (liveCaller.Id == target.Id) return true;

        // Admin discoverability check
        if (IsDiscoverableAdmin(target)) return true;

        // Mutual connected contacts check
        if (liveCaller.ContactUserIds.Contains(target.Id) || target.ContactUserIds.Contains(liveCaller.Id))
            return true;

        // Delegated user managers may browse non-admin directory members without bypassing admin stealth
        if (IsUserManager(liveCaller) && !target.IsAdmin)
            return true;

        var config = GetPrivacyConfig();
        switch (config.BaseScope)
        {
            case NetworkScope.All:
                return !target.IsAdmin || IsDiscoverableAdmin(target);

            case NetworkScope.SameSilo:
                if (_silos != null && _silos.HasAnySilos())
                {
                    return _silos.DoUsersShareSilo(liveCaller.Id, target.Id);
                }
                var callerTeams = GetUserTeamIds(liveCaller);
                var targetTeams = GetUserTeamIds(target);
                return callerTeams.Overlaps(targetTeams);

            case NetworkScope.ContactsOnly:
            case NetworkScope.None:
            default:
                return false;
        }
    }

    public bool CanViewUserEmail(Employee? caller, Employee? target)
    {
        if (target == null || target.IsSystem || target.Id == AccountDeletionService.SystemDeletedUserId)
            return false;
        if (caller == null) return false;

        var liveCaller = _employees.GetById(caller.Id) ?? caller;
        if (!liveCaller.IsActive || liveCaller.IsBanned || liveCaller.IsSystem) return false;

        if (liveCaller.Id == target.Id) return true;
        if (IsAdmin(liveCaller)) return true;
        if (IsUserManager(liveCaller) && !target.IsAdmin) return true;

        if (!CanDiscoverUser(liveCaller, target)) return false;

        return !IsFamilyEdition() || target.IsEmailPublic;
    }

    private bool IsFamilyEdition() =>
        string.Equals(_companyProfiles.Get()?.Edition, "Family", StringComparison.OrdinalIgnoreCase);

    public List<Employee> FilterDiscoverableEmployees(Employee? caller, IEnumerable<Employee> candidates)
    {
        if (caller == null) return [];
        var liveCaller = _employees.GetById(caller.Id) ?? caller;
        if (!liveCaller.IsActive || liveCaller.IsBanned || liveCaller.IsSystem) return [];
        if (IsAdmin(liveCaller)) return candidates.Where(e => !e.IsSystem && e.Id != AccountDeletionService.SystemDeletedUserId).ToList();

        return candidates.Where(e => CanDiscoverUser(liveCaller, e)).ToList();
    }

    public List<Team> FilterDiscoverableTeams(Employee? caller, IEnumerable<Team> teams)
    {
        if (caller == null) return [];
        var liveCaller = _employees.GetById(caller.Id) ?? caller;
        if (!liveCaller.IsActive || liveCaller.IsBanned || liveCaller.IsSystem) return [];
        if (IsAdmin(liveCaller) || IsUserManager(liveCaller)) return teams.ToList();

        var config = GetPrivacyConfig();
        switch (config.BaseScope)
        {
            case NetworkScope.All:
                return teams.ToList();

            case NetworkScope.SameSilo:
                if (_silos != null && _silos.HasAnySilos())
                {
                    var callerSilos = _silos.GetUserSiloIds(liveCaller.Id);
                    return teams.Where(t => callerSilos.Contains(SiloConstants.NormalizeSiloId(t.SiloId))).ToList();
                }
                var callerTeams = GetUserTeamIds(liveCaller);
                return teams.Where(t => callerTeams.Contains(t.Id)).ToList();

            case NetworkScope.ContactsOnly:
            case NetworkScope.None:
            default:
                return [];
        }
    }

    public bool CanCreateCompanyWideEvents(Employee? caller)
    {
        if (caller == null) return false;
        var liveCaller = _employees.GetById(caller.Id) ?? caller;
        if (!liveCaller.IsActiveUnsuspended || liveCaller.IsSystem) return false;
        if (IsAdmin(liveCaller)) return true;

        return GetPrivacyConfig().AllowNonAdminsCompanyWideCalendar;
    }

    public Task<AddContactResult> AddContactByIdentifierAsync(Employee caller, string identifier)
    {
        if (caller == null)
            throw new ArgumentNullException(nameof(caller));

        var liveCaller = _employees.GetById(caller.Id);
        if (!caller.IsActiveUnsuspended || liveCaller is not { IsActiveUnsuspended: true })
        {
            return Task.FromResult(new AddContactResult(AddContactStatus.Forbidden, Message: "Suspended or inactive accounts cannot modify contacts."));
        }

        var config = GetPrivacyConfig();
        if (config.DiscoveryMethod == UserDiscoveryMethod.None)
        {
            return Task.FromResult(new AddContactResult(AddContactStatus.DiscoveryDisabled, Message: "Out-of-band user discovery is disabled."));
        }

        // Rate limit check
        if (IsRateLimited(caller.Id))
        {
            return Task.FromResult(new AddContactResult(AddContactStatus.RateLimited, Message: "Too many discovery attempts. Please wait a few minutes before trying again."));
        }

        var trimmed = identifier?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return Task.FromResult(new AddContactResult(AddContactStatus.NotFound, Message: "User not found."));
        }

        // Self-contact check
        if (string.Equals(caller.Email?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(caller.Email) && string.Equals(caller.Email.Split('@')[0].Trim(), trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            return Task.FromResult(new AddContactResult(AddContactStatus.SelfContactDisallowed, Message: "You cannot add yourself as a contact."));
        }

        var pool = _employees.GetActiveEmployees()
            .Where(e => e.IsSelectable && e.Id != AccountDeletionService.SystemDeletedUserId)
            .Where(e => IsAdmin(liveCaller) || !e.IsAdmin || IsDiscoverableAdmin(e));

        var matched = FindExactEmployeeMatch(
            pool,
            trimmed,
            allowUsernameOrName: config.DiscoveryMethod != UserDiscoveryMethod.ExactEmailOnly);

        if (matched == null)
        {
            return Task.FromResult(new AddContactResult(AddContactStatus.NotFound, Message: "User not found."));
        }

        if (liveCaller.ContactUserIds.Contains(matched.Id))
        {
            return Task.FromResult(new AddContactResult(AddContactStatus.AlreadyConnected, matched, $"{matched.FullName} is already in your contacts."));
        }

        // Mutual connection
        liveCaller.ContactUserIds.Add(matched.Id);
        if (!ReferenceEquals(liveCaller, caller) && !caller.ContactUserIds.Contains(matched.Id))
        {
            caller.ContactUserIds.Add(matched.Id);
        }
        matched.ContactUserIds.Add(liveCaller.Id);

        // Atomic persistence per Spokes rules
        _employees.Save(liveCaller);
        _employees.Save(matched);

        return Task.FromResult(new AddContactResult(AddContactStatus.Success, matched, $"Added {matched.FullName} to your contacts."));
    }

    public Task<bool> RemoveContactAsync(Employee caller, string contactUserId)
    {
        if (caller is not { IsActiveUnsuspended: true } || string.IsNullOrEmpty(contactUserId))
            return Task.FromResult(false);

        var liveCaller = _employees.GetById(caller.Id);
        if (liveCaller is not { IsActiveUnsuspended: true })
            return Task.FromResult(false);

        var removed = liveCaller.ContactUserIds.Remove(contactUserId);
        if (!ReferenceEquals(liveCaller, caller))
        {
            caller.ContactUserIds.Remove(contactUserId);
        }
        if (removed)
        {
            _employees.Save(liveCaller);
        }

        // Reciprocal removal
        var target = _employees.GetById(contactUserId);
        if (target != null && target.ContactUserIds.Remove(liveCaller.Id))
        {
            _employees.Save(target);
        }

        return Task.FromResult(removed);
    }

    private static Employee? FindExactEmployeeMatch(IEnumerable<Employee> pool, string trimmedQuery, bool allowUsernameOrName)
    {
        if (trimmedQuery.Contains('@'))
        {
            return pool.FirstOrDefault(e =>
                string.Equals(e.Email?.Trim(), trimmedQuery, StringComparison.OrdinalIgnoreCase));
        }

        if (!allowUsernameOrName)
        {
            return null;
        }

        return pool.FirstOrDefault(e =>
            (!string.IsNullOrEmpty(e.Email) && string.Equals(e.Email.Split('@')[0].Trim(), trimmedQuery, StringComparison.OrdinalIgnoreCase)) ||
            string.Equals(e.FullName?.Trim(), trimmedQuery, StringComparison.OrdinalIgnoreCase));
    }

    public List<Employee> GetConnectedContacts(Employee caller)
    {
        if (caller == null || caller.ContactUserIds == null || caller.ContactUserIds.Count == 0)
            return [];

        return _employees.GetActiveEmployees()
            .Where(e => caller.ContactUserIds.Contains(e.Id) && e.IsActive && !e.IsSuspended && !e.IsBanned && !e.IsSystem)
            .OrderBy(e => e.FullName)
            .ToList();
    }

    public async Task<IEnumerable<Employee>> SearchDiscoverableEmployeesAsync(
        Employee? caller,
        string query,
        IEnumerable<Employee>? candidatePool = null,
        int maxResults = 20)
    {
        var page = await SearchDiscoverableEmployeesPageAsync(caller, query, candidatePool, maxResults);
        return page.Items;
    }

    public Task<AutocompleteSearchPage<Employee>> SearchDiscoverableEmployeesPageAsync(
        Employee? caller,
        string query,
        IEnumerable<Employee>? candidatePool = null,
        int maxResults = AutocompleteSearchHelper.DefaultMaxItems,
        bool includeInactive = false,
        bool includeSuspended = false,
        CancellationToken cancellationToken = default)
    {
        if (caller == null)
        {
            return Task.FromResult(AutocompleteSearchPage<Employee>.Empty);
        }

        var liveCaller = _employees.GetById(caller.Id) ?? caller;
        if (!liveCaller.IsActive || liveCaller.IsBanned || liveCaller.IsSystem)
        {
            return Task.FromResult(AutocompleteSearchPage<Employee>.Empty);
        }

        bool canIncludeRestrictedStates = IsAdmin(liveCaller) || IsUserManager(liveCaller);
        bool allowInactive = includeInactive && canIncludeRestrictedStates;
        bool allowSuspended = includeSuspended && canIncludeRestrictedStates;

        var rawPool = candidatePool ?? (allowInactive ? _employees.GetAll() : _employees.GetActiveEmployees());
        var source = rawPool.Where(e =>
            e != null &&
            !e.IsSystem &&
            !e.IsBanned &&
            e.Id != AccountDeletionService.SystemDeletedUserId &&
            (allowInactive || e.IsActive) &&
            (allowSuspended || !e.IsSuspended));

        var trimmedQuery = query?.Trim() ?? string.Empty;

        IEnumerable<string?> SecondaryTexts(Employee target)
        {
            var subtitle = _employeeDisplay?.GetSubtitle(target);
            if (!string.IsNullOrWhiteSpace(subtitle))
            {
                yield return subtitle;
            }
            if (CanViewUserEmail(liveCaller, target) && !string.IsNullOrWhiteSpace(target.Email))
            {
                yield return target.Email;
            }
        }

        // Admin sees all matching candidates in the pool
        if (IsAdmin(liveCaller))
        {
            return Task.FromResult(AutocompleteSearchHelper.Search(
                source,
                trimmedQuery,
                e => e.FullName,
                SecondaryTexts,
                maxItems: maxResults,
                cancellationToken: cancellationToken));
        }

        var config = GetPrivacyConfig();

        // 1. Gather all currently discoverable users for this caller
        var currentlyDiscoverable = source.Where(e => CanDiscoverUser(liveCaller, e));

        // 2. If out-of-band discovery by exact identifier is enabled, rate-limit before scanning non-discoverable users
        if (!string.IsNullOrWhiteSpace(trimmedQuery) &&
            liveCaller.IsActiveUnsuspended &&
            config.BaseScope != NetworkScope.All &&
            config.DiscoveryMethod is UserDiscoveryMethod.ExactEmailOnly or UserDiscoveryMethod.ExactEmailOrUsername)
        {
            bool canCheckOutOfBand = trimmedQuery.Contains('@') ||
                config.DiscoveryMethod == UserDiscoveryMethod.ExactEmailOrUsername;

            if (canCheckOutOfBand && !IsRateLimited(liveCaller.Id))
            {
                var outOfBandPool = source.Where(e => e.IsActive && !e.IsSuspended && (!e.IsAdmin || IsDiscoverableAdmin(e)));
                var exactMatch = FindExactEmployeeMatch(
                    outOfBandPool,
                    trimmedQuery,
                    allowUsernameOrName: config.DiscoveryMethod == UserDiscoveryMethod.ExactEmailOrUsername);

                if (exactMatch != null && !CanDiscoverUser(liveCaller, exactMatch))
                {
                    int remainingLimit = maxResults > 0 ? Math.Max(0, maxResults - 1) : 0;
                    var discoverablePage = AutocompleteSearchHelper.Search(
                        currentlyDiscoverable,
                        trimmedQuery,
                        e => e.FullName,
                        SecondaryTexts,
                        maxItems: remainingLimit,
                        cancellationToken: cancellationToken);

                    var combined = new List<Employee>(discoverablePage.Items.Count + 1) { exactMatch };
                    foreach (var item in discoverablePage.Items)
                    {
                        if (!string.Equals(item.Id, exactMatch.Id, StringComparison.Ordinal))
                        {
                            combined.Add(item);
                        }
                    }

                    int total = discoverablePage.TotalCount + 1;
                    return Task.FromResult(new AutocompleteSearchPage<Employee>(combined, total));
                }
            }
        }

        // Standard scoped ranked search
        return Task.FromResult(AutocompleteSearchHelper.Search(
            currentlyDiscoverable,
            trimmedQuery,
            e => e.FullName,
            SecondaryTexts,
            maxItems: maxResults,
            cancellationToken: cancellationToken));
    }

    public bool CanCreatePublicChannels(Employee? employee)
    {
        if (employee == null) return false;
        var liveEmployee = _employees.GetById(employee.Id) ?? employee;
        if (!liveEmployee.IsActiveUnsuspended || liveEmployee.IsSystem) return false;
        var config = GetPrivacyConfig();
        switch (config.PublicChannels)
        {
            case PublicChannelPolicy.Disabled:
                // Nobody (not even admins) can create public channels when disabled on the server
                return false;

            case PublicChannelPolicy.AnnouncementOnly:
                // Only admins can create public announcement broadcast channels
                return IsAdmin(liveEmployee);

            case PublicChannelPolicy.Allowed:
            default:
                return true;
        }
    }

    public bool CanAccessPublicChannel(ChatChannel? channel, Employee? employee)
    {
        if (channel == null || employee == null) return false;

        if (!channel.IsPublicChannel)
        {
            return true;
        }

        var config = GetPrivacyConfig();
        switch (config.PublicChannels)
        {
            case PublicChannelPolicy.Disabled:
                return false;

            case PublicChannelPolicy.AnnouncementOnly:
                return channel.IsAnnouncementOnly;

            case PublicChannelPolicy.Allowed:
            default:
                return true;
        }
    }

    public bool ShouldHideMemberList(ChatChannel? channel, Employee? viewer)
    {
        if (channel == null) return false;
        var liveViewer = viewer == null ? null : (_employees.GetById(viewer.Id) ?? viewer);
        if (IsAdmin(liveViewer)) return false;

        // In Team, Project, and Group channels, the member list is NEVER hidden (teammates need to know who reads messages)
        if (channel.ChannelType == ChatChannelType.Team ||
            channel.ChannelType == ChatChannelType.Project ||
            channel.ChannelType == ChatChannelType.Group ||
            channel.ChannelType == ChatChannelType.Direct)
        {
            return false;
        }

        // For Public / Announcement channels:
        if (_silos != null && _silos.HasAnySilos() &&
            SiloAuthorizationHelper.CanManageSilo(liveViewer, SiloConstants.NormalizeSiloId(channel.SiloId), _silos))
        {
            return false;
        }

        var config = GetPrivacyConfig();
        if (config.HidePublicChannelMemberList || config.PublicChannels != PublicChannelPolicy.Allowed)
        {
            return true;
        }

        return false;
    }

    public bool CanReactInChannel(ChatChannel? channel, Employee? employee)
    {
        if (channel == null || channel.IsArchived || employee == null) return false;
        var liveEmployee = _employees.GetById(employee.Id) ?? employee;
        if (!liveEmployee.IsActiveUnsuspended || liveEmployee.IsSystem) return false;
        if (IsAdmin(liveEmployee)) return true;

        if (_silos != null &&
            _silos.HasAnySilos() &&
            (channel.ChannelType == ChatChannelType.General || channel.ChannelType == ChatChannelType.Team) &&
            _silos.IsUserSuspendedInSilo(SiloConstants.NormalizeSiloId(channel.SiloId), liveEmployee.Id))
        {
            return false;
        }

        var config = GetPrivacyConfig();
        bool isAnnouncement = channel.IsAnnouncementOnly || 
            (channel.IsPublicChannel && config.PublicChannels == PublicChannelPolicy.AnnouncementOnly);

        if (isAnnouncement)
        {
            if (config.AnnouncementReactions == AnnouncementReactionMode.Disabled)
            {
                // Silo managers and allowed posters can react if reactions are disabled on announcements
                bool isSiloMgr = _silos != null && _silos.HasAnySilos() &&
                                 (channel.ChannelType == ChatChannelType.General || channel.ChannelType == ChatChannelType.Team) &&
                                 SiloAuthorizationHelper.CanManageSilo(liveEmployee, SiloConstants.NormalizeSiloId(channel.SiloId), _silos);
                bool isAllowedPoster = isSiloMgr ||
                                       (channel.AllowedPostUserIds != null && channel.AllowedPostUserIds.Contains(liveEmployee.Id)) ||
                                       (channel.AllowedPostTeamIds != null && channel.AllowedPostTeamIds.Any(t => GetUserTeamIds(liveEmployee).Contains(t)));
                return isAllowedPoster;
            }
        }

        return true;
    }

    public bool ShouldAnonymizeReactions(ChatChannel? channel, Employee? viewer)
    {
        if (channel == null) return false;
        var liveViewer = viewer == null ? null : (_employees.GetById(viewer.Id) ?? viewer);
        if (IsAdmin(liveViewer)) return false;

        var config = GetPrivacyConfig();
        bool isAnnouncement = channel.IsAnnouncementOnly || 
            (channel.IsPublicChannel && config.PublicChannels == PublicChannelPolicy.AnnouncementOnly);

        if (isAnnouncement)
        {
            return config.AnnouncementReactions == AnnouncementReactionMode.CountOnly;
        }

        return false;
    }

    public bool ShouldRestrictAlbumAudience(Album? album, Employee? viewer)
    {
        if (album == null || viewer == null) return false;
        var liveViewer = _employees.GetById(viewer.Id) ?? viewer;
        if (IsAdmin(liveViewer) || album.OwnerId == liveViewer.Id) return false;

        var config = GetPrivacyConfig();
        return config.RestrictAlbumAudienceVisibility || config.HidePublicChannelMemberList;
    }

    public bool CanShareContentToChannel(
        IEnumerable<string>? existingChannelIds,
        string targetChannelId,
        IEnumerable<string>? explicitContentSiloIds = null)
    {
        if (string.IsNullOrWhiteSpace(targetChannelId)) return true;

        var config = GetPrivacyConfig();
        if (config.AllowCrossSiloSharedContent) return true;
        if (_silos == null || _silos.GetAll().Count <= 1) return true;

        var origins = CollectSharedContentOrigins(
            existingChannelIds,
            explicitContentSiloIds,
            targetChannelId,
            out bool matchesExistingChannel);
        if (matchesExistingChannel || origins.IsEmpty)
        {
            return true;
        }

        var targetChannel = _channels?.GetById(targetChannelId);
        if (targetChannel == null) return true;

        if (targetChannel.ChannelType is ChatChannelType.General or ChatChannelType.Team)
        {
            var targetSiloId = SiloConstants.NormalizeSiloId(targetChannel.SiloId);
            if (origins.ExplicitSiloIds.Count > 0 && !origins.ExplicitSiloIds.Contains(targetSiloId))
            {
                return false;
            }

            if (origins.ChannelBoundSiloIds.Any(id => !string.Equals(id, targetSiloId, StringComparison.Ordinal)) &&
                !origins.ExplicitSiloIds.Contains(targetSiloId))
            {
                return false;
            }

            foreach (var dmOrigin in origins.DmOriginChannels)
            {
                if (dmOrigin.ParticipantIds is { Count: > 0 } &&
                    dmOrigin.ParticipantIds.Any(pid => !_silos.GetUserSiloIds(pid).Contains(targetSiloId)))
                {
                    return false;
                }
            }

            return true;
        }

        if (targetChannel.ChannelType is ChatChannelType.Direct or ChatChannelType.Group)
        {
            if (targetChannel.ParticipantIds == null || targetChannel.ParticipantIds.Count == 0) return true;
            return targetChannel.ParticipantIds.All(participantId =>
                IsUserCompatibleWithSharedContentOrigins(participantId, origins));
        }

        return true;
    }

    public bool CanUserJoinSharedContent(
        IEnumerable<string>? existingChannelIds,
        string candidateUserId,
        IEnumerable<string>? explicitContentSiloIds = null)
    {
        if (string.IsNullOrWhiteSpace(candidateUserId)) return false;

        var config = GetPrivacyConfig();
        if (config.AllowCrossSiloSharedContent) return true;
        if (_silos == null || _silos.GetAll().Count <= 1) return true;

        var origins = CollectSharedContentOrigins(
            existingChannelIds,
            explicitContentSiloIds,
            targetChannelId: null,
            out _);
        if (origins.IsEmpty)
        {
            return true;
        }

        return IsUserCompatibleWithSharedContentOrigins(candidateUserId, origins);
    }

    private readonly record struct SharedContentOrigins(
        HashSet<string> ExplicitSiloIds,
        HashSet<string> ChannelBoundSiloIds,
        List<ChatChannel> DmOriginChannels)
    {
        public bool IsEmpty => ExplicitSiloIds.Count == 0 && ChannelBoundSiloIds.Count == 0 && DmOriginChannels.Count == 0;
    }

    private SharedContentOrigins CollectSharedContentOrigins(
        IEnumerable<string>? existingChannelIds,
        IEnumerable<string>? explicitContentSiloIds,
        string? targetChannelId,
        out bool matchesExistingChannel)
    {
        matchesExistingChannel = false;

        var explicitSiloIds = new HashSet<string>(StringComparer.Ordinal);
        if (explicitContentSiloIds != null)
        {
            foreach (var siloId in explicitContentSiloIds)
            {
                if (!string.IsNullOrWhiteSpace(siloId))
                {
                    explicitSiloIds.Add(SiloConstants.NormalizeSiloId(siloId));
                }
            }
        }

        var channelBoundSiloIds = new HashSet<string>(StringComparer.Ordinal);
        var dmOriginChannels = new List<ChatChannel>();
        if (existingChannelIds != null && _channels != null)
        {
            foreach (var chId in existingChannelIds)
            {
                if (string.IsNullOrWhiteSpace(chId)) continue;
                if (targetChannelId != null && string.Equals(chId, targetChannelId, StringComparison.Ordinal))
                {
                    matchesExistingChannel = true;
                    return new SharedContentOrigins(explicitSiloIds, channelBoundSiloIds, dmOriginChannels);
                }

                var existingCh = _channels.GetById(chId);
                if (existingCh == null) continue;

                if (existingCh.ChannelType is ChatChannelType.General or ChatChannelType.Team)
                {
                    channelBoundSiloIds.Add(SiloConstants.NormalizeSiloId(existingCh.SiloId));
                }
                else if (existingCh.ChannelType is ChatChannelType.Direct or ChatChannelType.Group)
                {
                    dmOriginChannels.Add(existingCh);
                }
            }
        }

        return new SharedContentOrigins(explicitSiloIds, channelBoundSiloIds, dmOriginChannels);
    }

    private bool IsUserCompatibleWithSharedContentOrigins(string userId, SharedContentOrigins origins)
    {
        var userSilos = _silos!.GetUserSiloIds(userId);
        if (origins.ExplicitSiloIds.Count > 0 && !origins.ExplicitSiloIds.Any(userSilos.Contains))
        {
            return false;
        }

        if (origins.ChannelBoundSiloIds.Any(siloId => !origins.ExplicitSiloIds.Contains(siloId) && !userSilos.Contains(siloId)))
        {
            return false;
        }

        foreach (var dmOrigin in origins.DmOriginChannels)
        {
            if (dmOrigin.ParticipantIds is { Count: > 0 } &&
                dmOrigin.ParticipantIds.Any(originPid =>
                    !string.Equals(originPid, userId, StringComparison.Ordinal) &&
                    !_silos.GetUserSiloIds(originPid).Overlaps(userSilos)))
            {
                return false;
            }
        }

        return true;
    }

    private bool IsDiscoverableAdmin(Employee target)
    {
        if (!target.IsAdmin) return false;

        var config = GetPrivacyConfig();
        return config.AdminVisibility switch
        {
            AdminVisibilityMode.AllAdmins => true,
            AdminVisibilityMode.DesignatedAdminsOnly => config.DesignatedAdminIds.Contains(target.Id),
            AdminVisibilityMode.None => false,
            _ => false
        };
    }

    private bool IsRateLimited(string callerId)
    {
        var now = DateTimeOffset.UtcNow;
        var timestamps = _lookupTimestamps.GetOrAdd(callerId, _ => new List<DateTimeOffset>());

        lock (timestamps)
        {
            timestamps.RemoveAll(t => now - t > RateLimitWindow);
            if (timestamps.Count >= MaxLookupsPerWindow)
            {
                return true;
            }
            timestamps.Add(now);
            return false;
        }
    }

    private HashSet<string> GetUserTeamIds(Employee? employee) =>
        TeamRepository.GetUserTeamIds(_teams, employee?.Id, employee);

    private static bool IsAdmin(Employee? caller) =>
        caller != null && !caller.IsSystem && caller.IsEffectiveAdmin;

    private bool IsUserManager(Employee? caller) =>
        caller != null &&
        !caller.IsSystem &&
        caller.IsActiveUnsuspended &&
        !caller.IsAdmin &&
        (caller.HasPermission(AppPermissions.Admin.ManageUsers) ||
         (_employeeDisplay?.CanManageEmployeeDetails(caller) ?? false));
}

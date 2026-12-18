using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Communication.Notifications.Routing;
using Spokes_Server.Core.Services.Security;

namespace Spokes_Server.Core.Services.HR;

/// <summary>
/// Domain service for managing calendar events, attendance, and category configurations.
/// </summary>
public class CalendarService
{
    private readonly CalendarEventRepository _calendarEvents;
    private readonly EmployeeRepository? _employees;
    private readonly CompanyProfileRepository? _companyProfiles;
    private readonly TeamRepository? _teams;
    private readonly SiloRepository? _silos;
    private readonly ChatStateService? _chatStateService;
    private readonly NotificationQueueService? _notificationQueue;
    private readonly IChatChannelAccessService? _channelAccess;
    private readonly IUserPrivacyService? _privacyService;
    private readonly ConcurrentDictionary<string, object> _eventLocks = new(StringComparer.Ordinal);

    protected CalendarService()
    {
        _calendarEvents = null!;
    }

    public CalendarService(
        HrContext hrContext,
        CoreContext? coreContext = null,
        ChatStateService? chatStateService = null,
        NotificationQueueService? notificationQueue = null,
        IChatChannelAccessService? channelAccess = null,
        IUserPrivacyService? privacyService = null)
    {
        ArgumentNullException.ThrowIfNull(hrContext);
        _calendarEvents = hrContext.CalendarEvents;
        _employees = hrContext.Employees;
        _companyProfiles = coreContext?.CompanyProfile;
        _silos = coreContext?.Silos;
        _chatStateService = chatStateService;
        _teams = hrContext.Teams;
        _notificationQueue = notificationQueue;
        _channelAccess = channelAccess;
        _privacyService = privacyService;
    }

    private bool IsCalendarFeatureEnabled() => _companyProfiles?.Get()?.IsCalendarEnabled ?? true;

    public static bool HasCalendarViewAccess(Employee? user) =>
        user != null && user.IsActive && !user.IsBanned && user.HasEffectivePermission(AppPermissions.Calendar.View, allowSuspended: true);

    public static bool CanCreateOrParticipateInCalendar(Employee? user) =>
        user != null && user.IsActiveUnsuspended && user.HasEffectivePermission(AppPermissions.Calendar.View, allowSuspended: false);

    public static bool HasCalendarAdminOverride(Employee? user) =>
        user != null && user.IsActiveUnsuspended && user.IsEffectiveAdmin;

    public virtual HashSet<string> GetUserTeamIds(Employee? user) =>
        TeamRepository.GetUserTeamIds(_teams, user?.Id, user);

    private HashSet<string>? GetUserSiloIds(Employee? user) =>
        user != null && _silos != null && _silos.HasAnySilos()
            ? _silos.GetUserSiloIds(user.Id)
            : null;

    public virtual bool CanUserViewEvent(CalendarEvent? evt, Employee? user)
    {
        if (!IsCalendarFeatureEnabled())
        {
            return false;
        }

        if (CanUserViewEventCore(evt, user, GetUserTeamIds(user), GetUserSiloIds(user)))
        {
            return true;
        }

        if (evt == null || user == null)
        {
            return false;
        }

        if (!HasCalendarViewAccess(user) && !HasCalendarAdminOverride(user))
        {
            return false;
        }

        return HasSharedChannelAccess(evt, user);
    }

    private bool HasSharedChannelAccess(CalendarEvent evt, Employee user)
    {
        if (_channelAccess == null || evt.SharedWithChannelIds is not { Count: > 0 })
        {
            return false;
        }

        if (_channelAccess is IChatAuthorizationService auth)
        {
            foreach (var channelId in evt.SharedWithChannelIds)
            {
                if (!string.IsNullOrEmpty(channelId) && auth.CanUserAccessChannel(channelId, user.Id))
                {
                    return true;
                }
            }
            return false;
        }

        var accessibleChannelIds = _channelAccess.GetChannelsForUser(user.Id)
            .Select(c => c.Id)
            .ToHashSet(StringComparer.Ordinal);
        return evt.SharedWithChannelIds.Any(id => !string.IsNullOrEmpty(id) && accessibleChannelIds.Contains(id));
    }

    private static bool MatchesEventVisibility(
        CalendarEvent evt,
        string userId,
        IReadOnlySet<string>? userTeamIds,
        IReadOnlySet<string>? userSiloIds = null)
    {
        var effectiveSilos = evt.GetEffectiveSiloIds();
        bool serverWideMatch = evt.IsCompanyWide && effectiveSilos.Count == 0;
        bool siloMatch = effectiveSilos.Count > 0 &&
            (userSiloIds == null || effectiveSilos.Any(id => userSiloIds.Contains(id)));

        return serverWideMatch
            || siloMatch
            || (!string.IsNullOrEmpty(evt.EmployeeId) && string.Equals(evt.EmployeeId, userId, StringComparison.OrdinalIgnoreCase))
            || (evt.Attendees != null && evt.Attendees.Any(a => string.Equals(a, userId, StringComparison.OrdinalIgnoreCase)))
            || (userTeamIds != null && userTeamIds.Count > 0 && evt.InvitedTeamIds != null && evt.InvitedTeamIds.Any(tId => userTeamIds.Contains(tId)));
    }

    public static bool CanUserViewEventCore(
        CalendarEvent? evt,
        Employee? user,
        IReadOnlySet<string>? userTeamIds = null,
        IReadOnlySet<string>? userSiloIds = null)
    {
        if (evt == null || user == null)
            return false;

        if (!HasCalendarViewAccess(user) && !HasCalendarAdminOverride(user))
            return false;

        if (HasCalendarAdminOverride(user))
            return true;

        return MatchesEventVisibility(evt, user.Id, userTeamIds, userSiloIds);
    }

    public virtual bool CanUserEditEvent(CalendarEvent? evt, Employee? user)
    {
        if (!IsCalendarFeatureEnabled())
            return false;

        if (evt == null || user == null)
            return false;

        if (HasCalendarAdminOverride(user))
            return true;

        if (!CanCreateOrParticipateInCalendar(user))
            return false;

        return !string.IsNullOrEmpty(evt.EmployeeId)
            && string.Equals(evt.EmployeeId, user.Id, StringComparison.OrdinalIgnoreCase);
    }

    private bool TryResolveAuthorizedParticipant(string userId, out Employee employee, out SpokesResult? failure, string deniedMessage, bool allowNullEmployeeRepo = false)
    {
        if (allowNullEmployeeRepo && _employees == null)
        {
            employee = null!;
            failure = null;
            return true;
        }

        var resolved = _employees?.GetById(userId);
        if (resolved == null || (!CanCreateOrParticipateInCalendar(resolved) && !HasCalendarAdminOverride(resolved)))
        {
            employee = null!;
            failure = SpokesResult.Failure(deniedMessage, "FORBIDDEN");
            return false;
        }

        employee = resolved;
        failure = null;
        return true;
    }

    private bool TryGetAuthorizedEvent(
        string eventId,
        string userId,
        string deniedMessage,
        bool requireViewAccess,
        out CalendarEvent evt,
        out Employee employee,
        out SpokesResult? failure)
    {
        evt = null!;
        employee = null!;

        if (!IsCalendarFeatureEnabled())
        {
            failure = SpokesResult.Failure("Calendar is disabled by server settings.", "FORBIDDEN");
            return false;
        }

        if (string.IsNullOrWhiteSpace(eventId) || string.IsNullOrWhiteSpace(userId))
        {
            failure = SpokesResult.Failure("Event ID and user ID are required.");
            return false;
        }

        if (!TryResolveAuthorizedParticipant(userId, out employee, out failure, deniedMessage, allowNullEmployeeRepo: !requireViewAccess))
        {
            return false;
        }

        var loaded = _calendarEvents.GetById(eventId);
        if (loaded == null)
        {
            failure = SpokesResult.Failure(requireViewAccess ? "Event not found." : "Event not found or has no attendees.");
            return false;
        }

        if (requireViewAccess && !CanUserViewEvent(loaded, employee))
        {
            failure = SpokesResult.Failure("You do not have access to this event.");
            return false;
        }

        evt = loaded;
        failure = null;
        return true;
    }

    public virtual SpokesResult UpdateUserEventNotificationPreference(
        string eventId,
        string userId,
        List<CalendarReminder>? personalReminders = null,
        bool? receiveEventReminders = null,
        bool? isMuted = null)
    {
        if (!TryGetAuthorizedEvent(
                eventId,
                userId,
                "User does not have permission to update calendar event preferences.",
                requireViewAccess: true,
                out var evt,
                out var resolvedEmployee,
                out var failure))
        {
            return failure!;
        }

        evt.UserReminderPreferences ??= new();
        if (!evt.UserReminderPreferences.TryGetValue(userId, out var pref) || pref == null)
        {
            pref = new CalendarUserReminderPreference
            {
                ReceiveEventReminders = !resolvedEmployee.MuteSharedCalendarAlertsByDefault
            };
            evt.UserReminderPreferences[userId] = pref;
        }

        if (personalReminders != null)
        {
            pref.PersonalReminders = personalReminders.ConvertAll(r => r.Clone());
        }
        if (receiveEventReminders.HasValue)
        {
            pref.ReceiveEventReminders = receiveEventReminders.Value;
        }
        if (isMuted.HasValue)
        {
            pref.IsMuted = isMuted.Value;
        }

        _calendarEvents.Save(evt);
        _chatStateService?.NotifyCalendarEventUpdated(evt);
        return SpokesResult.Success();
    }

    public virtual List<CalendarEvent> GetEventsForUser(string userId)
    {
        if (!IsCalendarFeatureEnabled() || string.IsNullOrWhiteSpace(userId))
            return new List<CalendarEvent>();

        var employee = _employees?.GetById(userId);
        if (_employees != null && (employee == null || (!HasCalendarViewAccess(employee) && !HasCalendarAdminOverride(employee))))
            return new List<CalendarEvent>();

        var teamSet = GetUserTeamIds(employee);
        var siloSet = GetUserSiloIds(employee);

        return _calendarEvents.GetAll()
            .Where(e => MatchesEventVisibility(e, userId, teamSet, siloSet))
            .ToList();
    }

    public virtual CalendarEvent? GetEventById(string eventId) =>
        string.IsNullOrEmpty(eventId) ? null : _calendarEvents.GetById(eventId);

    private Employee ResolveActingEmployeeOrThrow(string? actingUserId)
    {
        if (string.IsNullOrWhiteSpace(actingUserId))
        {
            throw new UnauthorizedAccessException("Acting user ID is required.");
        }

        return _employees!.GetById(actingUserId)
            ?? throw new UnauthorizedAccessException("User not found.");
    }

    public virtual void SaveEvent(CalendarEvent evt, string? actingUserId = null)
    {
        ArgumentNullException.ThrowIfNull(evt);
        if (!IsCalendarFeatureEnabled())
        {
            throw new UnauthorizedAccessException("Calendar is disabled by server settings.");
        }

        var eventLock = !string.IsNullOrEmpty(evt.Id) ? GetEventLock(evt.Id) : new object();
        CalendarEvent? existing;

        lock (eventLock)
        {
            existing = !string.IsNullOrEmpty(evt.Id) ? _calendarEvents.GetById(evt.Id) : null;

            if (_employees != null)
            {
                var actor = ResolveActingEmployeeOrThrow(actingUserId);

                if (existing == null)
                {
                    if (!CanCreateOrParticipateInCalendar(actor) && !HasCalendarAdminOverride(actor))
                        throw new UnauthorizedAccessException("User does not have permission to create calendar events.");

                    if (!HasCalendarAdminOverride(actor)
                        && !string.IsNullOrEmpty(evt.EmployeeId)
                        && !string.Equals(evt.EmployeeId, actor.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new UnauthorizedAccessException("Users cannot create calendar events for another user.");
                    }

                    if (string.IsNullOrEmpty(evt.EmployeeId))
                    {
                        evt.EmployeeId = actor.Id;
                    }
                }
                else
                {
                    if (!CanUserEditEvent(existing, actor))
                        throw new UnauthorizedAccessException("User is not authorized to modify this calendar event.");

                    if (!HasCalendarAdminOverride(actor)
                        && !string.Equals(evt.EmployeeId, existing.EmployeeId, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new UnauthorizedAccessException("Users cannot reassign event ownership.");
                    }
                }

                // Normalize multi-silo sharing & legacy SiloId cleanly
                var normalizedSilos = evt.GetEffectiveSiloIds().ToList();
                evt.SharedSiloIds = normalizedSilos;
                evt.SiloId = normalizedSilos.Count == 1 ? normalizedSilos[0] : null;

                var existingEffectiveSilos = existing?.GetEffectiveSiloIds() ?? [];
                bool isBecomingServerWide = evt.IsServerWideAllSilos && (existing == null || !existing.IsServerWideAllSilos);
                bool isAddingSiloBroadcast = evt.SharedSiloIds.Any(id => !existingEffectiveSilos.Contains(id));
                var privacy = _companyProfiles?.Get()?.Privacy;
                bool allowNonAdminsCompanyWide = privacy?.AllowNonAdminsCompanyWideCalendar ?? true;
                if ((isBecomingServerWide || isAddingSiloBroadcast) && !allowNonAdminsCompanyWide && !HasCalendarAdminOverride(actor))
                {
                    throw new UnauthorizedAccessException("Only administrators can create company-wide calendar events.");
                }

                // Enforce Silo scoping on server-wide and silo-shared events
                if (!HasCalendarAdminOverride(actor) && _silos != null && _silos.HasAnySilos())
                {
                    var actorSilos = _silos.GetUserSiloIds(actor.Id);
                    bool allowCrossSilo = privacy?.AllowCrossSiloCalendarAllMembers ?? false;

                    foreach (var targetSiloId in evt.SharedSiloIds)
                    {
                        if (!actorSilos.Contains(targetSiloId))
                        {
                            throw new UnauthorizedAccessException("Users cannot share calendar events with a silo they do not belong to.");
                        }
                    }

                    if (evt.IsServerWideAllSilos && !allowCrossSilo && _silos.GetAll().Count > 1)
                    {
                        if (actorSilos.Count == 1)
                        {
                            var onlySilo = actorSilos.First();
                            evt.SharedSiloIds = [onlySilo];
                            evt.SiloId = onlySilo;
                            evt.IsCompanyWide = false;
                        }
                        else
                        {
                            throw new UnauthorizedAccessException("Only administrators can create server-wide events across all silos. Share with specific silos instead.");
                        }
                    }
                }
            }

            // SharedWithChannelIds is owned exclusively by ShareEventWithChannel / RemoveChannelShare*.
            // Preserve persisted channel shares so stale UI/collaborative snapshots never wipe chat visibility.
            if (existing != null)
            {
                evt.SharedWithChannelIds = existing.SharedWithChannelIds != null
                    ? new List<string>(existing.SharedWithChannelIds)
                    : [];
            }

            _calendarEvents.Save(evt);
        }

        _chatStateService?.NotifyCalendarEventUpdated(evt);
        if (existing != null)
        {
            _notificationQueue?.PurgeForCalendarEvent(evt.Id);
        }
    }

    public virtual void DeleteEvent(string eventId, string? actingUserId = null)
    {
        if (string.IsNullOrEmpty(eventId))
            return;
        if (!IsCalendarFeatureEnabled())
            throw new UnauthorizedAccessException("Calendar is disabled by server settings.");

        if (_employees != null)
        {
            var actor = ResolveActingEmployeeOrThrow(actingUserId);

            if (!CanCreateOrParticipateInCalendar(actor) && !HasCalendarAdminOverride(actor))
                throw new UnauthorizedAccessException("User does not have permission to delete calendar events.");

            var existing = _calendarEvents.GetById(eventId);
            if (existing == null)
                return;

            if (!CanUserEditEvent(existing, actor))
                throw new UnauthorizedAccessException("User is not authorized to delete this calendar event.");
        }

        _calendarEvents.Delete(eventId);
        _chatStateService?.NotifyCalendarEventDeleted(eventId);
        _notificationQueue?.PurgeForCalendarEvent(eventId);
    }

    public virtual SpokesResult RsvpToEvent(string eventId, string userId)
    {
        if (!TryGetAuthorizedEvent(eventId, userId, "User does not have permission to RSVP to calendar events.", requireViewAccess: true, out var evt, out _, out var failure))
            return failure!;

        evt.Attendees ??= new List<string>();
        if (!evt.Attendees.Contains(userId))
        {
            evt.Attendees.Add(userId);
            _calendarEvents.Save(evt);
            _chatStateService?.NotifyCalendarEventUpdated(evt);
            return SpokesResult.Success();
        }

        return SpokesResult.Failure("User is already attending this event.");
    }

    public virtual SpokesResult CancelRsvpEvent(string eventId, string userId)
    {
        if (!TryGetAuthorizedEvent(eventId, userId, "User does not have permission to modify calendar attendance.", requireViewAccess: false, out var evt, out _, out var failure))
            return failure!;

        if (evt.Attendees == null)
            return SpokesResult.Failure("Event not found or has no attendees.");

        if (evt.Attendees.Remove(userId))
        {
            _calendarEvents.Save(evt);
            _chatStateService?.NotifyCalendarEventUpdated(evt);
            _notificationQueue?.PurgeForCalendarEvent(eventId, userId);
            return SpokesResult.Success();
        }

        return SpokesResult.Failure("User was not attending this event.");
    }

    private object GetEventLock(string eventId) =>
        _eventLocks.GetOrAdd(eventId, static _ => new object());

    private bool HasChannelAccess(string userId, string channelId)
    {
        if (_channelAccess == null)
        {
            return true;
        }

        return _channelAccess is IChatAuthorizationService auth
            ? auth.CanUserAccessChannel(channelId, userId)
            : _channelAccess.GetChannelsForUser(userId).Any(c => string.Equals(c.Id, channelId, StringComparison.Ordinal));
    }

    private bool IsChannelWithinEventSilos(CalendarEvent evt, string channelId)
    {
        var effectiveSilos = evt.GetEffectiveSiloIds();
        if (effectiveSilos.Count == 0)
        {
            return false;
        }

        return _channelAccess is IChatAuthorizationService auth
            && auth.TryGetSiloScopedChannelSiloId(channelId, out var channelSiloId)
            && effectiveSilos.Contains(channelSiloId);
    }

    /// <summary>
    /// Canonical single source of truth determining whether a user can mention/share a calendar event
    /// in a given chat channel. Used by both <see cref="ShareEventWithChannel"/> and the chat `#` picker.
    /// </summary>
    public virtual bool CanUserShareEventToChannel(CalendarEvent? evt, Employee? actor, string? channelId)
    {
        if (!IsCalendarFeatureEnabled())
        {
            return false;
        }

        if (evt == null || actor == null || string.IsNullOrWhiteSpace(channelId))
        {
            return false;
        }

        if (!CanCreateOrParticipateInCalendar(actor) && !HasCalendarAdminOverride(actor))
        {
            return false;
        }

        if (!HasChannelAccess(actor.Id, channelId))
        {
            return false;
        }

        if (evt.SharedWithChannelIds != null && evt.SharedWithChannelIds.Contains(channelId, StringComparer.Ordinal))
        {
            return CanUserViewEvent(evt, actor);
        }

        if (_privacyService != null &&
            !_privacyService.CanShareContentToChannel(evt.SharedWithChannelIds, channelId, evt.GetEffectiveSiloIds()))
        {
            return false;
        }

        if (CanUserEditEvent(evt, actor))
        {
            return true;
        }

        return CanUserViewEvent(evt, actor)
            && (evt.IsServerWideAllSilos || IsChannelWithinEventSilos(evt, channelId));
    }

    /// <summary>
    /// Shares a calendar event with a chat channel so channel members can view the chat card and self-RSVP
    /// without adding the event to their personal calendars until they RSVP.
    /// </summary>
    public virtual SpokesResult ShareEventWithChannel(string eventId, string actingUserId, string channelId)
    {
        if (!IsCalendarFeatureEnabled())
        {
            return SpokesResult.Failure("Calendar is disabled by server settings.", "FORBIDDEN");
        }

        if (string.IsNullOrWhiteSpace(eventId) || string.IsNullOrWhiteSpace(actingUserId) || string.IsNullOrWhiteSpace(channelId))
        {
            return SpokesResult.Failure("Event ID, user ID, and channel ID are required.", "INVALID_ARGUMENT");
        }

        Employee? actor = null;
        if (_employees != null)
        {
            actor = _employees.GetById(actingUserId);
            if (actor == null || (!CanCreateOrParticipateInCalendar(actor) && !HasCalendarAdminOverride(actor)))
            {
                return SpokesResult.Failure("User does not have permission to share calendar events.", "FORBIDDEN");
            }
        }

        lock (GetEventLock(eventId))
        {
            var evt = _calendarEvents.GetById(eventId);
            if (evt == null)
            {
                return SpokesResult.Failure($"Event '{eventId}' not found.", "NOT_FOUND");
            }

            if (evt.SharedWithChannelIds != null && evt.SharedWithChannelIds.Contains(channelId, StringComparer.Ordinal))
            {
                if (actor != null && !CanUserViewEvent(evt, actor))
                {
                    return SpokesResult.Failure("User does not have access to this event.", "FORBIDDEN");
                }
                return SpokesResult.Success();
            }

            if (actor != null && !HasChannelAccess(actor.Id, channelId))
            {
                return SpokesResult.Failure($"User '{actingUserId}' does not have access to channel '{channelId}'.", "FORBIDDEN");
            }

            if (_privacyService != null &&
                !_privacyService.CanShareContentToChannel(evt.SharedWithChannelIds, channelId, evt.GetEffectiveSiloIds()))
            {
                return SpokesResult.Failure("Cross-silo sharing of calendar events is disabled in Silo Privacy settings.", "FORBIDDEN");
            }

            if (actor != null && !CanUserEditEvent(evt, actor))
            {
                if (CanUserViewEvent(evt, actor) && (evt.IsServerWideAllSilos || IsChannelWithinEventSilos(evt, channelId)))
                {
                    return SpokesResult.Success();
                }

                return SpokesResult.Failure("Only the event organizer or an administrator can share this event with a new channel.", "FORBIDDEN");
            }

            evt.SharedWithChannelIds ??= [];
            evt.SharedWithChannelIds.Add(channelId);
            _calendarEvents.Save(evt);
            _chatStateService?.NotifyCalendarEventUpdated(evt);

            return SpokesResult.Success();
        }
    }

    public virtual void RemoveChannelShareForScrubbedMentions(string eventId, string channelId)
    {
        if (string.IsNullOrWhiteSpace(eventId) || string.IsNullOrWhiteSpace(channelId))
        {
            return;
        }

        RemoveChannelShareCore(eventId, channelId);
    }

    public virtual void RemoveDeletedChannelShares(string channelId)
    {
        if (string.IsNullOrWhiteSpace(channelId))
        {
            return;
        }

        var affectedEventIds = _calendarEvents.GetAll()
            .Where(e => e.SharedWithChannelIds != null && e.SharedWithChannelIds.Contains(channelId, StringComparer.Ordinal))
            .Select(e => e.Id)
            .ToList();

        foreach (var eventId in affectedEventIds)
        {
            RemoveChannelShareCore(eventId, channelId);
        }
    }

    private void RemoveChannelShareCore(string eventId, string channelId)
    {
        lock (GetEventLock(eventId))
        {
            var evt = _calendarEvents.GetById(eventId);
            if (evt?.SharedWithChannelIds == null)
            {
                return;
            }

            if (evt.SharedWithChannelIds.RemoveAll(id => string.Equals(id, channelId, StringComparison.Ordinal)) > 0)
            {
                _calendarEvents.Save(evt);
                _chatStateService?.NotifyCalendarEventUpdated(evt);
            }
        }
    }

    public virtual SpokesResult UpdateUserCategories(string employeeId, List<CalendarCategory> categories)
    {
        if (string.IsNullOrEmpty(employeeId))
            return SpokesResult.Failure("Employee ID is required.");

        var employee = _employees?.GetById(employeeId);
        if (employee == null)
            return SpokesResult.Failure("Employee not found.");

        if (!CanCreateOrParticipateInCalendar(employee) && !HasCalendarAdminOverride(employee))
            return SpokesResult.Failure("User does not have permission to update calendar categories.", "FORBIDDEN");

        categories ??= [];
        foreach (var c in categories)
        {
            c.Name = (c.Name ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(c.Name))
            {
                return SpokesResult.Failure("All categories must have a name.");
            }
        }

        employee.CalendarCategories = categories;
        _employees?.Save(employee);

        // Cascade category updates to existing user events
        var catDict = categories.ToDictionary(c => c.Id, c => c);
        var userEvents = _calendarEvents.GetAll().Where(e => e.EmployeeId == employeeId).ToList();
        foreach (var evt in userEvents)
        {
            if (!string.IsNullOrEmpty(evt.CategoryId) && catDict.TryGetValue(evt.CategoryId, out var newCat))
            {
                if (evt.Category != newCat.Name || evt.CategoryColor != newCat.Color)
                {
                    evt.Category = newCat.Name;
                    evt.CategoryColor = newCat.Color;
                    _calendarEvents.Save(evt);
                    _chatStateService?.NotifyCalendarEventUpdated(evt);
                }
            }
        }

        return SpokesResult.Success();
    }

    public virtual List<CalendarCategory> GetEffectiveCategories(string? employeeId)
    {
        var serverProfile = _companyProfiles?.Get();
        if (string.IsNullOrEmpty(employeeId))
        {
            return CalendarCategoryDefaults.CloneList(serverProfile?.CalendarCategories);
        }

        var employee = _employees?.GetById(employeeId);
        return employee != null
            ? employee.EnsureCalendarCategories(serverProfile)
            : CalendarCategoryDefaults.CloneList(serverProfile?.CalendarCategories);
    }
}

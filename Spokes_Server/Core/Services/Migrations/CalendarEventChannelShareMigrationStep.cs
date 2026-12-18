using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.HR;
using Spokes_Server.Core.Services.Security;

namespace Spokes_Server.Core.Services.Migrations;

/// <summary>
/// One-time migration that backfills <see cref="CalendarEvent.SharedWithChannelIds"/> for historical
/// chat messages that mentioned calendar events (<c>MentionedEventIds</c>) before channel-scoped
/// event sharing was introduced. Only backfills when the message sender was authorized to share
/// the event (organizer or admin) and the target channel still exists and passes silo privacy rules.
/// </summary>
public class CalendarEventChannelShareMigrationStep : IMigrationStep
{
    private readonly CommunicationContext _communication;
    private readonly HrContext _hr;
    private readonly IUserPrivacyService? _privacyService;
    private readonly ILogger<CalendarEventChannelShareMigrationStep>? _logger;

    public string MigrationKey => "20261214_CalendarEventChannelShareBackfill";
    public string Description => "Backfills CalendarEvent.SharedWithChannelIds from historical chat event mentions";
    public int Order => 130;

    [ActivatorUtilitiesConstructor]
    public CalendarEventChannelShareMigrationStep(
        CommunicationContext communicationContext,
        HrContext hrContext,
        IUserPrivacyService? privacyService = null,
        ILogger<CalendarEventChannelShareMigrationStep>? logger = null)
    {
        _communication = communicationContext ?? throw new ArgumentNullException(nameof(communicationContext));
        _hr = hrContext ?? throw new ArgumentNullException(nameof(hrContext));
        _privacyService = privacyService;
        _logger = logger;
    }

    public Task ExecuteAsync(CancellationToken cancellationToken = default)
    {
        var existingChannelIds = _communication.ChatChannels.GetAll()
            .Where(c => !string.IsNullOrWhiteSpace(c.Id))
            .Select(c => c.Id)
            .ToHashSet(StringComparer.Ordinal);

        if (existingChannelIds.Count == 0)
        {
            return Task.CompletedTask;
        }

        // Group candidate (channelId, senderId) mentions per eventId from all non-deleted messages
        var mentionsByEventId = new Dictionary<string, List<(string ChannelId, string SenderId)>>(StringComparer.Ordinal);
        foreach (var message in _communication.ChatMessages.GetAll())
        {
            if (cancellationToken.IsCancellationRequested) break;

            if (message.IsDeleted ||
                string.IsNullOrWhiteSpace(message.ChannelId) ||
                !existingChannelIds.Contains(message.ChannelId) ||
                message.MentionedEventIds is not { Count: > 0 })
            {
                continue;
            }

            foreach (var eventId in message.MentionedEventIds)
            {
                if (string.IsNullOrWhiteSpace(eventId)) continue;

                if (!mentionsByEventId.TryGetValue(eventId, out var list))
                {
                    list = [];
                    mentionsByEventId[eventId] = list;
                }
                list.Add((message.ChannelId, message.SenderId ?? string.Empty));
            }
        }

        if (mentionsByEventId.Count == 0)
        {
            return Task.CompletedTask;
        }

        int migratedEvents = 0;
        int addedShares = 0;

        foreach (var (eventId, mentions) in mentionsByEventId)
        {
            if (cancellationToken.IsCancellationRequested) break;

            var evt = _hr.CalendarEvents.GetById(eventId);
            if (evt == null) continue;

            // Server-wide all-silo events are already visible to all calendar users without channel shares.
            if (evt.IsServerWideAllSilos) continue;

            evt.SharedWithChannelIds ??= [];
            var effectiveSilos = evt.GetEffectiveSiloIds();
            bool modified = false;

            foreach (var (channelId, senderId) in mentions)
            {
                if (evt.SharedWithChannelIds.Contains(channelId, StringComparer.Ordinal))
                {
                    continue;
                }

                if (!IsSenderAuthorizedToBackfillShare(evt, senderId))
                {
                    continue;
                }

                if (_privacyService != null &&
                    !_privacyService.CanShareContentToChannel(evt.SharedWithChannelIds, channelId, effectiveSilos))
                {
                    continue;
                }

                evt.SharedWithChannelIds.Add(channelId);
                modified = true;
                addedShares++;
            }

            if (modified)
            {
                _hr.CalendarEvents.Save(evt);
                migratedEvents++;
            }
        }

        if (migratedEvents > 0)
        {
            _logger?.LogInformation(
                "[CalendarEventChannelShareMigrationStep] Backfilled {ShareCount} channel share(s) across {EventCount} calendar event(s).",
                addedShares,
                migratedEvents);
        }

        return Task.CompletedTask;
    }

    private bool IsSenderAuthorizedToBackfillShare(CalendarEvent evt, string senderId)
    {
        if (string.IsNullOrWhiteSpace(senderId))
        {
            return false;
        }

        // Preserve historical shares posted by the original organizer even if their account was later deactivated.
        if (!string.IsNullOrEmpty(evt.EmployeeId) &&
            string.Equals(evt.EmployeeId, senderId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var sender = _hr.Employees.GetById(senderId);
        return sender != null && CalendarService.HasCalendarAdminOverride(sender);
    }
}

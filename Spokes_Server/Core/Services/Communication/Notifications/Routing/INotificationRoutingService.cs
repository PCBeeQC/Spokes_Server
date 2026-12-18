using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Communication.Notifications;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Modules;

namespace Spokes_Server.Core.Services.Communication.Notifications.Routing;

/// <summary>
/// Service interface defining centralized routing for chat, moderation, and module-contributed notifications and badge tracking.
/// </summary>
public interface INotificationRoutingService
{
    int GetTotalBadgeCount(string userId);
    BadgeBreakdownResult GetBadgeBreakdown(string userId);
    Task RouteChatNotificationAsync(ChatMessage message, ChatChannel channel, Employee sender);
    Task RouteArrivalCheckInNotificationAsync(ArrivalCheckIn checkIn, ChatChannel channel, Employee sender, ChatMessage? anchorMessage = null);
    Task ClearChannelNotificationsAsync(string channelId);
    Task RouteReactionNotificationAsync(ChatMessage message, ChatChannel channel, string emoji, Employee reactionSender);
    Task RouteModuleNotificationAsync(ModuleNotificationDispatchRequest request);
    Task RouteModerationNotificationAsync(ReportedMessage report);
    Task RouteSiloJoinRequestNotificationAsync(
        SiloJoinRequest request,
        string siloName,
        string requesterName,
        IReadOnlyCollection<string> recipientEmployeeIds,
        CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task RouteSiloCreationRequestNotificationAsync(
        SiloCreationRequest request,
        string requesterName,
        IReadOnlyCollection<string> recipientEmployeeIds,
        CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task ClearModerationNotificationAsync(
        string threadId,
        IReadOnlyCollection<string> recipientEmployeeIds,
        CancellationToken cancellationToken = default) => Task.CompletedTask;
}

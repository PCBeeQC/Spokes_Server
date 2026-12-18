using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Components;
using Spokes_Server.Core.Services.Communication.Notifications.InApp;

namespace Spokes_Server.Core.Services.Communication.Notifications.Presentation;

/// <summary>
/// Abstraction for presenting UI notifications (e.g. snackbars) to isolate Core domain services from Blazor presentation components.
/// </summary>
public interface IUiNotificationPresenter
{
    void ShowChatNotification(InAppNotification notification);
    void ShowModerationAlert(string reporterName, string reason);
    void ShowJoinRequestAlert(string requesterName, string targetName, string? siloId = null);
    void ShowSiloCreationRequestAlert(string requesterName, string requestedSiloName);
    void ShowCalendarNotification(CalendarNotificationModel notification);
    void ShowComponentNotification<TComponent>(Dictionary<string, object> parameters, int visibleStateDuration, string navigateUrl)
        where TComponent : IComponent;
    bool IsOnChatChannel(string channelId);
    bool IsOnRoute(string routePrefix);
}

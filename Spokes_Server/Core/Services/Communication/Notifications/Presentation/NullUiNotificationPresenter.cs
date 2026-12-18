using System.Collections.Generic;
using Microsoft.AspNetCore.Components;
using Spokes_Server.Core.Services.Communication.Notifications.InApp;

namespace Spokes_Server.Core.Services.Communication.Notifications.Presentation;

/// <summary>
/// Null fallback notification presenter for Core domain services when no UI presenter is provided.
/// Contains no presentation framework dependencies.
/// </summary>
public class NullUiNotificationPresenter : IUiNotificationPresenter
{
    public static readonly NullUiNotificationPresenter Instance = new();

    public void ShowChatNotification(InAppNotification notification) { }
    public void ShowModerationAlert(string reporterName, string reason) { }
    public void ShowJoinRequestAlert(string requesterName, string targetName, string? siloId = null) { }
    public void ShowSiloCreationRequestAlert(string requesterName, string requestedSiloName) { }
    public void ShowCalendarNotification(CalendarNotificationModel notification) { }
    public void ShowComponentNotification<TComponent>(
        Dictionary<string, object> parameters,
        int visibleStateDurationMs = 6000,
        string snackbarClass = "spokes-chat-snackbar") where TComponent : IComponent { }
    public bool IsOnChatChannel(string channelId) => false;
    public bool IsOnRoute(string routePrefix) => false;
}

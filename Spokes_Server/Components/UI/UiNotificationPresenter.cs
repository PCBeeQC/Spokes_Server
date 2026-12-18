using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using MudBlazor;
using Spokes_Server.Core.Services.Communication.Notifications;
using Spokes_Server.Core.Services.Communication.Notifications.InApp;
using Spokes_Server.Core.Services.Communication.Notifications.Presentation;
using Spokes_Server.Core.Services.UI;
using Spokes_Server.Resources;

namespace Spokes_Server.Components.UI;

/// <summary>
/// Blazor/MudBlazor implementation of IUiNotificationPresenter.
/// </summary>
public class UiNotificationPresenter : IUiNotificationPresenter
{
    private readonly ISnackbar _snackbar;
    private readonly NavigationManager _nav;
    private readonly ISoundService _soundService;
    private readonly IStringLocalizer<AppResources>? _loc;

    public UiNotificationPresenter(
        ISnackbar snackbar,
        NavigationManager nav,
        ISoundService soundService,
        IStringLocalizer<AppResources>? loc = null)
    {
        _snackbar = snackbar;
        _nav = nav;
        _soundService = soundService;
        _loc = loc;
    }

    public bool IsOnChatChannel(string channelId) =>
        _nav.Uri.Contains($"/chat/{channelId}", StringComparison.OrdinalIgnoreCase);

    public bool IsOnRoute(string routePrefix) =>
        !string.IsNullOrEmpty(routePrefix) && _nav.Uri.Contains(routePrefix, StringComparison.OrdinalIgnoreCase);

    public void ShowChatNotification(InAppNotification notification) =>
        AddComponentSnackbar<ChatNotificationContent>(
            new Dictionary<string, object>
            {
                { "SenderName", notification.SenderName },
                { "Content", notification.Content },
                { "Initials", notification.Initials },
                { "ChannelName", notification.ChannelName },
                { "AvatarUrl", notification.SenderAvatarUrl! },
                { "IsReaction", notification.IsReaction },
                { "IsGroupChat", notification.IsGroupChat },
                { "ServerName", notification.ServerName! }
            },
            visibleStateDuration: 5000,
            () =>
            {
                _soundService.StopCallRingtoneAsync();
                _nav.NavigateTo($"/chat/{notification.ChannelId}");
            });

    public void ShowModerationAlert(string reporterName, string reason) =>
        AddModerationActionSnackbar(
            string.Format(_loc?["{0} reported a message for: {1}"].Value ?? "{0} reported a message for: {1}", reporterName, reason),
            Severity.Warning,
            Color.Warning,
            "/admin/moderation");

    public void ShowJoinRequestAlert(string requesterName, string targetName, string? siloId = null)
    {
        var targetUrl = !string.IsNullOrWhiteSpace(siloId)
            ? $"/admin/moderation?tab=requests&silo={Uri.EscapeDataString(siloId)}"
            : "/admin/moderation?tab=requests";

        AddModerationActionSnackbar(
            string.Format(_loc?["{0} requested to join {1}"].Value ?? "{0} requested to join {1}", requesterName, targetName),
            Severity.Info,
            Color.Primary,
            targetUrl);
    }

    public void ShowSiloCreationRequestAlert(string requesterName, string requestedSiloName) =>
        AddModerationActionSnackbar(
            string.Format(_loc?["{0} requested to create a new silo: {1}"].Value ?? "{0} requested to create a new silo: {1}", requesterName, requestedSiloName),
            Severity.Info,
            Color.Primary,
            "/admin/moderation?tab=silos");

    private void AddModerationActionSnackbar(string message, Severity severity, Color actionColor, string targetUrl)
    {
        _snackbar.Add(
            message,
            severity,
            config =>
            {
                config.VisibleStateDuration = 10000;
                config.ShowCloseIcon = true;
                config.Action = _loc?["Review"].Value ?? "Review";
                config.ActionColor = actionColor;
                config.OnClick = _ =>
                {
                    _nav.NavigateTo(targetUrl);
                    return Task.CompletedTask;
                };
            });
    }

    public void ShowComponentNotification<TComponent>(
        Dictionary<string, object> parameters,
        int visibleStateDuration,
        string navigateUrl)
        where TComponent : IComponent =>
        AddComponentSnackbar<TComponent>(
            parameters,
            visibleStateDuration,
            () => _nav.NavigateTo(navigateUrl));

    public void ShowCalendarNotification(CalendarNotificationModel notification) =>
        AddComponentSnackbar<CalendarNotificationContent>(
            new Dictionary<string, object>
            {
                { "Title", string.IsNullOrWhiteSpace(notification.Title) ? (_loc?["Untitled Event"].Value ?? "Untitled Event") : notification.Title },
                { "TimeDescription", notification.TimeDescription },
                { "Location", notification.Location },
                { "EventId", notification.EventId },
                { "ServerName", notification.ServerName },
                { "ServerIconUrl", notification.ServerIconUrl ?? "" }
            },
            visibleStateDuration: 10000,
            () => _nav.NavigateTo("/planning/calendar"));

    private void AddComponentSnackbar<TComponent>(
        Dictionary<string, object> parameters,
        int visibleStateDuration,
        Action onClick)
        where TComponent : IComponent
    {
        _snackbar.Add<TComponent>(
            parameters,
            Severity.Normal,
            config =>
            {
                config.VisibleStateDuration = visibleStateDuration;
                config.ShowCloseIcon = true;
                config.SnackbarVariant = Variant.Filled;
                config.HideIcon = true;
                config.OnClick = _ =>
                {
                    onClick();
                    return Task.CompletedTask;
                };
            });
    }
}

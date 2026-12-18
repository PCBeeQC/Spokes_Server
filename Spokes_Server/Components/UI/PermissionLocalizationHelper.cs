using Microsoft.Extensions.Localization;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services.UI;
using Spokes_Server.Resources;

namespace Spokes_Server.Components.UI;

/// <summary>
/// Provides localized permission descriptions using AppResources for base/Family permissions,
/// delegating module-contributed permissions to IPermissionCatalogService and AppLabelService.
/// </summary>
public static class PermissionLocalizationHelper
{
    public static string GetLocalizedDescription(
        string permission,
        IStringLocalizer<AppResources> loc,
        AppLabelService appLabels,
        IPermissionCatalogService? permissionCatalog = null) => permission switch
    {
        AppPermissions.Admin.ManageUsers => loc["Full admin access to manage user access permissions, roles, and account activation."].Value,
        AppPermissions.Admin.ManageSettings => loc["Access to system-wide settings and configurations."].Value,
        AppPermissions.Chat.Use => string.Format(loc["Allows using the {0} chat."].Value, appLabels.Team.ToLower()),
        AppPermissions.Chat.CreateChannels => loc["Allows creating new chat channels in any silo you belong to. Silo managers always have this in silos they manage."].Value,
        AppPermissions.Chat.ViewArchive => loc["Allows viewing archived chat channels in silos you belong to. Silo managers always have this in silos they manage."].Value,
        AppPermissions.Chat.Moderator => loc["Allows moderating chat channels across all accessible silos (deleting reported messages, moderating polls and voice rooms, and suspending accounts)."].Value,
        AppPermissions.Chat.ViewInviteLinks => loc["Allows viewing and copying active guest invite links on accessible voice channels. Silo managers always have this in silos they manage."].Value,
        AppPermissions.Chat.CreateInviteLinks => loc["Allows creating and revoking your own guest invite links on accessible voice channels. Silo managers always have this in silos they manage."].Value,
        AppPermissions.Chat.ManageWebhooks => loc["Allows creating and managing incoming webhooks and inviting enabled bots on channels you manage. Silo managers always have this in silos they manage."].Value,
        AppPermissions.Silos.Request => loc["Allows requesting new silos for administrator approval."].Value,
        AppPermissions.Silos.Create => loc["Allows creating new silos directly and becoming their manager."].Value,
        AppPermissions.Silos.ManageAll => string.Format(loc["Allows managing, editing, deleting, approving requests, and managing channels for all silos on the {0}."].Value, appLabels.Company.ToLower()),
        AppPermissions.Albums.View => loc["Allows viewing and interacting with albums."].Value,
        AppPermissions.Meetings.View => loc["Allows viewing Meetings in navigation, seeing and joining active meetings, and copying their guest invite links."].Value,
        AppPermissions.Meetings.Create => loc["Allows creating temporary standalone meetings and managing meetings you host."].Value,
        AppPermissions.Meetings.Manage => string.Format(loc["Allows managing, locking, ending, and revoking links for any standalone meeting on the {0}."].Value, appLabels.Company.ToLower()),
        AppPermissions.Calendar.View => loc["Allows accessing the calendar."].Value,
        _ => permissionCatalog?.GetDescription(permission) ?? loc["Unknown permission."].Value
    };
}

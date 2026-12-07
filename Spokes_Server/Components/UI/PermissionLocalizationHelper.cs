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
        AppPermissions.Chat.CreateChannels => loc["Allows creating new chat channels."].Value,
        AppPermissions.Chat.ViewArchive => loc["Allows viewing archived chat channels."].Value,
        AppPermissions.Chat.EditAllPublicChannels => loc["Allows editing all public channels, even if not the creator."].Value,
        AppPermissions.Chat.Moderator => loc["Allows moderating chat channels (e.g. deleting reported messages and managing voice channel invite links)."].Value,
        AppPermissions.Chat.ViewInviteLinks => loc["Allows viewing and copying active guest invite links on accessible voice channels."].Value,
        AppPermissions.Chat.CreateInviteLinks => loc["Allows creating and revoking your own guest invite links on accessible voice channels."].Value,
        AppPermissions.Albums.View => loc["Allows viewing and interacting with albums."].Value,
        AppPermissions.Meetings.View => loc["Allows viewing Meetings in navigation, seeing and joining active meetings, and copying their guest invite links."].Value,
        AppPermissions.Meetings.Create => loc["Allows creating temporary standalone meetings and managing meetings you host."].Value,
        AppPermissions.Meetings.Manage => string.Format(loc["Allows managing, locking, ending, and revoking links for any standalone meeting on the {0}."].Value, appLabels.Company.ToLower()),
        AppPermissions.Calendar.View => loc["Allows accessing the calendar."].Value,
        _ => permissionCatalog?.GetDescription(permission) ?? loc["Unknown permission."].Value
    };
}

using System.Collections.Generic;
using Spokes_Server.Core.Models.Core;

namespace Spokes_Server.Core.Constants;

public static class DefaultPermissionGroups
{
    public static List<PermissionGroup> GetFriendDefaults() =>
    [
        new PermissionGroup
        {
            Id = "friend_member",
            Name = "Member",
            Permissions =
            [
                AppPermissions.Chat.Use,
                AppPermissions.Chat.ViewInviteLinks,
                AppPermissions.Chat.CreateInviteLinks,
                AppPermissions.Calendar.View,
                AppPermissions.Albums.View,
                AppPermissions.Meetings.View,
                AppPermissions.Meetings.Create
            ]
        },
        new PermissionGroup
        {
            Id = "friend_admin",
            Name = "Administrator",
            Permissions =
            [
                AppPermissions.Chat.Use,
                AppPermissions.Calendar.View,
                AppPermissions.Albums.View,
                AppPermissions.Meetings.View,
                AppPermissions.Meetings.Create,
                AppPermissions.Meetings.Manage,
                AppPermissions.Chat.CreateChannels,
                AppPermissions.Chat.ViewArchive,
                AppPermissions.Chat.EditAllPublicChannels,
                AppPermissions.Chat.Moderator,
                AppPermissions.Chat.ViewInviteLinks,
                AppPermissions.Chat.CreateInviteLinks
            ]
        }
    ];
}

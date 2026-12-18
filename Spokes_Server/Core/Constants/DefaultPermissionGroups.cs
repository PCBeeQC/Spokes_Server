using System;
using System.Collections.Generic;
using System.Linq;
using Spokes_Server.Core.Models.Core;

namespace Spokes_Server.Core.Constants;

public static class DefaultPermissionGroups
{
    /// <summary>
    /// Repairs legacy/corrupt permission group lists so every entry has a non-empty unique Id
    /// and exact duplicate entries (same Id, name, and permissions) are deduplicated.
    /// Returns true if the list was modified.
    /// </summary>
    public static bool NormalizePermissionGroups(List<PermissionGroup>? groups)
    {
        if (groups == null || groups.Count == 0)
        {
            return false;
        }

        bool changed = false;
        var seenById = new Dictionary<string, PermissionGroup>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            if (group == null)
            {
                groups.RemoveAt(i);
                i--;
                changed = true;
                continue;
            }

            if (group.Permissions == null)
            {
                group.Permissions = [];
                changed = true;
            }

            if (string.IsNullOrWhiteSpace(group.Id))
            {
                group.Id = Guid.NewGuid().ToString();
                changed = true;
            }

            if (seenById.TryGetValue(group.Id, out var existing))
            {
                bool sameName = string.Equals(existing.Name?.Trim(), group.Name?.Trim(), StringComparison.OrdinalIgnoreCase);
                var existingPerms = new HashSet<string>(existing.Permissions ?? [], StringComparer.OrdinalIgnoreCase);
                var currentPerms = new HashSet<string>(group.Permissions, StringComparer.OrdinalIgnoreCase);
                bool samePerms = existingPerms.SetEquals(currentPerms);

                if (sameName && samePerms)
                {
                    groups.RemoveAt(i);
                    i--;
                    changed = true;
                    continue;
                }

                // Distinct group colliding on an existing Id: preserve it under a fresh unique Id
                group.Id = Guid.NewGuid().ToString();
                changed = true;
            }

            seenById[group.Id] = group;
        }

        return changed;
    }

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
                AppPermissions.Meetings.Create,
                AppPermissions.Silos.Request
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
                AppPermissions.Chat.Moderator,
                AppPermissions.Chat.ViewInviteLinks,
                AppPermissions.Chat.CreateInviteLinks,
                AppPermissions.Silos.Request,
                AppPermissions.Silos.Create,
                AppPermissions.Silos.ManageAll
            ]
        }
    ];
}

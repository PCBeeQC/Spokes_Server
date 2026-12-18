using System;
using System.Collections.Generic;
using Spokes_Server.Core.Models.Core;

namespace Spokes_Server.Core.Constants;

/// <summary>
/// Server-wide optional features toggleable in Admin Settings -> Features.
/// </summary>
public enum ServerFeature
{
    Calendar,
    Albums,
    Meetings,
    ChatInviteLinks,
    BotsAndIntegrations,
    ArrivalCheckIns
}

public static class AppPermissions
{
    public static class Admin
    {
        public const string RoleName = "Admin";
        public const string PolicyName = "AdminAccess";
        public const string ManageUsers = "Admin.ManageUsers";
        public const string ManageSettings = "Admin.ManageSettings";
    }

    public static class Chat
    {
        public const string Use = "Chat.Use";
        public const string CreateChannels = "Chat.CreateChannels";
        public const string ViewArchive = "Chat.ViewArchive";
        public const string Moderator = "Chat.Moderator";
        public const string ViewInviteLinks = "Chat.ViewInviteLinks";
        public const string CreateInviteLinks = "Chat.CreateInviteLinks";
        public const string ManageWebhooks = "Chat.ManageWebhooks";
    }

    public static class Albums
    {
        public const string View = "Albums.View";
    }

    public static class Meetings
    {
        public const string View = "Meetings.View";
        public const string Create = "Meetings.Create";
        public const string Manage = "Meetings.Manage";
    }

    public static class Calendar
    {
        public const string View = "Calendar.View";
    }

    public static class Silos
    {
        public const string Create = "Silos.Create";
        public const string Request = "Silos.Request";
        public const string ManageAll = "Silos.ManageAll";
    }

    /// <summary>
    /// Returns all base (Family Edition) permissions grouped by UI category.
    /// Module-specific permissions are contributed via IPermissionCatalogProvider / IPermissionCatalogService.
    /// </summary>
    public static Dictionary<string, List<string>> GetAll() => new()
    {
        ["Admin"] = [Admin.ManageUsers, Admin.ManageSettings],
        ["Silos"] = [Silos.Request, Silos.Create, Silos.ManageAll],
        ["Chat"] = [Chat.Use, Chat.CreateChannels, Chat.ViewArchive, Chat.Moderator, Chat.ViewInviteLinks, Chat.CreateInviteLinks, Chat.ManageWebhooks],
        ["Albums"] = [Albums.View],
        ["Meetings"] = [Meetings.View, Meetings.Create, Meetings.Manage],
        ["Calendar"] = [Calendar.View]
    };

    /// <summary>
    /// Gets a user-friendly description for the specified base permission.
    /// </summary>
    public static string GetDescription(string permission) => permission switch
    {
        Admin.ManageUsers => "Full admin access to manage user access permissions, roles, and account activation.",
        Admin.ManageSettings => "Access to system-wide settings and configurations.",
        Chat.Use => "Allows using the team chat.",
        Chat.CreateChannels => "Allows creating new chat channels in any silo you belong to. Silo managers always have this in silos they manage.",
        Chat.ViewArchive => "Allows viewing archived chat channels in silos you belong to. Silo managers always have this in silos they manage.",
        Chat.Moderator => "Allows moderating chat channels across all accessible silos (deleting reported messages, moderating polls and voice rooms, and suspending accounts).",
        Chat.ViewInviteLinks => "Allows viewing and copying active guest invite links on accessible voice channels. Silo managers always have this in silos they manage.",
        Chat.CreateInviteLinks => "Allows creating and revoking your own guest invite links on accessible voice channels. Silo managers always have this in silos they manage.",
        Chat.ManageWebhooks => "Allows creating and managing incoming webhooks and inviting enabled bots on channels you manage. Silo managers always have this in silos they manage.",
        Albums.View => "Allows viewing and interacting with albums.",
        Meetings.View => "Allows viewing Meetings in navigation, seeing and joining active meetings, and copying their guest invite links.",
        Meetings.Create => "Allows creating temporary standalone meetings and managing meetings you host.",
        Meetings.Manage => "Allows managing, locking, ending, and revoking links for any standalone meeting on the server.",
        Calendar.View => "Allows accessing the calendar.",
        Silos.Request => "Allows requesting new silos for administrator approval.",
        Silos.Create => "Allows creating new silos directly and becoming their manager.",
        Silos.ManageAll => "Allows managing, editing, deleting, approving requests, and managing channels for all silos on the server.",
        _ => "Unknown permission."
    };

    /// <summary>
    /// Returns true strictly for read-only/view base permissions permitted while an account is suspended ("Read-Only Mode").
    /// </summary>
    public static bool IsReadOnlyAllowed(string? permission) => permission switch
    {
        Chat.Use => true,
        Chat.ViewArchive => true,
        Albums.View => true,
        Calendar.View => true,
        _ => false
    };

    /// <summary>
    /// Maps a permission key to its owning optional server feature, or <c>null</c> for always-on core permissions.
    /// </summary>
    public static ServerFeature? GetRequiredFeature(string? permission) => permission switch
    {
        Calendar.View => ServerFeature.Calendar,
        Albums.View => ServerFeature.Albums,
        Meetings.View or Meetings.Create or Meetings.Manage => ServerFeature.Meetings,
        Chat.ViewInviteLinks or Chat.CreateInviteLinks => ServerFeature.ChatInviteLinks,
        Chat.ManageWebhooks => ServerFeature.BotsAndIntegrations,
        _ => null
    };

    /// <summary>
    /// Maps a permission UI category key to its owning optional server feature, or <c>null</c> for always-on categories.
    /// </summary>
    public static ServerFeature? GetCategoryRequiredFeature(string? categoryKey)
    {
        if (string.IsNullOrWhiteSpace(categoryKey)) return null;
        if (string.Equals(categoryKey, "Calendar", StringComparison.OrdinalIgnoreCase)) return ServerFeature.Calendar;
        if (string.Equals(categoryKey, "Albums", StringComparison.OrdinalIgnoreCase)) return ServerFeature.Albums;
        if (string.Equals(categoryKey, "Meetings", StringComparison.OrdinalIgnoreCase)) return ServerFeature.Meetings;
        return null;
    }

    public static bool IsPermissionFeatureEnabled(string? permission, CompanyProfile? profile)
    {
        var required = GetRequiredFeature(permission);
        return !required.HasValue || profile == null || profile.IsFeatureEnabled(required.Value);
    }

    public static bool IsCategoryFeatureEnabled(string? categoryKey, CompanyProfile? profile)
    {
        var required = GetCategoryRequiredFeature(categoryKey);
        return !required.HasValue || profile == null || profile.IsFeatureEnabled(required.Value);
    }
}

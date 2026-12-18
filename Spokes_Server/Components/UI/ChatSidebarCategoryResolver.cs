using MudBlazor;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;

namespace Spokes_Server.Components.UI;

public enum ChatSidebarAddAction
{
    None,
    NewTeamChannel,
    NewDirectMessage
}

public sealed record ChatSidebarSectionSpec(
    string HeaderPaddingClass,
    string VoiceDividerMarginClass,
    bool UppercaseHeader,
    Color IconColor,
    string DefaultIcon,
    bool IsDirect,
    bool IsArchive,
    ChatSidebarAddAction AddAction,
    bool EmphasizedHeader = false);

/// <summary>
/// Single source of truth for ChatSidebar category classification, ordering, visibility,
/// and per-section presentation metadata across all 7 system and custom buckets.
/// </summary>
public static class ChatSidebarCategoryResolver
{
    public const string PublicCategoryId = SidebarOrderHelper.PublicCategoryId;
    public const string ProjectsCategoryId = SidebarOrderHelper.ProjectsCategoryId;
    public const string TeamsCategoryId = SidebarOrderHelper.TeamsCategoryId;
    public const string GroupsCategoryId = SidebarOrderHelper.GroupsCategoryId;
    public const string DirectCategoryId = SidebarOrderHelper.DirectCategoryId;
    public const string ArchiveCategoryId = SidebarOrderHelper.ArchiveCategoryId;

    private static readonly ChatSidebarSectionSpec PublicSpec = new(
        HeaderPaddingClass: "pt-2",
        VoiceDividerMarginClass: "mt-1 mb-1",
        UppercaseHeader: false,
        IconColor: Color.Default,
        DefaultIcon: Icons.Material.Filled.Public,
        IsDirect: false,
        IsArchive: false,
        AddAction: ChatSidebarAddAction.None);

    private static readonly ChatSidebarSectionSpec ProjectsSpec = new(
        HeaderPaddingClass: "pt-3",
        VoiceDividerMarginClass: "mt-2 mb-1",
        UppercaseHeader: false,
        IconColor: Color.Primary,
        DefaultIcon: Icons.Material.Filled.Folder,
        IsDirect: false,
        IsArchive: false,
        AddAction: ChatSidebarAddAction.None);

    private static readonly ChatSidebarSectionSpec TeamsSpec = new(
        HeaderPaddingClass: "pt-3",
        VoiceDividerMarginClass: "mt-2 mb-1",
        UppercaseHeader: true,
        IconColor: Color.Secondary,
        DefaultIcon: Icons.Material.Filled.Groups,
        IsDirect: false,
        IsArchive: false,
        AddAction: ChatSidebarAddAction.NewTeamChannel);

    private static readonly ChatSidebarSectionSpec GroupsSpec = new(
        HeaderPaddingClass: "pt-3",
        VoiceDividerMarginClass: "mt-2 mb-1",
        UppercaseHeader: false,
        IconColor: Color.Tertiary,
        DefaultIcon: Icons.Material.Filled.Group,
        IsDirect: false,
        IsArchive: false,
        AddAction: ChatSidebarAddAction.NewDirectMessage,
        EmphasizedHeader: true);

    private static readonly ChatSidebarSectionSpec DirectSpec = new(
        HeaderPaddingClass: "pt-3",
        VoiceDividerMarginClass: "mt-2 mb-1",
        UppercaseHeader: false,
        IconColor: Color.Default,
        DefaultIcon: Icons.Material.Filled.Person,
        IsDirect: true,
        IsArchive: false,
        AddAction: ChatSidebarAddAction.NewDirectMessage,
        EmphasizedHeader: true);

    private static readonly ChatSidebarSectionSpec ArchiveSpec = new(
        HeaderPaddingClass: "pt-3",
        VoiceDividerMarginClass: "mt-2 mb-1",
        UppercaseHeader: false,
        IconColor: Color.Default,
        DefaultIcon: Icons.Material.Filled.Archive,
        IsDirect: false,
        IsArchive: true,
        AddAction: ChatSidebarAddAction.None);

    private static readonly ChatSidebarSectionSpec CustomSpec = new(
        HeaderPaddingClass: "pt-2",
        VoiceDividerMarginClass: "mt-1 mb-1",
        UppercaseHeader: true,
        IconColor: Color.Default,
        DefaultIcon: Icons.Material.Filled.ChatBubbleOutline,
        IsDirect: false,
        IsArchive: false,
        AddAction: ChatSidebarAddAction.None);

    public static ChatSidebarSectionSpec GetSectionSpec(ChatCategory cat) => cat.Id switch
    {
        PublicCategoryId => PublicSpec,
        _ when cat.IsSiloDefault => PublicSpec,
        ProjectsCategoryId => ProjectsSpec,
        TeamsCategoryId => TeamsSpec,
        GroupsCategoryId => GroupsSpec,
        DirectCategoryId => DirectSpec,
        ArchiveCategoryId => ArchiveSpec,
        _ => CustomSpec
    };

    public static bool MatchesCategory(ChatCategory cat, ChatChannel channel)
    {
        if (cat.Id == ArchiveCategoryId)
        {
            return channel.IsArchived;
        }

        if (channel.IsArchived)
        {
            return false;
        }

        bool matchesSystemSlot = string.IsNullOrEmpty(channel.CategoryId) || channel.CategoryId == cat.Id;

        if (cat.Id == PublicCategoryId || cat.IsSiloDefault)
        {
            if (!channel.IsPublicChannel) return false;
            var catSiloId = SiloConstants.NormalizeSiloId(cat.SiloId);
            var chSiloId = SiloConstants.NormalizeSiloId(channel.SiloId);
            if (!string.Equals(catSiloId, chSiloId, StringComparison.Ordinal)) return false;
            return matchesSystemSlot;
        }

        return cat.Id switch
        {
            ProjectsCategoryId => channel.ChannelType == ChatChannelType.Project && matchesSystemSlot,
            TeamsCategoryId => (channel.ChannelType == ChatChannelType.Team ||
                                (channel.ChannelType == ChatChannelType.General && channel.AllowedTeamIds.Any())) &&
                               matchesSystemSlot,
            GroupsCategoryId => (channel.ChannelType == ChatChannelType.Group ||
                                 (channel.ChannelType == ChatChannelType.Direct && channel.ParticipantIds.Count > 2) ||
                                 (channel.ChannelType == ChatChannelType.General && channel.ParticipantIds.Any() && !channel.AllowedTeamIds.Any())) &&
                                matchesSystemSlot,
            DirectCategoryId => channel.ChannelType == ChatChannelType.Direct &&
                                channel.ParticipantIds.Count <= 2 &&
                                channel.ParticipantIds.Any() &&
                                matchesSystemSlot,
            _ when !cat.IsSystem => channel.CategoryId == cat.Id,
            _ => false
        };
    }

    public static List<ChatChannel> GetChannelsForCategory(
        ChatCategory cat,
        IEnumerable<ChatChannel> filteredChannels,
        IEnumerable<ChatChannel> archivedChannels,
        Func<ChatChannel, int> getChannelOrder,
        Func<ChatChannel, DateTime> getDirectChannelRecency)
    {
        if (cat.Id == ArchiveCategoryId)
        {
            return archivedChannels.ToList();
        }

        if (cat.IsSystem && !cat.IsSiloDefault &&
            cat.Id is not (PublicCategoryId or ProjectsCategoryId or TeamsCategoryId or GroupsCategoryId or DirectCategoryId))
        {
            return [];
        }

        var matching = filteredChannels.Where(c => MatchesCategory(cat, c));

        return cat.Id == DirectCategoryId
            ? matching.OrderBy(c => c.IsVoiceChannel ? 1 : 0).ThenByDescending(getDirectChannelRecency).ToList()
            : matching.OrderBy(c => c.IsVoiceChannel ? 1 : 0).ThenBy(getChannelOrder).ToList();
    }

    public static bool IsCategoryVisible(
        ChatCategory cat,
        IEnumerable<ChatChannel> filteredChannels,
        IEnumerable<ChatChannel> archivedChannels,
        bool isFriendEdition,
        bool canCreateTeamChannel,
        bool canViewArchive)
    {
        if (cat.Id == PublicCategoryId || cat.IsSiloDefault)
        {
            return filteredChannels.Any(c => MatchesCategory(cat, c));
        }

        return cat.Id switch
        {
            ProjectsCategoryId => !isFriendEdition && filteredChannels.Any(c => MatchesCategory(cat, c)),
            TeamsCategoryId => canCreateTeamChannel || filteredChannels.Any(c => MatchesCategory(cat, c)),
            GroupsCategoryId => filteredChannels.Any(c => MatchesCategory(cat, c)),
            DirectCategoryId => true,
            ArchiveCategoryId => canViewArchive && archivedChannels.Any(),
            _ when !cat.IsSystem => filteredChannels.Any(c => MatchesCategory(cat, c)),
            _ => false
        };
    }

    /// <summary>
    /// Maps a reordered subset of categories onto the sorted existing DisplayOrder slots of the original list
    /// (with strictly monotonic tie-breaking and sys_archive pinned at 10000) so reordering a single silo's
    /// categories never collides with or overwrites global system categories or other silos.
    /// </summary>
    public static Dictionary<string, int> BuildSlotPreservingCategoryOrders(
        IReadOnlyList<ChatCategory> originalOrder,
        IReadOnlyList<ChatCategory> reordered) =>
        SidebarOrderHelper.BuildSlotPreservingCategoryOrders(originalOrder, reordered);
}

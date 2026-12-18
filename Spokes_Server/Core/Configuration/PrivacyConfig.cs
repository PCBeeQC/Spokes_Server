namespace Spokes_Server.Core.Configuration;

public enum PrivacyPreset
{
    /// <summary>Cross-Silo Everything (Default): Channels stay per-silo; DMs, directory, calendar, and shared events/polls/albums work across silos.</summary>
    Open = 0,
    /// <summary>Isolated Silos: Each silo acts as a standalone community for channels, DMs, directory, calendar, and shared events/polls/albums.</summary>
    SiloIsolated = 1,
    /// <summary>Isolated Silos + Exact Lookup: Silos stay isolated, but members can connect across silos by searching exact email or full name.</summary>
    SiloAndExactDiscovery = 2,
    /// <summary>Legacy preset retained for backward-compatible JSON deserialization.</summary>
    PrivateContactsOnly = 3,
    /// <summary>Legacy preset retained for backward-compatible JSON deserialization.</summary>
    StealthSupportOnly = 4,
    /// <summary>Legacy preset retained for backward-compatible JSON deserialization.</summary>
    SiloWithCrossDm = 5,
    Custom = 99
}

public enum NetworkScope
{
    All = 0,
    SameSilo = 1,
    ContactsOnly = 2,
    None = 3
}

public enum UserDiscoveryMethod
{
    OpenSearch = 0,
    ExactEmailOnly = 1,
    ExactEmailOrUsername = 2,
    None = 3
}

public enum AdminVisibilityMode
{
    AllAdmins = 0,
    DesignatedAdminsOnly = 1,
    None = 2
}

public enum PublicChannelPolicy
{
    Allowed = 0,
    AnnouncementOnly = 1,
    Disabled = 2
}

public enum AnnouncementReactionMode
{
    Allowed = 0,
    CountOnly = 1,
    Disabled = 2
}

public class PrivacyConfig
{
    public PrivacyPreset Preset { get; set; } = PrivacyPreset.Open;
    public NetworkScope BaseScope { get; set; } = NetworkScope.All;
    public UserDiscoveryMethod DiscoveryMethod { get; set; } = UserDiscoveryMethod.OpenSearch;
    public AdminVisibilityMode AdminVisibility { get; set; } = AdminVisibilityMode.AllAdmins;
    public List<string> DesignatedAdminIds { get; set; } = [];
    public bool AllowDirectoryBrowsing { get; set; } = true;
    public bool AllowNonAdminsCompanyWideCalendar { get; set; } = true;
    public bool AllowCrossSiloCalendarAllMembers { get; set; } = false;
    public bool AllowCrossSiloSharedContent { get; set; } = true;

    public PublicChannelPolicy PublicChannels { get; set; } = PublicChannelPolicy.Allowed;
    public AnnouncementReactionMode AnnouncementReactions { get; set; } = AnnouncementReactionMode.Allowed;
    public bool HidePublicChannelMemberList { get; set; } = false;
    public bool RestrictAlbumAudienceVisibility { get; set; } = false;

    public bool HasNonDefaultAdvancedSettings() =>
        PublicChannels != PublicChannelPolicy.Allowed ||
        AnnouncementReactions != AnnouncementReactionMode.Allowed ||
        HidePublicChannelMemberList ||
        RestrictAlbumAudienceVisibility;

    public PrivacyPreset DetectMatchingPreset()
    {
        if (HasNonDefaultAdvancedSettings() ||
            AdminVisibility != AdminVisibilityMode.AllAdmins ||
            !AllowDirectoryBrowsing ||
            !AllowNonAdminsCompanyWideCalendar)
        {
            return PrivacyPreset.Custom;
        }

        if (BaseScope == NetworkScope.All &&
            !AllowCrossSiloCalendarAllMembers &&
            AllowCrossSiloSharedContent)
        {
            return PrivacyPreset.Open;
        }

        if (BaseScope == NetworkScope.SameSilo &&
            !AllowCrossSiloCalendarAllMembers &&
            !AllowCrossSiloSharedContent)
        {
            if (DiscoveryMethod == UserDiscoveryMethod.None)
            {
                return PrivacyPreset.SiloIsolated;
            }

            if (DiscoveryMethod == UserDiscoveryMethod.ExactEmailOrUsername)
            {
                return PrivacyPreset.SiloAndExactDiscovery;
            }
        }

        return PrivacyPreset.Custom;
    }

    public void SyncPresetFromCurrentSettings()
    {
        Preset = DetectMatchingPreset();
    }

    public void ApplyPreset(PrivacyPreset preset)
    {
        Preset = preset;
        switch (preset)
        {
            case PrivacyPreset.Open:
                BaseScope = NetworkScope.All;
                DiscoveryMethod = UserDiscoveryMethod.OpenSearch;
                AdminVisibility = AdminVisibilityMode.AllAdmins;
                AllowDirectoryBrowsing = true;
                AllowNonAdminsCompanyWideCalendar = true;
                AllowCrossSiloCalendarAllMembers = false;
                AllowCrossSiloSharedContent = true;
                PublicChannels = PublicChannelPolicy.Allowed;
                AnnouncementReactions = AnnouncementReactionMode.Allowed;
                HidePublicChannelMemberList = false;
                RestrictAlbumAudienceVisibility = false;
                break;

            case PrivacyPreset.SiloIsolated:
                BaseScope = NetworkScope.SameSilo;
                DiscoveryMethod = UserDiscoveryMethod.None;
                AdminVisibility = AdminVisibilityMode.AllAdmins;
                AllowDirectoryBrowsing = true;
                AllowNonAdminsCompanyWideCalendar = true;
                AllowCrossSiloCalendarAllMembers = false;
                AllowCrossSiloSharedContent = false;
                PublicChannels = PublicChannelPolicy.Allowed;
                AnnouncementReactions = AnnouncementReactionMode.Allowed;
                HidePublicChannelMemberList = false;
                RestrictAlbumAudienceVisibility = false;
                break;

            case PrivacyPreset.SiloAndExactDiscovery:
                BaseScope = NetworkScope.SameSilo;
                DiscoveryMethod = UserDiscoveryMethod.ExactEmailOrUsername;
                AdminVisibility = AdminVisibilityMode.AllAdmins;
                AllowDirectoryBrowsing = true;
                AllowNonAdminsCompanyWideCalendar = true;
                AllowCrossSiloCalendarAllMembers = false;
                AllowCrossSiloSharedContent = false;
                PublicChannels = PublicChannelPolicy.Allowed;
                AnnouncementReactions = AnnouncementReactionMode.Allowed;
                HidePublicChannelMemberList = false;
                RestrictAlbumAudienceVisibility = false;
                break;

            case PrivacyPreset.SiloWithCrossDm:
                BaseScope = NetworkScope.All;
                DiscoveryMethod = UserDiscoveryMethod.OpenSearch;
                AdminVisibility = AdminVisibilityMode.AllAdmins;
                AllowDirectoryBrowsing = true;
                AllowNonAdminsCompanyWideCalendar = true;
                AllowCrossSiloCalendarAllMembers = false;
                AllowCrossSiloSharedContent = true;
                PublicChannels = PublicChannelPolicy.Allowed;
                AnnouncementReactions = AnnouncementReactionMode.Allowed;
                HidePublicChannelMemberList = false;
                RestrictAlbumAudienceVisibility = false;
                break;

            case PrivacyPreset.PrivateContactsOnly:
                BaseScope = NetworkScope.ContactsOnly;
                DiscoveryMethod = UserDiscoveryMethod.ExactEmailOrUsername;
                AdminVisibility = AdminVisibilityMode.DesignatedAdminsOnly;
                AllowDirectoryBrowsing = false;
                AllowNonAdminsCompanyWideCalendar = false;
                AllowCrossSiloCalendarAllMembers = false;
                AllowCrossSiloSharedContent = false;
                PublicChannels = PublicChannelPolicy.Disabled;
                AnnouncementReactions = AnnouncementReactionMode.Disabled;
                HidePublicChannelMemberList = true;
                RestrictAlbumAudienceVisibility = true;
                break;

            case PrivacyPreset.StealthSupportOnly:
                BaseScope = NetworkScope.None;
                DiscoveryMethod = UserDiscoveryMethod.None;
                AdminVisibility = AdminVisibilityMode.DesignatedAdminsOnly;
                AllowDirectoryBrowsing = false;
                AllowNonAdminsCompanyWideCalendar = false;
                AllowCrossSiloCalendarAllMembers = false;
                AllowCrossSiloSharedContent = false;
                PublicChannels = PublicChannelPolicy.AnnouncementOnly;
                AnnouncementReactions = AnnouncementReactionMode.Disabled;
                HidePublicChannelMemberList = true;
                RestrictAlbumAudienceVisibility = true;
                break;

            case PrivacyPreset.Custom:
                // Retain current individual settings
                break;
        }
    }
}

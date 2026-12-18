namespace Spokes_Server.Core.Models.Core;

using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json.Serialization;
using Spokes_Server.Core.Configuration;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Models.HR;

public class CompanyProfile : IDataEntity
{
    public string Id { get; set; } = "GlobalProfile";

    // Application Edition (always "Family" in standalone Spokes_Server; toggleable when optional edition modules are installed)
    [JsonConverter(typeof(LegacyEditionConverter))]
    public string Edition { get; set; } = "Family";

    // Server-wide preferred date display format
    public string DateFormat { get; set; } = "yyyy-MM-dd";

    [JsonIgnore]
    public bool IsFamilyEdition => string.Equals(Edition, "Family", StringComparison.OrdinalIgnoreCase);

    // Core & Family Domain Configurations
    public BrandingConfig Branding { get; set; } = new();
    public ContactConfig Contact { get; set; } = new();
    public ChatConfig Chat { get; set; } = new();
    public PushConfig Push { get; set; } = new();
    private BackupConfig _backup = new();
    public BackupConfig Backup { get => _backup ??= new(); set => _backup = value ?? new(); }
    public LicensingConfig Licensing { get; set; } = new();
    public StorageConfig Storage { get; set; } = new();
    public AuthConfig Auth { get; set; } = new();
    public PrivacyConfig Privacy { get; set; } = new();
    private CalendarConfig _calendar = new();
    public CalendarConfig Calendar { get => _calendar ??= new(); set => _calendar = value ?? new(); }
    private AlbumConfig _albums = new();
    public AlbumConfig Albums { get => _albums ??= new(); set => _albums = value ?? new(); }
    private MeetingConfig _meetings = new();
    public MeetingConfig Meetings { get => _meetings ??= new(); set => _meetings = value ?? new(); }
    private ExternalShareConfig _externalShare = new();
    public ExternalShareConfig ExternalShare { get => _externalShare ??= new(); set => _externalShare = value ?? new(); }
    private IntegrationsConfig _integrations = new();
    public IntegrationsConfig Integrations { get => _integrations ??= new(); set => _integrations = value ?? new(); }
    private ArrivalCheckInConfig _arrivalCheckIns = new();
    public ArrivalCheckInConfig ArrivalCheckIns { get => _arrivalCheckIns ??= new(); set => _arrivalCheckIns = value ?? new(); }
    public ModerationSettings Moderation { get; set; } = new();

    [JsonIgnore]
    public bool IsCalendarEnabled => Calendar.Enabled;

    [JsonIgnore]
    public bool IsAlbumsEnabled => Albums.Enabled;

    [JsonIgnore]
    public bool IsMeetingsEnabled => Meetings.Enabled;

    [JsonIgnore]
    public bool IsExternalSharingEnabled => ExternalShare.Enabled;

    [JsonIgnore]
    public bool IsVoiceChannelGuestInvitesEnabled => ExternalShare.Enabled && ExternalShare.AllowGuestVoiceChannelInvites;

    [JsonIgnore]
    public bool IsBotsAndIntegrationsEnabled => Integrations.Enabled;

    [JsonIgnore]
    public bool IsArrivalCheckInsEnabled => ArrivalCheckIns.Enabled;

    public bool IsFeatureEnabled(Spokes_Server.Core.Constants.ServerFeature feature) => feature switch
    {
        Spokes_Server.Core.Constants.ServerFeature.Calendar => IsCalendarEnabled,
        Spokes_Server.Core.Constants.ServerFeature.Albums => IsAlbumsEnabled,
        Spokes_Server.Core.Constants.ServerFeature.Meetings => IsMeetingsEnabled,
        Spokes_Server.Core.Constants.ServerFeature.ChatInviteLinks => IsVoiceChannelGuestInvitesEnabled,
        Spokes_Server.Core.Constants.ServerFeature.BotsAndIntegrations => IsBotsAndIntegrationsEnabled,
        Spokes_Server.Core.Constants.ServerFeature.ArrivalCheckIns => IsArrivalCheckInsEnabled,
        _ => true
    };

    // Branding accessors (delegated to BrandingConfig)
    public string CompanyName { get => Branding.CompanyName; set => Branding.CompanyName = value; }
    public string LogoBase64 { get => Branding.LogoBase64; set => Branding.LogoBase64 = value; }
    public string IconBase64 { get => Branding.IconBase64; set => Branding.IconBase64 = value; }
    public int LogoVersion { get => Branding.LogoVersion; set => Branding.LogoVersion = value; }
    public int IconVersion { get => Branding.IconVersion; set => Branding.IconVersion = value; }
    public string PrimaryColor { get => Branding.PrimaryColor; set => Branding.PrimaryColor = value; }
    public string SecondaryColor { get => Branding.SecondaryColor; set => Branding.SecondaryColor = value; }

    [JsonIgnore]
    public bool HasCustomLogo => Branding.HasCustomLogo;

    [JsonIgnore]
    public bool HasCustomIcon => Branding.HasCustomIcon;

    // Contact accessors (delegated to ContactConfig)
    public string AddressStreet { get => Contact.AddressStreet; set => Contact.AddressStreet = value; }
    public string AddressCity { get => Contact.AddressCity; set => Contact.AddressCity = value; }
    public string AddressZip { get => Contact.AddressZip; set => Contact.AddressZip = value; }
    public string AddressState { get => Contact.AddressState; set => Contact.AddressState = value; }
    public string AddressCountry { get => Contact.AddressCountry; set => Contact.AddressCountry = value; }
    public string PhoneNumber { get => Contact.PhoneNumber; set => Contact.PhoneNumber = value; }
    public string Website { get => Contact.Website; set => Contact.Website = value; }
    public string PrivacyPolicyUrl { get => Contact.PrivacyPolicyUrl; set => Contact.PrivacyPolicyUrl = value; }

    // Chat accessors (delegated to ChatConfig)
    public string DefaultPublicChannelSubscription { get => Chat.DefaultPublicChannelSubscription; set => Chat.DefaultPublicChannelSubscription = value; }
    public string PublicChannelMasterPassword { get => Chat.PublicChannelMasterPassword; set => Chat.PublicChannelMasterPassword = value; }
    public int MaxChatCacheSizeMb { get => Chat.MaxChatCacheSizeMb; set => Chat.MaxChatCacheSizeMb = value; }
    public string GifProvider { get => Chat.GifProvider; set => Chat.GifProvider = value; }
    public string GifApiKey { get => Chat.GifApiKey; set => Chat.GifApiKey = value; }

    // Push accessors (delegated to PushConfig)
    public string VapidPublicKey { get => Push.VapidPublicKey; set => Push.VapidPublicKey = value; }
    public string VapidPrivateKey { get => Push.VapidPrivateKey; set => Push.VapidPrivateKey = value; }
    public string VapidSubject { get => Push.VapidSubject; set => Push.VapidSubject = value; }

    // Backup accessors (delegated to BackupConfig)
    public bool BackupsEnabled { get => Backup.BackupsEnabled; set => Backup.BackupsEnabled = value; }
    public int BackupRetentionCount { get => Backup.BackupRetentionCount; set => Backup.BackupRetentionCount = value; }
    public string BackupTimeLocal { get => Backup.BackupTimeLocal; set => Backup.BackupTimeLocal = value; }
    public bool EncryptBackupsWithMasterPassword { get => Backup.EncryptBackupsWithMasterPassword; set => Backup.EncryptBackupsWithMasterPassword = value; }

    // Licensing accessors (delegated to LicensingConfig)
    public string LicensePayload { get => Licensing.LicensePayload; set => Licensing.LicensePayload = value; }
    public bool SendUsageStatistics { get => Licensing.SendUsageStatistics; set => Licensing.SendUsageStatistics = value; }

    // Storage accessors (delegated to StorageConfig)
    public long MaxFileUploadSizeBytes { get => Storage.MaxFileUploadSizeBytes; set => Storage.MaxFileUploadSizeBytes = value; }

    // Auth accessors (delegated to AuthConfig)
    public bool AutoCreateEmployeeOnFirstLogin { get => Auth.AutoCreateEmployeeOnFirstLogin; set => Auth.AutoCreateEmployeeOnFirstLogin = value; }

    // Privacy accessors (delegated to PrivacyConfig)
    public PrivacyPreset PrivacyPreset { get => Privacy.Preset; set => Privacy.Preset = value; }

    // Default Calendar Category Configuration
    public List<CalendarCategory> CalendarCategories { get; set; } = [];

    // System TimeZone
    public string TimeZoneId { get; set; } = string.Empty;

    // Server Time & NTP Configuration
    public TimeConfig Time { get; set; } = new();

    // Permissions & Roles
    public List<PermissionGroup> PermissionGroups { get; set; } = [];
    public string DefaultPermissionGroupId { get; set; } = string.Empty;

    // Silos: null = legacy/unconfigured (falls back to bootstrapped default silo), "" = explicitly None, non-empty = silo ID
    public string? DefaultSiloId { get; set; }

    public CompanyProfile()
    {
        CalendarCategories = CalendarCategoryDefaults.GetSystemDefaults();
    }

    public static string? ExtractDomainFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var trimmed = url.Trim();
        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            trimmed = "https://" + trimmed;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
        {
            return null;
        }

        var host = uri.Host.Trim().TrimEnd('.').ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal) && host.Length > 4)
        {
            host = host[4..];
        }

        if (!host.Contains('.') ||
            string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            IPAddress.TryParse(host, out _))
        {
            return null;
        }

        return host;
    }

    public static string? ExtractDomainFromEmail(string? emailOrDomain)
    {
        if (string.IsNullOrWhiteSpace(emailOrDomain)) return null;
        var trimmed = emailOrDomain.Trim();
        var atIndex = trimmed.LastIndexOf('@');
        var domain = (atIndex >= 0 ? trimmed[(atIndex + 1)..] : trimmed).Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(domain) || !domain.Contains('.') || domain.Contains(' '))
        {
            return null;
        }

        return domain;
    }
}

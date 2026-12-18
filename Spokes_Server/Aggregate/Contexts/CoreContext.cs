namespace Spokes_Server.Aggregate.Contexts;

using System.Threading.Tasks;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Modules;

public class CoreContext : ISpokesDataContext
{
    public virtual CompanyProfileRepository CompanyProfile { get; }
    public virtual OpenIdAccountRepository OpenIdAccounts { get; }
    public virtual ServerConfigRepository ServerConfigs { get; }
    public virtual SystemConfigRepository SystemConfigs { get; }
    public virtual DeviceSessionRepository DeviceSessions { get; }
    public virtual DemoConfigRepository DemoConfigs { get; }
    public virtual ExternalShareLinkRepository ExternalShareLinks { get; }
    public virtual ExternalGuestSessionRepository ExternalGuestSessions { get; }
    public virtual SiloRepository Silos { get; }
    public virtual SiloInviteLinkRepository SiloInviteLinks { get; }
    public virtual SiloJoinRequestRepository SiloJoinRequests { get; }
    public virtual SiloCreationRequestRepository SiloCreationRequests { get; }

    protected CoreContext()
    {
        CompanyProfile = null!;
        OpenIdAccounts = null!;
        ServerConfigs = null!;
        SystemConfigs = null!;
        DeviceSessions = null!;
        DemoConfigs = null!;
        ExternalShareLinks = null!;
        ExternalGuestSessions = null!;
        Silos = null!;
        SiloInviteLinks = null!;
        SiloJoinRequests = null!;
        SiloCreationRequests = null!;
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public CoreContext(
        CompanyProfileRepository companyProfile,
        OpenIdAccountRepository openIdAccounts,
        ServerConfigRepository serverConfigs,
        SystemConfigRepository systemConfigs,
        DeviceSessionRepository deviceSessions,
        DemoConfigRepository demoConfigs,
        ExternalShareLinkRepository? externalShareLinks = null,
        ExternalGuestSessionRepository? externalGuestSessions = null,
        SiloRepository? silos = null,
        SiloInviteLinkRepository? siloInviteLinks = null,
        SiloJoinRequestRepository? siloJoinRequests = null,
        SiloCreationRequestRepository? siloCreationRequests = null)
    {
        CompanyProfile = companyProfile;
        OpenIdAccounts = openIdAccounts;
        ServerConfigs = serverConfigs;
        SystemConfigs = systemConfigs;
        DeviceSessions = deviceSessions;
        DemoConfigs = demoConfigs;
        ExternalShareLinks = externalShareLinks!;
        ExternalGuestSessions = externalGuestSessions!;
        Silos = silos!;
        SiloInviteLinks = siloInviteLinks!;
        SiloJoinRequests = siloJoinRequests!;
        SiloCreationRequests = siloCreationRequests!;
    }

    public virtual BrandingConfig GetBranding() => CompanyProfile?.GetBranding() ?? new BrandingConfig();
    public virtual ContactConfig GetContact() => CompanyProfile?.GetContact() ?? new ContactConfig();
    public virtual BackupConfig GetBackup() => CompanyProfile?.GetBackup() ?? new BackupConfig();
    public virtual LicensingConfig GetLicensing() => CompanyProfile?.GetLicensing() ?? new LicensingConfig();
    public virtual StorageConfig GetStorage() => CompanyProfile?.GetStorage() ?? new StorageConfig();
    public virtual AuthConfig GetAuth() => CompanyProfile?.GetAuth() ?? new AuthConfig();
    public virtual ExternalShareConfig GetExternalShare() => CompanyProfile?.GetExternalShare() ?? new ExternalShareConfig();

    public virtual BrandingConfig Branding => GetBranding();
    public virtual ContactConfig Contact => GetContact();
    public virtual BackupConfig Backup => GetBackup();
    public virtual LicensingConfig Licensing => GetLicensing();
    public virtual StorageConfig Storage => GetStorage();
    public virtual AuthConfig Auth => GetAuth();
    public virtual ExternalShareConfig ExternalShare => GetExternalShare();

    public virtual void Initialize()
    {
        Parallel.Invoke(
            () => CompanyProfile.LoadFromDisk(),
            () => OpenIdAccounts.LoadFromDisk(),
            () => ServerConfigs.LoadFromDisk(),
            () => SystemConfigs.LoadFromDisk(),
            () => DeviceSessions.LoadFromDisk(),
            () => DemoConfigs.LoadFromDisk(),
            () => ExternalShareLinks?.LoadFromDisk(),
            () => ExternalGuestSessions?.LoadFromDisk(),
            () => Silos?.LoadFromDisk(),
            () => SiloInviteLinks?.LoadFromDisk(),
            () => SiloJoinRequests?.LoadFromDisk(),
            () => SiloCreationRequests?.LoadFromDisk()
        );
    }
}

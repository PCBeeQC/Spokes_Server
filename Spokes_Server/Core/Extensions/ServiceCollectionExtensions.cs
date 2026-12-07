using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Modules;
using Spokes_Server.Core.Security;
using Spokes_Server.Core.Services;
using Spokes_Server.Core.Services.Communication;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Communication.Notifications;
using Spokes_Server.Core.Services.Communication.Notifications.InApp;
using Spokes_Server.Core.Services.Communication.Notifications.Presentation;
using Spokes_Server.Core.Services.Communication.Notifications.Routing;
using Spokes_Server.Core.Services.Communication.Notifications.WebPush;
using Spokes_Server.Core.Services.Communication.Presence;
using Spokes_Server.Core.Services.Communication.Voice;
using Spokes_Server.Core.Services.Communication.Voice.Pipeline;
using Spokes_Server.Core.Services.Content;
using Spokes_Server.Core.Services.HR;
using Spokes_Server.Core.Services.HR.Calendar;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Licensing;
using Spokes_Server.Core.Services.Logging;
using Spokes_Server.Core.Services.Maintenance;
using Spokes_Server.Core.Services.Maintenance.Destinations;
using Spokes_Server.Core.Services.Maintenance.Time;
using Spokes_Server.Core.Services.Migrations;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Security.ExternalShare;
using Spokes_Server.Core.Services.Storage;
using Spokes_Server.Core.Services.UI;

namespace Microsoft.Extensions.DependencyInjection;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers strongly-typed SpokesOptions bound from configuration section "Spokes"
    /// and environment variable fallback (SPOKES_RELAY_KEY).
    /// </summary>
    public static IServiceCollection AddSpokesConfiguration(this IServiceCollection services, IConfiguration? configuration = null)
    {
        services.AddOptions<Spokes_Server.Core.Configuration.SpokesOptions>()
            .Configure<IServiceProvider>((options, sp) =>
            {
                var config = configuration ?? sp.GetService<IConfiguration>();
                if (config != null)
                {
                    var section = config.GetSection(Spokes_Server.Core.Configuration.SpokesOptions.SectionName);
                    if (section.Exists())
                    {
                        section.Bind(options);
                    }
                }

                if (string.IsNullOrEmpty(options.PushRelayKey))
                {
                    options.PushRelayKey = config?["SPOKES_RELAY_KEY"]
                        ?? Environment.GetEnvironmentVariable("SPOKES_RELAY_KEY")
                        ?? string.Empty;
                }
            });

        return services;
    }

    public static IServiceCollection AddSpokesDatabase(this IServiceCollection services)
    {
        // 1. Persistence Engine
        services.AddSingleton<DiskPersistenceService>();
        services.AddHostedService(sp => sp.GetRequiredService<DiskPersistenceService>());
        services.TryAddSingleton<EncryptionService>();

        // 2. Base Repositories (Family & Shared Core)
        services.AddSingleton<SystemConfigRepository>();
        services.AddSingleton<ServerConfigRepository>();
        services.AddSingleton<EmployeeRepository>();
        services.AddSingleton<CompanyProfileRepository>();
        services.AddSingleton<TeamRepository>();
        services.AddSingleton<CalendarEventRepository>();
        services.AddSingleton<OpenIdAccountRepository>();
        services.AddSingleton<DeviceSessionRepository>();
        services.AddSingleton<DemoConfigRepository>();
        services.AddSingleton<ExternalShareLinkRepository>();
        services.AddSingleton<ExternalGuestSessionRepository>();

        // Chat, Albums, Voice & Meetings
        services.AddSingleton<ChatChannelRepository>();
        services.AddSingleton<ChatCategoryRepository>();
        services.AddSingleton<ChatMessageCacheService>();
        services.AddSingleton<ChatMessageRepository>();
        services.AddSingleton<ChatReadStateRepository>();
        services.AddSingleton<ReportedMessageRepository>();
        services.AddSingleton<AlbumRepository>();
        services.AddSingleton<ChatPollRepository>();
        services.AddSingleton<PhysicalVoiceRoomRepository>();
        services.AddSingleton<MeetingRoomRepository>();

        // 3. Domain Aggregate Contexts & Master Database Facade
        services.AddSingleton<HrContext>();
        services.AddSingleton<CommunicationContext>();
        services.AddSingleton<CoreContext>();

        services.AddSingleton<SequenceService>();
        services.AddSingleton<Database>(sp => new Database(
            sp.GetRequiredService<HrContext>(),
            sp.GetRequiredService<CommunicationContext>(),
            sp.GetRequiredService<CoreContext>(),
            sp.GetRequiredService<SequenceService>(),
            sp.GetServices<ISpokesDataContext>()));
        services.AddSingleton<DatabaseRelationshipCoordinator>();
        services.AddHostedService(sp => sp.GetRequiredService<DatabaseRelationshipCoordinator>());

        return services;
    }

    public static IServiceCollection AddSpokesCoreServices(this IServiceCollection services)
    {
        services.TryAddSingleton<ISpokesModuleRegistry>(_ => new SpokesModuleRegistry([]));
        services.TryAddSingleton<IPermissionCatalogService, PermissionCatalogService>();

        // 0. Identity, Privacy & Labels
        services.AddScoped<UserService>();
        services.AddSingleton<UserPrivacyService>();
        services.AddSingleton<IUserPrivacyService>(sp => sp.GetRequiredService<UserPrivacyService>());
        services.AddScoped<AccountDeletionService>();
        services.AddScoped<AppLabelService>(sp => new AppLabelService(
            sp.GetRequiredService<CoreContext>(),
            sp.GetService<Microsoft.Extensions.Localization.IStringLocalizer<Spokes_Server.Resources.AppResources>>(),
            sp.GetServices<IEditionLabelProvider>(),
            sp.GetService<ISpokesModuleRegistry>(),
            sp));
        services.AddSingleton<EmployeeDisplayService>();

        // 1. Real-Time Chat, Voice, Presence & Meetings
        services.AddSingleton<ChatStateService>();
        services.AddSingleton<VoiceStateService>();
        services.AddSingleton<PresenceStateService>(sp => new PresenceStateService(
            sp.GetRequiredService<VoiceStateService>(),
            sp.GetService<SessionService>(),
            sp.GetService<ILogger<PresenceStateService>>()));
        services.AddSingleton<IPushDecisionService>(sp =>
            sp.GetRequiredService<PresenceStateService>());
        services.AddHostedService<PresenceWatchdogHostedService>();
        services.AddSingleton<UserClientStateService>(sp => new UserClientStateService(
            sp.GetRequiredService<CommunicationContext>(),
            sp.GetRequiredService<ChatStateService>(),
            sp.GetRequiredService<ILogger<UserClientStateService>>()));
        services.AddSingleton<IUserClientStateService>(sp => sp.GetRequiredService<UserClientStateService>());
        services.AddSingleton<VoiceChannelService>();
        services.AddScoped<IVoiceJsInteropService, VoiceJsInteropService>();
        services.AddScoped<IVoiceDeviceService, VoiceDeviceService>();
        services.AddScoped<IDemoVoiceAdapter, DemoVoiceAdapter>();
        services.AddScoped<GlobalVoiceService>();
        services.AddScoped<Spokes_Server.Components.UI.IVoiceUiStateService, Spokes_Server.Components.UI.VoiceUiStateService>();
        services.AddHostedService<VoiceStateSyncService>();
        services.AddSingleton<LiveKitService>();
        services.AddSingleton<IExternalShareResourceProvider, MeetingShareProvider>();
        services.AddSingleton<ExternalShareService>();
        services.AddSingleton<MeetingAuthorizationService>();
        services.AddSingleton<MeetingService>();
        services.AddHostedService<MeetingCleanupBackgroundService>();
        services.AddSingleton<PhysicalVoiceRoomService>();
        services.AddSingleton<PhysicalRoomDirectSessionService>();
        services.AddSingleton<PhysicalRoomPipelineStage>();
        services.AddSingleton<IVoiceRoomPipelineStage>(sp => sp.GetRequiredService<PhysicalRoomPipelineStage>());
        services.AddSingleton<IVoiceBotService, VoiceBotService>();
        services.AddSingleton<MarkdownSanitizerService>();

        // Chat, Albums, Polls & Moderation
        services.AddSingleton<AlbumService>();
        services.AddSingleton<PollService>();
        services.AddSingleton<ISlideshowSessionService, SlideshowSessionService>();
        services.AddScoped<ISlideshowCastService, SlideshowCastService>();
        services.AddSingleton<ChatAuthorizationService>();
        services.AddSingleton<IChatAuthorizationService>(sp => sp.GetRequiredService<ChatAuthorizationService>());
        services.AddSingleton<IChatChannelAccessService>(sp => sp.GetRequiredService<ChatAuthorizationService>());
        services.AddSingleton<ChatSecurityService>();
        services.AddSingleton<IContentModerationService, ContentModerationService>();
        services.AddSingleton<ChatService>();
        services.AddSingleton<IChatService>(sp => sp.GetRequiredService<ChatService>());
        services.AddSingleton<ModerationReportService>();
        services.AddSingleton<IModerationReportService>(sp => sp.GetRequiredService<ModerationReportService>());
        services.AddScoped<ChatNotificationService>();
        services.AddSingleton<IGifSearchService, GifSearchService>();
        services.AddSingleton<ChatPickerPreferencesService>();
        services.AddSingleton<ImageProcessingService>();
        services.AddSingleton<IMp4FastStartService, Mp4FastStartService>();
        services.AddSingleton<CompanyBrandingService>();
        services.AddSingleton<ICompanyBrandingService>(sp => sp.GetRequiredService<CompanyBrandingService>());

        // Calendar & Search
        services.AddSingleton<CalendarReminderStateService>();
        services.AddScoped<CalendarNotificationService>();
        services.AddHostedService<CalendarReminderBackgroundService>();
        services.AddScoped<CalendarService>();
        services.AddScoped<IUiNotificationPresenter, Spokes_Server.Components.UI.UiNotificationPresenter>();
        services.AddScoped<ShareTargetStateService>();
        services.AddScoped<SearchService>();
        services.AddSingleton<LinkPreviewService>();
        services.TryAddSingleton<EncryptionService>();

        // Backups, Time & Maintenance
        services.AddSingleton<IBackupEncryptionService, BackupEncryptionService>();
        services.AddSingleton<IBackupDestinationProvider, LocalMountBackupProvider>();
        services.AddSingleton<IBackupDestinationProvider, S3BackupProvider>();
        services.AddSingleton<IBackupDestinationProvider, WebDavBackupProvider>();
        services.AddSingleton<IBackupDestinationProvider, SftpBackupProvider>();
        services.AddSingleton<IBackupDestinationProvider, GoogleDriveBackupProvider>();
        services.AddSingleton<IBackupDestinationProvider, GitHubBackupProvider>();
        services.AddSingleton<BackupDestinationCoordinator>();
        services.AddSingleton<StorageMaintenanceService>();
        services.AddSingleton<NtpClient>();
        services.AddSingleton<SpokesClockService>();
        services.AddSingleton<ISpokesClock>(sp => sp.GetRequiredService<SpokesClockService>());
        services.AddSingleton<TimeProvider>(sp => sp.GetRequiredService<SpokesClockService>());
        services.AddHostedService(sp => sp.GetRequiredService<SpokesClockService>());
        services.AddSingleton<BackupService>();
        services.AddSingleton<BackupRestoreUploadService>();
        services.AddHostedService(sp => sp.GetRequiredService<BackupService>());
        services.AddHostedService<DemoResetService>();

        // Unified Notifications & Push Relay
        services.AddSingleton<NotificationQueueService>();
        services.AddSingleton<NotificationRecipientFilter>();
        services.AddSingleton<NotificationContentDecryptor>();
        services.AddSingleton<NotificationRateLimiter>();
        services.AddSingleton<IInAppNotificationDispatcher, InAppNotificationDispatcher>();
        services.AddSingleton<NotificationRoutingService>();
        services.AddSingleton<INotificationRoutingService>(sp => sp.GetRequiredService<NotificationRoutingService>());

        services.AddSingleton<PushTokenService>();
        services.AddSingleton<PushPayloadBuilder>();
        services.AddSingleton<NativeRelayDispatcher>();
        services.AddSingleton<IWebPushService, WebPushService>();
        services.AddSingleton<WebPushService>(sp => (WebPushService)sp.GetRequiredService<IWebPushService>());
        services.AddSingleton<IPushLicenseEligibilityService, PushLicenseEligibilityService>();
        services.AddSingleton<AvatarGeneratorService>();
        services.AddSingleton<ShortcutIconService>();
        services.AddSingleton<VersionMetadata>();
        services.AddSingleton<LicenseValidationService>();
        services.AddSingleton<RelayTrialTicketService>();
        services.AddSingleton<SpokesRelayClient>();
        services.AddHttpClient();
        services.AddHttpClient(SpokesRelayClient.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            });
        services.AddHttpClient(GifSearchService.HttpClientName, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        });
        services.AddHttpClient("LinkPreview", client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; SpokesBot/1.0; +https://spokes.app)");
            client.Timeout = TimeSpan.FromSeconds(5);
            client.MaxResponseContentBufferSize = 512 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new SafeExternalHttpHandler());
        services.AddHttpClient("WebPush")
            .ConfigurePrimaryHttpMessageHandler(() => new SafeExternalHttpHandler(requireHttps: true, allowRedirects: false));
        services.AddHttpClient("ServerUpdate", client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Spokes-Update-Checker/1.0");
        });
        services.AddHttpClient("Casdoor");
        services.AddHttpClient("WebDavBackup")
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.HttpClientHandler
            {
                AllowAutoRedirect = false
            });
        services.AddHostedService<TelemetryBackgroundService>();
        services.AddHostedService<NotificationQueueBackgroundService>();
        services.AddHostedService<ServerUpdateService>();
        services.AddHostedService<TempFileCleanupBackgroundService>();
        services.AddHostedService<DatabaseBootstrapperHostedService>();
        services.AddSingleton<ServerUpdateService>(sp => sp.GetServices<IHostedService>().OfType<ServerUpdateService>().First());

        // File Services & Family Access Providers
        services.AddSingleton<ThumbnailCacheService>();
        services.AddSingleton<IFileService, FileService>();
        services.AddSingleton<IFileAccessProvider, ChatFileAccessProvider>();
        services.AddSingleton<IFileAccessProvider, AvatarFileAccessProvider>();
        services.AddSingleton<IFileAccessProvider, AlbumFileAccessProvider>();
        services.AddSingleton<IFileAccessProvider, TempFileAccessProvider>();

        // Cryptography & Vault
        services.AddSingleton<ICryptoService, CryptoService>();
        services.AddSingleton<ServerEscrowService>(sp => new ServerEscrowService(
            sp.GetRequiredService<CompanyProfileRepository>(),
            sp.GetRequiredService<ServerConfigRepository>(),
            sp.GetRequiredService<ICryptoService>(),
            sp.GetService<ILogger<ServerEscrowService>>(),
            sp.GetService<IConfiguration>()));
        services.AddSingleton<FileTokenService>();
        services.AddScoped<FileUrlSigner>();
        services.AddSingleton<OAuthStateNonceService>();
        services.AddSingleton<MobileOAuthChallengeService>();
        services.AddScoped<UploadCompletionVerifier>();
        services.AddSingleton<GlobalKeystoreService>();
        services.AddScoped<ScopedKeystoreService>();
        services.AddScoped<IFileKeyResolver, ChatFileKeyResolver>();
        services.AddScoped<IFileKeyResolver, AlbumFileKeyResolver>();
        services.AddScoped<IFileAuthorizationService, FileAuthorizationService>();

        // Migration Pipeline (Family & shared infrastructure one-time migrations)
        services.AddSingleton<IMigrationStep, PushDeviceSessionMigrationStep>();
        services.AddSingleton<IMigrationStep, AvatarMigrationStep>();
        services.AddSingleton<IMigrationStep, LegacyOidcSubMigrationStep>();
        services.AddSingleton<IMigrationStep, EmployeeChannelOrderMigrationStep>();
        services.AddSingleton<IMigrationStep, LegacyChatAttachmentRouteMigrationStep>();
        services.AddSingleton<IMigrationStep, PushSubscriptionsCaseFixMigrationStep>();
        services.AddSingleton<IMigrationStep, LiveKitUdpMuxMigrationStep>();

        services.AddSingleton<IMigrationRunner>(sp =>
            new MigrationRunnerService(
                sp.GetServices<IMigrationStep>(),
                sp.GetRequiredService<IConfiguration>(),
                sp.GetService<DiskPersistenceService>(),
                sp.GetService<ILogger<MigrationRunnerService>>()));
        services.AddSingleton<MigrationRunnerService>(sp =>
            (MigrationRunnerService)sp.GetRequiredService<IMigrationRunner>());

        // Identity Provider Provisioning
        services.AddSingleton<CasdoorConfigTemplateGenerator>();
        services.AddSingleton<CasdoorApiClient>();
        services.AddSingleton<CasdoorDatabaseMigrator>();
        services.AddScoped<CasdoorProvisioningService>();
        services.AddHostedService<CasdoorBrandingBackgroundService>();

        // Diagnostics, Logging & UI Helpers
        services.AddSingleton<ISystemLogService>(sp =>
            new SystemLogService(
                sp.GetRequiredService<IConfiguration>(),
                sp.GetService<ILogger<SystemLogService>>(),
                TimeProvider.System));
        services.AddSingleton<IStoragePersistenceLogger>(sp => sp.GetRequiredService<ISystemLogService>());
        services.AddSingleton<IStorageHealthService, StorageHealthService>();
        services.AddSingleton<IStorageHealthNotifier>(sp => sp.GetRequiredService<IStorageHealthService>());
        services.AddScoped<ImageRecoveryService>();
        services.AddScoped<ISoundService, SoundService>();
        services.AddScoped<StartupTimingService>();

        return services;
    }
}

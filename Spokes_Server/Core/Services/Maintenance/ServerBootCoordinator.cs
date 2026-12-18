using System;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Exceptions;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Communication.Notifications;
using Spokes_Server.Core.Services.Communication.Notifications.WebPush;
using Spokes_Server.Core.Services.Communication.Presence;
using Spokes_Server.Core.Services.Communication.Voice;
using Spokes_Server.Core.Services.Silos;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Licensing;
using Spokes_Server.Core.Services.Migrations;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Storage;

namespace Spokes_Server.Core.Services.Maintenance;

/// <summary>
/// Coordinates deterministic startup initialization, secret generation, migration execution, and graceful shutdown flushing.
/// </summary>
public static class ServerBootCoordinator
{

    public static async Task InitializeSpokesServerAsync(this IServiceProvider services)
    {
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger("ServerBootCoordinator");
        var configuration = services.GetService<IConfiguration>();
        var db = services.GetService<Database>();

        // Enforce fail-closed master password configuration before touching encrypted repositories
        if (db != null && !EncryptionService.TryResolveConfiguredMasterPassword(configuration, out _))
        {
            const string errorMessage = "CRITICAL ERROR: The master password is not configured. Please set the SPOKES_MASTER_PASSWORD environment variable to a secure value in your docker-compose.yml and restart the server.";
            logger?.LogCritical("[Bootloader] {Message}", errorMessage);
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[Bootloader] {errorMessage}");
            Console.ResetColor();
            throw new FatalConfigurationException(errorMessage);
        }

        // 1. Initialize repository caches from disk
        db?.Initialize();

        // 2. Register cross-aggregate event coordinators & file cascades
        services.GetService<DatabaseRelationshipCoordinator>()?.RegisterSubscriptions();
        var fileService = services.GetService<IFileService>();
        var diskWriter = services.GetService<DiskPersistenceService>();
        if (fileService != null && diskWriter != null)
        {
            diskWriter.AttachFileCascade(new RepositoryFileCascade(fileService, logger));
        }

        // 3. Execute all pending database and data migrations before accepting requests
        var migrationRunner = services.GetService<IMigrationRunner>();
        if (migrationRunner != null)
        {
            await migrationRunner.RunPendingMigrationsAsync();
        }

        // 3.5 Ensure Default Silo exists and backfill legacy unscoped channels, categories, teams, and members
        services.GetService<ISiloService>()?.EnsureDefaultSiloAndMigrate();

        // 4. Initialize server encryption escrow, proactive silo-key claiming, and presence state
        var escrowService = services.GetService<ServerEscrowService>();
        escrowService?.Initialize();
        services.GetService<ChatSecurityService>();
        services.GetService<AlbumService>()?.UpgradeLegacyEscrowedAlbums();

        var presenceState = services.GetService<PresenceStateService>();
        if (presenceState != null && db != null)
        {
            presenceState.InitializeFromSessions(db.DeviceSessions.GetAll());
        }

        if (db == null) return;

        // 4.5 Ensure server config database creation identity (version + id) for licensing and telemetry
        var licenseValidationService = services.GetService<LicenseValidationService>();
        if (licenseValidationService != null)
        {
            var serverConfig = db.ServerConfigs.GetOrCreateGlobalConfig();
            if (licenseValidationService.EnsureDatabaseCreationIdentity(serverConfig))
            {
                db.ServerConfigs.Save(serverConfig);
            }
        }

        // 5. Ensure VAPID keys exist for Web Push notifications
        var activeProfile = db.CompanyProfile.GetOrCreate();
        db.SystemConfigs.GetOrCreate();

        if (string.IsNullOrEmpty(activeProfile.VapidPublicKey))
        {
            var keys = WebPushService.GenerateVapidKeys();
            activeProfile.VapidPublicKey = keys.publicKey;
            activeProfile.VapidPrivateKey = keys.privateKey;
            if (string.IsNullOrEmpty(activeProfile.VapidSubject))
            {
                activeProfile.VapidSubject = "mailto:admin@localhost";
            }
            logger?.LogInformation("[Bootloader] Auto-generated VAPID keys for push notifications.");
            db.CompanyProfile.Save(activeProfile);
        }

        // 7. Run registered module boot hooks (e.g. Business currency localization)
        var moduleRegistry = services.GetService<Spokes_Server.Core.Modules.ISpokesModuleRegistry>();
        if (moduleRegistry != null)
        {
            foreach (var module in moduleRegistry.Modules)
            {
                module.OnBoot(services);
            }
        }

        // 8. Apply LiveKit port configuration
        var systemConfigRepo = services.GetService<SystemConfigRepository>();
        var systemConfig = systemConfigRepo?.Get();
        if (systemConfig != null)
        {
            var liveKitService = services.GetService<LiveKitService>();
            liveKitService?.ApplyPortConfiguration(systemConfig);
        }

        // 9. Ensure Casdoor frontend assets are patched for same-origin OIDC redirects if present
        var casdoorAssetsPath = configuration?["CasdoorAssetsPath"] ?? "/app/casdoor/web/build/assets";
        CasdoorAssetPatcher.PatchAssets(casdoorAssetsPath, logger);

        // 10. Pre-warm newest channel head messages asynchronously off-startup so first channel opens hit RAM
        db.ChatMessages.StartBackgroundChannelHeadPreWarm();
    }
}


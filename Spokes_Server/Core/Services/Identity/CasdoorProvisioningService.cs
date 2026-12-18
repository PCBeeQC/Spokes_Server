using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Core;

namespace Spokes_Server.Core.Services.Identity;

public class CasdoorProvisioningService
{
    private static readonly TimeSpan DefaultMigrationTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan DefaultOidcReadyTimeout = TimeSpan.FromSeconds(20);

    private readonly CompanyProfileRepository _companyProfiles;
    private readonly SystemConfigRepository _systemConfigs;
    private readonly string _dataPath;
    private readonly IConfiguration _configuration;
    private readonly CasdoorConfigTemplateGenerator _templateGenerator;
    private readonly CasdoorApiClient _apiClient;
    private readonly CasdoorDatabaseMigrator _databaseMigrator;
    private readonly ICasdoorProcessController _processController;
    private readonly TimeSpan _migrationTimeout;
    private readonly TimeSpan _oidcReadyTimeout;
    private readonly ILogger<CasdoorProvisioningService>? _logger;

    internal CasdoorProvisioningService(
        CompanyProfileRepository companyProfiles,
        SystemConfigRepository systemConfigs,
        IConfiguration configuration,
        CasdoorConfigTemplateGenerator? templateGenerator = null,
        CasdoorApiClient? apiClient = null,
        CasdoorDatabaseMigrator? databaseMigrator = null,
        ILogger<CasdoorProvisioningService>? logger = null,
        IHttpClientFactory? httpClientFactory = null,
        ICasdoorProcessController? processController = null,
        TimeSpan? migrationTimeout = null,
        TimeSpan? oidcReadyTimeout = null)
    {
        _companyProfiles = companyProfiles;
        _systemConfigs = systemConfigs;
        _configuration = configuration;
        _dataPath = _configuration["DataPath"] ?? "Data";
        _templateGenerator = templateGenerator ?? new CasdoorConfigTemplateGenerator();
        _apiClient = apiClient ?? (httpClientFactory != null ? new CasdoorApiClient(httpClientFactory) : new CasdoorApiClient());
        _databaseMigrator = databaseMigrator ?? new CasdoorDatabaseMigrator();
        _processController = processController ?? new SupervisorCasdoorProcessController(logger, httpClientFactory);
        _migrationTimeout = migrationTimeout ?? DefaultMigrationTimeout;
        _oidcReadyTimeout = oidcReadyTimeout ?? DefaultOidcReadyTimeout;
        _logger = logger;
    }

    [ActivatorUtilitiesConstructor]
    public CasdoorProvisioningService(
        CoreContext coreContext,
        IConfiguration configuration,
        CasdoorApiClient? apiClient = null,
        CasdoorDatabaseMigrator? databaseMigrator = null,
        CasdoorConfigTemplateGenerator? templateGenerator = null,
        ILogger<CasdoorProvisioningService>? logger = null,
        IHttpClientFactory? httpClientFactory = null,
        ICasdoorProcessController? processController = null)
        : this(coreContext.CompanyProfile, coreContext.SystemConfigs, configuration, templateGenerator, apiClient, databaseMigrator, logger, httpClientFactory, processController)
    {
    }

    public async Task<(string BuiltInPassword, string SpokesPassword, string ClientId, string ClientSecret)> ProvisionAsync(
        string publicUrl,
        string builtInUsername,
        string builtInPassword,
        string spokesUsername,
        string spokesPassword,
        CancellationToken cancellationToken = default)
    {
        if (_systemConfigs.Get().IsSetupComplete)
            throw new InvalidOperationException("Initial IDP provisioning is disabled after server setup is complete.");

        // Casdoor lowercases usernames on insert (isUsernameLowered=true in app.conf).
        // We must match that in init_data.json to avoid UNIQUE constraint crashes on restart.
        builtInUsername = builtInUsername.ToLowerInvariant();
        spokesUsername = spokesUsername.ToLowerInvariant();

        var hashedBuiltInPassword = BCrypt.Net.BCrypt.HashPassword(builtInPassword);
        var hashedSpokesPassword = BCrypt.Net.BCrypt.HashPassword(spokesPassword);

        var persistentCasdoorDir = Path.Combine(_dataPath, "casdoor");
        var ephemeralCasdoorDir = "/app/casdoor";
        var dbPath = Path.Combine(_dataPath, "casdoor.db");

        // 0. In Supervisor-managed containers, ensure Casdoor is stopped and any stale pre-setup
        // casdoor.db is archived before generating fresh init_data.json so initDataNewOnly=true
        // never skips built-in/admin or app-built-in.
        var supervisorManaged = _processController.IsAvailable;
        if (supervisorManaged)
        {
            await _processController.StopAsync(cancellationToken);
            ArchiveStalePreSetupDatabase(dbPath, persistentCasdoorDir);
        }

        // 1. Generate app.conf
        await SyncAppConfOriginAsync(publicUrl);

        // 2. Generate Application Credentials
        var clientId = GenerateRandomString(20);
        var clientSecret = GenerateRandomString(40);

        var profile = _companyProfiles.Get();
        var sysConfig = _systemConfigs.Get();
        var (companyName, logoUrl, faviconUrl, fixedLogoUrl, fixedFaviconUrl) = BuildBrandingUrls(profile, sysConfig, publicUrl);

        // 3. Generate init_data.json
        var initParams = new CasdoorInitDataParameters(
            publicUrl,
            builtInUsername,
            hashedBuiltInPassword,
            spokesUsername,
            hashedSpokesPassword,
            clientId,
            clientSecret,
            companyName,
            logoUrl,
            faviconUrl,
            fixedLogoUrl,
            fixedFaviconUrl);

        var initJson = _templateGenerator.GenerateInitDataJson(initParams);
        Directory.CreateDirectory(persistentCasdoorDir);
        FileHelper.SetOwnerOnlyPermissions(persistentCasdoorDir, isDirectory: true);
        var persistentInitDataPath = Path.Combine(persistentCasdoorDir, "init_data.json");
        await File.WriteAllTextAsync(persistentInitDataPath, initJson, cancellationToken);
        FileHelper.SetOwnerOnlyPermissions(persistentInitDataPath, isDirectory: false);
        try
        {
            Directory.CreateDirectory(ephemeralCasdoorDir);
            var ephemeralInitDataPath = Path.Combine(ephemeralCasdoorDir, "init_data.json");
            await File.WriteAllTextAsync(ephemeralInitDataPath, initJson, cancellationToken);
            FileHelper.SetOwnerOnlyPermissions(ephemeralInitDataPath, isDirectory: false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[Casdoor Provisioning] Could not write ephemeral init_data.json");
        }

        // 4. Ensure Casdoor frontend assets are patched for same-origin OIDC redirects
        var casdoorAssetsPath = _configuration["CasdoorAssetsPath"] ?? "/app/casdoor/web/build/assets";
        CasdoorAssetPatcher.PatchAssets(casdoorAssetsPath, _logger);

        // 5. Start/restart Casdoor via Supervisor and verify SQLite migration + OIDC readiness
        // BEFORE marking setup complete or writing casdoor.enabled (fail-closed).
        var migrationOptions = new CasdoorBrandingMigrationOptions
        {
            DbPath = dbPath,
            BuiltInUsername = builtInUsername,
            HashedBuiltInPassword = hashedBuiltInPassword,
            SpokesUsername = spokesUsername,
            HashedSpokesPassword = hashedSpokesPassword,
            CompanyName = companyName,
            LogoUrl = logoUrl,
            FaviconUrl = faviconUrl,
            FixedLogoUrl = fixedLogoUrl,
            FixedFaviconUrl = fixedFaviconUrl,
            ClientId = clientId,
            ClientSecret = clientSecret
        };

        if (supervisorManaged)
        {
            var casdoorStarted = await _processController.RestartAsync(cancellationToken);
            if (!casdoorStarted)
            {
                throw new InvalidOperationException("Failed to start the built-in Casdoor identity service via supervisord. Setup was not finalized; please retry.");
            }

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var migrationCompleted = false;

            while (stopwatch.Elapsed < _migrationTimeout && !cancellationToken.IsCancellationRequested)
            {
                if (File.Exists(dbPath))
                {
                    try
                    {
                        var rows = await _databaseMigrator.UpdateAdminCredentialsAndBrandingAsync(migrationOptions, cancellationToken);
                        if (rows > 0)
                        {
                            _logger?.LogInformation("[Casdoor Provisioning] SQLite migration applied {Rows} record updates after {Elapsed:0.0}s.", rows, stopwatch.Elapsed.TotalSeconds);
                            migrationCompleted = true;
                            break;
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogWarning(ex, "[Casdoor Provisioning] Waiting for Casdoor database to initialize (elapsed: {Elapsed:0.0}s)...", stopwatch.Elapsed.TotalSeconds);
                    }
                }

                await Task.Delay(250, cancellationToken);
            }

            if (!migrationCompleted)
            {
                throw new InvalidOperationException($"Built-in Casdoor database initialization timed out after {_migrationTimeout.TotalSeconds:0}s. Setup was not finalized; please retry.");
            }

            var oidcReady = await _processController.WaitForOidcReadyAsync(_oidcReadyTimeout, cancellationToken);
            if (!oidcReady)
            {
                throw new InvalidOperationException($"Built-in Casdoor OIDC discovery endpoint did not become ready within {_oidcReadyTimeout.TotalSeconds:0}s. Setup was not finalized; please retry.");
            }

            // Casdoor has ingested init_data.json and passed OIDC readiness — delete credential-bearing init files immediately.
            DeleteInitDataFiles();
        }
        else if (File.Exists(dbPath))
        {
            // Non-container/unit-test environment without supervisord: apply migration directly if a DB exists
            var rows = await _databaseMigrator.UpdateAdminCredentialsAndBrandingAsync(migrationOptions, cancellationToken);
            if (rows > 0)
            {
                _logger?.LogInformation("[Casdoor Provisioning] SQLite migration applied {Rows} record updates (non-supervisor environment).", rows);
            }
        }

        // 6. Persist System Config & casdoor.enabled ONLY after Casdoor is verified healthy and migrated
        var config = _systemConfigs.Get();
        config.ProviderType = IdpType.BuiltInCasdoor;
        config.Authority = publicUrl.TrimEnd('/');
        config.ClientId = clientId;
        config.ClientSecret = clientSecret;
        config.IsSetupComplete = true;
        _systemConfigs.Save(config);

        await File.WriteAllTextAsync(Path.Combine(_dataPath, "casdoor.enabled"), "true", cancellationToken);

        return (builtInPassword, spokesPassword, clientId, clientSecret);
    }

    private void ArchiveStalePreSetupDatabase(string dbPath, string persistentCasdoorDir)
    {
        if (!File.Exists(dbPath)) return;

        try
        {
            SqliteConnection.ClearAllPools();
            var backupDir = Path.Combine(persistentCasdoorDir, "pre-setup-backups", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(backupDir);

            foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
            {
                var source = dbPath + suffix;
                if (!File.Exists(source)) continue;

                var dest = Path.Combine(backupDir, Path.GetFileName(source));
                File.Move(source, dest, overwrite: true);
            }

            _logger?.LogWarning("[Casdoor Provisioning] Archived stale pre-setup casdoor.db to {BackupDir} before fresh initialization.", backupDir);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[Casdoor Provisioning] Could not archive stale pre-setup casdoor.db cleanly.");
        }
    }

    private static string GenerateRandomString(int length)
    {
        const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        var buffer = new char[length];
        for (int i = 0; i < length; i++)
        {
            buffer[i] = chars[RandomNumberGenerator.GetInt32(chars.Length)];
        }
        return new string(buffer);
    }

    private void DeleteInitDataFiles()
    {
        var persistentInitData = Path.Combine(_dataPath, "casdoor", "init_data.json");
        var ephemeralInitData = "/app/casdoor/init_data.json";
        try
        {
            if (File.Exists(persistentInitData))
            {
                File.Delete(persistentInitData);
                _logger?.LogInformation("[Casdoor] Removed persistent init_data.json after provisioning.");
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[Casdoor] Failed to delete persistent init_data.json.");
        }

        try
        {
            if (File.Exists(ephemeralInitData))
            {
                File.Delete(ephemeralInitData);
                _logger?.LogInformation("[Casdoor] Removed ephemeral init_data.json after provisioning.");
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[Casdoor] Failed to delete ephemeral init_data.json.");
        }
    }

    private static (string CompanyName, string LogoUrl, string FaviconUrl, string FixedLogoUrl, string FixedFaviconUrl) BuildBrandingUrls(
        CompanyProfile? profile,
        SystemConfig sysConfig,
        string baseUrl)
    {
        var trimmedBase = baseUrl.TrimEnd('/');
        var companyName = string.IsNullOrWhiteSpace(profile?.CompanyName) ? "Spokes" : profile.CompanyName;
        var logoUrl = $"{trimmedBase}/branding/{sysConfig.PublicBrandingToken}/logo.png";
        var faviconUrl = $"{trimmedBase}/branding/{sysConfig.PublicBrandingToken}/icon.png";
        var fixedLogoUrl = $"{trimmedBase}/spokes-org-logo.png";
        var fixedFaviconUrl = $"{trimmedBase}/spokes-org-icon.png";
        return (companyName, logoUrl, faviconUrl, fixedLogoUrl, fixedFaviconUrl);
    }

    private async Task SyncAppConfOriginAsync(string newPublicUrl)
    {
        var persistentConfDir = Path.Combine(_dataPath, "casdoor", "conf");
        if (!Directory.Exists(persistentConfDir)) Directory.CreateDirectory(persistentConfDir);
        FileHelper.SetOwnerOnlyPermissions(persistentConfDir, isDirectory: true);

        var ephemeralConfDir = "/app/casdoor/conf";
        if (!Directory.Exists(ephemeralConfDir)) Directory.CreateDirectory(ephemeralConfDir);

        var appConf = _templateGenerator.GenerateAppConf(newPublicUrl, _dataPath, "prod");
        var persistentAppConfPath = Path.Combine(persistentConfDir, "app.conf");
        await File.WriteAllTextAsync(persistentAppConfPath, appConf);
        FileHelper.SetOwnerOnlyPermissions(persistentAppConfPath, isDirectory: false);

        try
        {
            var ephemeralAppConfPath = Path.Combine(ephemeralConfDir, "app.conf");
            await File.WriteAllTextAsync(ephemeralAppConfPath, appConf);
            FileHelper.SetOwnerOnlyPermissions(ephemeralAppConfPath, isDirectory: false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[Casdoor Sync] Could not write ephemeral app.conf");
        }

        _logger?.LogInformation("[Casdoor Sync] app.conf origin updated to '{NewPublicUrl}'.", newPublicUrl);
    }

    public virtual async Task SyncBrandingAsync()
    {
        var profile = _companyProfiles.Get();
        var sysConfig = _systemConfigs.Get();
        if (sysConfig.ProviderType != IdpType.BuiltInCasdoor) return;

        // Ensure Casdoor frontend assets are patched for same-origin OIDC redirects
        var casdoorAssetsPath = _configuration["CasdoorAssetsPath"] ?? "/app/casdoor/web/build/assets";
        CasdoorAssetPatcher.PatchAssets(casdoorAssetsPath, _logger);

        // Sync app.conf origin with current ServerPublicUrl
        if (!string.IsNullOrWhiteSpace(sysConfig.ServerPublicUrl))
        {
            await SyncAppConfOriginAsync(sysConfig.ServerPublicUrl.TrimEnd('/'));
        }

        var (companyName, logoUrl, faviconUrl, fixedLogoUrl, fixedFaviconUrl) = BuildBrandingUrls(profile, sysConfig, sysConfig.ServerPublicUrl);

        var clientId = sysConfig.ClientId;
        var clientSecret = sysConfig.ClientSecret;

        // 1. Sync Spokes Application Branding (Always via API)
        try
        {
            var success = await _apiClient.UpdateApplicationBrandingAsync(new CasdoorApplicationBrandingRequest
            {
                Credentials = new CasdoorConnectionCredentials
                {
                    BaseUrl = "http://127.0.0.1:8000",
                    ClientId = clientId,
                    ClientSecret = clientSecret
                },
                CompanyName = companyName,
                LogoUrl = logoUrl,
                FaviconUrl = faviconUrl,
                ServerPublicUrl = sysConfig.ServerPublicUrl
            });

            if (success)
            {
                // Casdoor is healthy — remove init_data.json so it's never re-processed on restart.
                DeleteInitDataFiles();
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "[Casdoor Sync] Failed to sync application via API");
        }

        // 2. Sync Organization (One-Time Only via DB)
        if (!sysConfig.IsCasdoorSanitized)
        {
            var dbPath = Path.Combine(_dataPath, "casdoor.db");
            if (!File.Exists(dbPath)) return;

            var sanitized = await _databaseMigrator.SanitizeOrganizationAsync(new CasdoorOrganizationSanitizationOptions
            {
                DbPath = dbPath,
                CompanyName = companyName,
                FixedLogoUrl = fixedLogoUrl,
                FixedFaviconUrl = fixedFaviconUrl
            });
            if (sanitized)
            {
                sysConfig.IsCasdoorSanitized = true;
                _systemConfigs.Save(sysConfig);
                _logger?.LogInformation("[Casdoor Sync] First-run sanitization applied to Casdoor UI elements.");
            }
        }
    }
}

using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Services.Licensing;

namespace Spokes_Server.Core.Services.Maintenance;

public class ServerUpdateService : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromHours(6);
    private const int MaxTagPages = 20;

    private readonly ILogger<ServerUpdateService> _logger;
    private readonly HttpClient _httpClient;
    private readonly CoreContext _core;
    private readonly LicenseValidationService _licenseService;
    private readonly VersionMetadata _versionMetadata;
    private readonly IConfiguration? _configuration;
    private readonly SemaphoreSlim _checkLock = new(1, 1);

    private string? _lastAnnouncedVersion;
    private string? _lastAutoUpdateTriggeredVersion;

    public string? LatestVersion { get; private set; }
    public string CurrentVersion { get; private set; }
    public bool IsUpdateAvailable { get; private set; }
    public DateTimeOffset? LastCheckedAt { get; private set; }
    public string Channel { get; private set; } = "unknown";

    [ActivatorUtilitiesConstructor]
    public ServerUpdateService(
        ILogger<ServerUpdateService> logger,
        CoreContext coreContext,
        LicenseValidationService licenseService,
        VersionMetadata versionMetadata,
        IHttpClientFactory httpClientFactory,
        IConfiguration? configuration = null)
        : this(logger, coreContext, licenseService, versionMetadata, configuration, httpClientFactory?.CreateClient("ServerUpdate") ?? new HttpClient())
    {
    }

    public ServerUpdateService(
        ILogger<ServerUpdateService> logger,
        CoreContext coreContext,
        LicenseValidationService licenseService,
        VersionMetadata versionMetadata,
        IConfiguration? configuration = null)
        : this(logger, coreContext, licenseService, versionMetadata, configuration, (HttpClient?)null)
    {
    }

    internal ServerUpdateService(
        ILogger<ServerUpdateService> logger,
        CoreContext coreContext,
        LicenseValidationService licenseService,
        VersionMetadata versionMetadata,
        IConfiguration? configuration,
        HttpClient? httpClient)
    {
        _logger = logger;
        _core = coreContext;
        _licenseService = licenseService;
        _versionMetadata = versionMetadata;
        _configuration = configuration;
        _httpClient = httpClient ?? new HttpClient();
        if (httpClient == null && !_httpClient.DefaultRequestHeaders.UserAgent.Any())
        {
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Spokes-Update-Checker/1.0");
        }

        CurrentVersion = LicenseValidationService.AppVersion;
        Channel = _versionMetadata.Channel;
    }

    private string? GetWatchtowerToken() =>
        _configuration != null ? _configuration["WATCHTOWER_HTTP_API_TOKEN"] : Environment.GetEnvironmentVariable("WATCHTOWER_HTTP_API_TOKEN");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (Channel == "unknown")
        {
            _logger.LogInformation("Update check disabled for development build (version: {Version})", CurrentVersion);
            return;
        }

        _logger.LogInformation("Starting ServerUpdateService on channel '{Channel}'. Current Version: {Version}", Channel, CurrentVersion);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CheckForUpdatesAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to check for server updates.");
            }

            // Check every 6 hours
            await Task.Delay(PollInterval, stoppingToken);
        }
    }

    public async Task CheckForUpdatesAsync(CancellationToken stoppingToken = default)
    {
        if (Channel == "unknown") return;

        await _checkLock.WaitAsync(stoppingToken);
        try
        {
            string repoName = ResolveRepositoryName(Channel);

            string scope = $"repository:pcbeeqc/{repoName}:pull";
            string tokenUrl = $"https://ghcr.io/token?scope={scope}";

            // 1. Get anonymous token
            var tokenResponse = await _httpClient.GetAsync(tokenUrl, stoppingToken);
            tokenResponse.EnsureSuccessStatusCode();

            var tokenJson = await tokenResponse.Content.ReadAsStringAsync(stoppingToken);
            using var doc = JsonDocument.Parse(tokenJson);
            if (!doc.RootElement.TryGetProperty("token", out var tokenElement))
            {
                _logger.LogWarning("Failed to extract token from GHCR response.");
                return;
            }

            string token = tokenElement.GetString() ?? "";

            // 2. Fetch all tags across paginated responses
            var allTags = await FetchAllTagsAsync(repoName, token, stoppingToken);
            LastCheckedAt = DateTimeOffset.UtcNow;

            string expectedPrefix = ResolveTagPrefix(Channel);

            Version? highestVersion = null;
            string? highestTag = null;

            foreach (var tagStr in allTags)
            {
                if (string.IsNullOrWhiteSpace(tagStr))
                    continue;

                bool hasExpectedPrefix = tagStr.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase);
                bool isBareSemver = !hasExpectedPrefix && char.IsDigit(tagStr[0]);

                if ((hasExpectedPrefix || isBareSemver)
                    && TryParseVersion(tagStr, expectedPrefix, out var parsedVersion)
                    && parsedVersion != null
                    && parsedVersion.Build >= 0)
                {
                    if (highestVersion == null || parsedVersion > highestVersion)
                    {
                        highestVersion = parsedVersion;
                        highestTag = hasExpectedPrefix ? tagStr : $"{expectedPrefix}{tagStr}";
                    }
                }
            }

            if (highestVersion == null || highestTag == null)
            {
                LatestVersion = null;
                IsUpdateAvailable = false;
                _lastAnnouncedVersion = null;
                return;
            }

            LatestVersion = highestTag;

            if ((!TryParseVersion(_versionMetadata.RawVersion, expectedPrefix, out var currentParsed) || currentParsed == null) &&
                (!TryParseVersion(CurrentVersion, expectedPrefix, out currentParsed) || currentParsed == null))
            {
                IsUpdateAvailable = false;
                return;
            }

            if (highestVersion <= currentParsed)
            {
                IsUpdateAvailable = false;
                _lastAnnouncedVersion = null;
                return;
            }

            IsUpdateAvailable = true;

            if (!string.Equals(_lastAnnouncedVersion, highestTag, StringComparison.OrdinalIgnoreCase))
            {
                _lastAnnouncedVersion = highestTag;
                _logger.LogInformation("New update available: {LatestVersion}", LatestVersion);
            }

            if (!string.Equals(_lastAutoUpdateTriggeredVersion, highestTag, StringComparison.OrdinalIgnoreCase) &&
                TryTriggerAutoUpdate(highestVersion, highestTag, stoppingToken))
            {
                _lastAutoUpdateTriggeredVersion = highestTag;
            }
        }
        finally
        {
            _checkLock.Release();
        }
    }

    private async Task<List<string>> FetchAllTagsAsync(string repoName, string token, CancellationToken stoppingToken)
    {
        var tags = new List<string>();
        var visitedUrls = new HashSet<string>(StringComparer.Ordinal);
        Uri? currentUri = new Uri($"https://ghcr.io/v2/pcbeeqc/{repoName}/tags/list");

        for (int page = 0; page < MaxTagPages && currentUri != null; page++)
        {
            if (!visitedUrls.Add(currentUri.AbsoluteUri))
                break;

            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var tagsResponse = await _httpClient.SendAsync(request, stoppingToken);
            tagsResponse.EnsureSuccessStatusCode();

            var tagsJson = await tagsResponse.Content.ReadAsStringAsync(stoppingToken);
            using var tagsDoc = JsonDocument.Parse(tagsJson);

            if (tagsDoc.RootElement.TryGetProperty("tags", out var tagsElement) &&
                tagsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var tag in tagsElement.EnumerateArray())
                {
                    var tagStr = tag.GetString();
                    if (!string.IsNullOrWhiteSpace(tagStr))
                    {
                        tags.Add(tagStr);
                    }
                }
            }

            currentUri = TryParseNextLinkUri(tagsResponse.Headers, currentUri, out var nextUri)
                ? nextUri
                : null;
        }

        return tags;
    }

    internal static bool TryParseNextLinkUri(HttpResponseHeaders headers, Uri currentUri, out Uri? nextUri)
    {
        nextUri = null;
        if (!headers.TryGetValues("Link", out var linkValues))
            return false;

        foreach (var headerValue in linkValues)
        {
            if (string.IsNullOrWhiteSpace(headerValue))
                continue;

            foreach (var segment in headerValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int ltIndex = segment.IndexOf('<');
                int gtIndex = segment.IndexOf('>');
                if (ltIndex < 0 || gtIndex <= ltIndex + 1)
                    continue;

                var paramsPart = segment[(gtIndex + 1)..];
                bool isNext = false;
                foreach (var param in paramsPart.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (param.StartsWith("rel=", StringComparison.OrdinalIgnoreCase))
                    {
                        var relValue = param[4..].Trim().Trim('"');
                        if (relValue.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                            .Any(r => string.Equals(r, "next", StringComparison.OrdinalIgnoreCase)))
                        {
                            isNext = true;
                            break;
                        }
                    }
                }

                if (!isNext)
                    continue;

                var rawTarget = segment[(ltIndex + 1)..gtIndex].Trim();
                if (!Uri.TryCreate(currentUri, rawTarget, out var candidate))
                    continue;

                // Only follow links on the same registry origin so bearer tokens are never forwarded off-host.
                if (!string.Equals(candidate.Scheme, currentUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(candidate.Host, currentUri.Host, StringComparison.OrdinalIgnoreCase) ||
                    candidate.Port != currentUri.Port)
                {
                    continue;
                }

                nextUri = candidate;
                return true;
            }
        }

        return false;
    }

    internal static string ResolveRepositoryName(string channel) => channel switch
    {
        "server" => "spokes",
        _ => $"spokes-{channel}"
    };

    internal static string ResolveTagPrefix(string channel) => $"{channel}-v";

    internal static bool TryParseVersion(string versionRaw, string prefix, out Version? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(versionRaw)) return false;

        string cleanStr = versionRaw.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? versionRaw[prefix.Length..]
            : versionRaw;

        int plusIndex = cleanStr.IndexOf('+');
        if (plusIndex >= 0) cleanStr = cleanStr[..plusIndex];
        int minusIndex = cleanStr.IndexOf('-');
        if (minusIndex >= 0) cleanStr = cleanStr[..minusIndex];

        return Version.TryParse(cleanStr, out version);
    }

    private bool TryTriggerAutoUpdate(Version highestVersion, string highestTag, CancellationToken stoppingToken)
    {
        var config = _core.SystemConfigs.Get();
        var watchtowerToken = GetWatchtowerToken();
        if (config == null || !config.EnableAutoUpdate || string.IsNullOrEmpty(watchtowerToken))
            return false;

        if (!IsUpdatePermittedByLicense(highestVersion, highestTag, out var maxVerStr))
        {
            _logger.LogInformation("Auto-update skipped because the latest version ({LatestVersion}) exceeds the maximum allowed version by the license ({MaxVerStr}).", LatestVersion, maxVerStr);
            return false;
        }

        SendWatchtowerUpdateRequest(watchtowerToken, stoppingToken);
        return true;
    }

    public bool IsLatestUpdatePermittedByLicense(out string maxVerStr)
    {
        if (string.IsNullOrWhiteSpace(LatestVersion))
        {
            var valResult = ValidateCurrentLicense(out maxVerStr);
            if (valResult.Status != LicenseStatus.Valid)
            {
                return false;
            }

            // Fail closed when a license has an explicit version ceiling and the remote tag is unknown.
            return string.IsNullOrWhiteSpace(valResult.MaxAllowedVersion) ||
                   string.Equals(valResult.MaxAllowedVersion, "Unlimited", StringComparison.OrdinalIgnoreCase);
        }

        var expectedPrefix = $"{Channel}-v";
        if (!TryParseVersion(LatestVersion, expectedPrefix, out var targetVersion) || targetVersion == null)
        {
            maxVerStr = string.Empty;
            return false;
        }

        return IsUpdatePermittedByLicense(targetVersion, LatestVersion, out maxVerStr);
    }

    private bool IsUpdatePermittedByLicense(Version targetVersion, string targetTag, out string maxVerStr)
    {
        maxVerStr = string.Empty;

        // Allow auto-update for security patches regardless of license status
        if (!string.IsNullOrEmpty(targetTag) && targetTag.Contains("-security", StringComparison.OrdinalIgnoreCase))
            return true;

        var valResult = ValidateCurrentLicense(out maxVerStr);
        if (valResult.Status == LicenseStatus.HardLock)
            return false;

        if (valResult.Status == LicenseStatus.Valid &&
            string.Equals(maxVerStr, "Unlimited", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (TryParseVersion(maxVerStr, "v", out var maxVer) && maxVer != null)
        {
            return targetVersion <= maxVer;
        }

        return false;
    }

    private LicenseValidationResult ValidateCurrentLicense(out string maxVerStr)
    {
        var profile = _core.CompanyProfile.Get();
        var serverConfig = _core.ServerConfigs.GetOrCreateGlobalConfig();
        var valResult = _licenseService.ValidateLicense(profile?.LicensePayload, serverConfig);
        maxVerStr = valResult.MaxAllowedVersion ?? string.Empty;
        return valResult;
    }

    private void SendWatchtowerUpdateRequest(string token, CancellationToken stoppingToken = default)
    {
        _logger.LogInformation("Triggering Watchtower auto-update for DigitalOcean deployment...");
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, "http://watchtower:8080/v1/update");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            _ = _httpClient.SendAsync(req, stoppingToken); // Fire and forget since container will be killed
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to trigger Watchtower update.");
        }
    }

    public Task TriggerWatchtowerUpdateAsync()
    {
        var token = GetWatchtowerToken();
        if (!string.IsNullOrEmpty(token))
        {
            if (!IsLatestUpdatePermittedByLicense(out var maxVerStr))
            {
                _logger.LogWarning(
                    "Manual Watchtower update blocked because target version ({LatestVersion}) exceeds or cannot be verified against the license ceiling ({MaxVerStr}).",
                    LatestVersion, maxVerStr);
                return Task.CompletedTask;
            }

            _logger.LogInformation("Manually triggering Watchtower auto-update for DigitalOcean deployment...");
            SendWatchtowerUpdateRequest(token);
        }
        return Task.CompletedTask;
    }

    public override void Dispose()
    {
        base.Dispose();
        _checkLock.Dispose();
    }
}

using System.Net;
using System.Reflection;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Aggregate;
using Spokes_Server.Core.Services.Licensing;
using Spokes_Server.Tests;

namespace Spokes_Server.Tests.Core.Services.Maintenance;

[Collection("EnvironmentVariableTests")]
public class ServerUpdateServiceTests : TestDataTestBase
{
    private readonly ServiceProvider _serviceProvider;
    private readonly Database _db;
    private readonly Mock<ILogger<ServerUpdateService>> _mockLogger;
    private readonly Mock<ILogger<LicenseValidationService>> _mockLicenseLogger;

    public ServerUpdateServiceTests()
    {
        var services = new ServiceCollection();

        var mockConfig = new Mock<IConfiguration>();
        mockConfig.Setup(c => c["DataPath"]).Returns(_testDataPath);
        mockConfig.Setup(c => c["SPOKES_MASTER_PASSWORD"]).Returns("UnitTest-Master-Password-2026!");
        services.AddSingleton<IConfiguration>(mockConfig.Object);

        services.AddLogging(builder => builder.AddConsole());
        services.AddSingleton<EncryptionService>();
        services.AddSpokesDatabase();

        _serviceProvider = services.BuildServiceProvider();
        _db = _serviceProvider.GetRequiredService<Database>();

        _mockLogger = new Mock<ILogger<ServerUpdateService>>();
        _mockLicenseLogger = new Mock<ILogger<LicenseValidationService>>();
    }

    public override void Dispose()
    {
        _serviceProvider.Dispose();
        base.Dispose();
    }

    public class TestableServerUpdateService : ServerUpdateService
    {
        public TestableServerUpdateService(
            ILogger<ServerUpdateService> logger,
            Database db,
            LicenseValidationService license,
            VersionMetadata version,
            IConfiguration? configuration = null,
            HttpClient? httpClient = null)
            : base(logger, db.CoreContext, license, version, configuration, httpClient) { }

        public Task RunExecuteAsync(CancellationToken token) => ExecuteAsync(token);
    }

    private LicenseValidationService CreateLicenseService()
    {
        return new LicenseValidationService(_mockLicenseLogger.Object);
    }

    private TestableServerUpdateService CreateService(VersionMetadata? version = null, IConfiguration? configuration = null, HttpClient? httpClient = null)
    {
        var ver = version ?? new VersionMetadata("dev");
        var license = CreateLicenseService();
        return new TestableServerUpdateService(_mockLogger.Object, _db, license, ver, configuration, httpClient);
    }

    #region Constructor Tests

    [Fact]
    public void Constructor_SetsProperties()
    {
        var version = new VersionMetadata("server-v2026.9.16");
        var license = CreateLicenseService();

        var service = new ServerUpdateService(_mockLogger.Object, _db.CoreContext, license, version);

        Assert.Equal(LicenseValidationService.AppVersion, service.CurrentVersion);
        Assert.Equal("server", service.Channel);
        Assert.Null(service.LatestVersion);
        Assert.False(service.IsUpdateAvailable);
    }

    [Fact]
    public void Constructor_WithConfiguration_SetsProperties()
    {
        var version = new VersionMetadata("server-v2026.9.16");
        var license = CreateLicenseService();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WATCHTOWER_HTTP_API_TOKEN"] = "test-token"
        }).Build();

        var service = new ServerUpdateService(_mockLogger.Object, _db.CoreContext, license, version, config);

        Assert.Equal(LicenseValidationService.AppVersion, service.CurrentVersion);
        Assert.Equal("server", service.Channel);
    }

    [Theory]
    [InlineData("test-v2026.1.0", "test")]
    [InlineData("beta-v2026.1.0", "beta")]
    [InlineData("server-v2026.1.0", "server")]
    [InlineData("addon-v2026.1.0", "addon")]
    [InlineData("addon-test-v2026.1.0", "addon-test")]
    [InlineData("dev", "unknown")]
    [InlineData("", "unknown")]
    public void Constructor_InitializesChannelFromVersionMetadata(string rawVersion, string expectedChannel)
    {
        var version = new VersionMetadata(rawVersion);
        var service = CreateService(version);

        Assert.Equal(expectedChannel, service.Channel);
    }

    [Theory]
    [InlineData("server", "spokes", "server-v")]
    [InlineData("beta", "spokes-beta", "beta-v")]
    [InlineData("test", "spokes-test", "test-v")]
    [InlineData("addon", "spokes-addon", "addon-v")]
    [InlineData("addon-test", "spokes-addon-test", "addon-test-v")]
    public void ResolveChannelTargets_MapsRepositoryAndTagPrefix(string channel, string expectedRepo, string expectedPrefix)
    {
        Assert.Equal(expectedRepo, ServerUpdateService.ResolveRepositoryName(channel));
        Assert.Equal(expectedPrefix, ServerUpdateService.ResolveTagPrefix(channel));
    }

    #endregion

    #region ExecuteAsync Tests

    [Fact]
    public async Task ExecuteAsync_WhenChannelIsUnknown_ReturnsImmediately()
    {
        var version = new VersionMetadata("dev");
        Assert.Equal("unknown", version.Channel);

        var service = CreateService(version);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var executeTask = service.RunExecuteAsync(cts.Token);

        var completedTask = await Task.WhenAny(executeTask, Task.Delay(2000, cts.Token));
        Assert.Same(executeTask, completedTask);
        await executeTask;

        Assert.True(executeTask.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData("server-v2026.1.0", "server")]
    [InlineData("beta-v2026.1.0", "beta")]
    [InlineData("test-v2026.1.0", "test")]
    public async Task ExecuteAsync_WhenChannelIsKnownChannel_ExitsGracefullyOnCancellation(string rawVersion, string expectedChannel)
    {
        var version = new VersionMetadata(rawVersion);
        Assert.Equal(expectedChannel, version.Channel);

        var service = CreateService(version);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var executeTask = service.RunExecuteAsync(cts.Token);
        await executeTask;

        Assert.True(executeTask.IsCompleted);
    }

    #endregion

    #region CheckForUpdatesAsync Tests

    [Fact]
    public async Task CheckForUpdatesAsync_WhenChannelIsUnknown_ReturnsImmediately()
    {
        var version = new VersionMetadata("dev");
        Assert.Equal("unknown", version.Channel);

        var service = CreateService(version);

        var exception = await Record.ExceptionAsync(() => service.CheckForUpdatesAsync());
        Assert.Null(exception);

        Assert.Null(service.LatestVersion);
        Assert.False(service.IsUpdateAvailable);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_WhenChannelIsKnownAndCancelled_ThrowsOperationCanceledException()
    {
        var version = new VersionMetadata("server-v2026.1.0");
        var service = CreateService(version);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CheckForUpdatesAsync(cts.Token));
    }

    [Fact]
    public async Task CheckForUpdatesAsync_WhenGhcrReturnsBareSemverTags_NormalizesLatestVersionAndFlagsUpdate()
    {
        var handler = new FakeGhcrHandler("{\"tags\":[\"2026.9.5\",\"2026.10\",\"2026.10.0\",\"2026.11\",\"2026.11.0\",\"latest\"]}");
        using var httpClient = new HttpClient(handler);
        var version = new VersionMetadata("server-v2026.9.5");
        var service = CreateService(version, httpClient: httpClient);

        await service.CheckForUpdatesAsync();

        Assert.Equal("server-v2026.11.0", service.LatestVersion);
        Assert.True(service.IsUpdateAvailable);
        Assert.NotNull(service.LastCheckedAt);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_WhenNewerMonthTagPublishedAfterThreeDigitPatch_SelectsHigherNumericVersion()
    {
        var handler = new FakeGhcrHandler("{\"tags\":[\"latest\",\"2026.11.98\",\"2026.11.99\",\"2026.11.100\",\"2026.12.0\",\"2026.12.1\"]}");
        using var httpClient = new HttpClient(handler);
        var service = CreateService(new VersionMetadata("test-v2026.11.88"), httpClient: httpClient);

        await service.CheckForUpdatesAsync();

        Assert.Equal("test-v2026.12.1", service.LatestVersion);
        Assert.True(service.IsUpdateAvailable);
        Assert.NotNull(service.LastCheckedAt);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_WhenNewerTagAppearsOnSubsequentCheck_UpdatesLatestVersionAndRetriggersAutoUpdateOncePerVersion()
    {
        var systemConfig = _db.CoreContext.SystemConfigs.Get();
        systemConfig.EnableAutoUpdate = true;
        _db.CoreContext.SystemConfigs.Save(systemConfig);

        var serverConfig = _db.CoreContext.ServerConfigs.GetOrCreateGlobalConfig();
        serverConfig.DatabaseCreationVersion = "test-v2026.11.88";
        _db.CoreContext.ServerConfigs.Save(serverConfig);

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WATCHTOWER_HTTP_API_TOKEN"] = "test-token"
        }).Build();

        int watchtowerCalls = 0;
        var currentTagsJson = "{\"tags\":[\"2026.11.100\"]}";
        using var watchtowerSignal = new SemaphoreSlim(0);

        using var httpClient = new HttpClient(new DynamicGhcrHandler(
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(currentTagsJson) },
            () =>
            {
                Interlocked.Increment(ref watchtowerCalls);
                watchtowerSignal.Release();
            }));

        var service = CreateService(new VersionMetadata("test-v2026.11.88"), configuration: config, httpClient: httpClient);

        // 1st poll: detects test-v2026.11.100 and triggers Watchtower
        await service.CheckForUpdatesAsync();
        Assert.True(await watchtowerSignal.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("test-v2026.11.100", service.LatestVersion);
        Assert.Equal(1, watchtowerCalls);

        // 2nd poll: newer test-v2026.12.1 published -> updates LatestVersion and triggers Watchtower again
        currentTagsJson = "{\"tags\":[\"2026.11.100\",\"2026.12.0\",\"2026.12.1\"]}";
        await service.CheckForUpdatesAsync();
        Assert.True(await watchtowerSignal.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("test-v2026.12.1", service.LatestVersion);
        Assert.Equal(2, watchtowerCalls);

        // 3rd poll: same version -> does not re-trigger Watchtower
        await service.CheckForUpdatesAsync();
        Assert.False(await watchtowerSignal.WaitAsync(TimeSpan.FromMilliseconds(150)));
        Assert.Equal(2, watchtowerCalls);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_WhenHighestTagNoLongerExceedsCurrentVersion_ClearsIsUpdateAvailable()
    {
        var currentTagsJson = "{\"tags\":[\"2026.12.1\"]}";
        using var httpClient = new HttpClient(new DynamicGhcrHandler(
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(currentTagsJson) }));
        var service = CreateService(new VersionMetadata("test-v2026.11.88"), httpClient: httpClient);

        await service.CheckForUpdatesAsync();
        Assert.True(service.IsUpdateAvailable);
        Assert.Equal("test-v2026.12.1", service.LatestVersion);

        currentTagsJson = "{\"tags\":[\"2026.11.88\"]}";
        await service.CheckForUpdatesAsync();
        Assert.False(service.IsUpdateAvailable);
        Assert.Equal("test-v2026.11.88", service.LatestVersion);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_FollowsGhcrLinkNextPaginationHeadersAcrossPages()
    {
        int tagPageRequests = 0;
        using var httpClient = new HttpClient(new DynamicGhcrHandler(req =>
        {
            tagPageRequests++;
            var uri = req.RequestUri!.ToString();
            if (!uri.Contains("last="))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"tags\":[\"2026.11.99\",\"2026.11.100\"]}")
                };
                resp.Headers.TryAddWithoutValidation("Link", "</v2/pcbeeqc/spokes-test/tags/list?n=2&last=2026.11.100>; rel=\"next\"");
                return resp;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"tags\":[\"2026.12.0\",\"2026.12.1\"]}")
            };
        }));

        var service = CreateService(new VersionMetadata("test-v2026.11.88"), httpClient: httpClient);
        await service.CheckForUpdatesAsync();

        Assert.Equal(2, tagPageRequests);
        Assert.Equal("test-v2026.12.1", service.LatestVersion);
        Assert.True(service.IsUpdateAvailable);
    }

    [Theory]
    [InlineData("</v2/pcbeeqc/spokes/tags/list?n=100&last=2026.11.0>; rel=\"next\"", true, "https://ghcr.io/v2/pcbeeqc/spokes/tags/list?n=100&last=2026.11.0")]
    [InlineData("<https://ghcr.io/v2/pcbeeqc/spokes/tags/list?last=2026.11.0>; rel=next", true, "https://ghcr.io/v2/pcbeeqc/spokes/tags/list?last=2026.11.0")]
    [InlineData("</v2/pcbeeqc/spokes/tags/list?last=2026.10.0>; rel=\"prev\", </v2/pcbeeqc/spokes/tags/list?last=2026.11.0>; rel=\"next\"", true, "https://ghcr.io/v2/pcbeeqc/spokes/tags/list?last=2026.11.0")]
    [InlineData("</v2/pcbeeqc/spokes/tags/list?last=2026.10.0>; rel=\"prev\"", false, null)]
    [InlineData("<https://evil.example/v2/pcbeeqc/spokes/tags/list?last=2026.11.0>; rel=\"next\"", false, null)]
    public void TryParseNextLinkUri_ParsesAndValidatesSameOriginNextLinks(string linkHeader, bool expectedSuccess, string? expectedUri)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.TryAddWithoutValidation("Link", linkHeader);
        var currentUri = new Uri("https://ghcr.io/v2/pcbeeqc/spokes/tags/list");

        bool success = ServerUpdateService.TryParseNextLinkUri(response.Headers, currentUri, out var nextUri);

        Assert.Equal(expectedSuccess, success);
        Assert.Equal(expectedUri, nextUri?.AbsoluteUri);
    }

    private sealed class DynamicGhcrHandler(
        Func<HttpRequestMessage, HttpResponseMessage> onTagsRequest,
        Action? onWatchtowerCall = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? string.Empty;
            if (url.Contains("watchtower", StringComparison.OrdinalIgnoreCase))
            {
                onWatchtowerCall?.Invoke();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }
            if (url.Contains("/token"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"token\":\"fake-ghcr-token\"}")
                });
            }

            return Task.FromResult(onTagsRequest(request));
        }
    }

    private sealed class FakeGhcrHandler : HttpMessageHandler
    {
        private readonly string _tagsJson;
        public FakeGhcrHandler(string tagsJson) => _tagsJson = tagsJson;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? string.Empty;
            if (url.Contains("/token"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"token\":\"fake-ghcr-token\"}")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_tagsJson)
            });
        }
    }

    #endregion

    #region TriggerWatchtowerUpdateAsync Tests

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task TriggerWatchtowerUpdateAsync_WhenTokenNotConfigured_ReturnsSafely(string? tokenValue)
    {
        var originalToken = Environment.GetEnvironmentVariable("WATCHTOWER_HTTP_API_TOKEN");
        try
        {
            Environment.SetEnvironmentVariable("WATCHTOWER_HTTP_API_TOKEN", tokenValue);
            var service = CreateService();

            var exception = await Record.ExceptionAsync(() => service.TriggerWatchtowerUpdateAsync());
            Assert.Null(exception);
        }
        finally
        {
            Environment.SetEnvironmentVariable("WATCHTOWER_HTTP_API_TOKEN", originalToken);
        }
    }

    #endregion

    #region TryParseVersion Tests

    [Theory]
    [InlineData("server-v2026.9.16", "server-v", "2026.9.16")]
    [InlineData("beta-v2026.10.1-preview+abc", "beta-v", "2026.10.1")]
    [InlineData("test-v1.2.3.4-security", "test-v", "1.2.3.4")]
    [InlineData("2026.5.0", "server-v", "2026.5.0")]
    public void TryParseVersion_ValidVersions_ReturnsTrueAndParsedVersion(string raw, string prefix, string expectedVersion)
    {
        bool success = ServerUpdateService.TryParseVersion(raw, prefix, out var version);

        Assert.True(success);
        Assert.NotNull(version);
        Assert.Equal(Version.Parse(expectedVersion), version);
    }

    [Theory]
    [InlineData(null, "server-v")]
    [InlineData("", "server-v")]
    [InlineData("   ", "server-v")]
    [InlineData("invalid-version", "server-v")]
    public void TryParseVersion_InvalidVersions_ReturnsFalse(string? raw, string prefix)
    {
        bool success = ServerUpdateService.TryParseVersion(raw!, prefix, out var version);

        Assert.False(success);
        Assert.Null(version);
    }

    [Fact]
    public async Task IsLatestUpdatePermittedByLicense_And_TriggerWatchtower_FailClosedOnTamperedOrBlockedCeiling()
    {
        var originalToken = Environment.GetEnvironmentVariable("WATCHTOWER_HTTP_API_TOKEN");
        try
        {
            Environment.SetEnvironmentVariable("WATCHTOWER_HTTP_API_TOKEN", "test-token");
            var profile = _db.CompanyProfile.Get();
            profile.LicensePayload = "{\"licenseId\":\"tampered\",\"signature\":\"invalid\"}";
            _db.CompanyProfile.Save(profile);

            var triggered = false;
            using var httpClient = new HttpClient(new FakeGhcrWithCallbackHandler(
                "{\"tags\":[\"2026.12.0\"]}",
                () => triggered = true));
            var service = CreateService(new VersionMetadata("server-v2026.9.5"), httpClient: httpClient);

            await service.CheckForUpdatesAsync();
            Assert.True(service.IsUpdateAvailable);
            Assert.Equal("server-v2026.12.0", service.LatestVersion);
            Assert.False(service.IsLatestUpdatePermittedByLicense(out _));

            await service.TriggerWatchtowerUpdateAsync();
            await Task.Delay(50);
            Assert.False(triggered);
        }
        finally
        {
            Environment.SetEnvironmentVariable("WATCHTOWER_HTTP_API_TOKEN", originalToken);
        }
    }

    [Fact]
    public async Task IsLatestUpdatePermittedByLicense_And_TriggerWatchtower_FailClosedWhenLatestVersionEmptyAndLicenseInvalid()
    {
        var originalToken = Environment.GetEnvironmentVariable("WATCHTOWER_HTTP_API_TOKEN");
        try
        {
            Environment.SetEnvironmentVariable("WATCHTOWER_HTTP_API_TOKEN", "test-token");
            var profile = _db.CompanyProfile.Get();
            profile.LicensePayload = "{\"licenseId\":\"tampered\",\"signature\":\"invalid\"}";
            _db.CompanyProfile.Save(profile);

            var triggered = false;
            using var httpClient = new HttpClient(new FakeGhcrWithCallbackHandler(
                "{\"tags\":[]}",
                () => triggered = true));
            var service = CreateService(new VersionMetadata("server-v2026.9.5"), httpClient: httpClient);

            Assert.True(string.IsNullOrWhiteSpace(service.LatestVersion));
            Assert.False(service.IsLatestUpdatePermittedByLicense(out _));

            await service.TriggerWatchtowerUpdateAsync();
            await Task.Delay(50);
            Assert.False(triggered);
        }
        finally
        {
            Environment.SetEnvironmentVariable("WATCHTOWER_HTTP_API_TOKEN", originalToken);
        }
    }

    private sealed class FakeGhcrWithCallbackHandler(string tagsJson, Action onWatchtowerCall) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? string.Empty;
            if (url.Contains("watchtower", StringComparison.OrdinalIgnoreCase))
            {
                onWatchtowerCall();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }
            if (url.Contains("/token"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"token\":\"fake-ghcr-token\"}") });

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(tagsJson) });
        }
    }

    #endregion
}

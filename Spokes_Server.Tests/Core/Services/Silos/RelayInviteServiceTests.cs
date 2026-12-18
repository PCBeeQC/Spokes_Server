using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Licensing;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Silos;
using Xunit;

namespace Spokes_Server.Tests.Core.Services.Silos;

public sealed class RelayInviteServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly DiskPersistenceService _disk;

    public RelayInviteServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"Spokes_RelayInviteTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _disk = new DiskPersistenceService(NullLogger<DiskPersistenceService>.Instance);
    }

    public void Dispose()
    {
        _disk.Dispose();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task RegisterAndRevoke_PersistsShortCodeAcrossDiskReload_AndCallsRelayRevoke()
    {
        var config = BuildConfig(demoMode: true);
        var (core, hr, admin) = BuildContexts(config);

        var requestedUrls = new List<string>();
        var relayClient = new SpokesRelayClient(
            new StubHttpClientFactory(req =>
            {
                requestedUrls.Add(req.RequestUri!.AbsoluteUri);
                if (req.RequestUri.AbsolutePath.EndsWith("/api/relay-invite", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new
                        {
                            code = "K7M9P2QX",
                            formattedCode = "K7M9-P2QX",
                            joinUrl = "https://join.spokes.sh/K7M9-P2QX"
                        }), Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"deleted":true}""", Encoding.UTF8, "application/json")
                };
            }),
            configuration: config);

        var licenseSvc = new LicenseValidationService(NullLogger<LicenseValidationService>.Instance);
        var relayInviteSvc = new RelayInviteService(core, relayClient, licenseSvc, new SiloStateService(), config, NullLogger<RelayInviteService>.Instance);

        Assert.True(relayInviteSvc.CanUseRelayInvites(out _));

        var comm = BuildCommunicationContext(config, core.CompanyProfile);
        var siloService = new SiloService(core, hr, comm, new SiloStateService(), new ChatStateService());
        var joinService = new SiloJoinService(core, hr, siloService, relayInviteService: relayInviteSvc);

        var created = joinService.CreateInviteLink(new CreateSiloInviteLinkRequest(
            SiloId: null,
            Label: "Mom & Dad",
            ExpiresAtUtc: null), admin.Id);
        Assert.True(created.IsSuccess);

        var reg = await relayInviteSvc.TryRegisterRelayInviteAsync(created.Value!.Link, created.Value.RawToken);
        Assert.True(reg.IsSuccess);
        Assert.Equal("K7M9-P2QX", reg.Value!.FormattedCode);
        Assert.Equal("https://join.spokes.sh/K7M9-P2QX", reg.Value.JoinUrl);

        // Verify disk persistence across fresh repository reload
        await _disk.FlushAllAsync();
        var reloaded = new SiloInviteLinkRepository(_disk, config).GetById(created.Value.Link.Id);
        Assert.NotNull(reloaded);
        Assert.Equal("K7M9-P2QX", reloaded!.RelayShortCode);

        // Revoking via RelayInviteService hits /api/relay-invite/K7M9-P2QX/revoke
        var revoked = await relayInviteSvc.TryRevokeRelayInviteAsync(reloaded.RelayShortCode);
        Assert.True(revoked);
        Assert.Contains(requestedUrls, u => u.Contains("/api/relay-invite/K7M9-P2QX/revoke", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RegisterRelayInvite_WhenUnlicensedAndNotDemo_FailsClosedWithLicenseExpired()
    {
        var config = BuildConfig(demoMode: false);
        var (core, _, _) = BuildContexts(config);

        // Seed an invalid license payload so license check fails closed
        var profile = core.CompanyProfile.Get();
        profile.LicensePayload = "invalid-expired-license-payload";
        core.CompanyProfile.Save(profile);

        int httpCalls = 0;
        var relayClient = new SpokesRelayClient(
            new StubHttpClientFactory(_ =>
            {
                httpCalls++;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }),
            configuration: config);

        var relayInviteSvc = new RelayInviteService(core, relayClient, new LicenseValidationService(NullLogger<LicenseValidationService>.Instance), new SiloStateService(), config);

        Assert.False(relayInviteSvc.CanUseRelayInvites(out _));

        var link = new SiloInviteLink { Id = "inv-1", Label = "Test" };
        var res = await relayInviteSvc.TryRegisterRelayInviteAsync(link, "tok_synthetic_12345678");
        Assert.False(res.IsSuccess);
        Assert.Equal("LICENSE_EXPIRED", res.Code);
        Assert.Equal(0, httpCalls);
    }

    private IConfiguration BuildConfig(bool demoMode) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataPath"] = _tempDir,
                ["SPOKES_MASTER_PASSWORD"] = "SyntheticTestMasterPass!2026",
                ["Spokes_DemoMode"] = demoMode ? "true" : "false",
                ["Spokes:PushRelayUrl"] = "https://relay.acme.test/api/relay-push",
                ["Spokes:PushRelayKey"] = "synthetic-relay-key"
            })
            .Build();

    private (CoreContext Core, HrContext Hr, Employee Admin) BuildContexts(IConfiguration config)
    {
        var companyProfileRepo = new CompanyProfileRepository(_disk, config);
        var openIdRepo = new OpenIdAccountRepository(_disk, config);
        var serverConfigRepo = new ServerConfigRepository(_disk, config);
        var systemConfigRepo = new SystemConfigRepository(_disk, config);
        var deviceSessionRepo = new DeviceSessionRepository(_disk, config);
        var demoConfigRepo = new DemoConfigRepository(_disk, config);
        var shareLinkRepo = new ExternalShareLinkRepository(_disk, config);
        var shareGuestRepo = new ExternalGuestSessionRepository(_disk, config);
        var siloRepo = new SiloRepository(_disk, config);
        var inviteLinkRepo = new SiloInviteLinkRepository(_disk, config);
        var joinRequestRepo = new SiloJoinRequestRepository(_disk, config);

        companyProfileRepo.Save(new CompanyProfile { CompanyName = "Acme Family", Edition = "Family" });
        systemConfigRepo.Save(new SystemConfig { IsSetupComplete = true, ServerPublicUrl = "https://family.acme.test" });

        var employeeRepo = new EmployeeRepository(_disk, config);
        var teamRepo = new TeamRepository(_disk, config);
        var calendarRepo = new CalendarEventRepository(_disk, config);

        var admin = new Employee { Id = "emp-admin", FirstName = "Admin", LastName = "Owner", Email = "admin@acme.test", IsActive = true, IsAdmin = true };
        employeeRepo.Save(admin);

        var core = new CoreContext(
            companyProfileRepo,
            openIdRepo,
            serverConfigRepo,
            systemConfigRepo,
            deviceSessionRepo,
            demoConfigRepo,
            shareLinkRepo,
            shareGuestRepo,
            siloRepo,
            inviteLinkRepo,
            joinRequestRepo);
        var hr = new HrContext(employeeRepo, teamRepo, calendarRepo);
        return (core, hr, admin);
    }

    private CommunicationContext BuildCommunicationContext(IConfiguration config, CompanyProfileRepository companyProfileRepo) =>
        new(
            new ChatChannelRepository(_disk, config),
            new ChatCategoryRepository(_disk, config),
            new ChatMessageRepository(_disk, config, companyProfileRepo),
            new ChatReadStateRepository(_disk, config, companyProfileRepo),
            new ReportedMessageRepository(_disk, config),
            new AlbumRepository(_disk, config),
            companyProfileRepo,
            new PhysicalVoiceRoomRepository(_disk, config),
            new ChatPollRepository(_disk, config),
            new ArrivalCheckInRepository(_disk, config),
            new MeetingRoomRepository(_disk, config));

    private sealed class StubHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubMessageHandler(handler));

        private sealed class StubMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(handler(request));
        }
    }
}

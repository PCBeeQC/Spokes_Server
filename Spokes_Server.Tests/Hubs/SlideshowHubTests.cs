namespace Spokes_Server.Tests.Hubs;

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Aggregate;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Hubs;
using Xunit;

public class SlideshowHubTests : IDisposable
{
    private readonly string _testDataDir;
    private readonly DiskPersistenceService _writer;
    private readonly Mock<Database> _mockDb;
    private readonly AlbumRepository _albums;
    private readonly EmployeeRepository _employees;
    private readonly DeviceSessionRepository _deviceSessions;
    private readonly ChatChannelRepository _channels;
    private readonly SlideshowSessionService _sessionService;
    private readonly FileTokenService _fileTokenService;
    private readonly ScopedKeystoreService _keystoreService;
    private readonly AlbumService _albumService;
    private readonly UserService _userService;
    private readonly Mock<IChatChannelAccessService> _mockChatAccess;
    private readonly Mock<IHubCallerClients> _mockClients;
    private readonly Mock<ISingleClientProxy> _mockSingleClientProxy;
    private readonly Mock<IClientProxy> _mockGroupProxy;
    private readonly Mock<IGroupManager> _mockGroups;
    private readonly Mock<HubCallerContext> _mockContext;

    public SlideshowHubTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), $"Spokes_Test_SlideshowHub_{Guid.NewGuid()}");

        var mockConfig = new Mock<IConfiguration>();
        mockConfig.Setup(c => c["DataPath"]).Returns(_testDataDir);
        mockConfig.Setup(c => c["SPOKES_MASTER_PASSWORD"]).Returns("UnitTest-Master-Password-2026!");

        var mockPersistenceLogger = new Mock<ILogger<DiskPersistenceService>>();
        _writer = new DiskPersistenceService(mockPersistenceLogger.Object);

        _channels = new ChatChannelRepository(_writer, mockConfig.Object);
        _employees = new EmployeeRepository(_writer, mockConfig.Object);
        _deviceSessions = new DeviceSessionRepository(_writer, mockConfig.Object);
        _albums = new AlbumRepository(_writer, mockConfig.Object);
        var openIdAccounts = new OpenIdAccountRepository(_writer, mockConfig.Object);

        _mockDb = new Mock<Database>();
        _mockDb.Setup(d => d.Albums).Returns(_albums);
        _mockDb.Setup(d => d.Employees).Returns(_employees);
        _mockDb.Setup(d => d.DeviceSessions).Returns(_deviceSessions);

        _sessionService = new SlideshowSessionService();

        var mockDataProtection = new Mock<IDataProtectionProvider>();
        var mockProtector = new Mock<IDataProtector>();
        mockDataProtection.Setup(p => p.CreateProtector(It.IsAny<string>())).Returns(mockProtector.Object);
        mockProtector.Setup(p => p.Protect(It.IsAny<byte[]>())).Returns((byte[] b) => b);
        mockProtector.Setup(p => p.Unprotect(It.IsAny<byte[]>())).Returns((byte[] b) => b);

        _keystoreService = new ScopedKeystoreService(mockDataProtection.Object);
        _fileTokenService = new FileTokenService(mockDataProtection.Object, new MemoryCache(new MemoryCacheOptions()));

        var companyProfiles = new CompanyProfileRepository(_writer, mockConfig.Object);
        var serverConfigs = new ServerConfigRepository(_writer, mockConfig.Object);
        var escrow = new Mock<ServerEscrowService>(companyProfiles, serverConfigs, new Mock<ICryptoService>().Object, new Mock<ILogger<ServerEscrowService>>().Object, mockConfig.Object);
        var shComm = new Spokes_Server.Aggregate.Contexts.CommunicationContext(_channels, null!, null!, null!, null!, _albums, null!, null!, null!, null!);
        var shHr = new Spokes_Server.Aggregate.Contexts.HrContext(_employees, new Spokes_Server.Core.Data.Repositories.HR.TeamRepository(_writer, mockConfig.Object), null!);
        _albumService = new AlbumService(shComm, shHr, new Mock<ICryptoService>().Object, escrow.Object, new ChatAuthorizationService(shComm, shHr));

        var mockAuthState = new Mock<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider>();
        _userService = new UserService(mockAuthState.Object, new Spokes_Server.Aggregate.Contexts.HrContext(_employees, null!, null!), new Spokes_Server.Aggregate.Contexts.CoreContext(null!, openIdAccounts, null!, null!, null!, null!));
        _mockChatAccess = new Mock<IChatChannelAccessService>();

        _mockClients = new Mock<IHubCallerClients>();
        _mockSingleClientProxy = new Mock<ISingleClientProxy>();
        _mockGroupProxy = new Mock<IClientProxy>();
        _mockGroups = new Mock<IGroupManager>();
        _mockContext = new Mock<HubCallerContext>();

        _mockClients.Setup(c => c.Client(It.IsAny<string>())).Returns(_mockSingleClientProxy.Object);
        _mockClients.Setup(c => c.Group(It.IsAny<string>())).Returns(_mockGroupProxy.Object);
    }

    public void Dispose()
    {
        if (Directory.Exists(_testDataDir))
        {
            try { Directory.Delete(_testDataDir, true); } catch { }
        }
        _writer.Dispose();
    }

    private SlideshowHub CreateHub(string? userId = "user-1", string connectionId = "conn-1")
    {
        var contextMock = new Mock<HubCallerContext>();
        if (userId != null)
        {
            var claims = new[] { new Claim("sub", userId), new Claim("EmployeeId", userId) };
            var identity = new ClaimsIdentity(claims, "TestAuthType");
            var principal = new ClaimsPrincipal(identity);
            contextMock.Setup(c => c.User).Returns(principal);
        }
        else
        {
            contextMock.Setup(c => c.User).Returns((ClaimsPrincipal?)null);
        }

        contextMock.Setup(c => c.ConnectionId).Returns(connectionId);

        return new SlideshowHub(
            _sessionService,
            _mockDb.Object,
            _albumService,
            _userService,
            _keystoreService,
            new ServiceCollection().BuildServiceProvider(),
            new Mock<ILogger<SlideshowHub>>().Object)
        {
            Context = contextMock.Object,
            Clients = _mockClients.Object,
            Groups = _mockGroups.Object
        };
    }

    [Fact]
    public async Task RequestPairingCode_GeneratesSessionAndAddsToGroup()
    {
        var hub = CreateHub("user-1", "tv-conn-123");

        var session = await hub.RequestPairingCode();

        Assert.NotNull(session);
        Assert.Equal(6, session.PairingPin.Length);
        Assert.Equal("tv-conn-123", session.TvConnectionId);
        _mockGroups.Verify(g => g.AddToGroupAsync("tv-conn-123", $"session_{session.SessionId}", default), Times.Once);
    }

    [Fact]
    public async Task PairWithTv_Fails_WhenUnauthenticated()
    {
        var hub = CreateHub(userId: null, connectionId: "host-conn-1");

        var result = await hub.PairWithTv("123456", "album-1");

        Assert.False(result.IsSuccess);
        Assert.Equal("UNAUTHORIZED", result.Code);
    }

    [Fact]
    public async Task PairWithTv_Succeeds_ForAlbumOwner()
    {
        var emp = new Employee { Id = "owner-1", FirstName = "Alice", LastName = "Smith", Permissions = [AppPermissions.Albums.View] };
        _employees.Save(emp);

        var album = new Album
        {
            Id = "album-owner",
            Title = "Vacation Photos",
            OwnerId = "owner-1",
            IsEncrypted = false,
            Media = [new AlbumMedia { Id = "m1", FileName = "beach.jpg", FilePath = "/spokesapi/files/albums/album-owner/beach.jpg", ContentType = "image/jpeg" }]
        };
        _albums.Save(album);

        // TV creates session
        var tvSession = _sessionService.CreateSession("tv-screen-conn");
        string pin = tvSession.PairingPin;

        var hub = CreateHub(userId: "owner-1", connectionId: "host-phone-conn");

        var result = await hub.PairWithTv(pin, "album-owner", initialIndex: 0);

        Assert.True(result.IsSuccess);
        Assert.Equal(tvSession.SessionId, result.Value);

        // TV client should have received "SessionStarted" with ?st= capability token on URLs
        _mockClients.Verify(c => c.Client("tv-screen-conn"), Times.AtLeastOnce);
        _mockSingleClientProxy.Verify(p => p.SendCoreAsync(
            "SessionStarted",
            It.Is<object[]>(args =>
                args.Length == 1 &&
                args[0] is SlideshowStagePayload &&
                ((SlideshowStagePayload)args[0]).Items.Count == 1 &&
                ((SlideshowStagePayload)args[0]).Items[0].Url.Contains("?st=") &&
                ((SlideshowStagePayload)args[0]).Items[0].ThumbnailUrl.Contains("/thumb?st=")),
            default), Times.Once);
    }

    private Employee SeedAuthorizedHostAndAlbum(string ownerId = "owner-1", string albumId = "album-1")
    {
        var owner = new Employee
        {
            Id = ownerId,
            FirstName = "Host",
            LastName = "Owner",
            IsActive = true,
            Permissions = [AppPermissions.Albums.View]
        };
        _employees.Save(owner);
        _albums.Save(new Album { Id = albumId, Title = "Test Album", OwnerId = ownerId, IsEncrypted = false });
        return owner;
    }

    [Fact]
    public async Task NavigateSlide_SucceedsForHost_ThrowsForNonHost()
    {
        var owner = SeedAuthorizedHostAndAlbum();
        var session = _sessionService.CreateSession("tv-screen-conn");
        _sessionService.TryPair(session.PairingPin, "owner-1", "host-conn-verified", "album-1", out _, out _);

        var hostHub = CreateHub("owner-1", "host-conn-verified");
        await hostHub.NavigateSlide(session.SessionId, 3);

        // Verified host successfully dispatches slide change to TV
        _mockSingleClientProxy.Verify(p => p.SendCoreAsync("SlideChanged", It.Is<object[]>(args => (int)args[0] == 3), default), Times.Once);

        // Non-host caller throws HubException
        var imposterHub = CreateHub("imposter", "imposter-conn");
        await Assert.ThrowsAsync<HubException>(() => imposterHub.NavigateSlide(session.SessionId, 5));

        // Revoking Albums.View mid-session rejects subsequent NavigateSlide & ends session
        owner.Permissions.Clear();
        _employees.Save(owner);
        await Assert.ThrowsAsync<HubException>(() => hostHub.NavigateSlide(session.SessionId, 4));
        Assert.Null(_sessionService.GetSessionById(session.SessionId));
    }

    [Theory]
    [InlineData("VaultLocked")]
    [InlineData("Revoked")]
    public async Task NavigateSlide_WhenEncryptedSessionDeviceVaultLockedOrRevoked_RejectsAndEndsSession(string scenario)
    {
        var owner = new Employee
        {
            Id = $"owner-{scenario}",
            FirstName = "Host",
            LastName = "Owner",
            IsActive = true,
            Permissions = [AppPermissions.Albums.View]
        };
        _employees.Save(owner);
        _albums.Save(new Album
        {
            Id = $"album-enc-{scenario}",
            Title = "Encrypted Album",
            OwnerId = owner.Id,
            IsEncrypted = true,
            EncryptedAlbumKeys = new Dictionary<string, string> { [owner.Id] = "encrypted-album-key" }
        });

        var devSession = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = $"ds-hub-{scenario}",
            EmployeeId = owner.Id,
            HasVaultCookie = true,
            ExpiresAt = DateTime.UtcNow.AddDays(1)
        };
        _deviceSessions.Save(devSession);

        var session = _sessionService.CreateSession("tv-screen-conn");
        _sessionService.TryPair(
            session.PairingPin,
            owner.Id,
            $"host-conn-{scenario}",
            $"album-enc-{scenario}",
            out _,
            out _,
            hostDeviceSessionId: devSession.Id,
            requiresUnlockedVault: true);

        var hostHub = CreateHub(owner.Id, $"host-conn-{scenario}");
        await hostHub.NavigateSlide(session.SessionId, 1);

        if (scenario == "VaultLocked")
        {
            devSession.HasVaultCookie = false;
        }
        else
        {
            devSession.RevokedAt = DateTime.UtcNow;
        }
        _deviceSessions.Save(devSession);

        await Assert.ThrowsAsync<HubException>(() => hostHub.NavigateSlide(session.SessionId, 2));
        _mockSingleClientProxy.Verify(p => p.SendCoreAsync("SessionEnded", It.IsAny<object[]>(), default), Times.AtLeastOnce);
        Assert.Null(_sessionService.GetSessionById(session.SessionId));
    }

    [Fact]
    public async Task SyncZoom_DispatchesToTvClient()
    {
        SeedAuthorizedHostAndAlbum();
        var session = _sessionService.CreateSession("tv-screen-conn");
        _sessionService.TryPair(session.PairingPin, "owner-1", "host-conn-verified", "album-1", out _, out _);

        var hostHub = CreateHub("owner-1", "host-conn-verified");
        await hostHub.SyncZoom(session.SessionId, 2.0, 50.0, -30.0);

        _mockSingleClientProxy.Verify(p => p.SendCoreAsync("ZoomUpdated", It.Is<object[]>(args => (double)args[0] == 2.0), default), Times.Once);
    }

    [Fact]
    public async Task SyncVideoControl_DispatchesToTvClient_WithLooping()
    {
        SeedAuthorizedHostAndAlbum();
        var session = _sessionService.CreateSession("tv-screen-conn");
        _sessionService.TryPair(session.PairingPin, "owner-1", "host-conn-verified", "album-1", out _, out _);

        var hostHub = CreateHub("owner-1", "host-conn-verified");
        await hostHub.SyncVideoControl(session.SessionId, isPlaying: true, currentTime: 15.2, isMuted: false, isLooping: true);

        _mockSingleClientProxy.Verify(p => p.SendCoreAsync("VideoControlUpdated", It.Is<object[]>(args => 
            (bool)args[0] == true &&
            Math.Abs((double)args[1] - 15.2) < 0.01 &&
            (bool)args[2] == false &&
            (bool)args[3] == true
        ), default), Times.Once);
    }

    [Fact]
    public async Task EndSession_RejectsUnauthorizedCaller_AndNotifiesBothPeersForHost()
    {
        var hostEmp = new Employee { Id = "owner-1", IsActive = true };
        var attackerEmp = new Employee { Id = "attacker-1", IsActive = true };
        _employees.Save(hostEmp);
        _employees.Save(attackerEmp);

        var session = _sessionService.CreateSession("tv-screen-conn", SlideshowDisplayKind.SignalRCastReceiver);
        _sessionService.TryPair(session.PairingPin, "owner-1", "host-conn-verified", "album-1", out _, out _);

        var attackerHub = CreateHub("attacker-1", "attacker-conn");
        await attackerHub.EndSession(session.SessionId);
        Assert.NotNull(_sessionService.GetSessionById(session.SessionId));

        var hostHub = CreateHub("owner-1", "host-conn-verified");
        await hostHub.EndSession(session.SessionId);

        _mockSingleClientProxy.Verify(p => p.SendCoreAsync("SessionEnded", It.IsAny<object[]>(), default), Times.AtLeastOnce);
        Assert.Null(_sessionService.GetSessionById(session.SessionId));
    }

    [Fact]
    public async Task RebindTvConnection_RequiresDisconnectedCastReceiverAndValidTvSecret()
    {
        var session = _sessionService.CreateSession("tv-screen-conn", SlideshowDisplayKind.SignalRCastReceiver);
        _sessionService.TryPair(session.PairingPin, "owner-1", "host-conn-verified", "album-1", out _, out _);

        // Rejected before disconnect even with valid secret
        var prematureHub = CreateHub(userId: null, connectionId: "tv-premature-conn");
        Assert.False(await prematureHub.RebindTvConnection(session.SessionId, session.TvSecret));

        // Simulate TV disconnect
        _sessionService.HandleDisconnect("tv-screen-conn");

        // Rejected with wrong secret
        var hijackHub = CreateHub(userId: null, connectionId: "attacker-tv-conn");
        Assert.False(await hijackHub.RebindTvConnection(session.SessionId, "wrong-secret"));

        // Succeeds after disconnect with valid TvSecret
        var tvHub = CreateHub(userId: null, connectionId: "tv-reconnected-conn");
        bool result = await tvHub.RebindTvConnection(session.SessionId, session.TvSecret);

        Assert.True(result);
        var updated = _sessionService.GetSessionById(session.SessionId);
        Assert.NotNull(updated);
        Assert.Equal("tv-reconnected-conn", updated.TvConnectionId);
        _mockGroups.Verify(g => g.AddToGroupAsync("tv-reconnected-conn", $"session_{session.SessionId}", default), Times.Once);
    }

    [Fact]
    public async Task OnDisconnectedAsync_WhenPairedTvDisconnects_DoesNotNotifyHost()
    {
        var session = _sessionService.CreateSession("tv-screen-conn");
        _sessionService.TryPair(session.PairingPin, "owner-1", "host-conn-verified", "album-1", out _, out _);

        var tvHub = CreateHub(userId: null, connectionId: "tv-screen-conn");
        await tvHub.OnDisconnectedAsync(null);

        // Host should NOT receive SessionEnded because the TV is allowed to reconnect
        _mockSingleClientProxy.Verify(p => p.SendCoreAsync("SessionEnded", It.IsAny<object[]>(), default), Times.Never);
        Assert.NotNull(_sessionService.GetSessionById(session.SessionId));
    }

    [Fact]
    public async Task OnDisconnectedAsync_WhenHostDisconnects_NotifiesTvAndEndsSession()
    {
        var session = _sessionService.CreateSession("tv-screen-conn");
        _sessionService.TryPair(session.PairingPin, "owner-1", "host-conn-verified", "album-1", out _, out _);

        var hostHub = CreateHub(userId: "owner-1", connectionId: "host-conn-verified");
        await hostHub.OnDisconnectedAsync(null);

        // TV should receive SessionEnded
        _mockSingleClientProxy.Verify(p => p.SendCoreAsync("SessionEnded", It.IsAny<object[]>(), default), Times.Once);
        Assert.Null(_sessionService.GetSessionById(session.SessionId));
    }

    [Fact]
    public async Task ReportTvVideoTelemetry_ValidCastSenderDispatchesEvents_AndRejectsUnauthorizedOrInvalidInputs()
    {
        SeedAuthorizedHostAndAlbum();
        var session = _sessionService.CreateSession("cast-tv-conn", SlideshowDisplayKind.SignalRCastReceiver);
        _sessionService.TryPair(session.PairingPin, "owner-1", "host-conn-verified", "album-1", out _, out _);

        double? knownDuration = null;
        var timeUpdates = new List<(double Time, bool Playing, double Duration)>();
        int endedCount = 0;

        _sessionService.OnTvVideoDurationKnown += (sId, dur) => { if (sId == session.SessionId) knownDuration = dur; };
        _sessionService.OnTvVideoTimeUpdated += (sId, time, playing, dur) => { if (sId == session.SessionId) timeUpdates.Add((time, playing, dur)); };
        _sessionService.OnTvVideoEnded += (sId) => { if (sId == session.SessionId) endedCount++; };

        var castHub = CreateHub(userId: null, connectionId: "cast-tv-conn");
        var wrongConnHub = CreateHub(userId: null, connectionId: "other-conn");

        // Wrong secret, wrong connection, and non-finite/negative values are ignored
        await castHub.ReportTvVideoDuration(session.SessionId, "wrong-secret", 30.0);
        await wrongConnHub.ReportTvVideoDuration(session.SessionId, session.TvSecret, 30.0);
        await castHub.ReportTvVideoDuration(session.SessionId, session.TvSecret, -5.0);
        await castHub.ReportTvVideoDuration(session.SessionId, session.TvSecret, double.NaN);
        await castHub.ReportTvVideoTime(session.SessionId, session.TvSecret, -1.0, true, 30.0);
        await castHub.ReportTvVideoTime(session.SessionId, session.TvSecret, double.PositiveInfinity, true, 30.0);
        await wrongConnHub.ReportTvVideoEnded(session.SessionId, session.TvSecret);

        Assert.Null(knownDuration);
        Assert.Empty(timeUpdates);
        Assert.Equal(0, endedCount);

        // Valid Cast receiver telemetry dispatches cleanly
        await castHub.ReportTvVideoDuration(session.SessionId, session.TvSecret, 42.5);
        await castHub.ReportTvVideoTime(session.SessionId, session.TvSecret, 12.4, true, 42.5);
        await castHub.ReportTvVideoEnded(session.SessionId, session.TvSecret);

        Assert.Equal(42.5, knownDuration);
        Assert.Single(timeUpdates);
        Assert.Equal((12.4, true, 42.5), timeUpdates[0]);
        Assert.Equal(1, endedCount);
    }
}

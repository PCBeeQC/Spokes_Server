namespace Spokes_Server.Tests.Controllers;

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Spokes_Server.Aggregate;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Controllers;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Storage;
using Xunit;

public class SlideshowMediaControllerTests : IDisposable
{
    private readonly SlideshowSessionService _sessionService;
    private readonly SlideshowMediaController _controller;
    private readonly string _tempDir;

    public SlideshowMediaControllerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"slideshow_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        _sessionService = new SlideshowSessionService();
        _controller = new SlideshowMediaController(
            _sessionService,
            NullLogger<SlideshowMediaController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };
    }

    [Theory]
    [InlineData("", "media-1")]
    [InlineData("sess-1", "")]
    [InlineData("  ", "  ")]
    public async Task GetMedia_InvalidParameters_ReturnsBadRequest(string sessionId, string mediaId)
    {
        var result = await _controller.GetMedia(sessionId, mediaId);
        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task GetMedia_NonExistentSession_ReturnsForbidden403()
    {
        var result = await _controller.GetMedia("non-existent-session", "media-1");
        var objResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(403, objResult.StatusCode);
    }

    [Fact]
    public async Task GetMedia_UnpairedSession_ReturnsForbidden403()
    {
        var session = _sessionService.CreateSession("tv-conn-1");
        // Not paired yet
        var result = await _controller.GetMedia(session.SessionId, "media-1");
        var objResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(403, objResult.StatusCode);
    }

    [Fact]
    public async Task GetMedia_ActiveSessionWithoutBridge_ReturnsForbidden403()
    {
        var session = _sessionService.CreateSession("tv-conn-1");
        _sessionService.TryPair(session.PairingPin, "user-1", "host-1", "album-1", out _, out _, fileBridge: null);

        var result = await _controller.GetMedia(session.SessionId, "media-1");
        var objResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(403, objResult.StatusCode);
    }

    [Fact]
    public async Task GetMedia_ExpiredSession_ReturnsForbidden403()
    {
        var mockBridge = new Mock<ISlideshowFileBridge>();
        var session = _sessionService.CreateSession("tv-conn-1");
        _sessionService.TryPair(session.PairingPin, "user-1", "host-1", "album-1", out var pairedSession, out _, mockBridge.Object);

        // Force expiration
        pairedSession!.ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-5);

        var result = await _controller.GetMedia(session.SessionId, "media-1");
        var objResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(403, objResult.StatusCode);
    }

    [Fact]
    public async Task GetMedia_WhenSessionEnds_ImmediatelyReturnsForbidden403()
    {
        var mockBridge = new Mock<ISlideshowFileBridge>();
        mockBridge.Setup(b => b.GetMediaAsync("media-1", false, It.IsAny<CancellationToken>())).ReturnsAsync(new OkResult());

        var session = _sessionService.CreateSession("tv-conn-1");
        _sessionService.TryPair(session.PairingPin, "user-1", "host-1", "album-1", out _, out _, mockBridge.Object);

        // Works while session is active with valid capability secret
        var activeResult = await _controller.GetMedia(session.SessionId, "media-1", session.TvSecret);
        Assert.IsType<OkResult>(activeResult);

        // Presenter ends the session
        _sessionService.EndSession(session.SessionId);

        // Immediate 403 Forbidden even with secret
        var endedResult = await _controller.GetMedia(session.SessionId, "media-1", session.TvSecret);
        var objResult = Assert.IsType<ObjectResult>(endedResult);
        Assert.Equal(403, objResult.StatusCode);
    }

    [Fact]
    public async Task GetMedia_MissingOrInvalidCapabilitySecret_ReturnsForbidden403_UnlessAuthenticatedHost()
    {
        var mockBridge = new Mock<ISlideshowFileBridge>();
        mockBridge.Setup(b => b.GetMediaAsync("photo-1", false, It.IsAny<CancellationToken>())).ReturnsAsync(new OkResult());

        var session = _sessionService.CreateSession("tv-conn-1");
        _sessionService.TryPair(session.PairingPin, "user-1", "host-1", "album-1", out _, out _, mockBridge.Object);

        // Missing ?st= rejected with 403
        var missingSecret = Assert.IsType<ObjectResult>(await _controller.GetMedia(session.SessionId, "photo-1"));
        Assert.Equal(403, missingSecret.StatusCode);

        // Wrong ?st= rejected with 403
        var wrongSecret = Assert.IsType<ObjectResult>(await _controller.GetMedia(session.SessionId, "photo-1", "wrong-secret"));
        Assert.Equal(403, wrongSecret.StatusCode);

        // Authenticated non-host user without ?st= rejected with 403
        _controller.ControllerContext.HttpContext.User = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim("EmployeeId", "other-user")], "TestAuth"));
        var nonHostResult = Assert.IsType<ObjectResult>(await _controller.GetMedia(session.SessionId, "photo-1"));
        Assert.Equal(403, nonHostResult.StatusCode);

        // Authenticated session host user allowed without ?st=
        _controller.ControllerContext.HttpContext.User = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim("EmployeeId", "user-1")], "TestAuth"));
        Assert.IsType<OkResult>(await _controller.GetMedia(session.SessionId, "photo-1"));
    }

    [Fact]
    public async Task GetMedia_ActiveSessionWithBridge_DelegatesToBridge()
    {
        var mockBridge = new Mock<ISlideshowFileBridge>();
        var expectedResult = new PhysicalFileResult(Path.Combine(_tempDir, "photo.jpg"), "image/jpeg");
        mockBridge.Setup(b => b.GetMediaAsync("photo-1", false, It.IsAny<CancellationToken>())).ReturnsAsync(expectedResult);

        var session = _sessionService.CreateSession("tv-conn-1");
        _sessionService.TryPair(session.PairingPin, "user-1", "host-1", "album-1", out _, out _, mockBridge.Object);

        var result = await _controller.GetMedia(session.SessionId, "photo-1", session.TvSecret);

        Assert.Same(expectedResult, result);
        mockBridge.Verify(b => b.GetMediaAsync("photo-1", false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetMediaThumb_ActiveSessionWithBridge_DelegatesToBridgeWithThumbTrue()
    {
        var mockBridge = new Mock<ISlideshowFileBridge>();
        var expectedResult = new PhysicalFileResult(Path.Combine(_tempDir, "photo_thumb.jpg"), "image/jpeg");
        mockBridge.Setup(b => b.GetMediaAsync("photo-1", true, It.IsAny<CancellationToken>())).ReturnsAsync(expectedResult);

        var session = _sessionService.CreateSession("tv-conn-1");
        _sessionService.TryPair(session.PairingPin, "user-1", "host-1", "album-1", out _, out _, mockBridge.Object);

        var result = await _controller.GetMediaThumb(session.SessionId, "photo-1", session.TvSecret);

        Assert.Same(expectedResult, result);
        mockBridge.Verify(b => b.GetMediaAsync("photo-1", true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UserScopedBridge_MediaNotInAlbum_ReturnsNotFound404()
    {
        var allowedMedia = new Dictionary<string, string>
        {
            { "media-1", "photo1.jpg" }
        };

        var user = new Employee { Id = "user-1", IsActive = true, Permissions = [AppPermissions.Albums.View] };
        var serviceProvider = new ServiceCollection().BuildServiceProvider();
        var bridge = new UserScopedSlideshowBridge(serviceProvider, user, "album-1", null, allowedMedia);

        var result = await bridge.GetMediaAsync("unrelated-photo-id", thumb: false);
        var notFound = Assert.IsType<NotFoundObjectResult>(result);
        Assert.Contains("Media item not found", notFound.Value?.ToString());
    }

    [Fact]
    public async Task UserScopedBridge_DelegatesToFileControllerServeFileForUser()
    {
        var fakeFilePath = Path.Combine(_tempDir, "photo1.jpg");
        File.WriteAllText(fakeFilePath, "image bytes");

        var user = new Employee { Id = "user-1", IsActive = true, Permissions = [AppPermissions.Albums.View] };
        var allowedMedia = new Dictionary<string, string>
        {
            { "media-1", "photo1.jpg" }
        };

        var mockFileService = new Mock<IFileService>();
        mockFileService.Setup(f => f.GetPhysicalPath("albums", "album-1", "photo1.jpg")).Returns(fakeFilePath);
        mockFileService.Setup(f => f.GetContentType("photo1.jpg")).Returns("image/jpeg");

        var mockAuthService = new Mock<IFileAuthorizationService>();
        mockAuthService.Setup(a => a.IsKnownCategory("albums")).Returns(true);
        mockAuthService.Setup(a => a.CanAccess("albums", "album-1", user)).Returns(true);
        mockAuthService.Setup(a => a.ResolveDownloadKey("albums", "album-1", user, null, null))
            .Returns(FileKeyResolutionResult.NotEncrypted());

        var mockPersistenceLogger = new Mock<ILogger<DiskPersistenceService>>();
        var writer = new DiskPersistenceService(mockPersistenceLogger.Object);
        var mockConfig = new Mock<IConfiguration>();
        mockConfig.Setup(c => c["DataPath"]).Returns(_tempDir);
        mockConfig.Setup(c => c["SPOKES_MASTER_PASSWORD"]).Returns("UnitTest-Master-Password-2026!");

        var empRepo = new EmployeeRepository(writer, mockConfig.Object);
        var openIdRepo = new OpenIdAccountRepository(writer, mockConfig.Object);
        var mockAuthState = new Mock<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider>();
        var userService = new UserService(mockAuthState.Object, new Spokes_Server.Aggregate.Contexts.HrContext(empRepo, null!, null!), new Spokes_Server.Aggregate.Contexts.CoreContext(null!, openIdRepo, null!, null!, null!, null!));
        var companyProfileRepo = new CompanyProfileRepository(writer, mockConfig.Object);
        var chatChannelRepo = new ChatChannelRepository(writer, mockConfig.Object);

        var fileController = new FileController(
            mockFileService.Object,
            mockAuthService.Object,
            companyProfileRepo,
            NullLogger<FileController>.Instance,
            userService,
            new ImageProcessingService(),
            chatChannelRepo);

        var services = new ServiceCollection();
        services.AddSingleton(fileController);

        var sp = services.BuildServiceProvider();
        var bridge = new UserScopedSlideshowBridge(sp, user, "album-1", null, allowedMedia);

        var result = await bridge.GetMediaAsync("media-1", thumb: false);

        var physicalFile = Assert.IsType<PhysicalFileResult>(result);
        Assert.Equal(fakeFilePath, physicalFile.FileName);
        Assert.Equal("image/jpeg", physicalFile.ContentType);
        Assert.False(physicalFile.EnableRangeProcessing);
    }

    [Fact]
    public async Task UserScopedBridge_WhenFileNotFoundInAlbum_FallsBackToDemoMedia()
    {
        var demoMediaPath = Path.Combine(_tempDir, "DemoMedia");
        Directory.CreateDirectory(demoMediaPath);
        var demoFilePath = Path.Combine(demoMediaPath, "sample1.jpg");
        File.WriteAllText(demoFilePath, "demo image bytes");

        var user = new Employee { Id = "user-1", IsActive = true, Permissions = [AppPermissions.Albums.View] };
        var allowedMedia = new Dictionary<string, string>
        {
            { "media-1", "sample1.jpg" }
        };

        var mockFileService = new Mock<IFileService>();
        mockFileService.Setup(f => f.GetPhysicalPath("albums", "album-1", "sample1.jpg"))
            .Returns(Path.Combine(_tempDir, "albums", "album-1", "sample1.jpg"));
        mockFileService.Setup(f => f.GetContentType("sample1.jpg")).Returns("image/jpeg");

        var mockAuthService = new Mock<IFileAuthorizationService>();
        mockAuthService.Setup(a => a.IsKnownCategory("albums")).Returns(true);
        mockAuthService.Setup(a => a.CanAccess("albums", "album-1", user)).Returns(true);
        mockAuthService.Setup(a => a.ResolveDownloadKey("albums", "album-1", user, null, null))
            .Returns(FileKeyResolutionResult.NotEncrypted());

        var mockPersistenceLogger = new Mock<ILogger<DiskPersistenceService>>();
        using var writer = new DiskPersistenceService(mockPersistenceLogger.Object);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            { "DataPath", _tempDir }, { "SPOKES_MASTER_PASSWORD", "UnitTest-Master-Password-2026!" },
            { "Spokes_DemoMode", "true" }
        }).Build();

        var empRepo = new EmployeeRepository(writer, config);
        var openIdRepo = new OpenIdAccountRepository(writer, config);
        var mockAuthState = new Mock<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider>();
        var userService = new UserService(mockAuthState.Object, new Spokes_Server.Aggregate.Contexts.HrContext(empRepo, null!, null!), new Spokes_Server.Aggregate.Contexts.CoreContext(null!, openIdRepo, null!, null!, null!, null!));
        var companyProfileRepo = new CompanyProfileRepository(writer, config);
        var chatChannelRepo = new ChatChannelRepository(writer, config);

        var fileController = new FileController(
            mockFileService.Object,
            mockAuthService.Object,
            companyProfileRepo,
            NullLogger<FileController>.Instance,
            userService,
            new ImageProcessingService(),
            chatChannelRepo,
            config: config);

        var services = new ServiceCollection();
        services.AddSingleton(fileController);

        using var sp = services.BuildServiceProvider();
        var bridge = new UserScopedSlideshowBridge(sp, user, "album-1", null, allowedMedia);

        var result = await bridge.GetMediaAsync("media-1", thumb: false);

        var physicalFile = Assert.IsType<PhysicalFileResult>(result);
        Assert.Equal(Path.GetFullPath(demoFilePath), physicalFile.FileName);
    }

    [Fact]
    public async Task UserScopedSlideshowBridge_WhenHostSuspended_ReturnsForbidAndEndsSession()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["DataPath"] = _tempDir, ["SPOKES_MASTER_PASSWORD"] = "UnitTest-Master-Password-2026!" })
            .Build();
        using var persistence = new DiskPersistenceService(NullLogger<DiskPersistenceService>.Instance);
        var employees = new EmployeeRepository(persistence, config);
        var deviceSessions = new DeviceSessionRepository(persistence, config);
        var user = new Employee { Id = "emp-pres-susp", FirstName = "Presenter", IsActive = true, Permissions = [AppPermissions.Albums.View] };
        employees.Save(user);

        var devSession = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "ds-pres-susp",
            EmployeeId = user.Id,
            HasVaultCookie = true,
            ExpiresAt = DateTime.UtcNow.AddDays(1)
        };
        deviceSessions.Save(devSession);

        var allowedMedia = new Dictionary<string, string> { ["m-1"] = "photo.jpg" };
        var direct = _sessionService.CreateDirectSession(user.Id, "conn-susp", "album-1", hostDeviceSessionId: devSession.Id, requiresUnlockedVault: false);
        var services = new ServiceCollection();
        services.AddSingleton(employees);
        services.AddSingleton(deviceSessions);
        services.AddSingleton<ISlideshowSessionService>(_sessionService);
        using var sp = services.BuildServiceProvider();

        user.IsSuspended = true;
        employees.Save(user);

        var bridge = new UserScopedSlideshowBridge(sp, user, "album-1", null, allowedMedia, direct.SessionId, devSession.Id, requiresUnlockedVault: false);
        var result = await bridge.GetMediaAsync("m-1", thumb: false);
        Assert.IsType<ForbidResult>(result);
        Assert.Null(_sessionService.GetSessionById(direct.SessionId));
    }

    [Theory]
    [InlineData("VaultLocked")]
    [InlineData("Revoked")]
    public async Task UserScopedSlideshowBridge_WhenVaultBackedSessionDeviceInvalid_ReturnsForbidAndEndsSession(string scenario)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["DataPath"] = _tempDir, ["SPOKES_MASTER_PASSWORD"] = "UnitTest-Master-Password-2026!" })
            .Build();
        using var persistence = new DiskPersistenceService(NullLogger<DiskPersistenceService>.Instance);
        var employees = new EmployeeRepository(persistence, config);
        var deviceSessions = new DeviceSessionRepository(persistence, config);
        var user = new Employee { Id = $"emp-pres-{scenario}", FirstName = "Presenter", IsActive = true, Permissions = [AppPermissions.Albums.View] };
        employees.Save(user);

        var devSession = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = $"ds-pres-{scenario}",
            EmployeeId = user.Id,
            HasVaultCookie = true,
            ExpiresAt = DateTime.UtcNow.AddDays(1)
        };
        deviceSessions.Save(devSession);

        var allowedMedia = new Dictionary<string, string> { ["m-1"] = "photo.jpg" };
        var direct = _sessionService.CreateDirectSession(user.Id, $"conn-{scenario}", "album-1", hostDeviceSessionId: devSession.Id, requiresUnlockedVault: true);
        var services = new ServiceCollection();
        services.AddSingleton(employees);
        services.AddSingleton(deviceSessions);
        services.AddSingleton<ISlideshowSessionService>(_sessionService);
        using var sp = services.BuildServiceProvider();

        if (scenario == "VaultLocked")
        {
            devSession.HasVaultCookie = false;
        }
        else
        {
            devSession.RevokedAt = DateTime.UtcNow;
        }
        deviceSessions.Save(devSession);

        var bridge = new UserScopedSlideshowBridge(sp, user, "album-1", "plain-aes-key", allowedMedia, direct.SessionId, devSession.Id, requiresUnlockedVault: true);
        var result = await bridge.GetMediaAsync("m-1", thumb: false);
        Assert.IsType<ForbidResult>(result);
        Assert.Null(_sessionService.GetSessionById(direct.SessionId));
    }

    [Fact]
    public void EscrowBackedSlideshow_WithoutVaultCookie_RemainsAuthorizedAndSurvivesVaultLock_ButEndsOnSessionRevoke()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["DataPath"] = _tempDir, ["SPOKES_MASTER_PASSWORD"] = "UnitTest-Master-Password-2026!" })
            .Build();
        using var persistence = new DiskPersistenceService(NullLogger<DiskPersistenceService>.Instance);
        var employees = new EmployeeRepository(persistence, config);
        var deviceSessions = new DeviceSessionRepository(persistence, config);
        var user = new Employee { Id = "emp-vaultless", FirstName = "Alex", IsActive = true, Permissions = [AppPermissions.Albums.View] };
        employees.Save(user);

        var devSession = new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = "ds-vaultless",
            EmployeeId = user.Id,
            HasVaultCookie = false,
            ExpiresAt = DateTime.UtcNow.AddDays(1)
        };
        deviceSessions.Save(devSession);

        var escrowSession = _sessionService.CreateDirectSession(user.Id, "conn-escrow", "album-escrow", hostDeviceSessionId: devSession.Id, requiresUnlockedVault: false);
        var vaultSession = _sessionService.CreateDirectSession(user.Id, "conn-vault", "album-vault", hostDeviceSessionId: devSession.Id, requiresUnlockedVault: true);

        var services = new ServiceCollection();
        services.AddSingleton(employees);
        services.AddSingleton(deviceSessions);
        services.AddSingleton<ISlideshowSessionService>(_sessionService);
        using var sp = services.BuildServiceProvider();

        // Escrow-backed album must pass live host access check even when HasVaultCookie is false
        Assert.True(SlideshowSessionService.ValidateLiveHostSessionAccess(
            sp, user.Id, "album-escrow", devSession.Id, requiresUnlockedVault: false, out var liveUser));
        Assert.Equal(user.Id, liveUser?.Id);

        // Vault-lock eviction ends only vault-backed sessions and keeps escrow-backed sessions alive
        int ended = _sessionService.EndSessionsForUser(user.Id, vaultBackedOnly: true);
        Assert.Equal(1, ended);
        Assert.Null(_sessionService.GetSessionById(vaultSession.SessionId));
        Assert.NotNull(_sessionService.GetSessionById(escrowSession.SessionId));

        // Revoking the device session must still invalidate escrow-backed access
        devSession.RevokedAt = DateTime.UtcNow;
        deviceSessions.Save(devSession);
        Assert.False(SlideshowSessionService.ValidateLiveHostSessionAccess(
            sp, user.Id, "album-escrow", devSession.Id, requiresUnlockedVault: false, out _));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using MudBlazor.Services;
using Spokes_Server.Aggregate;
using Spokes_Server.Components.Pages.Albums;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Extensions;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Hubs;
using Xunit;

namespace Spokes_Server.Tests.Components.Pages.Albums;

public class SlideshowRemoteTests : BunitContext
{
    private readonly string _testDataDir;
    private readonly Database _db;
    private readonly SlideshowSessionService _sessionService;
    private readonly Mock<IHubContext<SlideshowHub>> _hubContextMock;
    private readonly Mock<IHubClients> _hubClientsMock;
    private readonly Mock<ISingleClientProxy> _tvClientProxyMock;
    private readonly Employee _hostUser;
    private readonly Album _album;

    public SlideshowRemoteTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), $"Spokes_SlideshowRemote_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testDataDir);

        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddLocalization();
        Services.AddLogging();
        Services.AddMemoryCache();
        Services.AddHttpClient();
        Services.AddDataProtection().UseEphemeralDataProtectionProvider();

        var envMock = new Mock<IWebHostEnvironment>();
        envMock.SetupGet(e => e.WebRootPath).Returns(_testDataDir);
        envMock.SetupGet(e => e.ContentRootPath).Returns(_testDataDir);
        envMock.SetupGet(e => e.EnvironmentName).Returns("Testing");
        Services.AddSingleton(envMock.Object);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataPath"] = _testDataDir,
                ["DatabasePath"] = _testDataDir,
                ["SPOKES_MASTER_PASSWORD"] = "UnitTest-Master-Password-2026!",
                ["Spokes_DemoMode"] = "false"
            })
            .Build();
        Services.AddSingleton<IConfiguration>(config);
        Services.AddSingleton<IHttpContextAccessor>(new HttpContextAccessor());

        Services.AddSpokesConfiguration(config);
        Services.AddSpokesDatabase();
        Services.AddSpokesCoreServices();
        Spokes_Server.Tests.TestHelpers.TestIdentityServiceExtensions.AddTestSessionService(Services, asSingleton: true);

        _sessionService = new SlideshowSessionService();
        Services.Replace(ServiceDescriptor.Singleton<ISlideshowSessionService>(_sessionService));

        _tvClientProxyMock = new Mock<ISingleClientProxy>();
        _tvClientProxyMock
            .Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _hubClientsMock = new Mock<IHubClients>();
        _hubClientsMock.Setup(c => c.Client(It.IsAny<string>())).Returns(_tvClientProxyMock.Object);
        _hubContextMock = new Mock<IHubContext<SlideshowHub>>();
        _hubContextMock.SetupGet(h => h.Clients).Returns(_hubClientsMock.Object);
        Services.Replace(ServiceDescriptor.Singleton(_hubContextMock.Object));

        _hostUser = new Employee
        {
            Id = "emp-host-1",
            FirstName = "Alex",
            LastName = "Tremblay",
            IsActive = true,
            Permissions = [AppPermissions.Albums.View]
        };

        var authProviderMock = new Mock<AuthenticationStateProvider>();
        authProviderMock
            .Setup(p => p.GetAuthenticationStateAsync())
            .ReturnsAsync(() =>
            {
                var identity = new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.NameIdentifier, _hostUser.Id),
                    new Claim("EmployeeId", _hostUser.Id),
                    new Claim("SessionId", $"sess-{_hostUser.Id}")
                ], authenticationType: "TestAuth");
                return new AuthenticationState(new ClaimsPrincipal(identity));
            });
        Services.AddSingleton<AuthenticationStateProvider>(authProviderMock.Object);

        _db = Services.GetRequiredService<Database>();
        _db.Employees.Save(_hostUser);
        _db.DeviceSessions.Save(new Spokes_Server.Core.Models.Core.DeviceSession
        {
            Id = $"sess-{_hostUser.Id}",
            EmployeeId = _hostUser.Id,
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        });

        _album = new Album
        {
            Id = "album-tv-1",
            Title = "Demo Vacation",
            OwnerId = _hostUser.Id,
            IsEncrypted = false,
            Media =
            [
                new AlbumMedia
                {
                    Id = "media-1",
                    FileName = "photo1.jpg",
                    ContentType = "image/jpeg",
                    FilePath = "/uploads/photo1.jpg"
                }
            ]
        };
        _db.Albums.Save(_album);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeAsync().AsTask().GetAwaiter().GetResult();
            if (Directory.Exists(_testDataDir))
            {
                try { Directory.Delete(_testDataDir, true); } catch { }
            }
        }
        base.Dispose(disposing);
    }

    private SlideshowSession CreatePairedSession(SlideshowDisplayKind displayKind, string tvConnectionId = "tv-conn-1")
    {
        if (displayKind == SlideshowDisplayKind.DirectExternalDisplay)
        {
            return _sessionService.CreateDirectSession(
                _hostUser.Id,
                "host-conn-1",
                _album.Id,
                hostDeviceSessionId: $"sess-{_hostUser.Id}");
        }

        var unpaired = _sessionService.CreateSession(tvConnectionId, displayKind);
        Assert.True(_sessionService.TryPair(
            unpaired.PairingPin,
            _hostUser.Id,
            "host-conn-1",
            _album.Id,
            out var paired,
            out _,
            hostDeviceSessionId: $"sess-{_hostUser.Id}"));
        return paired!;
    }

    [Fact]
    public async Task Disconnect_DirectExternalDisplay_StopsExternalDisplayWithoutCallingSpokesCast_AndEndsSession()
    {
        var session = CreatePairedSession(SlideshowDisplayKind.DirectExternalDisplay);
        var nav = Services.GetRequiredService<NavigationManager>();

        var cut = Render<SlideshowRemote>(p => p
            .Add(x => x.AlbumId, _album.Id)
            .Add(x => x.SessionId, session.SessionId));

        Assert.Contains(JSInterop.Invocations, inv => inv.Identifier == "spokesExternalDisplay.initListener");

        var disconnectBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Disconnect", StringComparison.OrdinalIgnoreCase));
        await cut.InvokeAsync(() => disconnectBtn.Click());

        Assert.Contains(JSInterop.Invocations, inv => inv.Identifier == "spokesExternalDisplay.stopPresentation");
        Assert.DoesNotContain(JSInterop.Invocations, inv => inv.Identifier.Contains("spokesCast", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(JSInterop.Invocations, inv => inv.Identifier == "SpokesBridge.cast.endSession");
        Assert.Null(_sessionService.GetSessionById(session.SessionId));
        Assert.EndsWith($"/albums/{_album.Id}", nav.Uri, StringComparison.Ordinal);

        await cut.Instance.DisposeAsync();
        Assert.Contains(JSInterop.Invocations, inv => inv.Identifier == "spokesExternalDisplay.removeListener");
    }

    [Fact]
    public async Task Disconnect_DirectExternalDisplay_WhenSessionAlreadyEnded_StillStopsPresentationAndReturnsToAlbum()
    {
        var session = CreatePairedSession(SlideshowDisplayKind.DirectExternalDisplay);
        var nav = Services.GetRequiredService<NavigationManager>();

        var cut = Render<SlideshowRemote>(p => p
            .Add(x => x.AlbumId, _album.Id)
            .Add(x => x.SessionId, session.SessionId));

        // Simulate external stage circuit ending the session before user taps Disconnect
        _sessionService.EndSession(session.SessionId);

        var disconnectBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Disconnect", StringComparison.OrdinalIgnoreCase));
        await cut.InvokeAsync(() => disconnectBtn.Click());

        Assert.Contains(JSInterop.Invocations, inv => inv.Identifier == "spokesExternalDisplay.stopPresentation");
        Assert.DoesNotContain(JSInterop.Invocations, inv => inv.Identifier.Contains("spokesCast", StringComparison.OrdinalIgnoreCase));
        Assert.EndsWith($"/albums/{_album.Id}", nav.Uri, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Disconnect_SignalRCastReceiver_UsesSafeCastBridgeAndNotifiesTvHub()
    {
        var session = CreatePairedSession(SlideshowDisplayKind.SignalRCastReceiver, "cast-tv-conn-9");
        var nav = Services.GetRequiredService<NavigationManager>();

        var cut = Render<SlideshowRemote>(p => p
            .Add(x => x.AlbumId, _album.Id)
            .Add(x => x.SessionId, session.SessionId));

        Assert.DoesNotContain(JSInterop.Invocations, inv => inv.Identifier == "spokesExternalDisplay.initListener");

        var disconnectBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Disconnect", StringComparison.OrdinalIgnoreCase));
        await cut.InvokeAsync(() => disconnectBtn.Click());

        Assert.Contains(JSInterop.Invocations, inv => inv.Identifier == "SpokesBridge.cast.endSession");
        Assert.DoesNotContain(JSInterop.Invocations, inv => inv.Identifier == "spokesExternalDisplay.stopPresentation");
        _hubClientsMock.Verify(c => c.Client("cast-tv-conn-9"), Times.Once);
        _tvClientProxyMock.Verify(p => p.SendCoreAsync("SessionEnded", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Null(_sessionService.GetSessionById(session.SessionId));
        Assert.EndsWith($"/albums/{_album.Id}", nav.Uri, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Disconnect_BlazorPinStage_SkipsBothCastAndExternalDisplayJsCalls()
    {
        var session = CreatePairedSession(SlideshowDisplayKind.BlazorPinStage, "pin-tv-conn-3");
        var nav = Services.GetRequiredService<NavigationManager>();

        var cut = Render<SlideshowRemote>(p => p
            .Add(x => x.AlbumId, _album.Id)
            .Add(x => x.SessionId, session.SessionId));

        Assert.DoesNotContain(JSInterop.Invocations, inv => inv.Identifier == "spokesExternalDisplay.initListener");

        var disconnectBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Disconnect", StringComparison.OrdinalIgnoreCase));
        await cut.InvokeAsync(() => disconnectBtn.Click());

        Assert.DoesNotContain(JSInterop.Invocations, inv => inv.Identifier.Contains("spokesCast", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(JSInterop.Invocations, inv => inv.Identifier == "SpokesBridge.cast.endSession");
        Assert.DoesNotContain(JSInterop.Invocations, inv => inv.Identifier == "spokesExternalDisplay.stopPresentation");
        Assert.Null(_sessionService.GetSessionById(session.SessionId));
        Assert.EndsWith($"/albums/{_album.Id}", nav.Uri, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnExternalDisplayChanged_DisconnectsDirectExternalDisplayOnly_AndIgnoresOtherDisplayKinds()
    {
        var castSession = CreatePairedSession(SlideshowDisplayKind.SignalRCastReceiver, "cast-tv-conn-2");
        var castCut = Render<SlideshowRemote>(p => p
            .Add(x => x.AlbumId, _album.Id)
            .Add(x => x.SessionId, castSession.SessionId));

        await castCut.InvokeAsync(() => castCut.Instance.OnExternalDisplayChanged(false));
        Assert.NotNull(_sessionService.GetSessionById(castSession.SessionId));

        var directSession = CreatePairedSession(SlideshowDisplayKind.DirectExternalDisplay);
        var directCut = Render<SlideshowRemote>(p => p
            .Add(x => x.AlbumId, _album.Id)
            .Add(x => x.SessionId, directSession.SessionId));

        await directCut.InvokeAsync(() => directCut.Instance.OnExternalDisplayChanged(false));
        Assert.Null(_sessionService.GetSessionById(directSession.SessionId));
        Assert.Contains(JSInterop.Invocations, inv => inv.Identifier == "spokesExternalDisplay.stopPresentation");
    }
}

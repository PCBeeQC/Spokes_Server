using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Bunit;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using MudBlazor;
using MudBlazor.Services;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Components.Dialogs.Communication.Chat;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Communication.Notifications;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Communication.Notifications.Routing;
using Spokes_Server.Core.Services.Communication.Notifications.WebPush;
using Spokes_Server.Core.Services.Communication.Presence;
using Spokes_Server.Core.Services.Communication.Voice;
using Spokes_Server.Core.Services.Content;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Storage;
using Xunit;

namespace Spokes_Server.Tests.Components.Dialogs.Communication.Chat;

public class CreateArrivalCheckInDialogTests : BunitContext
{
    private readonly string _testDataDir;
    private readonly DiskPersistenceService _persistence;
    private readonly ArrivalCheckInRepository _checkIns;
    private readonly ArrivalCheckInService _arrivalService;
    private readonly UserCircuitContext _circuitContext;
    private const string ChannelId = "ch-family-1";
    private const string UserId = "emp-alex";

    public CreateArrivalCheckInDialogTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddLocalization();
        Services.AddLogging();

        _testDataDir = Path.Combine(Path.GetTempPath(), "Spokes_Test_ArrivalDialog_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDataDir);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                { "DataPath", _testDataDir },
                { "SPOKES_MASTER_PASSWORD", "UnitTest-Master-Password-2026!" }
            })
            .Build();

        _persistence = new DiskPersistenceService(new Mock<ILogger<DiskPersistenceService>>().Object);

        var companyProfile = new CompanyProfileRepository(_persistence, config);
        companyProfile.Save(new CompanyProfile
        {
            Branding = new Spokes_Server.Core.Configuration.BrandingConfig { CompanyName = "Acme Family" },
            ArrivalCheckIns = new Spokes_Server.Core.Configuration.ArrivalCheckInConfig { Enabled = true, DefaultExpiryHours = 6 }
        });

        _checkIns = new ArrivalCheckInRepository(_persistence, config);
        var channels = new ChatChannelRepository(_persistence, config);
        var messages = new ChatMessageRepository(_persistence, config, companyProfile);
        var readStates = new ChatReadStateRepository(_persistence, config, companyProfile);
        var employees = new EmployeeRepository(_persistence, config);
        var teams = new TeamRepository(_persistence, config);
        var albums = new AlbumRepository(_persistence, config);
        var polls = new ChatPollRepository(_persistence, config);
        var openId = new OpenIdAccountRepository(_persistence, config);

        employees.Save(new Employee
        {
            Id = UserId,
            FirstName = "Alex",
            LastName = "Tremblay",
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use]
        });

        channels.Save(new ChatChannel
        {
            Id = ChannelId,
            Name = "Family",
            ChannelType = ChatChannelType.Group,
            ParticipantIds = [UserId]
        });

        var commContext = new Mock<CommunicationContext>();
        commContext.Setup(c => c.ArrivalCheckIns).Returns(_checkIns);
        commContext.Setup(c => c.ChatChannels).Returns(channels);
        commContext.Setup(c => c.ChatMessages).Returns(messages);
        commContext.Setup(c => c.ChatReadStates).Returns(readStates);
        commContext.Setup(c => c.Albums).Returns(albums);
        commContext.Setup(c => c.ChatPolls).Returns(polls);

        var hrContext = new Mock<HrContext>();
        hrContext.Setup(h => h.Employees).Returns(employees);
        hrContext.Setup(h => h.Teams).Returns(teams);

        var coreContext = new Mock<CoreContext>();
        coreContext.Setup(c => c.CompanyProfile).Returns(companyProfile);
        coreContext.Setup(c => c.OpenIdAccounts).Returns(openId);

        var chatAuth = new ChatAuthorizationService(commContext.Object, hrContext.Object);
        var chatState = new ChatStateService();
        var mockWebPush = new Mock<IWebPushService>();
        mockWebPush.Setup(w => w.SendNotificationAsync(It.IsAny<PushNotificationRequest>())).Returns(Task.CompletedTask);

        var notifQueue = new NotificationQueueService(
            new Mock<ILogger<NotificationQueueService>>().Object,
            _persistence,
            config,
            companyProfile);
        var routing = new NotificationRoutingService(
            commContext.Object,
            hrContext.Object,
            coreContext.Object,
            mockWebPush.Object,
            notifQueue,
            new GlobalKeystoreService(),
            new Mock<ICryptoService>().Object,
            new EphemeralDataProtectionProvider(),
            chatAuth,
            logger: new Mock<ILogger<NotificationRoutingService>>().Object);

        var mockModeration = new Mock<IContentModerationService>();
        mockModeration.Setup(m => m.EvaluateTextAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((false, string.Empty, TextModerationAction.Sanitize));

        var serverConfigRepo = new ServerConfigRepository(_persistence, config);
        var escrowService = new ServerEscrowService(companyProfile, serverConfigRepo, new Mock<ICryptoService>().Object);
        var chatService = new ChatService(
            commContext.Object,
            hrContext.Object,
            chatState,
            routing,
            new PresenceStateService(new VoiceStateService()),
            new Mock<IFileService>().Object,
            mockModeration.Object,
            new AlbumService(commContext.Object, hrContext.Object, new Mock<ICryptoService>().Object, escrowService, chatAuth),
            new Mock<ILogger<ChatService>>().Object,
            chatAuth: chatAuth);

        _arrivalService = new ArrivalCheckInService(
            commContext.Object,
            hrContext.Object,
            coreContext.Object,
            chatAuth,
            chatService,
            chatState,
            routing);

        _circuitContext = new UserCircuitContext
        {
            IsCapacitorApp = true
        };

        Services.AddSingleton(_arrivalService);
        Services.AddScoped(_ => _circuitContext);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeAsync().AsTask().GetAwaiter().GetResult();
            _persistence.Dispose();
            if (Directory.Exists(_testDataDir))
            {
                try { Directory.Delete(_testDataDir, true); } catch { }
            }
        }
        base.Dispose(disposing);
    }

    private void SetupNativeBridge(bool hasLocationPermission, bool grantOnRequest)
    {
        JSInterop.Setup<ArrivalNativeCapabilities>("SpokesBridge.arrival.getCapabilities")
            .SetResult(new ArrivalNativeCapabilities
            {
                IsNativeSupported = true,
                Platform = "android",
                HasLocationPermission = hasLocationPermission,
                HasAlwaysLocationPermission = hasLocationPermission,
                HasWifiSupport = true
            });

        JSInterop.Setup<List<SavedArrivalPlaceDto>>("SpokesBridge.arrival.getPlaceSummaries")
            .SetResult([
                new SavedArrivalPlaceDto
                {
                    Id = "plc_home",
                    Name = "Home",
                    HasWifi = true,
                    HasGeofence = true,
                    RadiusMeters = 150,
                    IsDefault = true
                }
            ]);

        JSInterop.Setup<CheckAtPlaceResultDto>("SpokesBridge.arrival.checkAtPlace", _ => true)
            .SetResult(new CheckAtPlaceResultDto { IsAtPlace = false });

        JSInterop.Setup<ArrivalPermissionResultDto>("SpokesBridge.arrival.requestPermissions")
            .SetResult(new ArrivalPermissionResultDto
            {
                Granted = grantOnRequest,
                AlwaysGranted = grantOnRequest
            });

        JSInterop.Setup<string>("SpokesBridge.getDeviceId")
            .SetResult("dev-android-test-1");

        JSInterop.Setup<ArmCheckInResultDto>("SpokesBridge.arrival.armCheckIn", _ => true)
            .SetResult(new ArmCheckInResultDto { Armed = true, WaitingForExit = false });
    }

    private async Task<(IRenderedComponent<MudDialogProvider> Provider, IDialogReference DialogRef)> OpenDialogAsync()
    {
        Render<MudPopoverProvider>();
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();

        var parameters = new DialogParameters<CreateArrivalCheckInDialog>
        {
            { x => x.ChannelId, ChannelId },
            { x => x.CurrentUserId, UserId }
        };

        var dialogRef = await provider.InvokeAsync(() =>
            dialogService.ShowAsync<CreateArrivalCheckInDialog>("Home Safe", parameters));

        provider.WaitForAssertion(() =>
        {
            Assert.Contains("Home", provider.Markup);
        });

        return (provider, dialogRef);
    }

    [Fact]
    public async Task OpeningDialog_WithoutLocationPermission_ShowsDisclosure_AndDoesNotPromptAutomatically()
    {
        SetupNativeBridge(hasLocationPermission: false, grantOnRequest: false);

        var (provider, _) = await OpenDialogAsync();

        Assert.Contains("Precise Location", provider.Markup);
        Assert.DoesNotContain(JSInterop.Invocations, inv => inv.Identifier == "SpokesBridge.arrival.requestPermissions");
    }

    [Fact]
    public async Task ClickingStart_WhenPermissionMissingAndDenied_BlocksPostingAndKeepsDialogOpen()
    {
        SetupNativeBridge(hasLocationPermission: false, grantOnRequest: false);

        var (provider, dialogRef) = await OpenDialogAsync();

        var startButton = provider.FindAll("button").First(b => b.TextContent.Contains("Start", StringComparison.Ordinal));
        await provider.InvokeAsync(() => startButton.Click());

        Assert.Contains(JSInterop.Invocations, inv => inv.Identifier == "SpokesBridge.arrival.requestPermissions");
        Assert.DoesNotContain(JSInterop.Invocations, inv => inv.Identifier == "SpokesBridge.arrival.armCheckIn");
        Assert.Empty(_checkIns.GetActiveBySender(UserId));
        Assert.False(dialogRef.Result.IsCompleted);
    }

    [Fact]
    public async Task ClickingStart_WhenPermissionMissingAndGranted_PostsCheckInAndArmsDevice()
    {
        SetupNativeBridge(hasLocationPermission: false, grantOnRequest: true);

        var (provider, dialogRef) = await OpenDialogAsync();

        var startButton = provider.FindAll("button").First(b => b.TextContent.Contains("Start", StringComparison.Ordinal));
        await provider.InvokeAsync(() => startButton.Click());

        var dialogResult = await dialogRef.Result;
        Assert.NotNull(dialogResult);
        Assert.False(dialogResult!.Canceled);

        Assert.Contains(JSInterop.Invocations, inv => inv.Identifier == "SpokesBridge.arrival.requestPermissions");
        Assert.Contains(JSInterop.Invocations, inv => inv.Identifier == "SpokesBridge.arrival.armCheckIn");

        var saved = _checkIns.GetActiveBySender(UserId);
        Assert.Single(saved);
        Assert.True(saved[0].IsAutomaticMonitoringArmed);
        Assert.Equal("Home", saved[0].PlaceLabel);
    }

    [Fact]
    public async Task ClickingStart_WhenPermissionAlreadyGranted_SkipsPromptAndPostsCheckIn()
    {
        SetupNativeBridge(hasLocationPermission: true, grantOnRequest: true);

        var (provider, dialogRef) = await OpenDialogAsync();

        Assert.DoesNotContain("Starting a Home Safe check-in will request Precise Location", provider.Markup);

        var startButton = provider.FindAll("button").First(b => b.TextContent.Contains("Start", StringComparison.Ordinal));
        await provider.InvokeAsync(() => startButton.Click());

        var dialogResult = await dialogRef.Result;
        Assert.NotNull(dialogResult);
        Assert.False(dialogResult!.Canceled);

        Assert.DoesNotContain(JSInterop.Invocations, inv => inv.Identifier == "SpokesBridge.arrival.requestPermissions");
        Assert.Contains(JSInterop.Invocations, inv => inv.Identifier == "SpokesBridge.arrival.armCheckIn");
        Assert.Single(_checkIns.GetActiveBySender(UserId));
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Controllers;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Communication;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Communication.Notifications.Routing;
using Spokes_Server.Core.Services.Communication.Notifications.WebPush;
using Spokes_Server.Core.Services.Communication.Presence;
using Spokes_Server.Core.Services.Communication.Voice;
using Spokes_Server.Core.Services.Content;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Storage;

namespace Spokes_Server.Tests.Controllers;

public class ArrivalCheckInControllerTests : IDisposable
{
    private readonly string _testDataDir;
    private readonly DiskPersistenceService _persistence;
    private readonly EmployeeRepository _employees;
    private readonly ChatChannelRepository _channels;
    private readonly ArrivalCheckInService _service;
    private readonly ArrivalCheckInController _controller;

    public ArrivalCheckInControllerTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), "Spokes_Test_ArrivalCtrl_" + Guid.NewGuid().ToString("N"));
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
        companyProfile.Save(new CompanyProfile());

        var checkIns = new ArrivalCheckInRepository(_persistence, config);
        _channels = new ChatChannelRepository(_persistence, config);
        var messages = new ChatMessageRepository(_persistence, config, companyProfile);
        var readStates = new ChatReadStateRepository(_persistence, config, companyProfile);
        _employees = new EmployeeRepository(_persistence, config);
        var teams = new TeamRepository(_persistence, config);
        var albums = new AlbumRepository(_persistence, config);
        var polls = new ChatPollRepository(_persistence, config);
        var openId = new OpenIdAccountRepository(_persistence, config);

        var commContext = new Mock<CommunicationContext>();
        commContext.Setup(c => c.ArrivalCheckIns).Returns(checkIns);
        commContext.Setup(c => c.ChatChannels).Returns(_channels);
        commContext.Setup(c => c.ChatMessages).Returns(messages);
        commContext.Setup(c => c.ChatReadStates).Returns(readStates);
        commContext.Setup(c => c.Albums).Returns(albums);
        commContext.Setup(c => c.ChatPolls).Returns(polls);

        var hrContext = new Mock<HrContext>();
        hrContext.Setup(h => h.Employees).Returns(_employees);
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

        _service = new ArrivalCheckInService(
            commContext.Object,
            hrContext.Object,
            coreContext.Object,
            chatAuth,
            chatService,
            chatState,
            routing);

        var userService = new UserService(
            new Mock<AuthenticationStateProvider>().Object,
            hrContext.Object,
            coreContext.Object);
        _controller = new ArrivalCheckInController(_service, userService);
    }

    public void Dispose()
    {
        _persistence.Dispose();
        if (Directory.Exists(_testDataDir))
        {
            try { Directory.Delete(_testDataDir, true); } catch { }
        }
    }

    private void SetAuthenticatedUser(Employee employee, string? deviceId = null)
    {
        var claims = new List<Claim>
        {
            new("EmployeeId", employee.Id),
            new(ClaimTypes.NameIdentifier, employee.Id)
        };
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "DeviceToken"))
        };
        if (!string.IsNullOrEmpty(deviceId))
        {
            httpContext.Request.Headers["X-Device-Id"] = deviceId;
        }
        _controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
    }

    [Fact]
    public async Task Create_GetActive_ConfirmArrival_EndToEndControllerFlow()
    {
        var alex = new Employee { Id = "emp-alex", FirstName = "Alex", LastName = "Tremblay", IsActive = true, Permissions = [AppPermissions.Chat.Use] };
        var sarah = new Employee { Id = "emp-sarah", FirstName = "Sarah", LastName = "Martin", IsActive = true, Permissions = [AppPermissions.Chat.Use] };
        _employees.Save(alex);
        _employees.Save(sarah);

        var dm = new ChatChannel
        {
            Id = "dm-alex-sarah",
            ChannelType = ChatChannelType.Direct,
            ParticipantIds = [alex.Id, sarah.Id]
        };
        _channels.Save(dm);

        SetAuthenticatedUser(alex, deviceId: "android-pixel-1");

        // 1. Create check-in
        var createRes = await _controller.CreateCheckIn(new ArrivalCheckInController.CreateArrivalCheckInRequest
        {
            ChannelId = dm.Id,
            PlaceLabel = "Home",
            IsAutomaticMonitoringArmed = true
        }, CancellationToken.None);

        var createdOk = Assert.IsType<OkObjectResult>(createRes);
        var createdDto = Assert.IsType<ArrivalCheckInController.ArrivalCheckInDto>(createdOk.Value);
        Assert.Equal("OnTheWay", createdDto.Status);
        Assert.Equal("android-pixel-1", createdDto.SenderDeviceId);

        // 2. GetActive includes the armed check-in
        var activeRes = Assert.IsType<OkObjectResult>(_controller.GetActive());
        var activePayload = Assert.IsType<ArrivalCheckInController.ActiveArrivalCheckInsResponse>(activeRes.Value);
        Assert.True(activePayload.Enabled);
        Assert.Single(activePayload.CheckIns);
        Assert.Equal(createdDto.Id, activePayload.CheckIns[0].Id);

        // 3. Confirm arrival (simulating locked phone background POST)
        var arriveRes = await _controller.ConfirmArrival(createdDto.Id, new ArrivalCheckInController.ConfirmArrivalRequest
        {
            Method = ArrivalTriggerMethod.AutoWifi
        }, CancellationToken.None);

        var arriveOk = Assert.IsType<OkObjectResult>(arriveRes);
        var arriveDto = Assert.IsType<ArrivalCheckInController.ArrivalTransitionDto>(arriveOk.Value);
        Assert.False(arriveDto.AlreadyFinalized);
        Assert.Equal("Arrived", arriveDto.CheckIn.Status);
        Assert.Equal("AutoWifi", arriveDto.CheckIn.ArrivalMethod);

        // 4. Active list is now empty
        var postActive = Assert.IsType<OkObjectResult>(_controller.GetActive());
        var postPayload = Assert.IsType<ArrivalCheckInController.ActiveArrivalCheckInsResponse>(postActive.Value);
        Assert.Empty(postPayload.CheckIns);
    }

    [Fact]
    public async Task SuspendedUser_Receives403Forbidden()
    {
        var suspended = new Employee
        {
            Id = "emp-susp",
            FirstName = "Pat",
            LastName = "Roy",
            IsActive = true,
            IsSuspended = true,
            Permissions = [AppPermissions.Chat.Use]
        };
        _employees.Save(suspended);
        SetAuthenticatedUser(suspended);

        var res = await _controller.CreateCheckIn(new ArrivalCheckInController.CreateArrivalCheckInRequest
        {
            ChannelId = "general",
            PlaceLabel = "Home"
        }, CancellationToken.None);

        var forbidden = Assert.IsType<ObjectResult>(res);
        Assert.Equal(403, forbidden.StatusCode);
    }
}

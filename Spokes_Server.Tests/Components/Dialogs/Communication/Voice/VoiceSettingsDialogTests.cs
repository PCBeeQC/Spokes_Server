using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Bunit;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Microsoft.JSInterop.Infrastructure;
using Moq;
using MudBlazor;
using MudBlazor.Services;
using Spokes_Server.Aggregate;
using Spokes_Server.Components.Dialogs.Communication.Voice;
using Spokes_Server.Components.UI;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Extensions;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Modules;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Communication.Presence;
using Spokes_Server.Core.Services.Communication.Voice;
using Spokes_Server.Core.Services.Identity;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.UI;
using Xunit;

namespace Spokes_Server.Tests.Components.Dialogs.Communication.Voice;

public class VoiceSettingsDialogTests : BunitContext
{
    private readonly string _testDataDir;
    private readonly Database _db;
    private readonly VoiceStateService _voiceState;
    private readonly GlobalVoiceService _voiceService;
    private readonly Mock<IJSObjectReference> _voiceModuleMock;
    private readonly Employee _localUser;
    private readonly Employee _peerUser;
    private bool _mockIsNativePlatform;
    private bool _mockIsAndroid;
    private bool _mockIsDesktopClient;

    public VoiceSettingsDialogTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), $"Spokes_Test_VoiceSettingsBunit_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testDataDir);

        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddLocalization();
        Services.AddLogging();

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataPath"] = _testDataDir,
                ["DatabasePath"] = _testDataDir,
                ["SPOKES_MASTER_PASSWORD"] = "UnitTest-Master-Password-2026!"
            })
            .Build();
        Services.AddSingleton<IConfiguration>(config);
        Services.AddSingleton<EncryptionService>();
        Services.AddSpokesDatabase();
        Services.AddSingleton(new Mock<ISpokesModuleRegistry>().Object);
        Services.AddScoped<EmployeeDisplayService>();

        _voiceState = new VoiceStateService();
        Services.AddSingleton(_voiceState);
        Services.AddSingleton(new PresenceStateService(_voiceState));

        var chatState = new ChatStateService();
        Services.AddSingleton(chatState);

        var chatAuthMock = new Mock<IChatAuthorizationService>();
        chatAuthMock.Setup(c => c.CanUserAccessChannel(It.IsAny<ChatChannel>(), It.IsAny<Employee>())).Returns(true);
        Services.AddSingleton(chatAuthMock.Object);

        var privacyMock = new Mock<IUserPrivacyService>();
        privacyMock.Setup(p => p.CanDiscoverUser(It.IsAny<Employee?>(), It.IsAny<Employee>())).Returns(true);
        Services.AddSingleton(privacyMock.Object);

        var authProviderMock = new Mock<AuthenticationStateProvider>();
        authProviderMock
            .Setup(p => p.GetAuthenticationStateAsync())
            .ReturnsAsync(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())));
        Services.AddSingleton<AuthenticationStateProvider>(authProviderMock.Object);
        Spokes_Server.Tests.TestHelpers.TestIdentityServiceExtensions.AddTestUserService(Services);

        var jsMock = new Mock<IJSRuntime>();
        _voiceModuleMock = new Mock<IJSObjectReference>();
        _voiceModuleMock
            .Setup(x => x.InvokeAsync<VoiceClientBootstrapInfo>("getClientVoiceBootstrap", It.IsAny<object[]>()))
            .Returns(() => new ValueTask<VoiceClientBootstrapInfo>(new VoiceClientBootstrapInfo
            {
                IsNativePlatform = _mockIsNativePlatform,
                IsAndroid = _mockIsAndroid,
                IsDesktopClient = _mockIsDesktopClient,
                DeviceId = "test-dev-1",
                DeviceName = "Test Device"
            }));
        _voiceModuleMock
            .Setup(x => x.InvokeAsync<bool>("connectToVoice", It.IsAny<object[]>()))
            .Returns(new ValueTask<bool>(true));
        _voiceModuleMock
            .Setup(x => x.InvokeAsync<IJSVoidResult>(It.IsAny<string>(), It.IsAny<object[]>()))
            .Returns(new ValueTask<IJSVoidResult>(Mock.Of<IJSVoidResult>()));
        jsMock.Setup(x => x.InvokeAsync<IJSObjectReference>("import", It.IsAny<object[]>()))
            .Returns(new ValueTask<IJSObjectReference>(_voiceModuleMock.Object));

        var jsInterop = new VoiceJsInteropService(jsMock.Object);
        var deviceService = new VoiceDeviceService(jsInterop, NullLogger<VoiceDeviceService>.Instance);
        var voiceChannelServiceMock = new Mock<VoiceChannelService>();
        var voiceBotMock = new Mock<IVoiceBotService>();
        var soundServiceMock = new Mock<ISoundService>();

        Services.AddSingleton<IVoiceJsInteropService>(jsInterop);
        Services.AddSingleton<IVoiceDeviceService>(deviceService);
        Services.AddSingleton(soundServiceMock.Object);

        Services.AddSingleton(sp =>
        {
            var db = sp.GetRequiredService<Database>();
            return new PhysicalVoiceRoomService(
                db.PhysicalVoiceRooms,
                _voiceState,
                NullLogger<PhysicalVoiceRoomService>.Instance,
                db.Employees,
                voiceBotMock.Object,
                userPrivacy: privacyMock.Object,
                channels: db.ChatChannels,
                chatAuth: chatAuthMock.Object);
        });

        Services.AddScoped(sp => new GlobalVoiceService(
            jsInterop,
            voiceChannelServiceMock.Object,
            _voiceState,
            chatState,
            NullLogger<GlobalVoiceService>.Instance,
            deviceService,
            physicalRoomService: sp.GetRequiredService<PhysicalVoiceRoomService>()));

        Services.AddScoped<IVoiceUiStateService, VoiceUiStateService>();

        _db = Services.GetRequiredService<Database>();
        _db.Initialize();
        _voiceService = Services.GetRequiredService<GlobalVoiceService>();

        _localUser = SaveEmployee("emp-local", "Alex", "Tremblay");
        _peerUser = SaveEmployee("emp-peer", "Sophie", "Martin");
    }

    private Employee SaveEmployee(string id, string first, string last)
    {
        var emp = new Employee
        {
            Id = id,
            FirstName = first,
            LastName = last,
            IsActive = true,
            Permissions = [AppPermissions.Chat.Use]
        };
        _db.Employees.Save(emp);
        return emp;
    }

    private async Task<IRenderedComponent<MudDialogProvider>> ConnectAndOpenDialogAsync(bool isNativeMobile)
    {
        _mockIsNativePlatform = isNativeMobile;
        _mockIsAndroid = isNativeMobile;
        _mockIsDesktopClient = !isNativeMobile;

        const string channelId = "ch-voice-settings-test";
        _voiceState.NotifyVoiceMemberJoined(channelId, _peerUser.Id);

        await _voiceService.ConnectAsync(new VoiceConnectionOptions(
            "synthetic-token",
            "wss://lk.example.test",
            channelId,
            _localUser.Id,
            64,
            "rnnoise"));

        Render<MudPopoverProvider>();
        var provider = Render<MudDialogProvider>();
        var dialogService = Services.GetRequiredService<IDialogService>();
        var parameters = new DialogParameters<VoiceSettingsDialog>
        {
            { x => x.Employee, _localUser }
        };

        await provider.InvokeAsync(() => dialogService.ShowAsync<VoiceSettingsDialog>("Voice Settings", parameters));
        return provider;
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

    [Fact]
    public async Task DesktopPlatform_RendersVolumeControls_AndTogglesParticipantMuteForMe()
    {
        var provider = await ConnectAndOpenDialogAsync(isNativeMobile: false);

        Assert.False(_voiceService.IsNativePlatform);
        Assert.True(_voiceService.IsInVoiceCall);

        var markup = provider.Markup;
        Assert.Contains("Volume Controls", markup, StringComparison.Ordinal);
        Assert.Contains("Master Volume", markup, StringComparison.Ordinal);
        Assert.Contains("Participant Volumes", markup, StringComparison.Ordinal);
        Assert.Contains("Sophie Martin", markup, StringComparison.Ordinal);
        Assert.Contains("Incoming Voice Normalization", markup, StringComparison.Ordinal);

        var recordedVolumes = new List<(string ParticipantId, double Volume)>();
        _voiceService.OnParticipantVolumeChanged += (id, vol) => recordedVolumes.Add((id, vol));

        var muteBtn = provider.Find("button[aria-label='Mute for me']");
        await provider.InvokeAsync(() => muteBtn.Click());

        Assert.Contains((_peerUser.Id, 0.0), recordedVolumes);
        Assert.Contains("Muted", provider.Markup, StringComparison.Ordinal);

        var unmuteBtn = provider.Find("button[aria-label='Unmute']");
        await provider.InvokeAsync(() => unmuteBtn.Click());

        Assert.Contains((_peerUser.Id, 100.0), recordedVolumes);
        Assert.Contains("100%", provider.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DesktopPlatform_ShowsInputModeControls_AndSwitchesToPushToTalkWithKeybindAndReleaseDelay()
    {
        var pttState = new DesktopPttStateDto
        {
            Supported = true,
            Platform = "darwin",
            Backend = "cgeventtap",
            PermissionStatus = "denied",
            WarningCode = "macos-input-monitoring",
            InputMode = "voiceActivity",
            Binding = null,
            ReleaseDelayMs = 200
        };
        _voiceModuleMock
            .Setup(x => x.InvokeAsync<DesktopPttStateDto?>("getDesktopPttState", It.IsAny<object[]>()))
            .Returns(() => new ValueTask<DesktopPttStateDto?>(pttState));
        _voiceModuleMock
            .Setup(x => x.InvokeAsync<DesktopPttConfigDto?>("setDesktopPttConfig", It.IsAny<object[]>()))
            .Returns((string _, object[] args) =>
            {
                pttState.InputMode = "pushToTalk";
                pttState.Binding = new DesktopPttBindingDto { Codes = ["Mouse4"], DisplayLabel = "Mouse 4" };
                return new ValueTask<DesktopPttConfigDto?>(new DesktopPttConfigDto
                {
                    InputMode = pttState.InputMode,
                    Binding = pttState.Binding,
                    ReleaseDelayMs = pttState.ReleaseDelayMs
                });
            });

        var provider = await ConnectAndOpenDialogAsync(isNativeMobile: false);

        Assert.Contains("Input Mode", provider.Markup, StringComparison.Ordinal);
        Assert.Contains("Voice Detection Sensitivity", provider.Markup, StringComparison.Ordinal);

        var pttToggle = provider.FindAll("button").First(b => b.TextContent.Contains("Push-to-Talk", StringComparison.Ordinal));
        await provider.InvokeAsync(() => pttToggle.Click());

        provider.WaitForAssertion(() =>
        {
            Assert.Contains("Push-to-Talk Keybind", provider.Markup, StringComparison.Ordinal);
            Assert.Contains("Mouse 4", provider.Markup, StringComparison.Ordinal);
            Assert.Contains("Release Delay", provider.Markup, StringComparison.Ordinal);
            Assert.Contains("macOS Input Monitoring permission is required", provider.Markup, StringComparison.Ordinal);
            Assert.DoesNotContain("Voice Detection Sensitivity", provider.Markup, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task OutdatedDesktopClient_ShowsDesktopUpdateRequiredNotice_AndDisablesPushToTalkSwitch()
    {
        var outdatedPttState = new DesktopPttStateDto
        {
            Supported = false,
            Platform = "desktop",
            Backend = "unsupported",
            PermissionStatus = "unknown",
            WarningCode = "desktop-update-required",
            InputMode = "voiceActivity",
            Binding = null,
            ReleaseDelayMs = 200
        };
        _voiceModuleMock
            .Setup(x => x.InvokeAsync<DesktopPttStateDto?>("getDesktopPttState", It.IsAny<object[]>()))
            .Returns(() => new ValueTask<DesktopPttStateDto?>(outdatedPttState));

        var provider = await ConnectAndOpenDialogAsync(isNativeMobile: false);

        provider.WaitForAssertion(() =>
        {
            var alert = provider.Find("[data-testid='voice-ptt-desktop-update-required']");
            Assert.Contains("Your Spokes Desktop app needs an update to support Push-to-Talk", alert.TextContent, StringComparison.Ordinal);
            var pttToggle = provider.FindAll("button").First(b => b.TextContent.Contains("Push-to-Talk", StringComparison.Ordinal));
            Assert.True(pttToggle.HasAttribute("disabled"));
        });

        Assert.False(_voiceService.IsPushToTalkMode);
    }
}

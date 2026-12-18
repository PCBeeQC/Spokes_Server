using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Spokes_Server.Core.Helpers;
using Spokes_Server.Core.Models.Communication;

namespace Spokes_Server.Core.Services.Communication.Voice;

public class VoiceJsInteropService : JsModuleBase, IVoiceJsInteropService
{
    private readonly ILogger<VoiceJsInteropService>? _logger;

    public VoiceJsInteropService(IJSRuntime? js, ILogger<VoiceJsInteropService>? logger = null)
        : base(js, "./js/voiceInterop.js")
    {
        _logger = logger;
    }

    public async Task InitializeAsync<T>(DotNetObjectReference<T> objRef) where T : class
    {
        if (IsModuleLoaded) return;
        try
        {
            await EnsureModuleAsync();
        }
        catch (JSDisconnectedException ex)
        {
            _logger?.LogDebug(ex, "GlobalVoiceService JS load disconnected: {Message}", ex.Message);
        }
        catch (TaskCanceledException ex)
        {
            _logger?.LogDebug(ex, "GlobalVoiceService JS load canceled: {Message}", ex.Message);
        }
        catch (Exception e)
        {
            _logger?.LogError(e, "GlobalVoiceService JS load failed: {Message}", e.Message);
            throw;
        }
    }

    public async Task<bool> IsAppleMobileDeviceAsync()
    {
        if (!IsModuleLoaded) return false;
        return await SafeInvokeAsync<bool>("isAppleMobileDevice");
    }

    public async Task<bool> IsAndroidDeviceAsync()
    {
        if (!IsModuleLoaded) return false;
        return await SafeInvokeAsync<bool>("isAndroidDevice");
    }

    public async Task<bool> IsNativePlatformAsync()
    {
        if (!IsModuleLoaded) return false;
        return await SafeInvokeAsync<bool>("isNativePlatformApp");
    }

    public async Task<bool> ConnectToVoiceAsync<T>(string token, string url, DotNetObjectReference<T> objRef, int audioBitrateKbps, string noiseSuppression, VoicePreJoinContext? preJoinContext = null) where T : class
    {
        if (!IsModuleLoaded) throw new InvalidOperationException("Voice module not initialized.");
        return preJoinContext != null
            ? await SafeInvokeAsync<bool>("connectToVoice", token, url, objRef, audioBitrateKbps, noiseSuppression, preJoinContext)
            : await SafeInvokeAsync<bool>("connectToVoice", token, url, objRef, audioBitrateKbps, noiseSuppression);
    }

    public async Task PrepareVoiceConnectionAsync(string url, string? token = null)
    {
        if (!IsModuleLoaded || string.IsNullOrWhiteSpace(url)) return;
        await SafeInvokeVoidAsync("prepareVoiceConnection", url, token ?? string.Empty);
    }

    public async Task<bool> IsRoomConnectedAsync()
    {
        if (!IsModuleLoaded) return false;
        var module = await EnsureModuleAsync();
        return module != null && await module.InvokeAsync<bool>("isRoomConnected");
    }

    public async Task DisconnectFromVoiceAsync()
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("disconnectFromVoice");
    }

    public async Task SetMicrophoneEnabledAsync(bool enabled)
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("setMicrophoneEnabled", enabled);
    }

    public async Task<CameraInitResult?> SetCameraEnabledAsync(bool enabled, string quality, int fps, string deviceId)
    {
        if (!IsModuleLoaded) return null;
        if (enabled)
        {
            return await SafeInvokeAsync<CameraInitResult>("setCameraEnabled", enabled, quality, fps, deviceId);
        }
        else
        {
            await SafeInvokeVoidAsync("setCameraEnabled", enabled, quality, fps, deviceId);
            return null;
        }
    }

    public async Task<string> SwitchActiveCameraAsync(string? deviceId = null)
    {
        if (!IsModuleLoaded) return "";
        return await SafeInvokeAsync<string>("switchActiveCamera", deviceId ?? "") ?? "";
    }

    public async Task UpdateCameraSettingsAsync(string quality, int fps, string deviceId)
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("updateCameraSettings", quality, fps, deviceId);
    }

    public async Task SwitchActiveMicrophoneAsync(string deviceId)
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("switchActiveMicrophone", deviceId);
    }

    public async Task SwitchActiveSpeakerAsync(string deviceId)
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("switchActiveSpeaker", deviceId);
    }

    public async Task UpdateAudioDevicesAsync()
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("updateAudioDevices");
    }

    public async Task SetNoiseSuppressionTypeAsync(string type)
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("setNoiseSuppressionType", type);
    }

    public async Task ReinitializeMicrophoneAsync()
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("reinitializeMicrophone");
    }

    public async Task<string> GetIosMicrophoneModeAsync()
    {
        if (!IsModuleLoaded) return "unsupported";
        return await SafeInvokeAsync<string>("getIosMicrophoneMode") ?? "unsupported";
    }

    public async Task PromptIosVoiceIsolationAsync()
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("promptIosVoiceIsolation");
    }

    public async Task SetMasterVolumeAsync(double volumePercent)
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("setMasterVolume", volumePercent);
    }

    public async Task SetParticipantVolumeAsync(string participantId, double volumePercent)
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("setParticipantVolume", participantId, volumePercent);
    }

    public async Task SetVoiceSensitivityAsync(double sensitivity)
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("setVoiceSensitivity", sensitivity);
    }

    public async Task SetAutoGainControlAsync(bool enabled)
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("setAutoGainControl", enabled);
    }

    public async Task SetIncomingVoiceNormalizationAsync(bool enabled)
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("setIncomingVoiceNormalization", enabled);
    }

    public async Task InitVoiceSettingsAsync(string settingsJson)
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("initVoiceSettings", settingsJson);
    }

    public async Task PlayTestSpeakerSoundAsync(string targetDevice)
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("playTestSpeakerSound", targetDevice);
    }

    public async Task SetScreenShareEnabledAsync(bool enabled, string quality, int fps, string mode = "motion", bool captureAudio = false)
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("setScreenShareEnabled", enabled, quality, fps, mode, captureAudio);
    }

    public async Task<bool> SetScreenShareAudioEnabledAsync(bool enabled)
    {
        if (!IsModuleLoaded) return false;
        return await SafeInvokeAsync<bool>("setScreenShareAudioEnabled", enabled);
    }

    public async Task UpdateScreenShareSettingsAsync(string quality, int fps, string mode)
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("updateScreenShareSettings", quality, fps, mode);
    }

    public async Task SetRemoteScreenAudioMutedAsync(string participantId, bool isMuted)
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("setRemoteScreenAudioMuted", participantId, isMuted);
    }

    public async Task ReattachAllTracksAsync()
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("reattachAllTracks");
    }

    public async Task RefreshVideoLayoutsAsync()
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("refreshVideoLayouts");
    }

    public async Task SetRemoteVideoQualityAsync(string participantId, string quality)
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("setRemoteVideoQuality", participantId, quality);
    }

    public async Task<PhysicalDeviceIdentity?> GetOrCreatePhysicalDeviceIdentityAsync()
    {
        if (!IsModuleLoaded) return null;
        return await SafeInvokeAsync<PhysicalDeviceIdentity>("getOrCreatePhysicalDeviceIdentity");
    }

    public async Task<VoiceClientBootstrapInfo?> GetClientVoiceBootstrapAsync()
    {
        if (!IsModuleLoaded) return null;
        return await SafeInvokeAsync<VoiceClientBootstrapInfo>("getClientVoiceBootstrap");
    }

    public async Task SyncPhysicalRoomStateAsync(string[] coLocatedUserIds, string[] mutedRoommateUserIds)
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("syncPhysicalRoomState", coLocatedUserIds, mutedRoommateUserIds);
    }

    public async Task<bool> IsDesktopDirectRoomSupportedAsync()
    {
        if (!IsModuleLoaded) return false;
        return await SafeInvokeAsync<bool>("isDesktopDirectRoomSupported");
    }

    public async Task<string[]?> PrepareDirectRoomEndpointsAsync()
    {
        if (!IsModuleLoaded) return null;
        return await SafeInvokeAsync<string[]>("prepareDirectRoomEndpoints");
    }

    public async Task SyncDirectRoomSessionAsync(PhysicalRoomDirectSessionDescriptor? session, bool isLocalMuted)
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("syncDirectRoomSession", session, isLocalMuted);
    }

    public async Task<DirectRoomClientTelemetry?> GetDirectRoomAudioTelemetryAsync()
    {
        if (!IsModuleLoaded) return null;
        return await SafeInvokeAsync<DirectRoomClientTelemetry>("getDirectRoomAudioTelemetry");
    }

    public async Task SyncPipMetadataAsync(VoicePipMetadataPayload payload)
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("syncPipMetadata", payload);
    }

    public async Task SyncSpeakingParticipantsAsync(string? channelId, string[] speakerIds)
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("syncSpeakingParticipants", channelId ?? string.Empty, (object)(speakerIds ?? Array.Empty<string>()));
    }

    public async Task SetInAppPipActiveAsync(bool active)
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("setInAppPipActive", active);
    }

    public async Task<bool> ToggleOsPipAsync()
    {
        if (!IsModuleLoaded) return false;
        return await SafeInvokeAsync<bool>("toggleOsPip");
    }

    public async Task<bool> IsOsPipSupportedAsync()
    {
        if (!IsModuleLoaded) return false;
        return await SafeInvokeAsync<bool>("isOsPipSupported");
    }

    public async Task EnterParticipantFullscreenAsync<T>(string participantId, DotNetObjectReference<T> dotNetHelper) where T : class
    {
        if (!IsModuleLoaded || string.IsNullOrWhiteSpace(participantId)) return;
        await SafeInvokeVoidAsync("enterParticipantFullscreen", participantId, dotNetHelper);
    }

    public async Task SetParticipantFullscreenRotationAsync(int rotationDeg)
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("setParticipantFullscreenRotation", rotationDeg);
    }

    public async Task ResetParticipantFullscreenZoomAsync()
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("resetParticipantFullscreenZoom");
    }

    public async Task ExitParticipantFullscreenAsync(bool goBack = true)
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("exitParticipantFullscreen", goBack);
    }

    public async Task<bool> SendMeetingChatAsync(string text, string senderName)
    {
        if (!IsModuleLoaded || string.IsNullOrWhiteSpace(text)) return false;
        return await SafeInvokeAsync<bool>("sendMeetingChat", text, senderName ?? string.Empty);
    }

    public async Task<DesktopPttStateDto?> GetDesktopPttStateAsync()
    {
        if (!IsModuleLoaded) return null;
        return await SafeInvokeAsync<DesktopPttStateDto?>("getDesktopPttState");
    }

    public async Task<DesktopPttConfigDto?> SetDesktopPttConfigAsync(object patch)
    {
        if (!IsModuleLoaded || patch == null) return null;
        return await SafeInvokeAsync<DesktopPttConfigDto?>("setDesktopPttConfig", patch);
    }

    public async Task<bool> RequestDesktopPttPermissionAsync()
    {
        if (!IsModuleLoaded) return false;
        return await SafeInvokeAsync<bool>("requestDesktopPttPermission");
    }

    public async Task<bool> OpenDesktopPttPermissionSettingsAsync()
    {
        if (!IsModuleLoaded) return false;
        return await SafeInvokeAsync<bool>("openDesktopPttPermissionSettings");
    }

    public async Task<bool> StartDesktopPttKeybindCaptureAsync()
    {
        if (!IsModuleLoaded) return false;
        return await SafeInvokeAsync<bool>("startDesktopPttKeybindCapture");
    }

    public async Task StopDesktopPttKeybindCaptureAsync()
    {
        if (!IsModuleLoaded) return;
        await SafeInvokeVoidAsync("stopDesktopPttKeybindCapture");
    }
}

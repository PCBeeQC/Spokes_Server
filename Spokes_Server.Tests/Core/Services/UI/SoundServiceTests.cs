using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Microsoft.JSInterop.Infrastructure;
using Moq;
using Spokes_Server.Core.Data;
using Spokes_Server.Core.Data.Repositories.Core;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication.Notifications;
using Spokes_Server.Core.Services.Communication.Notifications.Presentation;
using Spokes_Server.Core.Services.UI;
using System.Diagnostics;
using System.Text;
using Xunit;

namespace Spokes_Server.Tests.Core.Services.UI;

public class SoundServiceTests : IDisposable
{
    private readonly string _testDataDir;
    private readonly Mock<IJSRuntime> _mockJs;
    private readonly UserService _userService;
    private readonly SoundService _soundService;

    public SoundServiceTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), "Spokes_Test_SoundService_" + Guid.NewGuid().ToString());
        Directory.CreateDirectory(_testDataDir);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { { "DataPath", _testDataDir }, { "SPOKES_MASTER_PASSWORD", "UnitTest-Master-Password-2026!" } })
            .Build();

        var persistence = new DiskPersistenceService(new Mock<ILogger<DiskPersistenceService>>().Object);
        var employees = new EmployeeRepository(persistence, config);
        var openIds = new OpenIdAccountRepository(persistence, config);

        var mockAuth = new Mock<AuthenticationStateProvider>();
        _userService = new UserService(mockAuth.Object, new Spokes_Server.Aggregate.Contexts.HrContext(employees, null!, null!), new Spokes_Server.Aggregate.Contexts.CoreContext(null!, openIds, null!, null!, null!, null!));

        _mockJs = new Mock<IJSRuntime>();
        _soundService = new SoundService(_mockJs.Object, _userService);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testDataDir))
            {
                Directory.Delete(_testDataDir, true);
            }
        } catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
    }

    [Fact]
    public async Task PlaySoundAsync_WithSystemDefault_DoesNotInvokeJs()
    {
        await _soundService.PlaySoundAsync(NotificationSoundIds.SystemDefault);

        Assert.NotNull(_soundService);
        _mockJs.Verify(js => js.InvokeAsync<IJSVoidResult>(
            It.IsAny<string>(),
            It.IsAny<object[]>()), Times.Never);
    }

    [Fact]
    public async Task PlaySoundAsync_WithValidSound_InvokesJsSoundManager()
    {
        await _soundService.PlaySoundAsync("spokesnotif1.wav", isPreview: true);

        Assert.NotNull(_soundService);
        _mockJs.Verify(js => js.InvokeAsync<IJSVoidResult>(
            "SoundManager.play",
            It.Is<object[]>(args => (string)args[0] == "spokesnotif1.wav" && (bool)args[1] == true)), Times.Once);
    }

    [Fact]
    public async Task PlayNotificationSoundAsync_WithSystemDefault_DoesNotInvokeJs()
    {
        await _soundService.PlayNotificationSoundAsync(NotificationCategories.Chat, NotificationSoundIds.SystemDefault);

        Assert.NotNull(_soundService);
        _mockJs.Verify(js => js.InvokeAsync<IJSVoidResult>(
            It.IsAny<string>(),
            It.IsAny<object[]>()), Times.Never);
    }

    [Fact]
    public async Task PlayNotificationSoundAsync_WithExplicitSound_InvokesJsWithResolvedFile()
    {
        await _soundService.PlayNotificationSoundAsync(
            NotificationCategories.Call,
            "mixkit_vintage_telephone_ringtone_1356",
            isPreview: true);

        Assert.NotNull(_soundService);
        _mockJs.Verify(js => js.InvokeAsync<IJSVoidResult>(
            "SoundManager.play",
            It.Is<object[]>(args => (string)args[0] == "mixkit_vintage_telephone_ringtone_1356.wav" && (bool)args[1] == true)), Times.Once);
    }

    [Fact]
    public async Task IsCallRingtonePlaying_TracksActiveCallRingtoneAndResetsOnStop()
    {
        Assert.False(_soundService.IsCallRingtonePlaying);

        // Non-call sound does not flag call ringtone active
        await _soundService.PlaySoundAsync("spokesnotif1.wav", isPreview: false);
        Assert.False(_soundService.IsCallRingtonePlaying);

        // Preview of a call ringtone does not flag active call ringtone
        await _soundService.PlayNotificationSoundAsync(
            NotificationCategories.Call,
            "mixkit_vintage_telephone_ringtone_1356",
            isPreview: true);
        Assert.False(_soundService.IsCallRingtonePlaying);

        // Non-preview call ringtone sets IsCallRingtonePlaying = true
        await _soundService.PlayNotificationSoundAsync(
            NotificationCategories.Call,
            "mixkit_vintage_telephone_ringtone_1356",
            isPreview: false);
        Assert.True(_soundService.IsCallRingtonePlaying);

        // StopCallRingtoneAsync resets IsCallRingtonePlaying = false
        await _soundService.StopCallRingtoneAsync();
        Assert.False(_soundService.IsCallRingtonePlaying);
    }

    [Fact]
    public async Task SoundManagerJs_AppliesCalibratedGainNode_PerSoundTrims_AndDesktopBridgeSync()
    {
        var serverRoot = ResolveServerProjectRoot();
        var soundManagerPath = Path.Combine(serverRoot, "wwwroot", "js", "soundManager.js");
        var spokesBridgePath = Path.Combine(serverRoot, "wwwroot", "js", "spokesbridge.js");
        var soundsDir = Path.Combine(serverRoot, "wwwroot", "sounds");

        Assert.True(File.Exists(soundManagerPath), $"Expected soundManager.js at {soundManagerPath}");
        Assert.True(File.Exists(spokesBridgePath), $"Expected spokesbridge.js at {spokesBridgePath}");

        var tempDir = Path.Combine(Path.GetTempPath(), "Spokes_SoundManager_JsTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var runnerScript = $$"""
import assert from 'node:assert/strict';
import fs from 'node:fs';
import vm from 'node:vm';

const soundManagerSrc = fs.readFileSync({{System.Text.Json.JsonSerializer.Serialize(soundManagerPath)}}, 'utf8');
const spokesBridgeSrc = fs.readFileSync({{System.Text.Json.JsonSerializer.Serialize(spokesBridgePath)}}, 'utf8');
const wavFiles = fs.readdirSync({{System.Text.Json.JsonSerializer.Serialize(soundsDir)}}).filter(f => f.endsWith('.wav'));

let volumeChangedListener = null;
let desktopInitialVolume = 40;
const gainPlayCalls = [];
const htmlAudioPlayCalls = [];
let forceWebAudioFailure = false;

class FakeAudioContext {
    constructor() {
        this.state = 'running';
        this.destination = { kind: 'destination' };
    }
    async resume() { this.state = 'running'; }
    async decodeAudioData() { return { duration: 1.0 }; }
    createGain() {
        const node = {
            gain: { value: 1.0 },
            connectedTo: null,
            connect(target) { this.connectedTo = target; }
        };
        return node;
    }
    createBufferSource() {
        const src = {
            buffer: null,
            connectedNode: null,
            onended: null,
            connect(target) { this.connectedNode = target; },
            start() {
                if (forceWebAudioFailure) {
                    throw new Error('forced fallback');
                }
                gainPlayCalls.push({
                    connectedToGain: Boolean(this.connectedNode && this.connectedNode.gain),
                    gainValue: this.connectedNode && this.connectedNode.gain ? this.connectedNode.gain.value : null,
                    reachesDestination: Boolean(this.connectedNode && this.connectedNode.connectedTo && this.connectedNode.connectedTo.kind === 'destination')
                });
            },
            stop() {}
        };
        return src;
    }
}

class FakeAudio {
    constructor(src) {
        this.src = src;
        this.volume = 1.0;
        this.currentTime = 0;
    }
    pause() {}
    async play() {
        htmlAudioPlayCalls.push({ src: this.src, volume: this.volume });
    }
}

const storage = new Map();
const sandbox = {
    console,
    Math,
    Number,
    String,
    Array,
    Object,
    Set,
    Promise,
    setTimeout,
    clearTimeout,
    navigator: { userAgent: 'Mozilla/5.0 SpokesDesktop' },
    localStorage: {
        getItem: (k) => (storage.has(k) ? storage.get(k) : null),
        setItem: (k, v) => storage.set(k, String(v)),
        removeItem: (k) => storage.delete(k)
    },
    document: {
        addEventListener() {},
        removeEventListener() {}
    },
    fetch: async () => ({ ok: true, arrayBuffer: async () => new ArrayBuffer(16) }),
    AudioContext: FakeAudioContext,
    Audio: FakeAudio
};
sandbox.window = sandbox;
sandbox.window.addEventListener = () => {};
sandbox.window.isSpokesDesktop = true;
sandbox.window.SpokesBridge = {
    platform: 'desktop',
    isDesktop: true,
    getNotificationVolume: async () => desktopInitialVolume,
    onNotificationVolumeChanged: (cb) => {
        volumeChangedListener = cb;
        return () => { volumeChangedListener = null; };
    }
};

const ctx = vm.createContext(sandbox);
vm.runInContext(spokesBridgeSrc, ctx);
vm.runInContext(soundManagerSrc, ctx);

const sm = sandbox.window.SoundManager;
assert.ok(sm, 'window.SoundManager must be defined');

// Wait for initial desktop volume sync (40%)
await sm.play('spokesnotif1.wav', false);
assert.equal(sm.getVolume(), 40, 'SoundManager must sync initial Desktop notification volume');
assert.equal(gainPlayCalls.length, 1);
assert.equal(gainPlayCalls[0].connectedToGain, true, 'WebAudio source must connect through GainNode');
assert.equal(gainPlayCalls[0].reachesDestination, true, 'GainNode must connect to destination');

const expectedAt40 = Math.pow(10, -10 / 20) * Math.pow(0.4, 1.5);
assert.ok(Math.abs(gainPlayCalls[0].gainValue - expectedAt40) < 1e-6, `Expected gain ~${expectedAt40}, got ${gainPlayCalls[0].gainValue}`);
assert.ok(gainPlayCalls[0].gainValue < 0.25, 'Default/40% gain must be strongly attenuated below 1.0');

// Per-sound normalization spread & HTML5 safety (<= 1.0 at 100%)
const baseMax = sm.computeGain('spokesnotif1', 100);
const quickChimeMax = sm.computeGain('mixkit_alert_quick_chime_766', 100);
const vintageMax = sm.computeGain('mixkit_vintage_telephone_ringtone_1356', 100);
const happyBellMax = sm.computeGain('mixkit_happy_bell_alert_601', 100);
assert.ok(Math.abs(baseMax - Math.pow(10, -10 / 20)) < 1e-6);
assert.ok(quickChimeMax < baseMax);
assert.ok(vintageMax < quickChimeMax);
assert.ok(happyBellMax > baseMax && happyBellMax <= 1.0);

for (const file of wavFiles) {
    const g = sm.computeGain(file, 100);
    assert.ok(g > 0 && g <= 1.0, `WAV ${file} gain at 100% out of bounds: ${g}`);
}

// HTML5 fallback path applies calibrated volume
forceWebAudioFailure = true;
await sm.play('mixkit_alert_quick_chime_766.wav', false);
assert.equal(htmlAudioPlayCalls.length, 1);
assert.ok(Math.abs(htmlAudioPlayCalls[0].volume - sm.computeGain('mixkit_alert_quick_chime_766', 40)) < 1e-6);
forceWebAudioFailure = false;

// Live Desktop volume change to 0% mutes notification sounds & previews, while channel_leave stays calibrated
assert.ok(typeof volumeChangedListener === 'function', 'SoundManager must subscribe to SpokesBridge.onNotificationVolumeChanged');
volumeChangedListener(0);
assert.equal(sm.getVolume(), 0);

const beforeMuteCount = gainPlayCalls.length;
await sm.play('spokesnotif1.wav', false);
await sm.play('spokesnotif1.wav', true);
assert.equal(gainPlayCalls.length, beforeMuteCount, '0% volume must suppress notification and preview playback');

await sm.play('channel_leave', false);
assert.equal(gainPlayCalls.length, beforeMuteCount + 1, 'channel_leave voice feedback must remain audible when notification volume is 0%');
assert.ok(Math.abs(gainPlayCalls[gainPlayCalls.length - 1].gainValue - sm.computeGain('channel_leave', 100)) < 1e-6);

console.log('SOUND_MANAGER_CALIBRATION_OK');
""";

            await File.WriteAllTextAsync(Path.Combine(tempDir, "runner.mjs"), runnerScript, Encoding.UTF8);

            var psi = new ProcessStartInfo
            {
                FileName = "node",
                Arguments = "runner.mjs",
                WorkingDirectory = tempDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi)!;
            var stdout = await proc.StandardOutput.ReadToEndAsync();
            var stderr = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();

            Assert.True(proc.ExitCode == 0, $"SoundManager JS calibration test failed (exit {proc.ExitCode}):\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
            Assert.Contains("SOUND_MANAGER_CALIBRATION_OK", stdout);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }

    private static string ResolveServerProjectRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "Spokes_Server", "wwwroot", "js", "soundManager.js");
            if (File.Exists(candidate))
            {
                return Path.Combine(dir.FullName, "Spokes_Server");
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Spokes_Server project root containing wwwroot/js/soundManager.js");
    }
}

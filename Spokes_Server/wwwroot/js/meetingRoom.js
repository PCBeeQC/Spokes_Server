// Modular LiveKit, Web Audio, VAD, Fullscreen & Pre-Join runtime for external guest /s/app/meeting pages.
import {
    VAD_HANGOVER_MS,
    getRemoteParticipantsIterable,
    getParticipantTrackPublications,
    isScreenShareTrackOrPub,
    isScreenShareAudioTrackOrPub,
    isHumanMicrophonePublication,
    isBotIdentity,
    disconnectRoomBounded,
    sendMeetingChatMessage,
    parseMeetingChatPayload
} from './voice/voiceState.js';
import { createVoiceFullscreenController } from './voice/voiceFullscreenController.js';

const PREFS_STORAGE_KEY = 'spokes_meeting_guest_prefs_v1';
const AUDIO_SETTINGS_STORAGE_KEY = 'spokes_meeting_guest_audio_v1';
const VAD_RMS_THRESHOLD = 0.015;

let previewStream = null;
let previewAudioCtx = null;
let previewAnalyser = null;
let previewMeterRaf = null;

let activeRoom = null;
let activeRoomKey = '';
let activeDotNetRef = null;
let activeAudioContainer = null;
let activeAudioDeviceId = '';
let activeVideoDeviceId = '';
let activeSpeakerDeviceId = '';
let isCameraOn = false;
let isScreenSharing = false;
let isMicMuted = false;

let sfuActiveSpeakerIds = new Set();
let lastPublishedSpeakerKey = '';

// Web Audio playback & per-participant gain + VAD state
let meetingAudioCtx = null;
let meetingMasterGain = null;
let meetingOutputDest = null;
let meetingOutputAudioEl = null;
let vadPollTimer = null;

// Map<trackKey, { identity, audioEl, sourceNode, gainNode, analyserNode, vadData, lastSpokeAt, isScreenAudio }>
const audioTrackPipelines = new Map();
const mutedRemoteScreenAudio = new Set();
let localMicVadPipeline = null;

let guestAudioSettings = {
    masterVolume: 100,
    participantVolumes: {},
    speakerDeviceId: ''
};

const guestFullscreenController = createVoiceFullscreenController({
    rectPrefix: 'meeting-rect-',
    screenPrefix: 'meeting-screen-',
    videoPrefix: 'meeting-video-',
    backStackKey: 'guestMeetingFullscreen',
    backStackSource: 'guest-meeting-fullscreen'
});

function getCookie(name) {
    try {
        const prefix = `${name}=`;
        const parts = document.cookie.split(';');
        for (const p of parts) {
            const trimmed = p.trim();
            if (trimmed.startsWith(prefix)) {
                return decodeURIComponent(trimmed.substring(prefix.length));
            }
        }
    } catch { }
    return '';
}

function setCookie(name, value, days = 180) {
    try {
        const maxAge = Math.max(60, Math.floor(days * 86400));
        const secure = window.location.protocol === 'https:' ? '; Secure' : '';
        document.cookie = `${name}=${encodeURIComponent(value)}; Path=/; Max-Age=${maxAge}; SameSite=Lax${secure}`;
    } catch { }
}

export function loadGuestPrefs() {
    let prefs = {
        displayName: '',
        audioDeviceId: '',
        videoDeviceId: '',
        startMuted: false,
        startCameraOn: false
    };

    try {
        const raw = localStorage.getItem(PREFS_STORAGE_KEY);
        if (raw) {
            const parsed = JSON.parse(raw);
            prefs = { ...prefs, ...parsed };
        }
    } catch { }

    if (!prefs.displayName) {
        const cookieName = getCookie('Spokes_Guest_Prefs');
        if (cookieName) {
            prefs.displayName = cookieName;
        }
    }

    return prefs;
}

export function saveGuestPrefs(prefs) {
    try {
        const safe = {
            displayName: (prefs?.displayName || '').trim().slice(0, 48),
            audioDeviceId: prefs?.audioDeviceId || '',
            videoDeviceId: prefs?.videoDeviceId || '',
            startMuted: Boolean(prefs?.startMuted),
            startCameraOn: Boolean(prefs?.startCameraOn)
        };
        localStorage.setItem(PREFS_STORAGE_KEY, JSON.stringify(safe));
        if (safe.displayName) {
            setCookie('Spokes_Guest_Prefs', safe.displayName, 180);
        }
    } catch { }
}

export function computeEffectiveGain(masterVolumePercent, participantVolumePercent) {
    const master = Math.max(0, Math.min(200, Number.isFinite(Number(masterVolumePercent)) ? Number(masterVolumePercent) : 100));
    const participant = Math.max(0, Math.min(200, Number.isFinite(Number(participantVolumePercent)) ? Number(participantVolumePercent) : 100));
    if (master <= 0 || participant <= 0) return 0;
    return Math.min(4.0, (master / 100) * (participant / 100));
}

export function loadGuestAudioSettings() {
    let loaded = {
        masterVolume: 100,
        participantVolumes: {},
        speakerDeviceId: ''
    };
    try {
        const raw = localStorage.getItem(AUDIO_SETTINGS_STORAGE_KEY);
        if (raw) {
            const parsed = JSON.parse(raw);
            if (typeof parsed.masterVolume === 'number' && Number.isFinite(parsed.masterVolume)) {
                loaded.masterVolume = Math.max(0, Math.min(200, parsed.masterVolume));
            }
            if (parsed.participantVolumes && typeof parsed.participantVolumes === 'object') {
                loaded.participantVolumes = { ...parsed.participantVolumes };
            }
            if (typeof parsed.speakerDeviceId === 'string') {
                loaded.speakerDeviceId = parsed.speakerDeviceId;
            }
        }
    } catch { }
    guestAudioSettings = loaded;
    activeSpeakerDeviceId = loaded.speakerDeviceId || '';
    return {
        masterVolume: loaded.masterVolume,
        participantVolumes: { ...loaded.participantVolumes },
        speakerDeviceId: loaded.speakerDeviceId
    };
}

function persistGuestAudioSettings() {
    try {
        localStorage.setItem(AUDIO_SETTINGS_STORAGE_KEY, JSON.stringify(guestAudioSettings));
    } catch { }
}

export async function enumerateMediaDevices(requestTempPermission = true) {
    if (!navigator.mediaDevices || !navigator.mediaDevices.enumerateDevices) {
        return { audioInputs: [], videoInputs: [], audioOutputs: [], supportsSpeakerSelection: false };
    }

    if (requestTempPermission) {
        try {
            const initial = await navigator.mediaDevices.enumerateDevices();
            const hasLabels = initial.some(d => d.label && d.label.length > 0);
            if (!hasLabels) {
                try {
                    const temp = await navigator.mediaDevices.getUserMedia({ audio: true, video: false });
                    temp.getTracks().forEach(t => t.stop());
                } catch { }
            }
        } catch { }
    }

    const devices = await navigator.mediaDevices.enumerateDevices();
    const audioInputs = devices
        .filter(d => d.kind === 'audioinput')
        .map((d, idx) => ({ deviceId: d.deviceId, label: d.label || `Microphone ${idx + 1}` }));
    const videoInputs = devices
        .filter(d => d.kind === 'videoinput')
        .map((d, idx) => ({ deviceId: d.deviceId, label: d.label || `Camera ${idx + 1}` }));
    const audioOutputs = devices
        .filter(d => d.kind === 'audiooutput')
        .map((d, idx) => ({ deviceId: d.deviceId, label: d.label || `Speaker ${idx + 1}` }));
    const supportsSpeakerSelection = typeof HTMLMediaElement !== 'undefined' &&
        typeof HTMLMediaElement.prototype.setSinkId === 'function' &&
        audioOutputs.length > 0;

    return { audioInputs, videoInputs, audioOutputs, supportsSpeakerSelection };
}

export async function startPreJoinPreview(videoElementId, audioDeviceId, videoDeviceId, enableVideo, dotNetRef) {
    await stopPreJoinPreview();
    if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) {
        return { ok: false, error: 'Media devices are not supported in this browser.' };
    }

    try {
        const constraints = {
            audio: audioDeviceId ? { deviceId: { ideal: audioDeviceId } } : true,
            video: enableVideo
                ? (videoDeviceId ? { deviceId: { ideal: videoDeviceId }, width: { ideal: 1280 }, height: { ideal: 720 } } : { width: { ideal: 1280 }, height: { ideal: 720 } })
                : false
        };

        try {
            previewStream = await navigator.mediaDevices.getUserMedia(constraints);
        } catch {
            previewStream = await navigator.mediaDevices.getUserMedia({ audio: constraints.audio, video: false });
        }

        const videoEl = videoElementId ? document.getElementById(videoElementId) : null;
        if (videoEl) {
            if (previewStream.getVideoTracks().length > 0) {
                videoEl.srcObject = previewStream;
                videoEl.muted = true;
                videoEl.play().catch(() => { });
            } else {
                videoEl.srcObject = null;
            }
        }

        if (previewStream.getAudioTracks().length > 0 && dotNetRef) {
            const AudioCtx = window.AudioContext || window.webkitAudioContext;
            if (AudioCtx) {
                previewAudioCtx = new AudioCtx();
                const source = previewAudioCtx.createMediaStreamSource(previewStream);
                previewAnalyser = previewAudioCtx.createAnalyser();
                previewAnalyser.fftSize = 256;
                source.connect(previewAnalyser);
                const data = new Uint8Array(previewAnalyser.frequencyBinCount);
                let lastReport = 0;

                const tick = (ts) => {
                    if (!previewAnalyser) return;
                    if (ts - lastReport >= 90) {
                        lastReport = ts;
                        previewAnalyser.getByteTimeDomainData(data);
                        let sum = 0;
                        for (let i = 0; i < data.length; i++) {
                            const v = (data[i] - 128) / 128;
                            sum += v * v;
                        }
                        const rms = Math.sqrt(sum / data.length);
                        const level = Math.min(100, Math.round(rms * 350));
                        dotNetRef.invokeMethodAsync('OnPreviewMicLevel', level).catch(() => { });
                    }
                    previewMeterRaf = requestAnimationFrame(tick);
                };
                previewMeterRaf = requestAnimationFrame(tick);
            }
        }

        return { ok: true, hasVideo: previewStream.getVideoTracks().length > 0 };
    } catch (err) {
        return { ok: false, error: err?.message || 'Unable to access microphone or camera.' };
    }
}

export async function stopPreJoinPreview() {
    if (previewMeterRaf) {
        cancelAnimationFrame(previewMeterRaf);
        previewMeterRaf = null;
    }
    if (previewAudioCtx) {
        try { await previewAudioCtx.close(); } catch { }
        previewAudioCtx = null;
        previewAnalyser = null;
    }
    if (previewStream) {
        previewStream.getTracks().forEach(t => {
            try { t.stop(); } catch { }
        });
        previewStream = null;
    }
}

async function ensureLiveKit() {
    if (window.LivekitClient) return window.LivekitClient;
    if (typeof window.ensureLiveKitLoaded === 'function') {
        await window.ensureLiveKitLoaded();
        if (window.LivekitClient) return window.LivekitClient;
    }

    const assetUrl = window.__spokesBootConfig?.assets?.livekit || '/lib/livekit/livekit-client.umd.min.js';
    await new Promise((resolve, reject) => {
        const existing = document.querySelector(`script[data-spokes-livekit="1"]`);
        if (existing) {
            if (window.LivekitClient) { resolve(); return; }
            existing.addEventListener('load', resolve, { once: true });
            existing.addEventListener('error', reject, { once: true });
            return;
        }
        const script = document.createElement('script');
        script.src = assetUrl;
        script.dataset.spokesLivekit = '1';
        script.onload = resolve;
        script.onerror = reject;
        document.head.appendChild(script);
    });
    return window.LivekitClient;
}

function isScreenShareTarget(track, pub) {
    if (isScreenShareTrackOrPub(track, pub)) return true;
    const pubSrc = String(pub?.source || '').toLowerCase();
    const trackSrc = String(track?.source || pub?.track?.source || '').toLowerCase();
    return pubSrc === 'screen_share' || pubSrc === 'screenshare' || trackSrc === 'screen_share' || trackSrc === 'screenshare';
}

function isLiveVideoPublication(pub) {
    if (!pub || !pub.track || pub.isMuted || pub.track.isMuted) return false;
    const mst = pub.track.mediaStreamTrack;
    if (mst && mst.readyState !== 'live') return false;
    return true;
}

export function buildParticipantSnapshotList(room, localState = null, speakerIds = sfuActiveSpeakerIds) {
    if (!room) return [];
    const list = [];
    const pushParticipant = (p, isLocal) => {
        if (!p || !p.identity || isBotIdentity(p.identity)) return;
        let isGuest = p.identity.startsWith('guest-');
        let displayName = p.name || p.identity;
        try {
            if (p.metadata) {
                const meta = JSON.parse(p.metadata);
                if (typeof meta.isGuest === 'boolean') isGuest = meta.isGuest;
                if (meta.displayName) displayName = meta.displayName;
            }
        } catch { }

        let hasCamera = false;
        let hasScreen = false;
        let hasScreenAudio = false;
        let micMuted = true;

        const pubs = getParticipantTrackPublications(p);
        for (const pub of pubs) {
            if (!pub) continue;
            const kind = pub.kind || pub.track?.kind;
            if (kind === 'audio') {
                if (isScreenShareAudioTrackOrPub(pub.track, pub)) {
                    if (!pub.isMuted && (pub.isSubscribed !== false || pub.track)) {
                        hasScreenAudio = true;
                    }
                } else if (isHumanMicrophonePublication(pub, p)) {
                    micMuted = Boolean(pub.isMuted);
                }
            } else if (kind === 'video' && isScreenShareTarget(pub.track, pub)) {
                if (isLiveVideoPublication(pub)) hasScreen = true;
            } else if (kind === 'video') {
                if (isLiveVideoPublication(pub)) hasCamera = true;
            }
        }

        if (isLocal) {
            micMuted = localState ? Boolean(localState.isMicMuted) : isMicMuted;
            hasCamera = localState ? Boolean(localState.isCameraOn) : isCameraOn;
            hasScreen = localState ? Boolean(localState.isScreenSharing) : isScreenSharing;
            hasScreenAudio = false;
        }

        list.push({
            identity: p.identity,
            displayName,
            isGuest,
            isLocal,
            isMuted: micMuted,
            hasCamera,
            hasScreen,
            hasScreenAudio,
            isSpeaking: Boolean(p.isSpeaking) || Boolean(speakerIds && speakerIds.has(p.identity))
        });
    };

    pushParticipant(room.localParticipant, true);
    for (const remote of getRemoteParticipantsIterable(room)) {
        pushParticipant(remote, false);
    }
    return list;
}

function ensureAudioContainer() {
    if (!activeAudioContainer && typeof document !== 'undefined') {
        activeAudioContainer = document.createElement('div');
        activeAudioContainer.id = 'spokes-meeting-audio-root';
        activeAudioContainer.style.display = 'none';
        document.body.appendChild(activeAudioContainer);
    }
    return activeAudioContainer;
}

function ensureMeetingAudioGraph() {
    if (meetingAudioCtx && meetingAudioCtx.state !== 'closed') {
        if (meetingAudioCtx.state === 'suspended') {
            meetingAudioCtx.resume().catch(() => { });
        }
        return true;
    }
    try {
        const AudioCtx = typeof window !== 'undefined' && (window.AudioContext || window.webkitAudioContext);
        if (!AudioCtx) return false;
        meetingAudioCtx = new AudioCtx();
        meetingMasterGain = meetingAudioCtx.createGain();
        meetingMasterGain.gain.value = Math.max(0, Math.min(2, guestAudioSettings.masterVolume / 100));

        if (typeof meetingAudioCtx.createMediaStreamDestination === 'function') {
            meetingOutputDest = meetingAudioCtx.createMediaStreamDestination();
            meetingMasterGain.connect(meetingOutputDest);

            const container = ensureAudioContainer();
            meetingOutputAudioEl = document.createElement('audio');
            meetingOutputAudioEl.id = 'spokes-meeting-master-output';
            meetingOutputAudioEl.autoplay = true;
            meetingOutputAudioEl.playsInline = true;
            meetingOutputAudioEl.srcObject = meetingOutputDest.stream;
            if (container) container.appendChild(meetingOutputAudioEl);
            applySpeakerSink(meetingOutputAudioEl, activeSpeakerDeviceId);
            meetingOutputAudioEl.play?.().catch(() => { });
        } else {
            meetingMasterGain.connect(meetingAudioCtx.destination);
        }
        return true;
    } catch {
        meetingAudioCtx = null;
        meetingMasterGain = null;
        meetingOutputDest = null;
        return false;
    }
}

function applySpeakerSink(audioEl, deviceId) {
    if (!audioEl || typeof audioEl.setSinkId !== 'function') return;
    const targetId = deviceId || '';
    try {
        audioEl.setSinkId(targetId).catch(() => { });
    } catch { }
}

function getParticipantVolumePercent(identity) {
    if (!identity) return 100;
    const val = guestAudioSettings.participantVolumes?.[identity];
    return typeof val === 'number' && Number.isFinite(val) ? Math.max(0, Math.min(200, val)) : 100;
}

function applyAllAudioGains() {
    const masterPct = guestAudioSettings.masterVolume;
    if (meetingMasterGain && meetingAudioCtx) {
        meetingMasterGain.gain.setTargetAtTime(Math.max(0, Math.min(2, masterPct / 100)), meetingAudioCtx.currentTime, 0.015);
    }

    for (const pipe of audioTrackPipelines.values()) {
        if (pipe.isScreenAudio) {
            const isScreenMuted = mutedRemoteScreenAudio.has(pipe.identity);
            const targetGain = isScreenMuted ? 0 : 1.0;
            if (pipe.gainNode && meetingAudioCtx) {
                pipe.gainNode.gain.setTargetAtTime(targetGain, meetingAudioCtx.currentTime, 0.015);
            } else if (pipe.audioEl) {
                pipe.audioEl.muted = isScreenMuted;
                const eff = computeEffectiveGain(masterPct, 100);
                pipe.audioEl.volume = isScreenMuted ? 0 : Math.max(0, Math.min(1, eff));
            }
            continue;
        }

        const pPct = getParticipantVolumePercent(pipe.identity);
        if (pipe.gainNode && meetingAudioCtx) {
            pipe.gainNode.gain.setTargetAtTime(Math.max(0, Math.min(2, pPct / 100)), meetingAudioCtx.currentTime, 0.015);
        } else if (pipe.audioEl) {
            const eff = computeEffectiveGain(masterPct, pPct);
            pipe.audioEl.volume = Math.max(0, Math.min(1, eff));
        }
    }
}

export function setMeetingRemoteScreenAudioMuted(identity, isMuted) {
    if (!identity) return false;
    const muted = Boolean(isMuted);
    if (muted) {
        mutedRemoteScreenAudio.add(identity);
    } else {
        mutedRemoteScreenAudio.delete(identity);
    }
    applyAllAudioGains();
    return muted;
}

function attachLocalMicVad(mediaStreamTrack) {
    detachLocalMicVad();
    if (!mediaStreamTrack || !activeRoom?.localParticipant?.identity) return;
    if (!ensureMeetingAudioGraph() || !meetingAudioCtx) return;

    try {
        const stream = new MediaStream([mediaStreamTrack]);
        const sourceNode = meetingAudioCtx.createMediaStreamSource(stream);
        const analyserNode = meetingAudioCtx.createAnalyser();
        analyserNode.fftSize = 256;
        sourceNode.connect(analyserNode);
        localMicVadPipeline = {
            identity: activeRoom.localParticipant.identity,
            trackId: mediaStreamTrack.id,
            sourceNode,
            analyserNode,
            vadData: new Uint8Array(analyserNode.frequencyBinCount),
            lastSpokeAt: 0
        };
    } catch {
        localMicVadPipeline = null;
    }
}

function detachLocalMicVad() {
    if (!localMicVadPipeline) return;
    try { localMicVadPipeline.sourceNode?.disconnect(); } catch { }
    try { localMicVadPipeline.analyserNode?.disconnect(); } catch { }
    localMicVadPipeline = null;
}

function computeRms(analyser, buf) {
    if (!analyser || !buf) return 0;
    analyser.getByteTimeDomainData(buf);
    let sum = 0;
    for (let i = 0; i < buf.length; i++) {
        const v = (buf[i] - 128) / 128;
        sum += v * v;
    }
    return Math.sqrt(sum / buf.length);
}

function syncSpeakingDom(force = false) {
    if (!activeRoomKey) return;
    const now = Date.now();
    const activeIds = new Set();

    // 1. LiveKit SFU active speakers (filtered by mute state for local participant)
    for (const id of sfuActiveSpeakerIds) {
        if (!id || isBotIdentity(id)) continue;
        if (id === activeRoom?.localParticipant?.identity && isMicMuted) continue;
        activeIds.add(id);
    }

    // 2. Local mic Web Audio VAD (instant 0ms highlight when guest speaks)
    if (localMicVadPipeline && !isMicMuted) {
        const rms = computeRms(localMicVadPipeline.analyserNode, localMicVadPipeline.vadData);
        if (rms >= VAD_RMS_THRESHOLD) {
            localMicVadPipeline.lastSpokeAt = now;
        }
        if (now - localMicVadPipeline.lastSpokeAt <= VAD_HANGOVER_MS) {
            activeIds.add(localMicVadPipeline.identity);
        }
    }

    // 3. Remote participant Web Audio VAD (instant 0ms highlight on incoming voice audio only)
    for (const pipe of audioTrackPipelines.values()) {
        if (pipe.isScreenAudio || !pipe.analyserNode || !pipe.identity || isBotIdentity(pipe.identity)) continue;
        const rms = computeRms(pipe.analyserNode, pipe.vadData);
        if (rms >= VAD_RMS_THRESHOLD) {
            pipe.lastSpokeAt = now;
        }
        if (now - pipe.lastSpokeAt <= VAD_HANGOVER_MS) {
            activeIds.add(pipe.identity);
        }
    }

    const sorted = Array.from(activeIds).sort();
    const key = sorted.join(',');
    if (!force && key === lastPublishedSpeakerKey) return;
    lastPublishedSpeakerKey = key;

    if (typeof window !== 'undefined' && window.spokesVoiceSpeaking?.syncChannel) {
        window.spokesVoiceSpeaking.syncChannel(activeRoomKey, sorted);
    }
}

function startVadPolling() {
    stopVadPolling();
    if (typeof window === 'undefined') return;
    vadPollTimer = window.setInterval(() => syncSpeakingDom(false), 90);
}

function stopVadPolling() {
    if (vadPollTimer != null) {
        clearInterval(vadPollTimer);
        vadPollTimer = null;
    }
    lastPublishedSpeakerKey = '';
}

function detachParticipantAudioTrack(trackKey) {
    const pipe = audioTrackPipelines.get(trackKey);
    if (!pipe) return;
    audioTrackPipelines.delete(trackKey);
    try { pipe.sourceNode?.disconnect(); } catch { }
    try { pipe.gainNode?.disconnect(); } catch { }
    try { pipe.analyserNode?.disconnect(); } catch { }
    if (pipe.audioEl) {
        try {
            pipe.audioEl.pause();
            pipe.audioEl.srcObject = null;
            pipe.audioEl.remove();
        } catch { }
    }
}

function cleanupParticipantAudio(identity) {
    if (!identity) return;
    for (const [key, pipe] of Array.from(audioTrackPipelines.entries())) {
        if (pipe.identity === identity) {
            detachParticipantAudioTrack(key);
        }
    }
    if (activeAudioContainer) {
        activeAudioContainer.querySelectorAll(`[id^="meeting-audio-${identity}-"]`).forEach(el => el.remove());
    }
}

function notifyParticipantsChanged() {
    if (!activeDotNetRef || !activeRoom) return;
    const list = buildParticipantSnapshotList(activeRoom, null, sfuActiveSpeakerIds);
    activeDotNetRef.invokeMethodAsync('OnMeetingParticipantsUpdated', list).catch(() => { });
}

function clearGuestVideoElement(identity, isScreen) {
    if (!identity || typeof document === 'undefined') return;
    const videoId = isScreen ? `meeting-screen-${identity}` : `meeting-video-${identity}`;
    const el = document.getElementById(videoId);
    if (!el) return;
    try { el.pause(); } catch { }
    el.srcObject = null;
    el.style.opacity = '0';
    el.style.pointerEvents = 'none';
    el.classList.remove('has-stream');
    if (guestFullscreenController.getParticipantId() === identity) {
        guestFullscreenController.refreshPrimaryTarget();
    }
}

function attachTrackElement(participant, publication) {
    const track = publication?.track;
    if (!track || !participant?.identity || isBotIdentity(participant.identity)) return;

    const isLocalParticipant = Boolean(participant.isLocal) ||
        (activeRoom?.localParticipant && participant === activeRoom.localParticipant);

    if (track.kind === 'audio') {
        if (isLocalParticipant) {
            if (track.mediaStreamTrack && !isScreenShareTarget(track, publication)) {
                attachLocalMicVad(track.mediaStreamTrack);
            }
            return;
        }

        const trackKey = `${participant.identity}:${publication.trackSid || track.sid || 'audio'}`;
        if (audioTrackPipelines.has(trackKey)) {
            applyAllAudioGains();
            return;
        }

        const container = ensureAudioContainer();
        const elId = `meeting-audio-${participant.identity}-${publication.trackSid || track.sid || 'audio'}`;
        let audioEl = document.getElementById(elId);
        if (!audioEl) {
            audioEl = track.attach();
            audioEl.id = elId;
            audioEl.autoplay = true;
            audioEl.playsInline = true;
            if (container) container.appendChild(audioEl);
        }

        const isScreenAudio = isScreenShareAudioTrackOrPub(track, publication);
        const isScreenMuted = isScreenAudio && mutedRemoteScreenAudio.has(participant.identity);

        let sourceNode = null;
        let gainNode = null;
        let analyserNode = null;
        let vadData = null;

        if (track.mediaStreamTrack && ensureMeetingAudioGraph() && meetingAudioCtx && meetingMasterGain) {
            try {
                // Keep hidden LiveKit <audio> muted so WebRTC playback flows solely through our GainNode graph
                audioEl.muted = true;
                const stream = new MediaStream([track.mediaStreamTrack]);
                sourceNode = meetingAudioCtx.createMediaStreamSource(stream);
                gainNode = meetingAudioCtx.createGain();
                gainNode.gain.value = isScreenAudio
                    ? (isScreenMuted ? 0 : 1.0)
                    : Math.max(0, Math.min(2, getParticipantVolumePercent(participant.identity) / 100));

                if (isScreenAudio) {
                    sourceNode.connect(gainNode);
                } else {
                    analyserNode = meetingAudioCtx.createAnalyser();
                    analyserNode.fftSize = 256;
                    vadData = new Uint8Array(analyserNode.frequencyBinCount);
                    sourceNode.connect(analyserNode);
                    analyserNode.connect(gainNode);
                }
                gainNode.connect(meetingMasterGain);
                if (meetingOutputAudioEl) {
                    meetingOutputAudioEl.play?.().catch(() => { });
                }
            } catch {
                audioEl.muted = isScreenMuted;
                sourceNode = null;
                gainNode = null;
                analyserNode = null;
                vadData = null;
            }
        }

        if (!gainNode) {
            audioEl.muted = isScreenMuted;
            const effGain = isScreenAudio
                ? (isScreenMuted ? 0 : computeEffectiveGain(guestAudioSettings.masterVolume, 100))
                : computeEffectiveGain(guestAudioSettings.masterVolume, getParticipantVolumePercent(participant.identity));
            audioEl.volume = Math.max(0, Math.min(1, effGain));
            applySpeakerSink(audioEl, activeSpeakerDeviceId);
        }
        audioEl.play?.().catch(() => { });

        audioTrackPipelines.set(trackKey, {
            identity: participant.identity,
            audioEl,
            sourceNode,
            gainNode,
            analyserNode,
            vadData,
            lastSpokeAt: 0,
            isScreenAudio
        });
        return;
    }

    if (track.kind === 'video') {
        const isScreen = isScreenShareTarget(track, publication);
        if (!isLiveVideoPublication(publication)) {
            clearGuestVideoElement(participant.identity, isScreen);
            return;
        }
        const videoId = isScreen
            ? `meeting-screen-${participant.identity}`
            : `meeting-video-${participant.identity}`;
        const videoEl = document.getElementById(videoId);
        if (videoEl) {
            const existingTrackId = videoEl.srcObject?.getVideoTracks?.()?.[0]?.id;
            const nextTrackId = track.mediaStreamTrack?.id;
            if (!existingTrackId || !nextTrackId || existingTrackId !== nextTrackId) {
                track.attach(videoEl);
            }
            videoEl.muted = true;
            videoEl.style.opacity = '1';
            videoEl.style.pointerEvents = 'auto';
            videoEl.classList.add('has-stream');
            videoEl.play?.().catch(() => { });
            if (guestFullscreenController.getParticipantId() === participant.identity) {
                guestFullscreenController.refreshPrimaryTarget();
            }
        }
    }
}

export function reattachMeetingTracks() {
    if (!activeRoom) return;
    const allParticipants = [activeRoom.localParticipant, ...getRemoteParticipantsIterable(activeRoom)];
    for (const p of allParticipants) {
        if (!p || !p.identity) continue;
        let hasLiveScreen = false;
        let hasLiveCamera = false;
        for (const pub of getParticipantTrackPublications(p)) {
            if (!pub?.track) continue;
            const kind = pub.kind || pub.track.kind;
            if (kind === 'video') {
                const isScreen = isScreenShareTarget(pub.track, pub);
                if (isLiveVideoPublication(pub)) {
                    if (isScreen) hasLiveScreen = true;
                    else hasLiveCamera = true;
                    attachTrackElement(p, pub);
                }
            } else if (!pub.isMuted && !pub.track.isMuted) {
                attachTrackElement(p, pub);
            }
        }
        if (!hasLiveScreen) clearGuestVideoElement(p.identity, true);
        if (!hasLiveCamera) clearGuestVideoElement(p.identity, false);
    }
    syncSpeakingDom(true);
}

export async function connectMeetingRoom(options, dotNetRef) {
    await stopPreJoinPreview();
    await disconnectMeetingRoom();

    const LK = await ensureLiveKit();
    if (!LK) {
        return { ok: false, error: 'LiveKit client library failed to load.' };
    }

    loadGuestAudioSettings();
    activeDotNetRef = dotNetRef;
    activeRoomKey = options?.roomKey || '';
    activeAudioDeviceId = options?.audioDeviceId || '';
    activeVideoDeviceId = options?.videoDeviceId || '';
    isMicMuted = Boolean(options?.startMuted);
    isCameraOn = Boolean(options?.startCameraOn && options?.allowCamera);
    isScreenSharing = false;
    sfuActiveSpeakerIds = new Set();

    const room = new LK.Room({
        adaptiveStream: true,
        dynacast: true,
        audioCaptureDefaults: activeAudioDeviceId ? { deviceId: activeAudioDeviceId, echoCancellation: true, noiseSuppression: true, autoGainControl: true } : { echoCancellation: true, noiseSuppression: true, autoGainControl: true },
        videoCaptureDefaults: activeVideoDeviceId ? { deviceId: activeVideoDeviceId, resolution: LK.VideoPresets?.h720?.resolution } : { resolution: LK.VideoPresets?.h720?.resolution }
    });

    const { RoomEvent } = LK;

    room.on(RoomEvent.ParticipantConnected, () => notifyParticipantsChanged());
    room.on(RoomEvent.ParticipantDisconnected, (p) => {
        if (p?.identity) {
            cleanupParticipantAudio(p.identity);
            mutedRemoteScreenAudio.delete(p.identity);
            sfuActiveSpeakerIds.delete(p.identity);
            if (guestFullscreenController.getParticipantId() === p.identity) {
                guestFullscreenController.exit(false);
            }
        }
        syncSpeakingDom(true);
        notifyParticipantsChanged();
    });
    room.on(RoomEvent.TrackSubscribed, (track, pub, participant) => {
        attachTrackElement(participant, pub);
        notifyParticipantsChanged();
    });
    room.on(RoomEvent.TrackUnsubscribed, (track, pub, participant) => {
        try { track.detach(); } catch { }
        if (participant?.identity) {
            if (track.kind === 'video') {
                clearGuestVideoElement(participant.identity, isScreenShareTarget(track, pub));
            } else if (track.kind === 'audio') {
                const trackKey = `${participant.identity}:${pub?.trackSid || track?.sid || 'audio'}`;
                detachParticipantAudioTrack(trackKey);
            }
        }
        notifyParticipantsChanged();
    });
    if (RoomEvent.TrackUnpublished) {
        room.on(RoomEvent.TrackUnpublished, (pub, participant) => {
            if (participant?.identity && (pub?.kind === 'video' || pub?.track?.kind === 'video')) {
                clearGuestVideoElement(participant.identity, isScreenShareTarget(pub?.track, pub));
            }
            notifyParticipantsChanged();
        });
    }
    room.on(RoomEvent.LocalTrackPublished, (pub) => {
        attachTrackElement(room.localParticipant, pub);
        notifyParticipantsChanged();
    });
    room.on(RoomEvent.LocalTrackUnpublished, (pub) => {
        if (isScreenShareTarget(pub?.track, pub)) {
            isScreenSharing = false;
            clearGuestVideoElement(room.localParticipant?.identity, true);
        } else if (pub?.kind === 'video') {
            isCameraOn = false;
            clearGuestVideoElement(room.localParticipant?.identity, false);
        } else if (pub?.kind === 'audio') {
            detachLocalMicVad();
        }
        notifyParticipantsChanged();
    });
    room.on(RoomEvent.TrackMuted, (pub, participant) => {
        if ((pub?.kind === 'video' || pub?.track?.kind === 'video') && participant?.identity) {
            clearGuestVideoElement(participant.identity, isScreenShareTarget(pub?.track, pub));
        }
        notifyParticipantsChanged();
    });
    room.on(RoomEvent.TrackUnmuted, (pub, participant) => {
        if (pub?.track && participant) {
            attachTrackElement(participant, pub);
        }
        notifyParticipantsChanged();
    });
    room.on(RoomEvent.ActiveSpeakersChanged, (speakers) => {
        sfuActiveSpeakerIds = new Set((speakers || []).map(s => s?.identity).filter(Boolean));
        syncSpeakingDom(false);
    });

    room.on(RoomEvent.DataReceived, (payload, participant, _kind, topic) => {
        if (!activeDotNetRef) return;
        const msg = parseMeetingChatPayload(payload, participant, topic, false);
        if (msg) {
            activeDotNetRef.invokeMethodAsync('OnMeetingChatReceived', msg).catch(() => { });
        }
    });

    room.on(RoomEvent.Disconnected, (reason) => {
        if (activeRoom && activeRoom !== room) return;
        const ref = activeDotNetRef;
        cleanupActiveMeetingResources();
        if (ref) {
            ref.invokeMethodAsync('OnMeetingDisconnected', String(reason || 'disconnected')).catch(() => { });
        }
    });
    if (RoomEvent.Reconnecting) {
        room.on(RoomEvent.Reconnecting, () => {
            if (activeRoom !== room) return;
            activeDotNetRef?.invokeMethodAsync('OnMeetingReconnectingChanged', true).catch(() => { });
        });
    }
    if (RoomEvent.Reconnected) {
        room.on(RoomEvent.Reconnected, () => {
            if (activeRoom !== room) return;
            activeDotNetRef?.invokeMethodAsync('OnMeetingReconnectingChanged', false).catch(() => { });
            reattachMeetingTracks();
            notifyParticipantsChanged();
        });
    }
    if (RoomEvent.AudioPlaybackStatusChanged) {
        room.on(RoomEvent.AudioPlaybackStatusChanged, () => {
            if (activeRoom !== room) return;
            const blocked = room.canPlaybackAudio === false || (meetingAudioCtx && meetingAudioCtx.state === 'suspended');
            activeDotNetRef?.invokeMethodAsync('OnMeetingAudioBlockedChanged', Boolean(blocked)).catch(() => { });
        });
    }

    try {
        await room.connect(options.liveKitUrl, options.token, { maxRetries: 2, websocketTimeout: 8000 });
        activeRoom = room;
        if (!activeRoomKey) {
            activeRoomKey = room.name || 'guest-meeting';
        }
        let audioBlocked = false;
        if (typeof room.startAudio === 'function') {
            try {
                await room.startAudio();
            } catch {
                audioBlocked = true;
            }
        }
        ensureMeetingAudioGraph();
        if (room.canPlaybackAudio === false || (meetingAudioCtx && meetingAudioCtx.state === 'suspended')) {
            audioBlocked = true;
        }
        if (audioBlocked) {
            activeDotNetRef?.invokeMethodAsync('OnMeetingAudioBlockedChanged', true).catch(() => { });
        }
        startVadPolling();
        reattachMeetingTracks();

        await room.localParticipant.setMicrophoneEnabled(!isMicMuted);
        if (isCameraOn) {
            try {
                await room.localParticipant.setCameraEnabled(true);
            } catch {
                isCameraOn = false;
            }
        }

        notifyParticipantsChanged();
        syncSpeakingDom(true);
        return { ok: true };
    } catch (err) {
        try {
            if (typeof room.removeAllListeners === 'function') room.removeAllListeners();
            await disconnectRoomBounded(room, 2000);
        } catch { }
        cleanupActiveMeetingResources();
        return { ok: false, error: err?.message || 'Failed to connect to voice server.' };
    }
}

export async function resumeMeetingAudio() {
    let unlocked = true;
    try {
        if (meetingAudioCtx && meetingAudioCtx.state === 'suspended') {
            await meetingAudioCtx.resume();
        }
    } catch {
        unlocked = false;
    }
    try {
        if (activeRoom && typeof activeRoom.startAudio === 'function') {
            await activeRoom.startAudio();
        }
    } catch {
        unlocked = false;
    }
    try {
        if (meetingOutputAudioEl) {
            await meetingOutputAudioEl.play?.();
        }
    } catch { }
    for (const pipe of audioTrackPipelines.values()) {
        try { await pipe.audioEl?.play?.(); } catch { }
    }
    const stillBlocked = (activeRoom && activeRoom.canPlaybackAudio === false) ||
        (meetingAudioCtx && meetingAudioCtx.state === 'suspended') ||
        !unlocked;
    activeDotNetRef?.invokeMethodAsync('OnMeetingAudioBlockedChanged', Boolean(stillBlocked)).catch(() => { });
    return !stillBlocked;
}

export async function toggleMeetingMic() {
    if (!activeRoom) return false;
    const nextMuted = !isMicMuted;
    try {
        await activeRoom.localParticipant.setMicrophoneEnabled(!nextMuted);
        isMicMuted = nextMuted;
    } catch (err) {
        activeDotNetRef?.invokeMethodAsync('OnMeetingMediaError', err?.message || 'Unable to access microphone.').catch(() => { });
    }
    syncSpeakingDom(true);
    notifyParticipantsChanged();
    return isMicMuted;
}

export async function toggleMeetingCamera() {
    if (!activeRoom) return false;
    const next = !isCameraOn;
    try {
        if (next) {
            await activeRoom.localParticipant.setCameraEnabled(true);
            isCameraOn = true;
        } else {
            // Unpublish & stop all local camera tracks cleanly so the webcam LED turns off
            // and remote peers switch back to the participant's avatar immediately.
            try {
                await activeRoom.localParticipant.setCameraEnabled(false);
            } catch { }
            const local = activeRoom.localParticipant;
            for (const pub of getParticipantTrackPublications(local)) {
                const kind = pub?.kind || pub?.track?.kind;
                if (kind === 'video' && !isScreenShareTarget(pub?.track, pub) && pub?.track) {
                    try { await local.unpublishTrack(pub.track, true); } catch { }
                    try { pub.track.stop(); } catch { }
                }
            }
            clearGuestVideoElement(local?.identity, false);
            isCameraOn = false;
        }
    } catch (err) {
        isCameraOn = false;
        activeDotNetRef?.invokeMethodAsync('OnMeetingMediaError', err?.message || 'Unable to access camera.').catch(() => { });
    }
    notifyParticipantsChanged();
    return isCameraOn;
}

export async function toggleMeetingScreenShare() {
    if (!activeRoom) return false;
    const next = !isScreenSharing;
    try {
        await activeRoom.localParticipant.setScreenShareEnabled(next, { audio: true });
        isScreenSharing = next;
        if (!next) {
            clearGuestVideoElement(activeRoom.localParticipant?.identity, true);
        }
    } catch (err) {
        isScreenSharing = false;
        if (next && err?.name !== 'NotAllowedError') {
            activeDotNetRef?.invokeMethodAsync('OnMeetingMediaError', err?.message || 'Unable to start screen share.').catch(() => { });
        }
    }
    notifyParticipantsChanged();
    return isScreenSharing;
}

export async function switchMeetingScreenSource() {
    if (!activeRoom) return false;
    try {
        if (isScreenSharing) {
            await activeRoom.localParticipant.setScreenShareEnabled(false);
            clearGuestVideoElement(activeRoom.localParticipant?.identity, true);
        }
        await activeRoom.localParticipant.setScreenShareEnabled(true, { audio: true });
        isScreenSharing = true;
    } catch {
        isScreenSharing = false;
    }
    notifyParticipantsChanged();
    return isScreenSharing;
}

export async function switchMeetingMicrophone(deviceId) {
    activeAudioDeviceId = deviceId || '';
    if (!activeRoom) return false;
    try {
        await activeRoom.switchActiveDevice('audioinput', activeAudioDeviceId);
        // Re-bind local mic VAD to the switched track
        const local = activeRoom.localParticipant;
        for (const pub of getParticipantTrackPublications(local)) {
            if (isHumanMicrophonePublication(pub, local) && pub?.track?.mediaStreamTrack) {
                attachLocalMicVad(pub.track.mediaStreamTrack);
                break;
            }
        }
        return true;
    } catch {
        return false;
    }
}

export async function switchMeetingSpeaker(deviceId) {
    activeSpeakerDeviceId = deviceId || '';
    guestAudioSettings.speakerDeviceId = activeSpeakerDeviceId;
    persistGuestAudioSettings();

    if (meetingOutputAudioEl) {
        applySpeakerSink(meetingOutputAudioEl, activeSpeakerDeviceId);
    }
    for (const pipe of audioTrackPipelines.values()) {
        if (pipe.audioEl && !pipe.gainNode) {
            applySpeakerSink(pipe.audioEl, activeSpeakerDeviceId);
        }
    }
    if (activeRoom && typeof activeRoom.switchActiveDevice === 'function' && activeSpeakerDeviceId) {
        try { await activeRoom.switchActiveDevice('audiooutput', activeSpeakerDeviceId); } catch { }
    }
    return true;
}

export async function switchMeetingCamera(deviceId) {
    activeVideoDeviceId = deviceId || '';
    if (!activeRoom || !isCameraOn) return false;
    try {
        await activeRoom.switchActiveDevice('videoinput', activeVideoDeviceId);
        return true;
    } catch {
        return false;
    }
}

export function setMeetingMasterVolume(percent) {
    const clamped = Math.max(0, Math.min(200, Number.isFinite(Number(percent)) ? Number(percent) : 100));
    guestAudioSettings.masterVolume = clamped;
    persistGuestAudioSettings();
    applyAllAudioGains();
    return clamped;
}

export function setMeetingParticipantVolume(identity, percent) {
    if (!identity) return 100;
    const clamped = Math.max(0, Math.min(200, Number.isFinite(Number(percent)) ? Number(percent) : 100));
    guestAudioSettings.participantVolumes[identity] = clamped;
    persistGuestAudioSettings();
    applyAllAudioGains();
    return clamped;
}

export function enterMeetingFullscreen(participantId, dotNetRef) {
    guestFullscreenController.enter(participantId, dotNetRef);
}

export function setMeetingFullscreenRotation(rotationDeg) {
    guestFullscreenController.setRotation(rotationDeg);
}

export function resetMeetingFullscreenZoom() {
    guestFullscreenController.resetZoom();
}

export function exitMeetingFullscreen(goBack = true) {
    guestFullscreenController.exit(goBack);
}

export async function sendMeetingChat(text, senderName) {
    return await sendMeetingChatMessage(activeRoom, text, senderName, 'Guest');
}

function cleanupActiveMeetingResources() {
    guestFullscreenController.exit(false);
    stopVadPolling();
    if (activeRoomKey && typeof window !== 'undefined' && window.spokesVoiceSpeaking?.clearChannel) {
        window.spokesVoiceSpeaking.clearChannel(activeRoomKey);
    }
    detachLocalMicVad();
    for (const key of Array.from(audioTrackPipelines.keys())) {
        detachParticipantAudioTrack(key);
    }
    if (meetingOutputAudioEl) {
        try {
            meetingOutputAudioEl.pause();
            meetingOutputAudioEl.srcObject = null;
            meetingOutputAudioEl.remove();
        } catch { }
        meetingOutputAudioEl = null;
    }
    if (meetingAudioCtx) {
        try { meetingAudioCtx.close(); } catch { }
        meetingAudioCtx = null;
        meetingMasterGain = null;
        meetingOutputDest = null;
    }
    if (activeAudioContainer) {
        activeAudioContainer.remove();
        activeAudioContainer = null;
    }
    activeRoom = null;
    activeRoomKey = '';
    activeDotNetRef = null;
    isCameraOn = false;
    isScreenSharing = false;
    isMicMuted = false;
    mutedRemoteScreenAudio.clear();
    sfuActiveSpeakerIds = new Set();
}

export async function disconnectMeetingRoom() {
    const room = activeRoom;
    cleanupActiveMeetingResources();
    if (room) {
        await disconnectRoomBounded(room, 2000);
    }
}

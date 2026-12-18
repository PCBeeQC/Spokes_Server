window.SoundManager = (function() {
    let audioCtx = null;
    let audioBuffers = {};
    let isInitialized = false;
    let activeCallSource = null;
    let activePreviewSource = null;
    let previewAudio = null;
    let callTimeout = null;
    let currentSinkId = '';
    let hasAppliedNonDefaultSink = false;

    // Canonical Desktop/Web notification loudness calibration (must match Spokes_Desktop notification-sound-policy.ts):
    // -10 dB ceiling at 100%, perceptual v^1.5 curve, default 60%, per-sound active-RMS trims (-19.0 dBFS reference).
    const DEFAULT_NOTIFICATION_VOLUME = 60;
    const NOTIFICATION_VOLUME_STORAGE_KEY = 'spokes_notification_volume_v1';
    const NOTIFICATION_REFERENCE_CEILING_DB = -10;
    const NOTIFICATION_VOLUME_EXPONENT = 1.5;
    const REFERENCE_CEILING_GAIN = Math.pow(10, NOTIFICATION_REFERENCE_CEILING_DB / 20);
    const SOUND_TRIM_DB_BY_KEY = Object.freeze({
        spokesnotif1: 0.0,
        mixkit_alert_quick_chime_766: -5.8,
        mixkit_cowbell_sharp_hit_1743: -2.0,
        mixkit_happy_bell_alert_601: 8.2,
        mixkit_long_pop_2358: -0.5,
        mixkit_marimba_ringtone_1359: 2.4,
        mixkit_on_hold_ringtone_1361: -3.6,
        mixkit_uplifting_bells_notification_938: -1.5,
        mixkit_vintage_telephone_ringtone_1356: -8.3,
        channel_join: -3.2,
        channel_leave: -2.7
    });

    let notificationVolumePercent = DEFAULT_NOTIFICATION_VOLUME;
    let desktopVolumeSyncPromise = null;
    let desktopVolumeSubscribed = false;

    const SYNTHETIC_MOBILE_ROUTES = new Set(['earpiece', 'speaker', 'speakerphone', 'headset', 'bluetooth']);

    function normalizeVolumePercent(raw) {
        const num = typeof raw === 'number' ? raw : Number(raw);
        if (!Number.isFinite(num)) return DEFAULT_NOTIFICATION_VOLUME;
        const rounded = Math.round(num);
        if (rounded < 0) return 0;
        if (rounded > 100) return 100;
        return rounded;
    }

    function isDesktopBridgeAvailable() {
        return typeof window !== 'undefined' && Boolean(
            window.SpokesBridge &&
            window.SpokesBridge.isDesktop &&
            typeof window.SpokesBridge.getNotificationVolume === 'function'
        );
    }

    function getSoundTrimDb(soundName) {
        const key = sanitizeSoundName(soundName).toLowerCase();
        if (!key) return 0;
        const trim = SOUND_TRIM_DB_BY_KEY[key];
        return typeof trim === 'number' && Number.isFinite(trim) ? trim : 0;
    }

    function computeGain(soundName, volumeOverride) {
        const vol = volumeOverride !== undefined
            ? normalizeVolumePercent(volumeOverride)
            : notificationVolumePercent;
        if (vol <= 0) return 0;
        const sliderFactor = Math.pow(vol / 100, NOTIFICATION_VOLUME_EXPONENT);
        const trimGain = Math.pow(10, getSoundTrimDb(soundName) / 20);
        const gain = REFERENCE_CEILING_GAIN * sliderFactor * trimGain;
        if (!Number.isFinite(gain) || gain <= 0) return 0;
        return Math.min(1.0, gain);
    }

    function loadWebStoredVolume() {
        try {
            if (isNativeMobilePlatform() || isDesktopBridgeAvailable()) return;
            const raw = localStorage.getItem(NOTIFICATION_VOLUME_STORAGE_KEY);
            if (raw !== null && raw !== '') {
                notificationVolumePercent = normalizeVolumePercent(raw);
            }
        } catch (e) {}
    }

    function ensureDesktopVolumeSynced() {
        if (!isDesktopBridgeAvailable()) {
            return Promise.resolve(notificationVolumePercent);
        }
        if (!desktopVolumeSubscribed && typeof window.SpokesBridge.onNotificationVolumeChanged === 'function') {
            desktopVolumeSubscribed = true;
            try {
                window.SpokesBridge.onNotificationVolumeChanged(function (nextVolume) {
                    notificationVolumePercent = normalizeVolumePercent(nextVolume);
                });
            } catch (e) {}
        }
        if (!desktopVolumeSyncPromise) {
            desktopVolumeSyncPromise = Promise.resolve(window.SpokesBridge.getNotificationVolume())
                .then(function (vol) {
                    if (vol !== null && vol !== undefined) {
                        notificationVolumePercent = normalizeVolumePercent(vol);
                    }
                    return notificationVolumePercent;
                })
                .catch(function () {
                    return notificationVolumePercent;
                });
        }
        return desktopVolumeSyncPromise;
    }

    loadWebStoredVolume();
    if (isDesktopBridgeAvailable()) {
        ensureDesktopVolumeSynced();
    }

    function isNativeMobilePlatform() {
        if (typeof window === 'undefined') return false;
        if (typeof window.isCapacitorNative === 'function') {
            return Boolean(window.isCapacitorNative());
        }
        return Boolean(window.Capacitor && typeof window.Capacitor.isNativePlatform === 'function' && window.Capacitor.isNativePlatform());
    }

    function isSyntheticMobileRouteId(sinkId) {
        return Boolean(sinkId) && SYNTHETIC_MOBILE_ROUTES.has(String(sinkId).trim().toLowerCase());
    }

    function normalizeWebAudioSinkId(sinkId) {
        if (!sinkId || isNativeMobilePlatform()) return '';
        const clean = String(sinkId).trim();
        if (!clean || clean === 'default' || isSyntheticMobileRouteId(clean)) {
            return '';
        }
        return clean;
    }

    try {
        const storedSinkId = localStorage.getItem('spokes_active_speaker_id') || '';
        if (isSyntheticMobileRouteId(storedSinkId) || (isNativeMobilePlatform() && storedSinkId)) {
            localStorage.removeItem('spokes_active_speaker_id');
            currentSinkId = '';
        } else {
            currentSinkId = normalizeWebAudioSinkId(storedSinkId);
        }
    } catch(e) {}

    const defaultSoundsToLoad = ['spokesnotif1', 'channel_leave'];

    async function applySinkId() {
        if (isNativeMobilePlatform()) return;
        if (audioCtx && typeof audioCtx.setSinkId === 'function') {
            const targetSink = normalizeWebAudioSinkId(currentSinkId);
            if (!targetSink && !hasAppliedNonDefaultSink) {
                return;
            }
            try {
                await audioCtx.setSinkId(targetSink);
                hasAppliedNonDefaultSink = Boolean(targetSink);
            } catch (e) {
                console.warn('[SoundManager] Failed to apply sinkId to audioCtx:', e);
            }
        }
    }

    async function setSinkId(deviceId) {
        if (isNativeMobilePlatform() || isSyntheticMobileRouteId(deviceId)) {
            currentSinkId = '';
            return;
        }
        currentSinkId = normalizeWebAudioSinkId(deviceId);
        await applySinkId();
    }

    function ensureAudioContext(applySink = false) {
        if (!audioCtx) {
            const AudioContext = window.AudioContext || window.webkitAudioContext;
            if (AudioContext) {
                audioCtx = new AudioContext();
                if (applySink) {
                    applySinkId();
                }
            }
        }
        return audioCtx;
    }

    async function init(preloadDefaults = false) {
        if (isInitialized) return;
        
        try {
            ensureAudioContext();
            await applySinkId();
            
            // Preload essential default sounds
            const fetchPromises = (preloadDefaults ? defaultSoundsToLoad : []).map(async (soundName) => {
                await loadSound(soundName);
            });

            await Promise.all(fetchPromises);
            isInitialized = true;
        } catch (e) {
            console.error("[SoundManager] Failed to initialize AudioContext", e);
        }
    }

    const unlockEvents = ['click', 'keydown'];
    let unlockListenersAttached = false;

    function detachUnlockListeners() {
        if (!unlockListenersAttached) return;
        unlockListenersAttached = false;
        unlockEvents.forEach(evt => {
            document.removeEventListener(evt, unlockAudio, { capture: false });
        });
    }

    function unlockAudio() {
        try {
            if (isNativeMobilePlatform()) {
                detachUnlockListeners();
                return;
            }
            const ctx = ensureAudioContext(true);
            if (!ctx) {
                detachUnlockListeners();
                return;
            }
            if (ctx.state === 'running') {
                detachUnlockListeners();
                return;
            }
            if (ctx.state === 'suspended') {
                ctx.resume().then(() => {
                    if (audioCtx && audioCtx.state === 'running') {
                        detachUnlockListeners();
                    }
                }).catch(() => {});
            }
            try {
                const buffer = ctx.createBuffer(1, 1, 22050);
                const source = ctx.createBufferSource();
                source.buffer = buffer;
                source.connect(ctx.destination);
                source.start(0);
            } catch (e) {}
            if (ctx.state === 'running') {
                detachUnlockListeners();
            }
        } catch (e) {}
    }

    // Attach self-removing bubble-phase unlock listeners on Web/Desktop only (avoids blocking pointerdown first-tap LoAF;
    // native mobile initializes WebAudio lazily on explicit playback)
    if (!isNativeMobilePlatform() && typeof document !== 'undefined') {
        unlockListenersAttached = true;
        unlockEvents.forEach(evt => {
            document.addEventListener(evt, unlockAudio, { passive: true, capture: false });
        });
    }

    function sanitizeSoundName(soundName) {
        if (!soundName) return '';
        let clean = String(soundName).trim();
        const slashIdx = Math.max(clean.lastIndexOf('/'), clean.lastIndexOf('\\'));
        if (slashIdx >= 0) {
            clean = clean.substring(slashIdx + 1);
        }
        if (clean.toLowerCase().endsWith('.wav')) {
            clean = clean.substring(0, clean.length - 4);
        }
        return clean;
    }

    async function loadSound(soundName) {
        const key = sanitizeSoundName(soundName);
        if (!key) return null;
        if (audioBuffers[key]) return audioBuffers[key];

        try {
            ensureAudioContext();

            const response = await fetch(`/sounds/${key}.wav`);
            if (!response.ok) throw new Error(`HTTP ${response.status}`);
            const arrayBuffer = await response.arrayBuffer();
            if (audioCtx) {
                const audioBuffer = await audioCtx.decodeAudioData(arrayBuffer);
                audioBuffers[key] = audioBuffer;
                return audioBuffer;
            }
            return null;
        } catch (e) {
            console.warn(`[SoundManager] Failed to load sound ${soundName}:`, e);
            return null;
        }
    }

    // Attempt early initialization
    // Lazy-init AudioContext and decode .wav buffers on first playback instead of downloading 622 KB during cold boot.

    function stopCallRingtone() {
        if (callTimeout) {
            clearTimeout(callTimeout);
            callTimeout = null;
        }
        if (activeCallSource) {
            try {
                activeCallSource.stop();
            } catch (e) {}
            activeCallSource = null;
        }
    }

    function stopPreview() {
        if (activePreviewSource) {
            try {
                activePreviewSource.stop();
            } catch (e) {}
            activePreviewSource = null;
        }
        if (previewAudio) {
            try {
                previewAudio.pause();
                previewAudio.currentTime = 0;
            } catch (e) {}
            previewAudio = null;
        }
    }

    async function playViaHtmlAudio(key, isPreview, gain) {
        try {
            stopPreview();
            const audio = new Audio(`/sounds/${key}.wav`);
            if (typeof gain === 'number' && Number.isFinite(gain)) {
                audio.volume = Math.max(0, Math.min(1.0, gain));
            }
            if (isPreview) {
                previewAudio = audio;
                audio.onended = function() {
                    if (previewAudio === audio) previewAudio = null;
                };
            }
            if (!isNativeMobilePlatform() && currentSinkId && typeof audio.setSinkId === 'function') {
                try {
                    await audio.setSinkId(normalizeWebAudioSinkId(currentSinkId));
                } catch(e) {}
            }
            await audio.play();
            return true;
        } catch (e) {
            console.warn('[SoundManager] HTML5 audio fallback failed:', e);
            return false;
        }
    }

    // Stop active call ringtone when the user focuses the window or navigates
    window.addEventListener('focus', function() {
        if (activeCallSource) {
            stopCallRingtone();
        }
    });

    return {
        preloadSounds: async function(soundNames) {
            if (!Array.isArray(soundNames)) return;
            for (const name of soundNames) {
                try {
                    await loadSound(name);
                } catch (e) {}
            }
        },

        unlock: function() {
            unlockAudio();
        },

        play: async function (soundName, isPreview = false) {
            try {
                if (!soundName || soundName === 'system_default') {
                    // System Default stays silent on desktop (handled natively by the OS)
                    return;
                }

                const key = sanitizeSoundName(soundName);
                const isChannelLeave = key === 'channel_leave';
                const isNativeMobile = isNativeMobilePlatform();
                const isMobileDevice = isNativeMobile || /Android|webOS|iPhone|iPad|iPod|BlackBerry|IEMobile|Opera Mini/i.test(navigator.userAgent || '');
                // CRITICAL FIX: Playing Web Audio on mobile WebViews during active WebRTC VoiceChat 
                // forces the OS to switch AudioSession categories and revokes mic permissions.
                // Previews in user settings and channel leave sounds (after WebRTC disconnect) are safe and permitted on mobile.
                if ((isNativeMobile || (isMobileDevice && window._spokesInVoiceCall)) && !isPreview && !isChannelLeave) {
                    return;
                }

                if (isDesktopBridgeAvailable()) {
                    await ensureDesktopVolumeSynced();
                }

                // Compute calibrated playback gain on Desktop/Web (Native Mobile uses OS hardware volume)
                let playbackGain = 1.0;
                if (!isNativeMobile) {
                    playbackGain = isChannelLeave
                        ? computeGain(key, 100)
                        : computeGain(key);
                    if (playbackGain <= 0) {
                        if (isPreview) {
                            stopPreview();
                        }
                        return;
                    }
                }

                if (!isInitialized || !audioCtx) {
                    await init();
                }

                if (audioCtx && audioCtx.state === 'suspended') {
                    try {
                        await audioCtx.resume();
                    } catch (e) {}
                }

                if (isPreview) {
                    stopPreview();
                }

                const isCall = key.includes('ringtone') || key.includes('call');
                if (isCall && !isPreview) {
                    stopCallRingtone();
                }

                // If audioCtx is available and running, attempt Web Audio playback
                if (audioCtx) {
                    let buffer = audioBuffers[key];
                    if (!buffer) {
                        buffer = await loadSound(key);
                    }

                    if (buffer) {
                        try {
                            const source = audioCtx.createBufferSource();
                            source.buffer = buffer;
                            if (typeof audioCtx.createGain === 'function') {
                                const gainNode = audioCtx.createGain();
                                gainNode.gain.value = playbackGain;
                                source.connect(gainNode);
                                gainNode.connect(audioCtx.destination);
                            } else {
                                source.connect(audioCtx.destination);
                            }

                            if (isPreview) {
                                activePreviewSource = source;
                                source.onended = function() {
                                    if (activePreviewSource === source) activePreviewSource = null;
                                };
                            } else if (isCall) {
                                activeCallSource = source;
                                source.onended = function() {
                                    if (activeCallSource === source) activeCallSource = null;
                                };
                                // 30 second safety timeout for ringtones
                                callTimeout = setTimeout(() => {
                                    stopCallRingtone();
                                }, 30000);
                            }

                            source.start(0);
                            return;
                        } catch (e) {
                            console.warn("[SoundManager] WebAudio playback failed, attempting HTML5 fallback:", e);
                        }
                    }
                }

                // Fallback for iOS / suspended AudioContext / missing buffer / preview
                await playViaHtmlAudio(key, isPreview, playbackGain);

            } catch (e) {
                console.warn("[SoundManager] Failed to play sound", e);
            }
        },

        stopCallRingtone: function() {
            stopCallRingtone();
        },

        stopPreview: function() {
            stopPreview();
        },

        setSinkId: async function(deviceId) {
            await setSinkId(deviceId);
        },

        getVolume: function() {
            return notificationVolumePercent;
        },

        setVolume: function(volumePercent) {
            notificationVolumePercent = normalizeVolumePercent(volumePercent);
            if (!isNativeMobilePlatform() && !isDesktopBridgeAvailable()) {
                try {
                    localStorage.setItem(NOTIFICATION_VOLUME_STORAGE_KEY, String(notificationVolumePercent));
                } catch (e) {}
            }
            return notificationVolumePercent;
        },

        computeGain: function(soundName, volumeOverride) {
            return computeGain(soundName, volumeOverride);
        }
    };
})();

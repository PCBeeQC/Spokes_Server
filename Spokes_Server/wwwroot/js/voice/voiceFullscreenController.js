// voiceFullscreenController.js — Shared fullscreen, pinch/wheel zoom, pan, and 90-degree
// rotation controller for both member voice stages (voiceInterop.js) and external guest
// meeting stages (meetingRoom.js).
import { MediaZoomGestureController } from '../mediaZoomGesture.js';

export function createVoiceFullscreenController({
    rectPrefix = 'participant-rect-',
    screenPrefix = 'participant-screen-',
    videoPrefix = 'participant-video-',
    backStackKey = 'voiceFullscreen',
    backStackSource = 'voice-fullscreen',
    resolveNativePrimarySource = null,
    resolveNativeAspectRatio = null,
    onTransformChange = null,
    onLifecycleChange = null
} = {}) {
    let activeParticipantId = '';
    let activeDotNetHelper = null;
    let gestureController = null;
    let currentTransform = {
        identity: '',
        source: '',
        scale: 1,
        panX: 0,
        panY: 0,
        rotationDeg: 0
    };

    function resolvePrimarySource(identity) {
        if (!identity) return 'camera';
        if (typeof resolveNativePrimarySource === 'function') {
            const nativeSrc = resolveNativePrimarySource(identity);
            if (nativeSrc) return nativeSrc;
        }
        const screenEl = document.getElementById(`${screenPrefix}${identity}`);
        if (screenEl && screenEl.classList.contains('has-stream')) {
            return 'screenshare';
        }
        return 'camera';
    }

    function resolveTargetElement(identity) {
        if (!identity) return null;
        const source = resolvePrimarySource(identity);
        const screenEl = document.getElementById(`${screenPrefix}${identity}`);
        const camEl = document.getElementById(`${videoPrefix}${identity}`);
        if (source === 'screenshare' && camEl) {
            // Keep corner webcam unzoomed while screen share is the primary zoom target
            camEl.style.transform = 'translateZ(0)';
            camEl.style.transition = '';
        }
        return source === 'screenshare' ? screenEl : camEl;
    }

    function resolveAspectRatio(identity) {
        if (!identity) return 0;
        const source = resolvePrimarySource(identity);
        if (typeof resolveNativeAspectRatio === 'function') {
            const nativeRatio = resolveNativeAspectRatio(identity, source);
            if (Number.isFinite(nativeRatio) && nativeRatio > 0) {
                return nativeRatio;
            }
        }
        const el = resolveTargetElement(identity);
        if (el && el.videoWidth > 0 && el.videoHeight > 0) {
            return el.videoWidth / el.videoHeight;
        }
        const rectEl = document.getElementById(`${rectPrefix}${identity}`);
        if (rectEl) {
            const prop = source === 'screenshare' ? '--screen-aspect' : '--cam-aspect';
            const style = getComputedStyle(rectEl);
            const val = parseFloat(style.getPropertyValue(prop) || style.getPropertyValue('--tile-video-aspect') || '0');
            if (Number.isFinite(val) && val > 0.05 && val < 20) {
                return val;
            }
        }
        return 16 / 9;
    }

    function resetVideoTransform(identity, { screen = true, camera = true } = {}) {
        if (!identity) return;
        if (screen) {
            const screenEl = document.getElementById(`${screenPrefix}${identity}`);
            if (screenEl) {
                screenEl.style.transform = 'translateZ(0)';
                screenEl.style.transition = '';
            }
        }
        if (camera) {
            const camEl = document.getElementById(`${videoPrefix}${identity}`);
            if (camEl) {
                camEl.style.transform = 'translateZ(0)';
                camEl.style.transition = '';
            }
        }
    }

    function notifyTransform() {
        if (typeof onTransformChange === 'function') {
            onTransformChange({ ...currentTransform });
        }
    }

    function notifyLifecycle() {
        if (typeof onLifecycleChange === 'function') {
            onLifecycleChange({
                participantId: activeParticipantId,
                active: Boolean(gestureController),
                transform: { ...currentTransform }
            });
        }
    }

    function refreshPrimaryTarget() {
        if (!activeParticipantId || !gestureController) return;
        const newSource = resolvePrimarySource(activeParticipantId);
        const prevSource = currentTransform.source;

        if (prevSource && prevSource !== newSource) {
            resetVideoTransform(activeParticipantId);
            currentTransform.source = newSource;
            gestureController.resetZoom(false);
        } else {
            currentTransform.source = newSource;
            if (newSource === 'screenshare') {
                resetVideoTransform(activeParticipantId, { screen: false, camera: true });
            }
            gestureController.updateTransform(false);
        }
        notifyTransform();
        notifyLifecycle();
    }

    function enter(participantId, dotNetObjRef) {
        if (!participantId) return;
        if (gestureController) {
            exit(false);
        }

        const containerEl = document.getElementById(`${rectPrefix}${participantId}`);
        if (!containerEl) return;

        activeParticipantId = participantId;
        activeDotNetHelper = dotNetObjRef || null;
        const primarySource = resolvePrimarySource(participantId);
        currentTransform = {
            identity: participantId,
            source: primarySource,
            scale: 1,
            panX: 0,
            panY: 0,
            rotationDeg: 0
        };

        try {
            if (window.Capacitor?.Plugins?.StatusBar) {
                window.Capacitor.Plugins.StatusBar.hide().catch(() => {});
            }
        } catch { }

        window.SpokesBridge?.backStack?.remove?.(backStackKey, { popHistory: false });
        window.SpokesBridge?.backStack?.push?.(backStackKey, () => {
            const helper = activeDotNetHelper;
            exit(false);
            if (helper) {
                helper.invokeMethodAsync('OnFullscreenBackRequested').catch(() => {});
            }
        }, { useHistoryGuard: true, source: backStackSource });

        gestureController = new MediaZoomGestureController({
            container: containerEl,
            getTargetElement: () => resolveTargetElement(participantId),
            getContentAspectRatio: () => resolveAspectRatio(participantId),
            maxScale: 10,
            canSwipeHorizontal: false,
            enableSwipeDownClose: true,
            onTransformChange: ({ scale, x, y, rotationDeg }) => {
                currentTransform = {
                    identity: participantId,
                    source: resolvePrimarySource(participantId),
                    scale,
                    panX: x,
                    panY: y,
                    rotationDeg
                };
                notifyTransform();
            },
            onZoomPercentChange: (percent) => {
                if (activeDotNetHelper) {
                    activeDotNetHelper.invokeMethodAsync('OnFullscreenZoomChanged', percent).catch(() => {});
                }
            },
            onSingleTap: () => {
                if (activeDotNetHelper) {
                    activeDotNetHelper.invokeMethodAsync('OnFullscreenSingleTap').catch(() => {});
                }
            },
            onSwipeDownClose: () => {
                if (activeDotNetHelper) {
                    activeDotNetHelper.invokeMethodAsync('OnFullscreenExitRequested').catch(() => {});
                }
            },
            onEscape: () => {
                if (activeDotNetHelper) {
                    activeDotNetHelper.invokeMethodAsync('OnFullscreenEscapeRequested').catch(() => {});
                }
            }
        });

        notifyTransform();
        notifyLifecycle();
    }

    function setRotation(rotationDeg) {
        if (!gestureController) return;
        gestureController.setRotation(rotationDeg, true);
        notifyLifecycle();
    }

    function resetZoom() {
        if (!gestureController) return;
        gestureController.resetZoom(true);
        notifyLifecycle();
    }

    function exit(goBack = true) {
        const prevId = activeParticipantId;
        activeParticipantId = '';
        activeDotNetHelper = null;
        currentTransform = {
            identity: '',
            source: '',
            scale: 1,
            panX: 0,
            panY: 0,
            rotationDeg: 0
        };

        if (gestureController) {
            gestureController.destroy(true);
            gestureController = null;
        }

        if (prevId) {
            resetVideoTransform(prevId);
        }

        window.SpokesBridge?.backStack?.remove?.(backStackKey, { popHistory: Boolean(goBack) });

        try {
            if (window.Capacitor?.Plugins?.StatusBar) {
                window.Capacitor.Plugins.StatusBar.show().catch(() => {});
            }
        } catch { }

        notifyTransform();
        notifyLifecycle();
    }

    return {
        enter,
        setRotation,
        resetZoom,
        exit,
        refreshPrimaryTarget,
        getParticipantId: () => activeParticipantId,
        isActive: () => Boolean(gestureController)
    };
}

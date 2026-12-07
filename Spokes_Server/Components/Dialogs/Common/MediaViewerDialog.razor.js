import { MediaZoomGestureController } from '../../../js/mediaZoomGesture.js';

let activeGestureHandler = null;
let fullscreenChangeHandler = null;
let drawerFocusInHandler = null;

export function initGestureHandler(containerId, dotNetRef, canSwipeHorizontal = true) {
    destroyGestureHandler();

    if (dotNetRef) {
        fullscreenChangeHandler = () => {
            dotNetRef.invokeMethodAsync('OnBrowserFullscreenChanged', Boolean(document.fullscreenElement)).catch(() => {});
        };
        document.addEventListener('fullscreenchange', fullscreenChangeHandler);
    }

    if (window.spokesIosViewport?.isIosDevice()) {
        window.spokesIosViewport.update();
        drawerFocusInHandler = (e) => {
            const target = e.target;
            if (target && target.closest?.('.lightbox-info-drawer') && (target.tagName === 'INPUT' || target.tagName === 'TEXTAREA')) {
                window.spokesIosViewport.startFocusSync(target);
            }
        };
        document.addEventListener('focusin', drawerFocusInHandler);
    }

    activeGestureHandler = new MediaZoomGestureController({
        container: containerId,
        getTargetElement: () => document.getElementById('lightbox-image') || document.getElementById('lightbox-video'),
        maxScale: 50,
        canSwipeHorizontal,
        enableSwipeDownClose: true,
        ignoreSelector: '.lightbox-controls-overlay, .lightbox-fullscreen-exit-pill, .lightbox-info-drawer, button, a, input, textarea, select',
        onZoomPercentChange: (percent) => {
            if (dotNetRef) {
                dotNetRef.invokeMethodAsync('OnZoomChanged', percent).catch(() => {});
            }
        },
        onSingleTap: () => {
            const videoEl = document.getElementById('lightbox-video');
            if (!videoEl && dotNetRef) {
                dotNetRef.invokeMethodAsync('HandleImageSingleTapAsync').catch(() => {});
            }
        },
        onSwipeDownClose: () => {
            if (dotNetRef) {
                dotNetRef.invokeMethodAsync('HandleSwipeDownClose').catch(() => {});
            }
        },
        onSwipeHorizontal: (direction) => {
            if (dotNetRef) {
                dotNetRef.invokeMethodAsync('ChangeImage', direction).catch(() => {});
            }
        },
        onEscape: () => {
            if (dotNetRef) {
                dotNetRef.invokeMethodAsync('HandleEscapeKey').catch(() => {});
            }
        }
    });
}

export function updateImage(targetId, canSwipeHorizontal) {
    if (activeGestureHandler) {
        if (canSwipeHorizontal !== undefined) {
            activeGestureHandler.setCanSwipeHorizontal(canSwipeHorizontal);
        }
        activeGestureHandler.updateMediaTarget(targetId);
    }
}

export function destroyGestureHandler() {
    if (drawerFocusInHandler) {
        document.removeEventListener('focusin', drawerFocusInHandler);
        drawerFocusInHandler = null;
    }
    if (fullscreenChangeHandler) {
        document.removeEventListener('fullscreenchange', fullscreenChangeHandler);
        fullscreenChangeHandler = null;
    }
    if (activeGestureHandler) {
        activeGestureHandler.destroy();
        activeGestureHandler = null;
    }
}

export function resetZoom() {
    if (activeGestureHandler) {
        activeGestureHandler.resetZoom(true);
    }
}

export function zoomIn() {
    if (activeGestureHandler) {
        activeGestureHandler.zoomStep(true);
    }
}

export function zoomOut() {
    if (activeGestureHandler) {
        activeGestureHandler.zoomStep(false);
    }
}

export function setZoom(percent) {
    if (activeGestureHandler) {
        activeGestureHandler.zoomToPercent(percent);
    }
}

export function pan(dx, dy) {
    if (activeGestureHandler) {
        activeGestureHandler.panOffset(dx, dy);
    }
}

export function setFullscreen(enabled) {
    const statusBar = window.Capacitor?.Plugins?.StatusBar;
    if (enabled) {
        if (statusBar) {
            statusBar.hide();
        } else if (document.documentElement.requestFullscreen) {
            document.documentElement.requestFullscreen().catch(() => {});
        }
    } else {
        if (statusBar) {
            statusBar.show();
        }
        if (document.fullscreenElement) {
            document.exitFullscreen().catch(() => {});
        }
    }
}

export function focusElementById(id) {
    try {
        const el = document.getElementById(id);
        if (el && typeof el.focus === 'function') {
            el.focus();
            if (typeof el.setSelectionRange === 'function' && typeof el.value === 'string') {
                const len = el.value.length;
                el.setSelectionRange(len, len);
            }
            window.spokesIosViewport?.startFocusSync(el);
        }
    } catch { }
}

export function blurActiveElement() {
    try {
        if (document.activeElement && typeof document.activeElement.blur === 'function') {
            document.activeElement.blur();
        }
    } catch { }
}

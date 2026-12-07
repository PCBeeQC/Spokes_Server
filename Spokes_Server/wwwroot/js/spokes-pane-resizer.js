// Spokes Reusable Zero-RTT Horizontal Pane Resizer
// Attribute-driven, delegated pointer/keyboard splitter updating CSS custom properties
// directly in the browser (0 Blazor Server round-trips) with localStorage persistence.
(function (globalScope) {
    'use strict';

    const STORAGE_PREFIX = 'spokes.paneWidth.';
    const SAFE_KEY_RE = /^[a-z0-9][a-z0-9-]{0,63}$/;
    const SAFE_CSS_VAR_RE = /^--[a-z0-9][a-z0-9-]{0,63}$/;
    const HYDRATE_MIN_PX = 80;
    const HYDRATE_MAX_PX = 10000;
    const KEYBOARD_STEP_PX = 16;
    const KEYBOARD_LARGE_STEP_PX = 32;

    function toFiniteNumber(value, fallback) {
        if (value === null || value === undefined || value === '') {
            return fallback;
        }
        const parsed = typeof value === 'number' ? value : Number(value);
        return Number.isFinite(parsed) ? parsed : fallback;
    }

    function isSafeStorageKey(key) {
        return typeof key === 'string' && SAFE_KEY_RE.test(key);
    }

    function isSafeCssVar(name) {
        return typeof name === 'string' && SAFE_CSS_VAR_RE.test(name);
    }

    function resolveEffectiveMax(bounds, min) {
        const b = bounds || {};
        const rawMax = toFiniteNumber(b.max, Infinity);
        let effectiveMax = rawMax > 0 ? Math.round(rawMax) : Infinity;

        const containerWidth = toFiniteNumber(b.containerWidth, 0);
        const maxRatio = toFiniteNumber(b.maxRatio, 0);
        if (containerWidth > 0 && maxRatio > 0 && maxRatio <= 1) {
            const ratioCap = Math.floor(containerWidth * maxRatio);
            effectiveMax = Math.min(effectiveMax, ratioCap);
        }

        const minRemaining = toFiniteNumber(b.minRemaining, 0);
        if (containerWidth > 0 && minRemaining > 0) {
            const remainingCap = Math.floor(containerWidth - minRemaining);
            effectiveMax = Math.min(effectiveMax, remainingCap);
        }

        if (effectiveMax < min) {
            effectiveMax = min;
        }

        return effectiveMax;
    }

    function clampPaneWidth(width, bounds) {
        const b = bounds || {};
        const min = Math.max(0, Math.round(toFiniteNumber(b.min, 0)));
        const effectiveMax = resolveEffectiveMax(b, min);
        const numeric = Math.round(toFiniteNumber(width, min));
        return Math.min(effectiveMax, Math.max(min, numeric));
    }

    function computeNextPaneWidth(startWidth, deltaX, side, bounds) {
        const signedDelta = side === 'end' ? -deltaX : deltaX;
        return clampPaneWidth(startWidth + signedDelta, bounds);
    }

    function parseStoredPaneWidth(rawValue, bounds) {
        if (rawValue === null || rawValue === undefined) {
            return null;
        }
        const trimmed = String(rawValue).trim();
        if (!trimmed || !/^\d+(\.\d+)?$/.test(trimmed)) {
            return null;
        }
        const parsed = Number(trimmed);
        if (!Number.isFinite(parsed) || parsed <= 0) {
            return null;
        }
        if (bounds) {
            return clampPaneWidth(parsed, bounds);
        }
        if (parsed < HYDRATE_MIN_PX || parsed > HYDRATE_MAX_PX) {
            return null;
        }
        return Math.round(parsed);
    }

    function readConfigFromHandle(handle) {
        if (!handle || typeof handle.getAttribute !== 'function') {
            return null;
        }
        const cssVar = handle.getAttribute('data-resize-var') || '';
        if (!isSafeCssVar(cssVar)) {
            return null;
        }
        const rawStorageKey = handle.getAttribute('data-resize-storage-key') || cssVar.slice(2);
        const storageKey = isSafeStorageKey(rawStorageKey) ? rawStorageKey : null;
        const defaultWidth = Math.round(toFiniteNumber(handle.getAttribute('data-resize-default'), 260));
        const min = Math.round(toFiniteNumber(handle.getAttribute('data-resize-min'), 160));
        const rawMax = toFiniteNumber(handle.getAttribute('data-resize-max'), Infinity);
        const max = rawMax > 0 && Number.isFinite(rawMax) ? Math.round(rawMax) : Infinity;
        const maxRatio = toFiniteNumber(handle.getAttribute('data-resize-max-ratio'), 0);
        const minRemaining = Math.max(0, Math.round(toFiniteNumber(handle.getAttribute('data-resize-min-remaining'), 0)));
        const side = handle.getAttribute('data-resize-side') === 'end' ? 'end' : 'start';
        const targetSelector = handle.getAttribute('data-resize-target') || '';

        return {
            cssVar,
            storageKey,
            defaultWidth,
            min,
            max,
            maxRatio,
            minRemaining,
            side,
            targetSelector
        };
    }

    function resolveTargetPane(handle, config) {
        if (!handle || !config) {
            return null;
        }
        if (config.targetSelector && handle.parentElement && typeof handle.parentElement.querySelector === 'function') {
            const explicit = handle.parentElement.querySelector(config.targetSelector);
            if (explicit) {
                return explicit;
            }
        }
        return config.side === 'end' ? handle.nextElementSibling : handle.previousElementSibling;
    }

    function hydrateStoredPaneWidths(storage, rootStyle) {
        const applied = {};
        if (!storage || !rootStyle || typeof rootStyle.setProperty !== 'function') {
            return applied;
        }
        try {
            const len = typeof storage.length === 'number' ? storage.length : 0;
            for (let i = 0; i < len; i++) {
                const fullKey = typeof storage.key === 'function' ? storage.key(i) : null;
                if (!fullKey || !fullKey.startsWith(STORAGE_PREFIX)) {
                    continue;
                }
                const suffix = fullKey.slice(STORAGE_PREFIX.length);
                if (!isSafeStorageKey(suffix)) {
                    continue;
                }
                const cssVar = '--' + suffix;
                if (!isSafeCssVar(cssVar)) {
                    continue;
                }
                const width = parseStoredPaneWidth(storage.getItem(fullKey));
                if (width === null) {
                    continue;
                }
                rootStyle.setProperty(cssVar, width + 'px');
                applied[cssVar] = width;
            }
        } catch (_) {
            // Ignore storage access errors (private browsing / restricted webviews).
        }
        return applied;
    }

    function persistPaneWidth(storage, storageKey, widthPx) {
        if (!storage || !isSafeStorageKey(storageKey)) {
            return false;
        }
        try {
            storage.setItem(STORAGE_PREFIX + storageKey, String(Math.round(widthPx)));
            return true;
        } catch (_) {
            return false;
        }
    }

    function clearStoredPaneWidth(storage, storageKey) {
        if (!storage || !isSafeStorageKey(storageKey)) {
            return false;
        }
        try {
            storage.removeItem(STORAGE_PREFIX + storageKey);
            return true;
        } catch (_) {
            return false;
        }
    }

    function applyWidth(rootStyle, handle, cssVar, widthPx) {
        if (rootStyle && typeof rootStyle.setProperty === 'function') {
            rootStyle.setProperty(cssVar, Math.round(widthPx) + 'px');
        }
        if (handle && typeof handle.setAttribute === 'function') {
            handle.setAttribute('aria-valuenow', String(Math.round(widthPx)));
        }
    }

    function resetPaneWidth(handle, storage, rootStyle) {
        const config = readConfigFromHandle(handle);
        if (!config) {
            return null;
        }
        if (rootStyle && typeof rootStyle.removeProperty === 'function') {
            rootStyle.removeProperty(config.cssVar);
        }
        if (config.storageKey) {
            clearStoredPaneWidth(storage, config.storageKey);
        }
        if (handle && typeof handle.setAttribute === 'function') {
            handle.setAttribute('aria-valuenow', String(config.defaultWidth));
        }
        return config.defaultWidth;
    }

    function initBrowserDelegates(win, doc) {
        if (!win || !doc || !doc.documentElement) {
            return;
        }

        const rootStyle = doc.documentElement.style;
        let storage = null;
        try {
            storage = win.localStorage;
        } catch (_) {
            storage = null;
        }

        hydrateStoredPaneWidths(storage, rootStyle);

        if (win.__spokesPaneResizerInitialized) {
            return;
        }
        win.__spokesPaneResizerInitialized = true;

        let activeDrag = null;

        function finishDrag(commit) {
            if (!activeDrag) {
                return;
            }
            const drag = activeDrag;
            activeDrag = null;

            try {
                if (typeof drag.handle.releasePointerCapture === 'function' &&
                    typeof drag.handle.hasPointerCapture === 'function' &&
                    drag.handle.hasPointerCapture(drag.pointerId)) {
                    drag.handle.releasePointerCapture(drag.pointerId);
                }
            } catch (_) { }

            if (drag.handle.dataset) {
                delete drag.handle.dataset.resizing;
            }
            doc.documentElement.classList.remove('spokes-pane-resizing');

            if (commit && drag.didMove) {
                if (drag.config.storageKey) {
                    persistPaneWidth(storage, drag.config.storageKey, drag.lastWidth);
                }
            } else if (!commit && drag.didMove) {
                if (drag.hadPreviousInlineValue) {
                    applyWidth(rootStyle, drag.handle, drag.config.cssVar, drag.previousInlineWidth);
                } else {
                    rootStyle.removeProperty(drag.config.cssVar);
                    drag.handle.setAttribute('aria-valuenow', String(Math.round(drag.startWidth)));
                }
            }
        }

        doc.addEventListener('pointerdown', function (ev) {
            if (!ev || !ev.target || typeof ev.target.closest !== 'function') {
                return;
            }
            if (ev.pointerType === 'mouse' && ev.button !== 0) {
                return;
            }
            const handle = ev.target.closest('[data-spokes-pane-resizer]');
            if (!handle) {
                return;
            }
            const config = readConfigFromHandle(handle);
            if (!config) {
                return;
            }
            const targetPane = resolveTargetPane(handle, config);
            if (!targetPane || typeof targetPane.getBoundingClientRect !== 'function') {
                return;
            }
            const paneRect = targetPane.getBoundingClientRect();
            if (!paneRect || paneRect.width <= 0) {
                return;
            }
            const containerRect = handle.parentElement && typeof handle.parentElement.getBoundingClientRect === 'function'
                ? handle.parentElement.getBoundingClientRect()
                : null;

            ev.preventDefault();

            const previousRaw = rootStyle.getPropertyValue(config.cssVar);
            const previousInlineWidth = parseStoredPaneWidth(previousRaw.replace(/px$/i, ''));

            activeDrag = {
                handle,
                config,
                pointerId: ev.pointerId,
                startX: ev.clientX,
                startWidth: paneRect.width,
                containerWidth: containerRect ? containerRect.width : 0,
                lastWidth: Math.round(paneRect.width),
                didMove: false,
                hadPreviousInlineValue: previousInlineWidth !== null,
                previousInlineWidth: previousInlineWidth ?? Math.round(paneRect.width)
            };

            if (handle.dataset) {
                handle.dataset.resizing = 'true';
            }
            doc.documentElement.classList.add('spokes-pane-resizing');

            try {
                if (typeof handle.setPointerCapture === 'function') {
                    handle.setPointerCapture(ev.pointerId);
                }
            } catch (_) { }
        });

        doc.addEventListener('pointermove', function (ev) {
            if (!activeDrag || !ev || ev.pointerId !== activeDrag.pointerId) {
                return;
            }
            const deltaX = ev.clientX - activeDrag.startX;
            if (!activeDrag.didMove && Math.abs(deltaX) < 1) {
                return;
            }
            activeDrag.didMove = true;

            const containerRect = activeDrag.handle.parentElement &&
                typeof activeDrag.handle.parentElement.getBoundingClientRect === 'function'
                ? activeDrag.handle.parentElement.getBoundingClientRect()
                : null;
            const containerWidth = containerRect && containerRect.width > 0
                ? containerRect.width
                : activeDrag.containerWidth;

            const bounds = {
                min: activeDrag.config.min,
                max: activeDrag.config.max,
                containerWidth,
                maxRatio: activeDrag.config.maxRatio,
                minRemaining: activeDrag.config.minRemaining
            };
            const nextWidth = computeNextPaneWidth(
                activeDrag.startWidth,
                deltaX,
                activeDrag.config.side,
                bounds
            );

            activeDrag.lastWidth = nextWidth;
            applyWidth(rootStyle, activeDrag.handle, activeDrag.config.cssVar, nextWidth);
            const effectiveMax = resolveEffectiveMax(bounds, activeDrag.config.min);
            if (Number.isFinite(effectiveMax)) {
                activeDrag.handle.setAttribute('aria-valuemax', String(effectiveMax));
            }
        });

        doc.addEventListener('pointerup', function (ev) {
            if (!activeDrag || !ev || ev.pointerId !== activeDrag.pointerId) {
                return;
            }
            finishDrag(true);
        });

        doc.addEventListener('pointercancel', function (ev) {
            if (!activeDrag || !ev || ev.pointerId !== activeDrag.pointerId) {
                return;
            }
            finishDrag(false);
        });

        doc.addEventListener('dblclick', function (ev) {
            if (!ev || !ev.target || typeof ev.target.closest !== 'function') {
                return;
            }
            const handle = ev.target.closest('[data-spokes-pane-resizer]');
            if (!handle) {
                return;
            }
            ev.preventDefault();
            resetPaneWidth(handle, storage, rootStyle);
        });

        doc.addEventListener('keydown', function (ev) {
            if (!ev || !ev.target || typeof ev.target.closest !== 'function') {
                return;
            }
            const handle = ev.target.closest('[data-spokes-pane-resizer]');
            if (!handle) {
                return;
            }
            const config = readConfigFromHandle(handle);
            if (!config) {
                return;
            }

            if (ev.key === 'Home' || ev.key === 'Enter') {
                ev.preventDefault();
                resetPaneWidth(handle, storage, rootStyle);
                return;
            }

            if (ev.key !== 'ArrowLeft' && ev.key !== 'ArrowRight') {
                return;
            }

            const targetPane = resolveTargetPane(handle, config);
            if (!targetPane || typeof targetPane.getBoundingClientRect !== 'function') {
                return;
            }
            const paneRect = targetPane.getBoundingClientRect();
            if (!paneRect || paneRect.width <= 0) {
                return;
            }
            const containerRect = handle.parentElement && typeof handle.parentElement.getBoundingClientRect === 'function'
                ? handle.parentElement.getBoundingClientRect()
                : null;

            ev.preventDefault();
            const step = ev.shiftKey ? KEYBOARD_LARGE_STEP_PX : KEYBOARD_STEP_PX;
            const deltaX = ev.key === 'ArrowRight' ? step : -step;
            const bounds = {
                min: config.min,
                max: config.max,
                containerWidth: containerRect ? containerRect.width : 0,
                maxRatio: config.maxRatio,
                minRemaining: config.minRemaining
            };
            const nextWidth = computeNextPaneWidth(paneRect.width, deltaX, config.side, bounds);

            applyWidth(rootStyle, handle, config.cssVar, nextWidth);
            const effectiveMax = resolveEffectiveMax(bounds, config.min);
            if (Number.isFinite(effectiveMax)) {
                handle.setAttribute('aria-valuemax', String(effectiveMax));
            }
            if (config.storageKey) {
                persistPaneWidth(storage, config.storageKey, nextWidth);
            }
        });

        doc.addEventListener('focusin', function (ev) {
            if (!ev || !ev.target || typeof ev.target.closest !== 'function') {
                return;
            }
            const handle = ev.target.closest('[data-spokes-pane-resizer]');
            if (!handle) {
                return;
            }
            const config = readConfigFromHandle(handle);
            const targetPane = resolveTargetPane(handle, config);
            if (targetPane && typeof targetPane.getBoundingClientRect === 'function') {
                const w = Math.round(targetPane.getBoundingClientRect().width);
                if (w > 0) {
                    handle.setAttribute('aria-valuenow', String(w));
                }
            }
        });
    }

    const api = {
        STORAGE_PREFIX,
        clampPaneWidth,
        computeNextPaneWidth,
        parseStoredPaneWidth,
        readConfigFromHandle,
        resolveTargetPane,
        hydrateStoredPaneWidths,
        persistPaneWidth,
        clearStoredPaneWidth,
        resetPaneWidth,
        initBrowserDelegates
    };

    if (typeof module !== 'undefined' && module.exports) {
        module.exports = api;
    }

    if (globalScope && typeof globalScope.document !== 'undefined') {
        globalScope.spokesPaneResizer = api;
        initBrowserDelegates(globalScope, globalScope.document);
    }
})(typeof window !== 'undefined' ? window : globalThis);

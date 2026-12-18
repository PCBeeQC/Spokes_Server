// Spokes real-time collaborative editing JS bridge (0 RTT local typing, OT diffing,
// caret-preserving remote text application, live colored remote cursors/selections,
// and scoped Undo/Redo keyboard shortcuts).
window.spokesCollab = (function () {
    const textareas = new Map();
    const fields = new Map();
    const undoScopes = new Map();
    let globalKeydownRegistered = false;

    const MIRROR_STYLE_PROPS = [
        'direction',
        'fontFamily',
        'fontSize',
        'fontStyle',
        'fontVariant',
        'fontWeight',
        'letterSpacing',
        'lineHeight',
        'paddingTop',
        'paddingRight',
        'paddingBottom',
        'paddingLeft',
        'tabSize',
        'textAlign',
        'textIndent',
        'textTransform',
        'wordSpacing'
    ];

    function computeSingleSplice(before, after) {
        before = before || '';
        after = after || '';
        let prefix = 0;
        const minLen = Math.min(before.length, after.length);
        while (prefix < minLen && before.charCodeAt(prefix) === after.charCodeAt(prefix)) {
            prefix++;
        }
        let beforeEnd = before.length;
        let afterEnd = after.length;
        while (beforeEnd > prefix && afterEnd > prefix && before.charCodeAt(beforeEnd - 1) === after.charCodeAt(afterEnd - 1)) {
            beforeEnd--;
            afterEnd--;
        }
        return {
            position: prefix,
            deleteCount: beforeEnd - prefix,
            insertText: after.slice(prefix, afterEnd)
        };
    }

    function transformCursor(cursorPos, opPos, opDel, opInsLen) {
        const pos = Math.max(0, cursorPos);
        const end = opPos + opDel;
        if (pos <= opPos) return pos;
        if (pos >= end) return Math.max(0, pos - opDel + opInsLen);
        return opPos + opInsLen;
    }

    function ensureMirrorElement(state, el) {
        if (!state.mirrorEl) {
            const mirror = document.createElement('div');
            mirror.setAttribute('aria-hidden', 'true');
            mirror.style.position = 'fixed';
            mirror.style.top = '-99999px';
            mirror.style.left = '-99999px';
            mirror.style.visibility = 'hidden';
            mirror.style.pointerEvents = 'none';
            mirror.style.overflow = 'hidden';
            mirror.style.whiteSpace = 'pre-wrap';
            mirror.style.overflowWrap = 'break-word';
            mirror.style.wordBreak = 'break-word';
            mirror.style.boxSizing = 'border-box';
            mirror.style.border = '0';
            document.body.appendChild(mirror);
            state.mirrorEl = mirror;
        }

        const cs = window.getComputedStyle(el);
        const mirror = state.mirrorEl;
        for (let i = 0; i < MIRROR_STYLE_PROPS.length; i++) {
            const prop = MIRROR_STYLE_PROPS[i];
            mirror.style[prop] = cs[prop];
        }
        mirror.style.width = el.clientWidth + 'px';
        return mirror;
    }

    function measureCaret(mirror, el, text, offset) {
        const clamped = Math.max(0, Math.min(offset, text.length));
        mirror.textContent = '';
        if (clamped > 0) {
            mirror.appendChild(document.createTextNode(text.slice(0, clamped)));
        }
        const span = document.createElement('span');
        span.textContent = '\u200b';
        mirror.appendChild(span);
        if (clamped < text.length) {
            mirror.appendChild(document.createTextNode(text.slice(clamped)));
        }
        return {
            left: span.offsetLeft - el.scrollLeft,
            top: span.offsetTop - el.scrollTop,
            height: span.offsetHeight || parseFloat(window.getComputedStyle(el).lineHeight) || 18
        };
    }

    function measureSelectionRects(mirror, el, text, start, end) {
        const min = Math.max(0, Math.min(start, end, text.length));
        const max = Math.max(0, Math.min(Math.max(start, end), text.length));
        if (min >= max || text.length === 0) return [];

        mirror.textContent = '';
        const textNode = document.createTextNode(text + (text.endsWith('\n') ? '\u200b' : ''));
        mirror.appendChild(textNode);

        const range = document.createRange();
        try {
            range.setStart(textNode, min);
            range.setEnd(textNode, max);
        } catch {
            return [];
        }

        const mirrorRect = mirror.getBoundingClientRect();
        const clientRects = range.getClientRects();
        const rects = [];
        for (let i = 0; i < clientRects.length; i++) {
            const r = clientRects[i];
            if (r.height <= 0) continue;
            const left = r.left - mirrorRect.left - el.scrollLeft;
            const top = r.top - mirrorRect.top - el.scrollTop;
            const width = Math.max(4, r.width);
            if (top + r.height < 0 || top > el.clientHeight) continue;
            rects.push({ left: left, top: top, width: width, height: r.height });
        }
        return rects;
    }

    function getCompactFirstName(displayName) {
        const trimmed = (displayName || '').trim();
        if (!trimmed) return 'User';
        const parts = trimmed.split(/\s+/);
        return parts[0] || trimmed;
    }

    function paintRemoteCursors(state) {
        const el = document.getElementById(state.elementId);
        const layer = document.getElementById(state.elementId + '-cursors');
        if (!el || !layer) return;

        // Keep overlay locked to exact textarea client box (respecting manual vertical resize).
        layer.style.width = el.clientWidth + 'px';
        layer.style.height = el.clientHeight + 'px';

        const cursors = state.remoteCursors || [];
        if (cursors.length === 0) {
            layer.textContent = '';
            state.renderedCaretPoints = [];
            return;
        }

        const mirror = ensureMirrorElement(state, el);
        const text = el.value || '';
        const frag = document.createDocumentFragment();
        const caretPoints = [];
        const now = Date.now();

        for (let i = 0; i < cursors.length; i++) {
            const c = cursors[i];
            const color = c.accentColor || 'var(--mud-palette-primary)';
            const selStart = typeof c.selectionStart === 'number' ? c.selectionStart : 0;
            const selEnd = typeof c.selectionEnd === 'number' ? c.selectionEnd : selStart;

            if (selStart !== selEnd) {
                const rects = measureSelectionRects(mirror, el, text, selStart, selEnd);
                for (let rIdx = 0; rIdx < rects.length; rIdx++) {
                    const rect = rects[rIdx];
                    const selEl = document.createElement('div');
                    selEl.className = 'spokes-collab-selection-rect';
                    selEl.style.left = rect.left + 'px';
                    selEl.style.top = rect.top + 'px';
                    selEl.style.width = rect.width + 'px';
                    selEl.style.height = rect.height + 'px';
                    selEl.style.setProperty('--collab-color', color);
                    frag.appendChild(selEl);
                }
            }

            const caret = measureCaret(mirror, el, text, selEnd);
            if (caret.top + caret.height < 0 || caret.top > el.clientHeight) {
                continue;
            }
            if (caret.left < -4 || caret.left > el.clientWidth + 4) {
                continue;
            }

            const lastActive = state.cursorLastActive.get(c.circuitId) || now;
            const isHovered = state.hoveredCursorCircuitId === c.circuitId;
            const isIdle = !isHovered && (now - lastActive >= 3000);
            const isBelow = caret.top < 20;

            const caretEl = document.createElement('div');
            caretEl.className = 'spokes-collab-caret' + (isIdle ? ' is-idle' : '') + (isBelow ? ' is-below' : '');
            caretEl.dataset.circuitId = c.circuitId || '';
            caretEl.style.left = Math.max(0, Math.min(el.clientWidth - 2, caret.left)) + 'px';
            caretEl.style.top = caret.top + 'px';
            caretEl.style.height = caret.height + 'px';
            caretEl.style.setProperty('--collab-color', color);

            const barEl = document.createElement('div');
            barEl.className = 'spokes-collab-caret-bar';
            caretEl.appendChild(barEl);

            const flagEl = document.createElement('span');
            flagEl.className = 'spokes-collab-caret-flag';
            flagEl.textContent = getCompactFirstName(c.displayName);
            caretEl.appendChild(flagEl);

            frag.appendChild(caretEl);
            caretPoints.push({
                circuitId: c.circuitId,
                x: caret.left,
                y: caret.top,
                h: caret.height
            });
        }

        layer.textContent = '';
        layer.appendChild(frag);
        state.renderedCaretPoints = caretPoints;
    }

    function scheduleCursorIdleTuck(state, circuitId) {
        const prevTimer = state.idleTimers.get(circuitId);
        if (prevTimer) clearTimeout(prevTimer);

        const timer = setTimeout(function () {
            state.idleTimers.delete(circuitId);
            if (!textareas.has(state.elementId)) return;
            paintRemoteCursors(state);
        }, 3050);
        state.idleTimers.set(circuitId, timer);
    }

    function reportLocalCursor(state, force) {
        if (state.cursorThrottleTimer) {
            clearTimeout(state.cursorThrottleTimer);
            state.cursorThrottleTimer = null;
        }
        const el = document.getElementById(state.elementId);
        if (!el || document.activeElement !== el || el.readOnly || el.disabled) return;

        const start = typeof el.selectionStart === 'number' ? el.selectionStart : 0;
        const end = typeof el.selectionEnd === 'number' ? el.selectionEnd : start;
        if (!force && start === state.lastReportedStart && end === state.lastReportedEnd) return;

        state.lastReportedStart = start;
        state.lastReportedEnd = end;

        if (state.dotNetRef && !window._blazorDisconnected) {
            state.dotNetRef.invokeMethodAsync('OnCollabCursorChanged', start, end).catch(function () {});
        }
    }

    function scheduleCursorReport(state) {
        if (state.cursorThrottleTimer) return;
        state.cursorThrottleTimer = setTimeout(function () {
            state.cursorThrottleTimer = null;
            reportLocalCursor(state, false);
        }, 55);
    }

    function flushTextarea(state) {
        if (state.debounceTimer) {
            clearTimeout(state.debounceTimer);
            state.debounceTimer = null;
        }
        const el = document.getElementById(state.elementId);
        if (!el || state.isApplyingRemote) return;

        const currentValue = el.value || '';
        if (currentValue === state.shadowValue) return;

        const op = computeSingleSplice(state.shadowValue, currentValue);
        const baseVersion = state.serverVersion;
        state.shadowValue = currentValue;
        state.inFlightCount++;

        // Keep local cursor tracking aligned with the text edit.
        state.lastReportedStart = typeof el.selectionStart === 'number' ? el.selectionStart : op.position + op.insertText.length;
        state.lastReportedEnd = typeof el.selectionEnd === 'number' ? el.selectionEnd : state.lastReportedStart;

        // Immediately transform cached remote cursors locally so they don't jump before the server echo.
        if (state.remoteCursors && state.remoteCursors.length > 0) {
            for (let i = 0; i < state.remoteCursors.length; i++) {
                const c = state.remoteCursors[i];
                c.selectionStart = Math.min(currentValue.length, transformCursor(c.selectionStart, op.position, op.deleteCount, op.insertText.length));
                c.selectionEnd = Math.min(currentValue.length, transformCursor(c.selectionEnd, op.position, op.deleteCount, op.insertText.length));
            }
            paintRemoteCursors(state);
        }

        if (state.dotNetRef && !window._blazorDisconnected) {
            state.dotNetRef
                .invokeMethodAsync('OnCollabLocalTextOp', op.position, op.deleteCount, op.insertText, baseVersion)
                .then(function (ackVersion) {
                    state.inFlightCount = Math.max(0, state.inFlightCount - 1);
                    if (typeof ackVersion === 'number' && ackVersion > state.serverVersion) {
                        state.serverVersion = ackVersion;
                    }
                })
                .catch(function () {
                    state.inFlightCount = Math.max(0, state.inFlightCount - 1);
                });
        } else {
            state.inFlightCount = Math.max(0, state.inFlightCount - 1);
        }
    }

    function attachTextarea(elementId, initialText, initialVersion, dotNetRef) {
        detachTextarea(elementId);
        const el = document.getElementById(elementId);
        if (!el) return;

        const safeInitial = initialText || '';
        if (el.value !== safeInitial) {
            el.value = safeInitial;
        }

        const state = {
            elementId: elementId,
            dotNetRef: dotNetRef,
            shadowValue: safeInitial,
            serverVersion: typeof initialVersion === 'number' ? initialVersion : 0,
            inFlightCount: 0,
            isApplyingRemote: false,
            debounceTimer: null,
            cursorThrottleTimer: null,
            lastReportedStart: -1,
            lastReportedEnd: -1,
            remoteCursors: [],
            cursorLastActive: new Map(),
            cursorLastSig: new Map(),
            idleTimers: new Map(),
            renderedCaretPoints: [],
            hoveredCursorCircuitId: null,
            mirrorEl: null,
            resizeObserver: null,
            onInput: null,
            onFocus: null,
            onBlur: null,
            onSelectionActivity: null,
            onScroll: null,
            onMouseMove: null,
            onMouseLeave: null
        };

        state.onInput = function () {
            if (state.isApplyingRemote) return;
            if (state.debounceTimer) clearTimeout(state.debounceTimer);
            state.debounceTimer = setTimeout(function () {
                flushTextarea(state);
            }, 60);
        };

        state.onSelectionActivity = function () {
            if (state.isApplyingRemote) return;
            scheduleCursorReport(state);
        };

        state.onScroll = function () {
            if (state.remoteCursors.length > 0) {
                paintRemoteCursors(state);
            }
        };

        state.onMouseMove = function (evt) {
            if (!state.renderedCaretPoints || state.renderedCaretPoints.length === 0) return;
            const rect = el.getBoundingClientRect();
            const mx = evt.clientX - rect.left;
            const my = evt.clientY - rect.top;
            let matched = null;
            for (let i = 0; i < state.renderedCaretPoints.length; i++) {
                const pt = state.renderedCaretPoints[i];
                if (Math.abs(mx - pt.x) <= 22 && my >= pt.y - 22 && my <= pt.y + pt.h + 18) {
                    matched = pt.circuitId;
                    break;
                }
            }
            if (matched !== state.hoveredCursorCircuitId) {
                state.hoveredCursorCircuitId = matched;
                paintRemoteCursors(state);
            }
        };

        state.onMouseLeave = function () {
            if (state.hoveredCursorCircuitId !== null) {
                state.hoveredCursorCircuitId = null;
                paintRemoteCursors(state);
            }
        };

        state.onFocus = function () {
            if (state.dotNetRef && !window._blazorDisconnected) {
                state.dotNetRef.invokeMethodAsync('OnCollabFocusChanged', true).catch(function () {});
                reportLocalCursor(state, true);
            }
        };

        state.onBlur = function () {
            flushTextarea(state);
            if (state.cursorThrottleTimer) {
                clearTimeout(state.cursorThrottleTimer);
                state.cursorThrottleTimer = null;
            }
            // Defer one tick so OS window deactivation (e.g. clicking another browser window)
            // updates document.hasFocus() cleanly. Preserve remote caret across OS window switches;
            // clear immediately on genuine in-app blur.
            setTimeout(function () {
                if (!textareas.has(state.elementId)) return;
                const currentEl = document.getElementById(state.elementId);
                if (currentEl && !document.hasFocus() && document.activeElement === currentEl) {
                    return;
                }
                if (currentEl && document.activeElement === currentEl) {
                    return;
                }
                state.lastReportedStart = -1;
                state.lastReportedEnd = -1;
                if (state.dotNetRef && !window._blazorDisconnected) {
                    state.dotNetRef.invokeMethodAsync('OnCollabCursorCleared').catch(function () {});
                    state.dotNetRef.invokeMethodAsync('OnCollabFocusChanged', false).catch(function () {});
                }
            }, 16);
        };

        el.addEventListener('input', state.onInput);
        el.addEventListener('focus', state.onFocus);
        el.addEventListener('blur', state.onBlur);
        el.addEventListener('keyup', state.onSelectionActivity);
        el.addEventListener('mouseup', state.onSelectionActivity);
        el.addEventListener('click', state.onSelectionActivity);
        el.addEventListener('select', state.onSelectionActivity);
        el.addEventListener('scroll', state.onScroll, { passive: true });
        el.addEventListener('mousemove', state.onMouseMove, { passive: true });
        el.addEventListener('mouseleave', state.onMouseLeave, { passive: true });

        if (typeof ResizeObserver !== 'undefined') {
            state.resizeObserver = new ResizeObserver(function () {
                if (state.remoteCursors.length > 0) {
                    paintRemoteCursors(state);
                }
            });
            state.resizeObserver.observe(el);
        }

        textareas.set(elementId, state);
    }

    function detachTextarea(elementId) {
        const state = textareas.get(elementId);
        if (!state) return;
        if (state.debounceTimer) {
            clearTimeout(state.debounceTimer);
            state.debounceTimer = null;
        }
        if (state.cursorThrottleTimer) {
            clearTimeout(state.cursorThrottleTimer);
            state.cursorThrottleTimer = null;
        }
        if (state.idleTimers) {
            state.idleTimers.forEach(function (t) { clearTimeout(t); });
            state.idleTimers.clear();
        }
        if (state.resizeObserver) {
            try { state.resizeObserver.disconnect(); } catch {}
            state.resizeObserver = null;
        }
        if (state.mirrorEl && state.mirrorEl.parentNode) {
            state.mirrorEl.parentNode.removeChild(state.mirrorEl);
            state.mirrorEl = null;
        }
        const layer = document.getElementById(elementId + '-cursors');
        if (layer) layer.textContent = '';

        const el = document.getElementById(elementId);
        if (el) {
            if (state.onInput) el.removeEventListener('input', state.onInput);
            if (state.onFocus) el.removeEventListener('focus', state.onFocus);
            if (state.onBlur) el.removeEventListener('blur', state.onBlur);
            if (state.onSelectionActivity) {
                el.removeEventListener('keyup', state.onSelectionActivity);
                el.removeEventListener('mouseup', state.onSelectionActivity);
                el.removeEventListener('click', state.onSelectionActivity);
                el.removeEventListener('select', state.onSelectionActivity);
            }
            if (state.onScroll) el.removeEventListener('scroll', state.onScroll);
            if (state.onMouseMove) el.removeEventListener('mousemove', state.onMouseMove);
            if (state.onMouseLeave) el.removeEventListener('mouseleave', state.onMouseLeave);
        }
        textareas.delete(elementId);
    }

    function renderTextareaCursors(elementId, cursors) {
        const state = textareas.get(elementId);
        if (!state) return;

        const next = Array.isArray(cursors) ? cursors : [];
        const now = Date.now();
        const activeIds = new Set();

        for (let i = 0; i < next.length; i++) {
            const c = next[i];
            const cid = c.circuitId || '';
            activeIds.add(cid);
            const sig = (c.selectionStart || 0) + ':' + (c.selectionEnd || 0);
            if (state.cursorLastSig.get(cid) !== sig) {
                state.cursorLastSig.set(cid, sig);
                state.cursorLastActive.set(cid, now);
                scheduleCursorIdleTuck(state, cid);
            }
        }

        // Prune timers for circuits that blurred/left.
        Array.from(state.idleTimers.keys()).forEach(function (cid) {
            if (!activeIds.has(cid)) {
                clearTimeout(state.idleTimers.get(cid));
                state.idleTimers.delete(cid);
                state.cursorLastActive.delete(cid);
                state.cursorLastSig.delete(cid);
            }
        });

        state.remoteCursors = next.map(function (c) {
            return {
                circuitId: c.circuitId,
                displayName: c.displayName,
                accentColor: c.accentColor,
                selectionStart: c.selectionStart,
                selectionEnd: c.selectionEnd
            };
        });

        paintRemoteCursors(state);
    }

    function applyRemoteTextareaOp(elementId, opPos, opDel, opInsert, newVersion, fullText) {
        const state = textareas.get(elementId);
        const el = document.getElementById(elementId);
        if (!state || !el) return;

        const currentDom = el.value || '';
        const hasPendingLocal = currentDom !== state.shadowValue;
        const wasFocused = document.activeElement === el;
        const prevStart = el.selectionStart || 0;
        const prevEnd = el.selectionEnd || 0;
        const prevScrollTop = el.scrollTop;

        state.isApplyingRemote = true;
        try {
            let nextValue;
            const insertText = opInsert || '';
            if (!hasPendingLocal && typeof fullText === 'string') {
                nextValue = fullText;
            } else {
                const safePos = Math.max(0, Math.min(opPos, currentDom.length));
                const safeDel = Math.max(0, Math.min(opDel, currentDom.length - safePos));
                nextValue = currentDom.slice(0, safePos) + insertText + currentDom.slice(safePos + safeDel);
            }

            el.value = nextValue;
            state.shadowValue = typeof fullText === 'string' && !hasPendingLocal ? fullText : nextValue;
            if (typeof newVersion === 'number' && newVersion > state.serverVersion) {
                state.serverVersion = newVersion;
            }

            if (wasFocused) {
                const newStart = Math.min(nextValue.length, transformCursor(prevStart, opPos, opDel, insertText.length));
                const newEnd = Math.min(nextValue.length, transformCursor(prevEnd, opPos, opDel, insertText.length));
                el.setSelectionRange(newStart, newEnd);
                state.lastReportedStart = newStart;
                state.lastReportedEnd = newEnd;
            }
            el.scrollTop = prevScrollTop;
        } finally {
            state.isApplyingRemote = false;
        }

        if (state.remoteCursors.length > 0) {
            paintRemoteCursors(state);
        }
    }

    function syncTextareaProgrammatic(elementId, newValue, newVersion, cursorPos) {
        const state = textareas.get(elementId);
        const el = document.getElementById(elementId);
        if (!el) return;

        const safeVal = newValue || '';
        if (state) {
            state.isApplyingRemote = true;
            state.shadowValue = safeVal;
            if (typeof newVersion === 'number' && newVersion > state.serverVersion) {
                state.serverVersion = newVersion;
            }
        }
        try {
            el.value = safeVal;
            if (typeof cursorPos === 'number') {
                const clamped = Math.max(0, Math.min(cursorPos, safeVal.length));
                el.focus();
                el.setSelectionRange(clamped, clamped);
            }
        } finally {
            if (state) state.isApplyingRemote = false;
        }

        if (state && state.remoteCursors.length > 0) {
            paintRemoteCursors(state);
        }
    }

    function ensureGlobalUndoListener() {
        if (globalKeydownRegistered) return;
        globalKeydownRegistered = true;

        document.addEventListener('keydown', function (e) {
            if (undoScopes.size === 0 || window._blazorDisconnected) return;
            if (!(e.ctrlKey || e.metaKey) || e.altKey) return;

            const key = (e.key || '').toLowerCase();
            if (key !== 'z' && key !== 'y') return;

            // Let native text undo/redo work normally when the user is actively typing in an input/textarea/contenteditable.
            const active = document.activeElement;
            if (active && (
                active.tagName === 'INPUT' ||
                active.tagName === 'TEXTAREA' ||
                active.isContentEditable)) {
                return;
            }

            // Target the most recently registered active dialog/editor scope (LIFO).
            const entries = Array.from(undoScopes.values());
            const top = entries[entries.length - 1];
            if (!top) return;

            const isRedo = key === 'y' || (key === 'z' && e.shiftKey);
            e.preventDefault();
            top.invokeMethodAsync(isRedo ? 'OnShortcutRedoAsync' : 'OnShortcutUndoAsync').catch(function () {});
        });
    }

    function attachField(elementId, dotNetRef) {
        detachField(elementId);
        const container = document.getElementById(elementId);
        if (!container) return;

        const state = {
            elementId: elementId,
            dotNetRef: dotNetRef,
            hasLock: false,
            lastHeartbeatAt: 0,
            releaseTimer: null,
            popoverCheckTimer: null,
            onFocusIn: null,
            onFocusOut: null,
            onActivity: null,
            onKeyDown: null
        };

        function clearTimers() {
            if (state.releaseTimer) {
                clearTimeout(state.releaseTimer);
                state.releaseTimer = null;
            }
            if (state.popoverCheckTimer) {
                clearTimeout(state.popoverCheckTimer);
                state.popoverCheckTimer = null;
            }
        }

        function releaseNow() {
            clearTimers();
            if (!state.hasLock) return;
            state.hasLock = false;
            if (state.dotNetRef && !window._blazorDisconnected) {
                state.dotNetRef.invokeMethodAsync('OnFieldFocusReleased').catch(function () {});
            }
        }

        function isFieldLockedByOther(el) {
            if (!el) return true;
            if (el.classList.contains('is-locked')) return true;
            const body = el.querySelector('.spokes-collab-field-body');
            return Boolean(body && body.inert);
        }

        function schedulePopoverWatch() {
            if (state.popoverCheckTimer) clearTimeout(state.popoverCheckTimer);
            state.popoverCheckTimer = setTimeout(function () {
                state.popoverCheckTimer = null;
                if (!fields.has(state.elementId) || !state.hasLock) return;
                const el = document.getElementById(state.elementId);
                if (!el) {
                    releaseNow();
                    return;
                }
                const active = document.activeElement;
                if (active && el.contains(active)) return;
                if (!document.hasFocus() && active && el.contains(active)) return;
                if (active && active.closest && active.closest('.mud-popover-open')) {
                    schedulePopoverWatch();
                    return;
                }
                const openPopover = document.querySelector('.mud-popover-open');
                if (openPopover && (!document.hasFocus() || (active && openPopover.contains(active)))) {
                    schedulePopoverWatch();
                    return;
                }
                releaseNow();
            }, 250);
        }

        state.onFocusIn = function () {
            const el = document.getElementById(state.elementId);
            if (!el || isFieldLockedByOther(el)) return;
            clearTimers();
            state.lastHeartbeatAt = Date.now();
            if (!state.hasLock) {
                state.hasLock = true;
                if (state.dotNetRef && !window._blazorDisconnected) {
                    state.dotNetRef.invokeMethodAsync('OnFieldFocusAcquired').catch(function () {});
                }
            }
        };

        state.onFocusOut = function (e) {
            const el = document.getElementById(state.elementId);
            if (!el || isFieldLockedByOther(el)) return;
            if (e && e.relatedTarget && el.contains(e.relatedTarget)) {
                return;
            }
            if (state.releaseTimer) clearTimeout(state.releaseTimer);
            state.releaseTimer = setTimeout(function () {
                state.releaseTimer = null;
                if (!fields.has(state.elementId) || !state.hasLock) return;
                const currentEl = document.getElementById(state.elementId);
                if (!currentEl) {
                    releaseNow();
                    return;
                }
                const active = document.activeElement;
                // Focus stayed inside this field (e.g., input -> adornment button).
                if (active && currentEl.contains(active)) {
                    return;
                }
                // OS window deactivation / alt-tab (e.g., switching between Regular & Incognito windows):
                // Blink fires focusout with relatedTarget=null while activeElement stays inside the field.
                if (!document.hasFocus() && active && currentEl.contains(active)) {
                    return;
                }
                // Focus moved into a MudBlazor popover (e.g., MudDatePicker calendar popup).
                if (active && active.closest && active.closest('.mud-popover-open')) {
                    schedulePopoverWatch();
                    return;
                }
                releaseNow();
            }, 20);
        };

        state.onActivity = function () {
            if (!state.hasLock) return;
            const now = Date.now();
            if (now - state.lastHeartbeatAt < 5000) return;
            state.lastHeartbeatAt = now;
            if (state.dotNetRef && !window._blazorDisconnected) {
                state.dotNetRef.invokeMethodAsync('OnFieldActivityHeartbeat').catch(function () {});
            }
        };

        state.onKeyDown = function (e) {
            if (!e) return;
            if (e.key === 'Escape' && state.hasLock) {
                const el = document.getElementById(state.elementId);
                const active = document.activeElement;
                if (el && active && el.contains(active) && typeof active.blur === 'function') {
                    try { active.blur(); } catch {}
                }
                releaseNow();
                return;
            }
            state.onActivity();
        };

        container.addEventListener('focusin', state.onFocusIn);
        container.addEventListener('focusout', state.onFocusOut);
        container.addEventListener('input', state.onActivity);
        container.addEventListener('keydown', state.onKeyDown);
        fields.set(elementId, state);
    }

    function detachField(elementId) {
        const state = fields.get(elementId);
        if (!state) return;
        if (state.releaseTimer) {
            clearTimeout(state.releaseTimer);
            state.releaseTimer = null;
        }
        if (state.popoverCheckTimer) {
            clearTimeout(state.popoverCheckTimer);
            state.popoverCheckTimer = null;
        }
        const container = document.getElementById(elementId);
        if (container) {
            if (state.onFocusIn) container.removeEventListener('focusin', state.onFocusIn);
            if (state.onFocusOut) container.removeEventListener('focusout', state.onFocusOut);
            if (state.onActivity) container.removeEventListener('input', state.onActivity);
            if (state.onKeyDown) container.removeEventListener('keydown', state.onKeyDown);
        }
        fields.delete(elementId);
    }

    function registerUndoShortcuts(scopeId, dotNetRef) {
        ensureGlobalUndoListener();
        undoScopes.set(scopeId, dotNetRef);
    }

    function unregisterUndoShortcuts(scopeId) {
        undoScopes.delete(scopeId);
    }

    return {
        attachTextarea: attachTextarea,
        detachTextarea: detachTextarea,
        applyRemoteTextareaOp: applyRemoteTextareaOp,
        syncTextareaProgrammatic: syncTextareaProgrammatic,
        renderTextareaCursors: renderTextareaCursors,
        attachField: attachField,
        detachField: detachField,
        registerUndoShortcuts: registerUndoShortcuts,
        unregisterUndoShortcuts: unregisterUndoShortcuts
    };
})();

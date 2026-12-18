// ChatComposer JS interop helpers
// iOS visualViewport tracking lives globally in window.spokesIosViewport (wwwroot/js/spokes-app.js).

const COMPOSER_AUTOCOMPLETE_DEBOUNCE_MS = 80;
const COMPOSER_DRAFT_DEBOUNCE_MS = 400;
const COMPOSER_TYPING_THROTTLE_MS = 2000;
const COMPOSER_AUTOCOMPLETE_POPOVER_PREFIXES = [
    'mention-popover-container-',
    'event-popover-container-',
    'snippet-popover-container-'
];

const _supportsCssFieldSizing = typeof CSS !== 'undefined' && typeof CSS.supports === 'function'
    ? CSS.supports('field-sizing', 'content')
    : false;

export function hasActiveAutocompleteTrigger(text) {
    if (!text) return false;

    const lastAt = text.lastIndexOf('@');
    if (lastAt >= 0) {
        const afterAt = text.slice(lastAt + 1);
        if (!(afterAt.includes('[') && afterAt.includes(']')) && !afterAt.includes('\n') && afterAt.length <= 40) {
            return true;
        }
    }

    const lastHash = text.lastIndexOf('#');
    if (lastHash >= 0) {
        const afterHash = text.slice(lastHash + 1);
        if (!(afterHash.includes('[') && afterHash.includes(']')) && !afterHash.includes('\n') && afterHash.length <= 40) {
            return true;
        }
    }

    const lastBracket = text.lastIndexOf('[');
    if (lastBracket >= 0) {
        const afterBracket = text.slice(lastBracket + 1);
        if (!afterBracket.includes(' ') && !afterBracket.includes('\n') && !afterBracket.includes(']')) {
            return true;
        }
    }

    return false;
}

function hasOpenAutocompletePopover(idSuffix) {
    if (idSuffix == null || typeof document === 'undefined') return false;
    for (const prefix of COMPOSER_AUTOCOMPLETE_POPOVER_PREFIXES) {
        if (document.getElementById(`${prefix}${idSuffix}`)) {
            return true;
        }
    }
    return false;
}

function adjustComposerHeight(textarea) {
    if (!textarea) return;
    if (textarea.tagName === 'TEXTAREA' && textarea.closest?.('.mobile-composer') && textarea.rows !== 1) {
        textarea.rows = 1;
    }
    if (_supportsCssFieldSizing) return;
    textarea.style.height = 'auto';
    if (textarea.value && textarea.value.length > 0 && textarea.scrollHeight > 0) {
        const mobileMaxHeight = typeof window !== 'undefined' && window.innerHeight > 0
            ? Math.min(160, Math.round(window.innerHeight * 0.28))
            : 160;
        const maxHeight = textarea.closest?.('.mobile-composer') ? mobileMaxHeight : 220;
        textarea.style.height = `${Math.min(textarea.scrollHeight, maxHeight)}px`;
    }
}

function canSendFromUi(textarea, sendBtn) {
    const hasText = !!(textarea && textarea.value && textarea.value.trim().length > 0);
    if (!sendBtn) return hasText;
    const hasChannel = sendBtn.dataset?.hasChannel !== 'false';
    const isUploading = sendBtn.dataset?.isUploading === 'true';
    const hasAttachments = sendBtn.dataset?.hasAttachments === 'true';
    return hasChannel && !isUploading && (hasText || hasAttachments);
}

function syncSendButtonState(textarea, sendBtn, isDesktop) {
    if (!sendBtn || sendBtn._spokesSyncingSendBtn) return;
    sendBtn._spokesSyncingSendBtn = true;
    try {
        const enabled = canSendFromUi(textarea, sendBtn);
        if (isDesktop) {
            const nativeBtn = sendBtn.tagName === 'BUTTON' ? sendBtn : sendBtn.querySelector?.('button');
            if (nativeBtn) {
                const shouldDisable = !enabled;
                if (nativeBtn.disabled !== shouldDisable) {
                    nativeBtn.disabled = shouldDisable;
                }
                if (nativeBtn.classList && nativeBtn.classList.contains('mud-disabled') !== shouldDisable) {
                    nativeBtn.classList.toggle('mud-disabled', shouldDisable);
                }
            }
        } else {
            const targetOpacity = enabled ? '1' : '0.5';
            const targetPointer = enabled ? 'auto' : 'none';
            if (sendBtn.style.opacity !== targetOpacity) sendBtn.style.opacity = targetOpacity;
            if (sendBtn.style.pointerEvents !== targetPointer) sendBtn.style.pointerEvents = targetPointer;
        }
        // Drain any attribute mutations caused by our own write so the MutationObserver never self-loops.
        if (sendBtn._spokesSendObserver && typeof sendBtn._spokesSendObserver.takeRecords === 'function') {
            sendBtn._spokesSendObserver.takeRecords();
        }
    } finally {
        sendBtn._spokesSyncingSendBtn = false;
    }
}

function clearPendingComposerTimers(textarea) {
    if (!textarea || !textarea._spokesComposerState) return;
    const state = textarea._spokesComposerState;
    if (state.syncTimer) {
        clearTimeout(state.syncTimer);
        state.syncTimer = null;
    }
}

function performComposerSend(textarea, sendBtn, isDesktop, dotNetHelper) {
    if (!dotNetHelper) return;
    if (!canSendFromUi(textarea, sendBtn)) return;

    clearPendingComposerTimers(textarea);
    window.spokesEmojiPicker?.close?.();
    const currentText = textarea ? (textarea.value || '') : '';
    if (textarea && currentText.length > 0) {
        textarea.value = '';
        if (!_supportsCssFieldSizing) {
            textarea.style.height = 'auto';
        }
    }
    if (textarea?._spokesComposerState) {
        textarea._spokesComposerState.lastTypingPingAt = 0;
        textarea._spokesComposerState.lastSyncedText = '';
    }
    syncSendButtonState(textarea, sendBtn, isDesktop);
    dotNetHelper.invokeMethodAsync('TriggerSend', currentText);
}

export function initComposerAll(idSuffix, autofocus, dotNetHelper) {
    window.spokesChatDiagnostics?.mark(`Client: JS ChatComposer.initComposerAll (${idSuffix})`);
    initComposer(`chat-message-input-${idSuffix}`, false, autofocus, dotNetHelper, idSuffix);
    initComposer(`chat-message-input-desktop-${idSuffix}`, true, autofocus, dotNetHelper, idSuffix);
    initMobileSendButton(`mobile-send-btn-${idSuffix}`, `chat-message-input-${idSuffix}`, dotNetHelper);
    initDesktopSendButton(`desktop-send-btn-${idSuffix}`, `chat-message-input-desktop-${idSuffix}`, dotNetHelper);
    initMentionPopover(`mention-popover-container-${idSuffix}`, dotNetHelper);
    initEventPopover(`event-popover-container-${idSuffix}`, dotNetHelper);
    initSnippetPopover(`snippet-popover-container-${idSuffix}`, dotNetHelper);
    initFormattingToolbar(idSuffix);
    initMobileFabSwipe(idSuffix, dotNetHelper);
}

function initMobileFabSwipe(idSuffix, dotNetHelper) {
    const wrap = document.getElementById(`mobile-fab-wrap-${idSuffix}`);
    if (!wrap || wrap._spokesFabSwipeInit) return;
    wrap._spokesFabSwipeInit = true;

    let startY = 0;
    let startX = 0;
    let swiped = false;

    const getCurrentPage = () => Number(wrap.dataset.fabPage || '0');
    const hasPages = () => wrap.dataset.fabHasPages === 'true';

    const onTouchStart = (e) => {
        if (!hasPages() || !e.touches || e.touches.length !== 1) return;
        const menu = wrap.querySelector('.mud-fab-menu');
        if (!menu || !menu.contains(e.target)) return;
        startY = e.touches[0].clientY;
        startX = e.touches[0].clientX;
        swiped = false;
    };

    const onTouchMove = (e) => {
        if (!hasPages() || swiped || !e.touches || e.touches.length !== 1) return;
        const menu = wrap.querySelector('.mud-fab-menu');
        if (!menu || !menu.contains(e.target)) return;
        const dy = e.touches[0].clientY - startY;
        const dx = e.touches[0].clientX - startX;
        if (Math.abs(dy) < 28 || Math.abs(dy) < Math.abs(dx)) return;

        const currentPage = getCurrentPage();
        if (dy < -28 && currentPage === 0) {
            swiped = true;
            e.preventDefault();
            dotNetHelper?.invokeMethodAsync('SetMobileFabPageFromSwipe', 1).catch(() => {});
        } else if (dy > 28 && currentPage === 1) {
            swiped = true;
            e.preventDefault();
            dotNetHelper?.invokeMethodAsync('SetMobileFabPageFromSwipe', 0).catch(() => {});
        }
    };

    let lastWheelAt = 0;
    const onWheel = (e) => {
        if (!hasPages()) return;
        const menu = wrap.querySelector('.mud-fab-menu');
        if (!menu || !menu.contains(e.target)) return;
        if (Math.abs(e.deltaY) < 12) return;
        e.preventDefault();
        const now = Date.now();
        if (now - lastWheelAt < 240) return;
        lastWheelAt = now;
        const currentPage = getCurrentPage();
        if (e.deltaY < 0 && currentPage === 0) {
            dotNetHelper?.invokeMethodAsync('SetMobileFabPageFromSwipe', 1).catch(() => {});
        } else if (e.deltaY > 0 && currentPage === 1) {
            dotNetHelper?.invokeMethodAsync('SetMobileFabPageFromSwipe', 0).catch(() => {});
        }
    };

    wrap.addEventListener('touchstart', onTouchStart, { passive: true });
    wrap.addEventListener('touchmove', onTouchMove, { passive: false });
    wrap.addEventListener('wheel', onWheel, { passive: false });
}

/**
 * Prevent Enter (without Shift) from inserting a newline in the textarea,
 * manage client-side auto-grow, gate Blazor input/key sync, and handle file paste.
 */
export function initComposer(textareaId, preventEnter, autofocus, dotNetHelper, idSuffixArg) {
    window.spokesChatDiagnostics?.mark(`Client: JS ChatComposer.initComposer (${textareaId})`);
    const container = document.getElementById(textareaId);
    if (!container) return;

    // MudTextField renders a <textarea> (or <input>) inside the container div
    const textarea = container.querySelector('textarea, input') || container;
    const isDesktop = !!preventEnter;
    const idSuffix = idSuffixArg ?? textareaId.replace(/^chat-message-input-(?:desktop-)?/, '');
    const getSendBtn = () => document.getElementById(isDesktop ? `desktop-send-btn-${idSuffix}` : `mobile-send-btn-${idSuffix}`);

    if (textarea._spokesComposerInit) {
        adjustComposerHeight(textarea);
        syncSendButtonState(textarea, getSendBtn(), isDesktop);
        return;
    }
    textarea._spokesComposerInit = true;

    // Client-side ":shortcode" emoji autocomplete (spokes-emoji-picker.js) — no server round trips.
    window.spokesEmojiPicker?.attachAutocomplete?.(textarea)?.catch?.(() => {});

    const state = {
        syncTimer: null,
        lastTypingPingAt: 0,
        lastSyncedText: textarea.value || '',
        isDesktop,
        idSuffix
    };
    textarea._spokesComposerState = state;

    const scheduleSync = (delayMs, triggerTyping) => {
        if (!dotNetHelper) return;
        if (state.syncTimer) {
            clearTimeout(state.syncTimer);
            state.syncTimer = null;
        }
        const dispatch = () => {
            state.syncTimer = null;
            const val = textarea.value || '';
            state.lastSyncedText = val;
            dotNetHelper.invokeMethodAsync('SyncComposerText', val, triggerTyping).catch(() => {});
        };
        if (delayMs <= 0) {
            dispatch();
        } else {
            state.syncTimer = setTimeout(dispatch, delayMs);
        }
    };

    textarea.addEventListener('input', () => {
        const val = textarea.value || '';
        adjustComposerHeight(textarea);
        syncSendButtonState(textarea, getSendBtn(), isDesktop);

        if (!dotNetHelper) return;

        if (val.trim().length === 0) {
            state.lastTypingPingAt = 0;
            if (state.lastSyncedText !== val || hasOpenAutocompletePopover(idSuffix)) {
                scheduleSync(0, false);
            }
            return;
        }

        const autocompleteActive = hasOpenAutocompletePopover(idSuffix) || hasActiveAutocompleteTrigger(val);
        if (autocompleteActive) {
            scheduleSync(COMPOSER_AUTOCOMPLETE_DEBOUNCE_MS, true);
            return;
        }

        const now = Date.now();
        if (now - state.lastTypingPingAt >= COMPOSER_TYPING_THROTTLE_MS) {
            state.lastTypingPingAt = now;
            dotNetHelper.invokeMethodAsync('NotifyComposerTyping').catch(() => {});
        }
        scheduleSync(COMPOSER_DRAFT_DEBOUNCE_MS, false);
    });

    textarea.addEventListener('blur', () => {
        if (!dotNetHelper || !state.syncTimer) return;
        scheduleSync(0, false);
    });

    textarea.addEventListener('keydown', (e) => {
        if (!isDesktop) return;

        const popoverOpen = hasOpenAutocompletePopover(idSuffix);
        if (popoverOpen && (e.key === 'ArrowDown' || e.key === 'ArrowUp' || e.key === 'Enter' || e.key === 'Tab' || e.key === 'Escape')) {
            e.preventDefault();
            dotNetHelper?.invokeMethodAsync('HandleComposerSpecialKey', e.key).catch(() => {});
            return;
        }

        if (e.key === 'Enter' && !e.shiftKey) {
            e.preventDefault(); // Prevent newline insertion
            performComposerSend(textarea, getSendBtn(), true, dotNetHelper);
            return;
        }

        const isEditMode = container.closest?.('[data-edit-mode="true"]') != null || container.dataset?.editMode === 'true';
        if (e.key === 'ArrowUp' && (!textarea.value || textarea.value.length === 0) && !isEditMode) {
            dotNetHelper?.invokeMethodAsync('HandleComposerSpecialKey', 'ArrowUp').catch(() => {});
            return;
        }

        if (e.key === 'Escape' && isEditMode) {
            e.preventDefault();
            dotNetHelper?.invokeMethodAsync('HandleComposerSpecialKey', 'Escape').catch(() => {});
        }
    });

    // iOS Safari sometimes fails to fire the visualViewport.resize event on the very first tap.
    // Delegate to the global iOS viewport manager (wwwroot/js/spokes-app.js).
    if (window.spokesIosViewport?.isIosDevice()) {
        textarea.addEventListener('focus', () => {
            window.spokesIosViewport.startFocusSync(textarea);
        });
    }

    textarea.addEventListener('paste', (e) => {
        const items = e.clipboardData.items;
        const files = [];

        for (const item of items) {
            if (item.kind === 'file') {
                const file = item.getAsFile();
                if (file) files.push(file);
            }
        }

        if (files.length > 0) {
            e.preventDefault(); // Prevent pasting filename text if it's a file
            window.spokesUpload?.uploadFilesWithDotNet(files, dotNetHelper, {
                allowInputUrlFallback: true,
                errorPrefix: 'Error uploading pasted file:'
            });
        }
    });

    // Automatically focus the textarea when it's initialized (unless explicitly disabled)
    // ONLY focus on desktop by default, to avoid mobile keyboard popups on page load
    if (autofocus && window.innerWidth >= 960) {
        textarea.focus();
        // Place cursor at the end of the text (useful for edit mode)
        const val = textarea.value;
        if (val) {
            textarea.value = '';
            textarea.value = val;
        }
    }

    adjustComposerHeight(textarea);
    syncSendButtonState(textarea, getSendBtn(), isDesktop);
}

function replaceTextareaRange(textarea, replaceStart, replaceEnd, insertion, cursorPos, focus = true) {
    const text = textarea.value || '';
    textarea.value = text.substring(0, replaceStart) + insertion + text.substring(replaceEnd);
    textarea.selectionStart = cursorPos;
    textarea.selectionEnd = cursorPos;
    if (focus) {
        textarea.focus();
    }
    textarea.dispatchEvent(new Event('input', { bubbles: true }));
    textarea.dispatchEvent(new Event('change', { bubbles: true }));
}

/**
 * Insert text at cursor position or wrap selected text; the textarea 'input' pipeline syncs the draft.
 */
function insertFormatting(textarea, prefix, suffix) {
    const start = textarea.selectionStart;
    const end = textarea.selectionEnd;
    const selectedText = (textarea.value || '').substring(start, end);
    const cursorPos = selectedText.length > 0
        ? start + prefix.length + selectedText.length + suffix.length
        : start + prefix.length;

    replaceTextareaRange(textarea, start, end, prefix + selectedText + suffix, cursorPos);
}

/**
 * Server-driven formatting insert (e.g. "[code-lang]" snippet chosen from the server-rendered snippet popover).
 */
export function insertFormattingById(textareaId, prefix, suffix) {
    const container = document.getElementById(textareaId);
    if (!container) return;
    insertFormatting(container.querySelector('textarea') || container, prefix, suffix);
}

/**
 * Insert a prefix at the start of the current line (for quotes, lists).
 */
function insertLinePrefix(textarea, prefix) {
    const start = textarea.selectionStart;
    const lineStart = (textarea.value || '').lastIndexOf('\n', start - 1) + 1;
    replaceTextareaRange(textarea, lineStart, lineStart, prefix, start + prefix.length);
}

/**
 * Client-only formatting toolbar: buttons carry data-composer-format-prefix/-suffix or
 * data-composer-line-prefix and are applied directly to the desktop textarea, with zero server
 * round trips. pointerdown preventDefault keeps focus and selection in the textarea (no blur event).
 */
function initFormattingToolbar(idSuffix) {
    const container = document.getElementById(`chat-message-input-desktop-${idSuffix}`);
    const toolbar = container?.closest?.('.composer-box')?.querySelector?.('.composer-toolbar');
    if (!toolbar || toolbar._spokesFormattingInit) return;
    toolbar._spokesFormattingInit = true;

    const isFormatButton = (btn) => btn && (btn.hasAttribute('data-composer-format-prefix') || btn.hasAttribute('data-composer-line-prefix'));

    toolbar.addEventListener('pointerdown', (e) => {
        if (isFormatButton(e.target.closest('button'))) {
            e.preventDefault();
        }
    });

    toolbar.addEventListener('click', (e) => {
        const btn = e.target.closest('button');
        if (!isFormatButton(btn)) return;
        e.preventDefault();
        const textarea = container.querySelector('textarea') || container;
        if (btn.hasAttribute('data-composer-line-prefix')) {
            insertLinePrefix(textarea, btn.getAttribute('data-composer-line-prefix') || '');
        } else {
            insertFormatting(textarea, btn.getAttribute('data-composer-format-prefix') || '', btn.getAttribute('data-composer-format-suffix') || '');
        }
    });
}

function isElementVisible(el) {
    if (!el) return false;
    if (typeof el.checkVisibility === 'function') {
        return el.checkVisibility({ checkVisibilityCSS: true });
    }
    return el.offsetParent !== null;
}

/**
 * Returns the currently visible/active composer textarea element for the given idSuffix.
 */
export function getActiveComposerTextarea(idSuffix) {
    const desktopContainer = document.getElementById(`chat-message-input-desktop-${idSuffix}`);
    if (desktopContainer && isElementVisible(desktopContainer)) {
        return desktopContainer.querySelector('textarea') || desktopContainer;
    }

    const mobileContainer = document.getElementById(`chat-message-input-${idSuffix}`);
    if (mobileContainer && isElementVisible(mobileContainer)) {
        return mobileContainer.querySelector('textarea') || mobileContainer;
    }

    // Fallback based on viewport width (>= 960px is desktop md breakpoint in MudBlazor)
    if (window.innerWidth >= 960 && desktopContainer) {
        return desktopContainer.querySelector('textarea') || desktopContainer;
    }
    if (mobileContainer) {
        return mobileContainer.querySelector('textarea') || mobileContainer;
    }
    if (desktopContainer) {
        return desktopContainer.querySelector('textarea') || desktopContainer;
    }

    return null;
}

/**
 * Focuses the active (visible) composer textarea.
 */
export function focusComposer(idSuffix) {
    const textarea = getActiveComposerTextarea(idSuffix);
    if (textarea) {
        textarea.focus();
    }
}

function attachSendButtonObserver(btn, textareaId, isDesktop, observerOptions) {
    const getTextarea = () => {
        const container = document.getElementById(textareaId);
        return container ? (container.querySelector('textarea') || container) : null;
    };

    const syncClientSendButton = () => {
        syncSendButtonState(getTextarea(), btn, isDesktop);
    };

    syncClientSendButton();

    // Prevent stale server renders from disabling the send button while the user has non-empty text
    if (typeof MutationObserver !== 'undefined') {
        const observer = new MutationObserver(syncClientSendButton);
        btn._spokesSendObserver = observer;
        observer.observe(btn, observerOptions);
    }

    return getTextarea;
}

/**
 * Initializes the mobile send button to securely prevent focus loss (keyboard flashing)
 * by intercepting `touchstart` with a non-passive listener, and synchronizes send button
 * enabled state and text payload directly from the client textarea in 0ms.
 */
export function initMobileSendButton(btnId, textareaId, dotNetHelper) {
    window.spokesChatDiagnostics?.mark('Client: JS ChatComposer.initMobileSendButton');
    const btn = document.getElementById(btnId);
    if (!btn || btn._spokesMobileSendInit) return;
    btn._spokesMobileSendInit = true;

    const getTextarea = attachSendButtonObserver(btn, textareaId, false, {
        attributes: true,
        attributeFilter: ['style', 'data-has-attachments', 'data-is-uploading', 'data-has-channel']
    });

    const preventFocusLoss = (e) => {
        // e.preventDefault() prevents the browser from shifting focus away from the input,
        // which prevents the virtual keyboard from dismissing.
        e.preventDefault();
    };

    // Passive MUST be false to allow preventDefault()
    btn.addEventListener('touchstart', preventFocusLoss, { passive: false });
    btn.addEventListener('mousedown', preventFocusLoss, { passive: false });

    const performSend = () => {
        performComposerSend(getTextarea(), btn, false, dotNetHelper);
    };

    // Since we prevented default on touchstart/mousedown, the native `click` 
    // event will NOT fire. We must manually trigger the callback on touchend/mouseup.
    
    let isHandlingTouch = false;

    btn.addEventListener('touchend', (e) => {
        e.preventDefault();
        isHandlingTouch = true;
        performSend();
        setTimeout(() => isHandlingTouch = false, 300); // Debounce paired clicks
    });

    btn.addEventListener('mouseup', (e) => {
        e.preventDefault();
        if (!isHandlingTouch) {
            performSend();
        }
    });
}

export function initDesktopSendButton(btnId, textareaId, dotNetHelper) {
    const btn = document.getElementById(btnId);
    if (!btn || btn._spokesDesktopSendInit) return;
    btn._spokesDesktopSendInit = true;

    const getTextarea = attachSendButtonObserver(btn, textareaId, true, {
        attributes: true,
        subtree: true,
        attributeFilter: ['disabled', 'class', 'data-has-attachments', 'data-is-uploading', 'data-has-channel']
    });

    btn.addEventListener('click', (e) => {
        e.preventDefault();
        performComposerSend(getTextarea(), btn, true, dotNetHelper);
    });
}

export function setComposerText(idSuffix, value) {
    const textarea = getActiveComposerTextarea(idSuffix);
    if (!textarea) return;
    clearPendingComposerTimers(textarea);
    const nextValue = value ?? '';
    textarea.value = nextValue;
    if (textarea._spokesComposerState) {
        textarea._spokesComposerState.lastSyncedText = nextValue;
    }
    adjustComposerHeight(textarea);
    const isDesktop = !!(textarea._spokesComposerState?.isDesktop);
    const sendBtn = document.getElementById(isDesktop ? `desktop-send-btn-${idSuffix}` : `mobile-send-btn-${idSuffix}`);
    syncSendButtonState(textarea, sendBtn, isDesktop);
}

/**
 * Sets up autocomplete popovers for smooth touch scrolling on mobile while preventing
 * focus loss on desktop and avoiding accidental item selection during swipe/drag.
 */
function setupPopoverTouchScrollAndSelection(containerId, itemClass, callbackMethod, dotNetHelper) {
    const container = document.getElementById(containerId);
    if (!container || container._spokesPopoverInit) return;
    container._spokesPopoverInit = true;

    let touchStartY = 0;
    let touchStartX = 0;
    let isScrolling = false;
    let isHandlingTouch = false;

    // Allow native momentum scrolling by keeping touchstart passive and uncancelled
    container.addEventListener('touchstart', (e) => {
        if (e.touches && e.touches.length > 0) {
            touchStartY = e.touches[0].clientY;
            touchStartX = e.touches[0].clientX;
            isScrolling = false;
        }
    }, { passive: true });

    // Track finger movement: if delta > 8px, it is a scroll gesture, not a tap
    container.addEventListener('touchmove', (e) => {
        if (e.touches && e.touches.length > 0) {
            const deltaY = Math.abs(e.touches[0].clientY - touchStartY);
            const deltaX = Math.abs(e.touches[0].clientX - touchStartX);
            if (deltaY > 8 || deltaX > 8) {
                isScrolling = true;
            }
        }
    }, { passive: true });

    // Touchend selects the item only if the user tapped (did not scroll)
    container.addEventListener('touchend', (e) => {
        if (isScrolling) {
            return;
        }
        const item = e.target.closest(itemClass);
        if (item) {
            e.preventDefault(); // Prevent synthetic mouse/click and focus loss
            isHandlingTouch = true;
            const indexStr = item.getAttribute('data-index');
            if (indexStr) {
                dotNetHelper.invokeMethodAsync(callbackMethod, parseInt(indexStr, 10));
            }
            setTimeout(() => isHandlingTouch = false, 300); // Debounce paired clicks
        }
    });

    // On desktop: prevent default on mousedown so clicking popover does not blur the input
    container.addEventListener('mousedown', (e) => {
        const item = e.target.closest(itemClass);
        if (item) {
            e.preventDefault();
        }
    });

    // On desktop: trigger selection on mouseup
    container.addEventListener('mouseup', (e) => {
        const item = e.target.closest(itemClass);
        if (item) {
            e.preventDefault();
            if (!isHandlingTouch) {
                const indexStr = item.getAttribute('data-index');
                if (indexStr) {
                    dotNetHelper.invokeMethodAsync(callbackMethod, parseInt(indexStr, 10));
                }
            }
        }
    });
}

export function initMentionPopover(containerId, dotNetHelper) {
    window.spokesChatDiagnostics?.mark('Client: JS ChatComposer.initMentionPopover');
    setupPopoverTouchScrollAndSelection(containerId, '.mention-popover-item', 'TriggerMentionMobile', dotNetHelper);
}

export function initEventPopover(containerId, dotNetHelper) {
    window.spokesChatDiagnostics?.mark('Client: JS ChatComposer.initEventPopover');
    setupPopoverTouchScrollAndSelection(containerId, '.event-popover-item', 'TriggerEventMobile', dotNetHelper);
}

export function initSnippetPopover(containerId, dotNetHelper) {
    window.spokesChatDiagnostics?.mark('Client: JS ChatComposer.initSnippetPopover');
    setupPopoverTouchScrollAndSelection(containerId, '.snippet-popover-item', 'TriggerSnippetMobile', dotNetHelper);
}

export function scrollSnippetPopoverToSelected(containerId) {
    const container = document.getElementById(containerId);
    if (!container) return;
    // Using a small timeout to let Blazor render the selected state
    setTimeout(() => {
        const selected = container.querySelector('.snippet-popover-item[style*="background"]');
        if (selected) {
            selected.scrollIntoView({ block: 'nearest' });
        } else {
            // Fallback: scroll to bottom if nothing selected but we want bottom default
            container.scrollTop = container.scrollHeight;
        }
    }, 10);
}
export async function uploadSharedFilesToComposer(filesArray, uploadUrl, dotNetHelper) {
    const proxyDotNetRef = {
        invokeMethodAsync: async (methodName, ...args) => {
            if (methodName === 'OnProgressUpdateCallback') {
                return dotNetHelper.invokeMethodAsync('OnPasteProgressUpdate', ...args);
            } else if (methodName === 'OnCompressingCallback') {
                return dotNetHelper.invokeMethodAsync('OnPasteCompressingUpdate', ...args);
            } else if (methodName === 'OnUploadStartedCallback') {
                return dotNetHelper.invokeMethodAsync('OnPasteUploadStarted');
            } else if (methodName === 'OnUploadErrorCallback') {
                return dotNetHelper.invokeMethodAsync('OnPasteUploadError', ...args);
            }
        }
    };

    if (window.Capacitor?.isNativePlatform?.() && window.Capacitor?.Plugins?.BridgeManager?.uploadSharedFiles) {
        try {
            const uris = filesArray.map(f => {
                if (!f || typeof f.uri !== 'string' || !f.uri) return null;
                return f.uri;
            }).filter(u => !!u);
            
            if (uris.length > 0) {
                const result = await window.spokesUpload.uploadNativeFiles(uris, uploadUrl, proxyDotNetRef);
                if (result && !result.cancelled) {
                    await dotNetHelper.invokeMethodAsync('OnPasteUploadCompleted', JSON.stringify(result));
                }
            }
        } catch(e) {
            console.error("Native shared upload failed", e);
            await dotNetHelper.invokeMethodAsync('OnPasteUploadError', e.message || "Upload failed");
        }
        return;
    }

    for (const f of filesArray) {
        if (!f.uri) continue;
        await dotNetHelper.invokeMethodAsync('OnPasteUploadStarted');
        try {
            // Convert native URI to web-accessible local URL
            const webUrl = window.Capacitor?.convertFileSrc ? window.Capacitor.convertFileSrc(f.uri) : f.uri;
            const response = await fetch(webUrl);
            if (!response.ok) throw new Error(`Failed to fetch shared file (${response.status})`);
            const blob = await response.blob();
            
            // spokesUpload expects a File object with .name and .type for compression logic
            const fileObj = new File([blob], f.name || 'shared_file', { type: f.mimeType || blob.type });

            const result = await window.spokesUpload.uploadFileObject(fileObj, uploadUrl, proxyDotNetRef);
            await dotNetHelper.invokeMethodAsync('OnPasteUploadCompleted', JSON.stringify(result));
        } catch(e) {
            console.error("Failed to upload shared file", f, e);
            await dotNetHelper.invokeMethodAsync('OnPasteUploadError', e.message || "Upload failed");
        }
    }
}

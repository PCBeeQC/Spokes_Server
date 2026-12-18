// Lightweight client-side UX controller for ChatSidebar:
// 1) Pull-down / scroll-up at top, clicking the slim grabber pill, or dragging the pill (or
//    sticky header) straight down reveals the search row; stays open while search text is
//    non-empty.
// 2) Scrolling down past the search row (or swiping/wheeling down on a short list, or
//    tapping outside an empty search box) collapses back to the grabber pill smoothly with
//    zero scroll jump so scrolling back up always restores the sidebar's clean default state.
// (Horizontal wheel, drag-to-scroll, and active-chip scroll-into-view for the silo row live in HorizontalPillBar.razor.js.)

const instances = new WeakMap();

export function initChatSidebar(scrollHost) {
    if (!scrollHost) return;
    disposeChatSidebar(scrollHost);

    const getSearchWrap = () => scrollHost.querySelector('.chat-sidebar-search-collapse');
    const getSearchInput = () => scrollHost.querySelector('.chat-sidebar-search input');
    const getSiloBar = () => scrollHost.querySelector('.chat-silo-filter-bar');
    const getStickyHeader = () => scrollHost.querySelector('.chat-sidebar-sticky-header');

    const hasTextOrReorder = () => {
        const wrap = getSearchWrap();
        if (!wrap) return false;
        if (wrap.dataset.forceOpen === 'true') return true;
        const input = getSearchInput();
        return !!(input && input.value && input.value.trim().length > 0);
    };

    const setRevealed = (revealed) => {
        const wrap = getSearchWrap();
        if (!wrap) return;
        const next = revealed ? 'true' : 'false';
        if (wrap.dataset.revealed !== next) {
            wrap.dataset.revealed = next;
        }
        if (scrollHost.dataset.searchRevealed !== next) {
            scrollHost.dataset.searchRevealed = next;
        }
    };

    const isRevealed = () => {
        const wrap = getSearchWrap();
        return wrap?.dataset.revealed === 'true' || wrap?.dataset.forceOpen === 'true';
    };

    const blurEmptySearchInput = () => {
        const input = getSearchInput();
        if (input && document.activeElement === input && (!input.value || input.value.trim().length === 0)) {
            input.blur();
        }
    };

    const getSearchHeight = () => {
        const wrap = getSearchWrap();
        return wrap ? wrap.getBoundingClientRect().height : 0;
    };

    let lastNonTopScrollAt = 0;
    let isTouchActive = false;
    let pendingSilentCollapse = false;
    let pendingPartialSettle = false;
    let touchSettleTimer = null;
    let programmaticScrollToTop = false;
    let programmaticScrollTimer = null;

    const clearTouchSettleTimer = () => {
        if (touchSettleTimer !== null) {
            clearTimeout(touchSettleTimer);
            touchSettleTimer = null;
        }
    };

    const clearProgrammaticScrollToTop = () => {
        programmaticScrollToTop = false;
        if (programmaticScrollTimer !== null) {
            clearTimeout(programmaticScrollTimer);
            programmaticScrollTimer = null;
        }
    };

    const revealSearch = ({ scrollToTop = false, focus = false } = {}) => {
        clearTouchSettleTimer();
        pendingSilentCollapse = false;
        pendingPartialSettle = false;

        if (scrollToTop && scrollHost.scrollTop > 2) {
            clearProgrammaticScrollToTop();
            programmaticScrollToTop = true;
            programmaticScrollTimer = setTimeout(clearProgrammaticScrollToTop, 650);
            setRevealed(true);
            scrollHost.scrollTo({ top: 0, behavior: 'smooth' });
        } else {
            setRevealed(true);
        }

        if (focus) {
            const input = getSearchInput();
            if (input) {
                setTimeout(() => input.focus({ preventScroll: true }), 160);
            }
        }
    };

    // Collapse the off-screen search row instantaneously and preserve exact scroll position
    // (capture targetScrollTop BEFORE DOM mutation; CSS overflow-anchor: none prevents double
    // compensation, and data-search-instant only targets the off-screen search row so the
    // visible grabber pill still glides back in smoothly).
    const collapseSilentlyKeepingScroll = (searchHeight) => {
        blurEmptySearchInput();
        const targetScrollTop = Math.max(0, scrollHost.scrollTop - searchHeight);
        scrollHost.dataset.searchInstant = 'true';
        setRevealed(false);
        void scrollHost.offsetHeight;
        scrollHost.scrollTop = targetScrollTop;
        requestAnimationFrame(() => {
            delete scrollHost.dataset.searchInstant;
        });
    };

    const collapseAnimated = () => {
        clearTouchSettleTimer();
        pendingSilentCollapse = false;
        pendingPartialSettle = false;
        blurEmptySearchInput();
        setRevealed(false);
    };

    // Direct pointer drag on the slim grabber pill (works with both mouse and touch, at any scrollTop).
    let pillDragActive = false;
    let pillDragPointerId = null;
    let pillDragTarget = null;
    let pillDragStartY = 0;
    let pillDragStartX = 0;
    let pillDragTriggered = false;
    let suppressPillClickUntil = 0;

    const endPillDrag = () => {
        if (!pillDragActive) return;
        if (pillDragTriggered) {
            suppressPillClickUntil = Date.now() + 450;
        }
        if (pillDragTarget && pillDragPointerId !== null && typeof pillDragTarget.releasePointerCapture === 'function') {
            try {
                if (typeof pillDragTarget.hasPointerCapture !== 'function' || pillDragTarget.hasPointerCapture(pillDragPointerId)) {
                    pillDragTarget.releasePointerCapture(pillDragPointerId);
                }
            } catch {
                // Ignore if pointer already ended or element detached
            }
        }
        pillDragActive = false;
        pillDragPointerId = null;
        pillDragTarget = null;
        pillDragTriggered = false;
        delete scrollHost.dataset.pillDragging;
    };

    const onPointerDown = (e) => {
        if (e.pointerType === 'mouse' && e.button !== undefined && e.button !== 0) return;
        const btn = e.target?.closest?.('.chat-sidebar-search-pull-hint');
        if (!btn || !scrollHost.contains(btn) || isRevealed()) return;

        pillDragActive = true;
        pillDragPointerId = e.pointerId ?? null;
        pillDragTarget = btn;
        pillDragStartY = e.clientY;
        pillDragStartX = e.clientX;
        pillDragTriggered = false;
        scrollHost.dataset.pillDragging = 'true';

        if (pillDragPointerId !== null && typeof btn.setPointerCapture === 'function') {
            try {
                btn.setPointerCapture(pillDragPointerId);
            } catch {
                // Ignore synthetic events without an active pointer
            }
        }
    };

    const onPointerMove = (e) => {
        if (!pillDragActive || pillDragTriggered) return;
        if (pillDragPointerId !== null && e.pointerId !== undefined && e.pointerId !== pillDragPointerId) return;

        const dy = e.clientY - pillDragStartY;
        const dx = e.clientX - pillDragStartX;
        if (dy >= 10 && dy > Math.abs(dx)) {
            pillDragTriggered = true;
            suppressPillClickUntil = Date.now() + 450;
            revealSearch({ scrollToTop: true, focus: false });
        }
    };

    const onPointerUpOrCancel = (e) => {
        if (!pillDragActive) return;
        if (pillDragPointerId !== null && e.pointerId !== undefined && e.pointerId !== pillDragPointerId) return;
        endPillDrag();
    };

    // Click on slim grabber pill -> reveal search & focus input.
    // Tapping an item inside the sidebar (outside search/popover) while search is revealed and empty -> collapse cleanly
    // AFTER click (never on pointerdown inside scrollHost so Chrome Android compositor 1-finger scrolling is never disrupted).
    const onClick = (e) => {
        if (Date.now() < suppressPillClickUntil) {
            return;
        }
        const target = e.target;
        const btn = target?.closest?.('.chat-sidebar-search-pull-hint');
        if (btn && scrollHost.contains(btn)) {
            revealSearch({ scrollToTop: true, focus: true });
            return;
        }

        if (!isRevealed() || hasTextOrReorder()) return;
        if (!target || typeof target.closest !== 'function') return;
        const wrap = getSearchWrap();
        if (wrap && wrap.contains(target)) return;
        if (target.closest('.mud-popover-provider')) return;

        const searchHeight = getSearchHeight();
        if (scrollHost.scrollTop >= searchHeight && searchHeight > 4) {
            collapseSilentlyKeepingScroll(searchHeight);
        } else {
            collapseAnimated();
        }
    };

    const flushPostTouchSettle = () => {
        clearTouchSettleTimer();
        if (isTouchActive) return;
        const hadSilent = pendingSilentCollapse;
        const hadPartial = pendingPartialSettle;
        pendingSilentCollapse = false;
        pendingPartialSettle = false;
        if (!hadSilent && !hadPartial) return;
        if (!isRevealed() || hasTextOrReorder()) return;

        const searchHeight = getSearchHeight();
        if (searchHeight <= 4) return;

        if (scrollHost.scrollTop >= searchHeight) {
            collapseSilentlyKeepingScroll(searchHeight);
        } else if (hadPartial && scrollHost.scrollTop >= Math.min(16, searchHeight * 0.35)) {
            collapseAnimated();
        }
    };

    const schedulePostTouchSettle = () => {
        clearTouchSettleTimer();
        touchSettleTimer = setTimeout(flushPostTouchSettle, 110);
    };

    // Scroll handler: once the revealed search row scrolls completely above the sticky header,
    // silently collapse it and compensate scrollTop so the grabber pill glides back in smoothly.
    // Never force reflow or mutate scrollTop mid-touch (aborts Chrome Android compositor touch scrolling);
    // defer until touch ends and momentum settles.
    const onScroll = () => {
        const st = scrollHost.scrollTop;
        if (st > 4) {
            lastNonTopScrollAt = Date.now();
        }
        if (programmaticScrollToTop) {
            if (st <= 2) {
                clearProgrammaticScrollToTop();
            }
            return;
        }
        if (!isRevealed() || hasTextOrReorder()) return;
        const searchHeight = getSearchHeight();
        if (searchHeight <= 4) return;

        if (st >= searchHeight) {
            pendingPartialSettle = false;
            if (isTouchActive) {
                pendingSilentCollapse = true;
            } else if (pendingSilentCollapse) {
                schedulePostTouchSettle();
            } else {
                collapseSilentlyKeepingScroll(searchHeight);
            }
        } else if (st > 4) {
            if (isTouchActive) {
                pendingPartialSettle = true;
            } else if (pendingPartialSettle || pendingSilentCollapse) {
                schedulePostTouchSettle();
            }
        } else {
            pendingPartialSettle = false;
            pendingSilentCollapse = false;
        }
    };

    const onScrollEnd = () => {
        if (programmaticScrollToTop) {
            clearProgrammaticScrollToTop();
        }
        if (!isTouchActive && (pendingSilentCollapse || pendingPartialSettle)) {
            flushPostTouchSettle();
        }
    };

    // Desktop wheel handler:
    // - At top of channel list: wheel up reveals search bar; wheel down on a short/barely-overflowing list collapses it
    // - If HorizontalPillBar already consumed a wheel event over the overflowing silo bar (defaultPrevented), skip.
    const onWheel = (e) => {
        if (e.defaultPrevented) return;

        if (e.deltaY > 0 && programmaticScrollToTop) {
            clearProgrammaticScrollToTop();
        }

        if (e.deltaY < -4 && scrollHost.scrollTop <= 2) {
            if (!isRevealed() && (Date.now() - lastNonTopScrollAt) > 300) {
                revealSearch({ scrollToTop: false, focus: false });
            }
        } else if (e.deltaY > 4 && isRevealed() && !hasTextOrReorder()) {
            const searchHeight = getSearchHeight();
            const maxScroll = scrollHost.scrollHeight - scrollHost.clientHeight;
            if (maxScroll < searchHeight + 4) {
                collapseAnimated();
            } else {
                blurEmptySearchInput();
            }
        }
    };

    // Touch pull-down-at-top & pill/sticky-header direct drag handler (mobile)
    let touchStartY = 0;
    let touchStartX = 0;
    let touchStartedAtTop = false;
    let touchInPullHint = false;
    let touchInStickyHeader = false;
    let touchInSiloBar = false;

    const onTouchStart = (e) => {
        clearTouchSettleTimer();
        isTouchActive = true;
        if (!e.touches || e.touches.length !== 1) return;
        const target = e.target;
        const siloBar = getSiloBar();
        const stickyHeader = getStickyHeader();
        touchInPullHint = !!(target?.closest?.('.chat-sidebar-search-pull-hint'));
        touchInSiloBar = !!(siloBar && siloBar.contains(target));
        touchInStickyHeader = !!(stickyHeader && stickyHeader.contains(target));
        if (!touchInPullHint && programmaticScrollToTop) {
            clearProgrammaticScrollToTop();
        }
        touchStartY = e.touches[0].clientY;
        touchStartX = e.touches[0].clientX;
        touchStartedAtTop = scrollHost.scrollTop <= 2;
    };

    const onTouchMove = (e) => {
        if (!e.touches || e.touches.length !== 1) return;
        const dy = e.touches[0].clientY - touchStartY;
        const dx = e.touches[0].clientX - touchStartX;

        // Direct drag down on the grabber pill (works at any scrollTop, touch fallback alongside pointer events)
        if (touchInPullHint) {
            if (!isRevealed() && dy >= 10 && dy > Math.abs(dx)) {
                suppressPillClickUntil = Date.now() + 450;
                revealSearch({ scrollToTop: true, focus: false });
            }
            return;
        }

        // Clear vertical drag on the sticky header / silo bar (preserves horizontal silo scrolling)
        if (touchInSiloBar || touchInStickyHeader) {
            if (Math.abs(dy) <= Math.abs(dx) * 1.5) return;
            if (!isRevealed() && dy >= 18) {
                suppressPillClickUntil = Date.now() + 450;
                revealSearch({ scrollToTop: true, focus: false });
            } else if (isRevealed() && !hasTextOrReorder() && dy <= -18) {
                collapseAnimated();
            }
            return;
        }

        if (Math.abs(dy) < Math.abs(dx)) return;

        if (touchStartedAtTop && dy > 22 && scrollHost.scrollTop <= 2 && !isRevealed()) {
            revealSearch({ scrollToTop: false, focus: false });
        } else if (dy < -22 && isRevealed() && !hasTextOrReorder()) {
            const searchHeight = getSearchHeight();
            const maxScroll = scrollHost.scrollHeight - scrollHost.clientHeight;
            if (maxScroll < searchHeight + 4) {
                collapseAnimated();
            } else {
                blurEmptySearchInput();
            }
        }
    };

    const onTouchEndOrCancel = (e) => {
        if (e && e.touches && e.touches.length > 0) return;
        isTouchActive = false;
        if (pendingSilentCollapse || pendingPartialSettle) {
            schedulePostTouchSettle();
        }
    };

    // Clicking or tapping completely outside the sidebar collapses an empty revealed search row.
    // Interactions inside scrollHost are handled via onClick / onScroll so touch drags never get interrupted on pointerdown.
    const onDocumentPointerDown = (e) => {
        if (!isRevealed() || hasTextOrReorder()) return;
        const target = e.target;
        if (!target || typeof target.closest !== 'function') return;
        if (scrollHost.contains(target)) return;
        if (target.closest('.mud-popover-provider')) return;

        const searchHeight = getSearchHeight();
        if (scrollHost.scrollTop >= searchHeight && searchHeight > 4) {
            collapseSilentlyKeepingScroll(searchHeight);
        } else {
            collapseAnimated();
        }
    };

    // Keep revealed while focused inside search row (e.g., menu button or input)
    const onFocusIn = (e) => {
        const wrap = getSearchWrap();
        if (wrap && wrap.contains(e.target)) {
            setRevealed(true);
        }
    };

    scrollHost.addEventListener('click', onClick);
    scrollHost.addEventListener('scroll', onScroll, { passive: true });
    scrollHost.addEventListener('scrollend', onScrollEnd, { passive: true });
    scrollHost.addEventListener('wheel', onWheel, { passive: false });
    scrollHost.addEventListener('pointerdown', onPointerDown);
    scrollHost.addEventListener('touchstart', onTouchStart, { passive: true });
    scrollHost.addEventListener('touchmove', onTouchMove, { passive: true });
    scrollHost.addEventListener('touchend', onTouchEndOrCancel, { passive: true });
    scrollHost.addEventListener('touchcancel', onTouchEndOrCancel, { passive: true });
    scrollHost.addEventListener('focusin', onFocusIn);
    document.addEventListener('pointermove', onPointerMove);
    document.addEventListener('pointerup', onPointerUpOrCancel);
    document.addEventListener('pointercancel', onPointerUpOrCancel);
    document.addEventListener('pointerdown', onDocumentPointerDown, true);

    instances.set(scrollHost, () => {
        clearTouchSettleTimer();
        clearProgrammaticScrollToTop();
        endPillDrag();
        scrollHost.removeEventListener('click', onClick);
        scrollHost.removeEventListener('scroll', onScroll);
        scrollHost.removeEventListener('scrollend', onScrollEnd);
        scrollHost.removeEventListener('wheel', onWheel);
        scrollHost.removeEventListener('pointerdown', onPointerDown);
        scrollHost.removeEventListener('touchstart', onTouchStart);
        scrollHost.removeEventListener('touchmove', onTouchMove);
        scrollHost.removeEventListener('touchend', onTouchEndOrCancel);
        scrollHost.removeEventListener('touchcancel', onTouchEndOrCancel);
        scrollHost.removeEventListener('focusin', onFocusIn);
        document.removeEventListener('pointermove', onPointerMove);
        document.removeEventListener('pointerup', onPointerUpOrCancel);
        document.removeEventListener('pointercancel', onPointerUpOrCancel);
        document.removeEventListener('pointerdown', onDocumentPointerDown, true);
    });
}

export function disposeChatSidebar(scrollHost) {
    if (!scrollHost) return;
    const cleanup = instances.get(scrollHost);
    if (cleanup) {
        cleanup();
        instances.delete(scrollHost);
    }
}

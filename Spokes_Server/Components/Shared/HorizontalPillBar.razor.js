// Reusable client-side controller for HorizontalPillBar:
// 1) Minimal horizontal-only scroll-into-view when a pill is selected (0 RTT on click,
//    instant on initial mount, and post-render re-verify for badge/font-weight shifts).
// 2) Desktop mouse click-and-drag scrolling with a forgiving 8px dead-zone, zero early
//    pointer capture, zero initial snap jump, and one-shot trailing-click suppression so
//    clicking a chip never feels finicky (including immediately after dragging).
// 3) Vertical mouse-wheel to horizontal scroll conversion when overflowing.

export const DRAG_THRESHOLD_PX = 8;
const POST_CLICK_REVERIFY_WINDOW_MS = 450;
const PILL_SELECTOR = '.spokes-silo-pill, [role="tab"]';
const ACTIVE_PILL_SELECTOR = '.spokes-silo-pill.is-active, [role="tab"][aria-selected="true"], [aria-pressed="true"]';

const instances = new WeakMap();

/**
 * Computes the minimal target scrollLeft needed to make `itemRect` completely visible
 * inside `barRect` (respecting horizontal padding), or returns null if already fully visible.
 */
export function computeScrollLeftToReveal(barRect, itemRect, currentScrollLeft, maxScrollLeft, padLeft = 0, padRight = 0) {
    if (!barRect || !itemRect) return null;
    const max = Math.max(0, Number(maxScrollLeft) || 0);
    if (max <= 0.5) return null;

    const current = Number(currentScrollLeft) || 0;
    const safePadLeft = Math.max(0, Number(padLeft) || 0);
    const safePadRight = Math.max(0, Number(padRight) || 0);

    const visibleLeft = barRect.left + safePadLeft;
    const visibleRight = barRect.right - safePadRight;
    const availableWidth = Math.max(0, visibleRight - visibleLeft);
    const itemWidth = typeof itemRect.width === 'number'
        ? itemRect.width
        : Math.max(0, itemRect.right - itemRect.left);

    let target = null;
    if (itemWidth >= availableWidth) {
        // Ultra-wide pill: align its start edge cleanly to the bar's left padding.
        target = current + (itemRect.left - visibleLeft);
    } else if (itemRect.left < visibleLeft - 0.5) {
        target = current + (itemRect.left - visibleLeft);
    } else if (itemRect.right > visibleRight + 0.5) {
        target = current + (itemRect.right - visibleRight);
    } else {
        return null;
    }

    const clamped = Math.max(0, Math.min(max, target));
    if (Math.abs(clamped - current) < 0.5) {
        return null;
    }
    return clamped;
}

function getHorizontalPadding(el) {
    try {
        if (typeof globalThis.getComputedStyle === 'function') {
            const style = globalThis.getComputedStyle(el);
            if (style) {
                return {
                    padLeft: parseFloat(style.paddingLeft) || 0,
                    padRight: parseFloat(style.paddingRight) || 0
                };
            }
        }
    } catch {
        // Ignore in minimal/non-DOM environments
    }
    return { padLeft: 0, padRight: 0 };
}

function prefersReducedMotion() {
    try {
        return !!(typeof globalThis.matchMedia === 'function' &&
            globalThis.matchMedia('(prefers-reduced-motion: reduce)')?.matches);
    } catch {
        return false;
    }
}

export function initHorizontalPillBar(bar) {
    if (!bar) return;
    disposeHorizontalPillBar(bar);

    const win = globalThis.window || globalThis.document;
    const findActivePill = () => typeof bar.querySelector === 'function'
        ? bar.querySelector(ACTIVE_PILL_SELECTOR)
        : null;

    let pointerActive = false;
    let pointerId = null;
    let startX = 0;
    let startY = 0;
    let isDragging = false;
    let hasCapture = false;
    let dragOriginX = 0;
    let dragOriginScrollLeft = 0;

    let suppressNextClick = false;
    let suppressClearTimer = null;

    let pendingScrollTarget = null;
    let pendingScrollAt = 0;
    let lastClickScrollAt = 0;
    let lastActivePill = findActivePill();
    let reverifyRafId = null;

    const clearSuppressTimer = () => {
        if (suppressClearTimer !== null) {
            clearTimeout(suppressClearTimer);
            suppressClearTimer = null;
        }
    };

    const clearSuppressClick = () => {
        suppressNextClick = false;
        clearSuppressTimer();
    };

    const cancelReverifyRaf = () => {
        if (reverifyRafId !== null && typeof globalThis.cancelAnimationFrame === 'function') {
            globalThis.cancelAnimationFrame(reverifyRafId);
        }
        reverifyRafId = null;
    };

    const scrollPillIntoView = (pill, behavior = 'smooth', { dedupeInFlight = false } = {}) => {
        if (!pill || (typeof bar.contains === 'function' && !bar.contains(pill))) return false;
        const maxScrollLeft = bar.scrollWidth - bar.clientWidth;
        if (maxScrollLeft <= 1) return false;
        if (typeof bar.getBoundingClientRect !== 'function' || typeof pill.getBoundingClientRect !== 'function') {
            return false;
        }

        const barRect = bar.getBoundingClientRect();
        const itemRect = pill.getBoundingClientRect();
        if (!barRect || !itemRect || barRect.width <= 0 || itemRect.width <= 0) return false;

        const { padLeft, padRight } = getHorizontalPadding(bar);
        const target = computeScrollLeftToReveal(barRect, itemRect, bar.scrollLeft, maxScrollLeft, padLeft, padRight);
        if (target === null) return false;

        const effectiveBehavior = prefersReducedMotion() ? 'auto' : behavior;
        const now = Date.now();
        if (dedupeInFlight &&
            effectiveBehavior === 'smooth' &&
            pendingScrollTarget !== null &&
            Math.abs(target - pendingScrollTarget) < 1 &&
            (now - pendingScrollAt) < 400) {
            return false;
        }

        if (effectiveBehavior === 'smooth') {
            pendingScrollTarget = target;
            pendingScrollAt = now;
        } else {
            pendingScrollTarget = null;
        }

        if (typeof bar.scrollTo === 'function') {
            bar.scrollTo({ left: target, behavior: effectiveBehavior });
        } else {
            bar.scrollLeft = target;
        }
        return true;
    };

    const detachWindowListeners = () => {
        if (!win) return;
        win.removeEventListener('pointermove', onWindowPointerMove);
        win.removeEventListener('pointerup', onWindowPointerUpOrCancel);
        win.removeEventListener('pointercancel', onWindowPointerUpOrCancel);
        win.removeEventListener('blur', onWindowBlur);
    };

    const finishPointer = (didDrag) => {
        if (!pointerActive && !isDragging) return;
        detachWindowListeners();

        if (hasCapture && pointerId !== null && typeof bar.releasePointerCapture === 'function') {
            try {
                if (typeof bar.hasPointerCapture !== 'function' || bar.hasPointerCapture(pointerId)) {
                    bar.releasePointerCapture(pointerId);
                }
            } catch {
                // Ignore if capture already released or element detached
            }
        }

        pointerActive = false;
        pointerId = null;
        isDragging = false;
        hasCapture = false;
        if (bar.dataset) {
            delete bar.dataset.dragging;
        }

        if (didDrag) {
            suppressNextClick = true;
            clearSuppressTimer();
            suppressClearTimer = setTimeout(() => {
                suppressNextClick = false;
                suppressClearTimer = null;
            }, 0);
        }
    };

    const onPointerDown = (e) => {
        // Any brand-new press represents fresh user intent — never let a prior drag suppress it.
        clearSuppressClick();

        if (e.pointerType !== 'mouse') return;
        if (e.button !== undefined && e.button !== 0) return;
        if (bar.scrollWidth <= bar.clientWidth + 1) return;

        // Do NOT call setPointerCapture or preventDefault here; keep native clicks 100% untouched
        // unless the pointer actually moves past DRAG_THRESHOLD_PX.
        pointerActive = true;
        pointerId = e.pointerId ?? null;
        startX = e.clientX;
        startY = e.clientY;
        isDragging = false;
        hasCapture = false;

        if (win) {
            win.addEventListener('pointermove', onWindowPointerMove);
            win.addEventListener('pointerup', onWindowPointerUpOrCancel);
            win.addEventListener('pointercancel', onWindowPointerUpOrCancel);
            win.addEventListener('blur', onWindowBlur);
        }
    };

    const onWindowPointerMove = (e) => {
        if (!pointerActive) return;
        if (pointerId !== null && e.pointerId !== undefined && e.pointerId !== pointerId) return;

        if (!isDragging) {
            if (typeof e.buttons === 'number' && (e.buttons & 1) === 0) {
                finishPointer(false);
                return;
            }
            const dx = e.clientX - startX;
            const dy = e.clientY - startY;
            if (Math.abs(dx) < DRAG_THRESHOLD_PX) return;
            if (Math.abs(dy) > Math.abs(dx) * 1.5) {
                finishPointer(false);
                return;
            }

            isDragging = true;
            pendingScrollTarget = null;
            dragOriginX = e.clientX;
            dragOriginScrollLeft = bar.scrollLeft;
            if (bar.dataset) {
                bar.dataset.dragging = 'true';
            }

            if (pointerId !== null && typeof bar.setPointerCapture === 'function') {
                try {
                    bar.setPointerCapture(pointerId);
                    hasCapture = true;
                } catch {
                    hasCapture = false;
                }
            }
        }

        if (isDragging) {
            if (typeof e.preventDefault === 'function') {
                e.preventDefault();
            }
            const maxScrollLeft = Math.max(0, bar.scrollWidth - bar.clientWidth);
            const nextScrollLeft = dragOriginScrollLeft - (e.clientX - dragOriginX);
            bar.scrollLeft = Math.max(0, Math.min(maxScrollLeft, nextScrollLeft));
        }
    };

    const onWindowPointerUpOrCancel = (e) => {
        if (!pointerActive) return;
        if (pointerId !== null && e?.pointerId !== undefined && e.pointerId !== pointerId) return;
        finishPointer(isDragging);
    };

    const onWindowBlur = () => {
        if (!pointerActive) return;
        finishPointer(isDragging);
    };

    const onLostPointerCapture = () => {
        if (!pointerActive) return;
        finishPointer(isDragging);
    };

    const onDragStart = (e) => {
        if (pointerActive || isDragging) {
            if (typeof e.preventDefault === 'function') {
                e.preventDefault();
            }
        }
    };

    const onClickCapture = (e) => {
        if (!suppressNextClick) return;
        clearSuppressClick();
        if (typeof e.preventDefault === 'function') e.preventDefault();
        if (typeof e.stopPropagation === 'function') e.stopPropagation();
        if (typeof e.stopImmediatePropagation === 'function') e.stopImmediatePropagation();
    };

    const onClickBubble = (e) => {
        if (suppressNextClick) return;
        const pill = e.target?.closest?.(PILL_SELECTOR);
        if (!pill || (typeof bar.contains === 'function' && !bar.contains(pill))) return;

        lastClickScrollAt = Date.now();
        scrollPillIntoView(pill, 'smooth');
    };

    const onWheel = (e) => {
        if (bar.scrollWidth > bar.clientWidth + 1 && Math.abs(e.deltaY) > Math.abs(e.deltaX)) {
            pendingScrollTarget = null;
            bar.scrollLeft += e.deltaY;
            if (typeof e.preventDefault === 'function') {
                e.preventDefault();
            }
        }
    };

    // Scoped MutationObserver handles two cases without Blazor JS round-trips:
    // 1) Programmatic / keyboard / deep-linked active pill switches.
    // 2) Post-click layout shifts after Blazor renders (e.g. "All" gaining an unread badge or
    //    active font-weight shifting sibling pills rightward).
    let observer = null;
    if (typeof globalThis.MutationObserver === 'function') {
        observer = new globalThis.MutationObserver(() => {
            if (isDragging) return;
            const activePill = findActivePill();
            if (!activePill) {
                lastActivePill = null;
                return;
            }
            const activeChanged = activePill !== lastActivePill;
            const inPostClickWindow = (Date.now() - lastClickScrollAt) <= POST_CLICK_REVERIFY_WINDOW_MS;
            if (!activeChanged && !inPostClickWindow) {
                return;
            }
            lastActivePill = activePill;
            cancelReverifyRaf();
            const schedule = typeof globalThis.requestAnimationFrame === 'function'
                ? globalThis.requestAnimationFrame
                : (cb) => { cb(); return 1; };
            reverifyRafId = schedule(() => {
                reverifyRafId = null;
                if (!isDragging) {
                    scrollPillIntoView(activePill, 'smooth', { dedupeInFlight: true });
                }
            });
        });
        observer.observe(bar, {
            attributes: true,
            attributeFilter: ['class', 'aria-selected', 'aria-pressed'],
            childList: true,
            subtree: true
        });
    }

    bar.addEventListener('pointerdown', onPointerDown);
    bar.addEventListener('lostpointercapture', onLostPointerCapture);
    bar.addEventListener('dragstart', onDragStart);
    bar.addEventListener('click', onClickCapture, true);
    bar.addEventListener('click', onClickBubble);
    bar.addEventListener('wheel', onWheel, { passive: false });

    // On initial mount, ensure an already-active off-screen pill (e.g. deep-linked ?silo=...) is visible.
    if (lastActivePill) {
        scrollPillIntoView(lastActivePill, 'auto');
    }

    instances.set(bar, () => {
        clearSuppressClick();
        cancelReverifyRaf();
        finishPointer(false);
        if (observer) {
            observer.disconnect();
            observer = null;
        }
        bar.removeEventListener('pointerdown', onPointerDown);
        bar.removeEventListener('lostpointercapture', onLostPointerCapture);
        bar.removeEventListener('dragstart', onDragStart);
        bar.removeEventListener('click', onClickCapture, true);
        bar.removeEventListener('click', onClickBubble);
        bar.removeEventListener('wheel', onWheel);
    });
}

export function disposeHorizontalPillBar(bar) {
    if (!bar) return;
    const cleanup = instances.get(bar);
    if (cleanup) {
        cleanup();
        instances.delete(bar);
    }
}

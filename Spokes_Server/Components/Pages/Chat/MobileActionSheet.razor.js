const OPEN_CLICK_GUARD_MS = 220;
const DRAG_SLOP_PX = 10;
const activeCleanups = new Map();

export function initSwipeToDismiss(elementId, dotNetRef) {
    disposeSwipeToDismiss(elementId);

    const sheet = document.getElementById(elementId);
    if (!sheet) return;
    const backdrop = sheet.previousElementSibling?.classList?.contains('action-sheet-backdrop')
        ? sheet.previousElementSibling
        : null;

    const openedAt = Date.now();
    let sawFreshInteractionOnSheet = false;
    let sawFreshInteractionOnBackdrop = false;

    let startY = 0;
    let currentY = 0;
    let isDragging = false;
    let hasExceededSlop = false;
    let startTime = 0;

    // Require a fresh pointerdown/touchstart originating AFTER the sheet opened (plus a brief
    // reveal grace period) before honoring any click on the sheet or its backdrop. This prevents
    // lingering long-press release clicks or slight finger drift during slide-up from accidentally
    // triggering a quick reaction or immediately dismissing the sheet.
    const markSheetInteraction = () => {
        if (Date.now() - openedAt >= OPEN_CLICK_GUARD_MS) {
            sawFreshInteractionOnSheet = true;
        }
    };

    const markBackdropInteraction = () => {
        if (Date.now() - openedAt >= OPEN_CLICK_GUARD_MS) {
            sawFreshInteractionOnBackdrop = true;
        }
    };

    const guardSheetClick = (e) => {
        if (Date.now() - openedAt < OPEN_CLICK_GUARD_MS || !sawFreshInteractionOnSheet) {
            e.stopPropagation();
            e.preventDefault();
        }
    };

    const guardBackdropClick = (e) => {
        if (Date.now() - openedAt < OPEN_CLICK_GUARD_MS || !sawFreshInteractionOnBackdrop) {
            e.stopPropagation();
            e.preventDefault();
        }
    };

    const handleTouchStart = (e) => {
        if (!e.touches || e.touches.length !== 1) return;
        markSheetInteraction();

        // Allow inner scrollable elements to scroll normally
        let target = e.target;
        let isScrollable = false;
        while (target && target !== sheet) {
            if (target.scrollHeight > target.clientHeight && target.scrollTop > 0) {
                isScrollable = true;
                break;
            }
            target = target.parentNode;
        }

        if (!isScrollable) {
            startY = e.touches[0].clientY;
            currentY = 0;
            isDragging = true;
            hasExceededSlop = false;
            startTime = Date.now();
        }
    };

    const handleTouchMove = (e) => {
        if (!isDragging || !e.touches || e.touches.length !== 1) return;
        const deltaY = e.touches[0].clientY - startY;

        if (!hasExceededSlop) {
            if (deltaY < DRAG_SLOP_PX) {
                return;
            }
            hasExceededSlop = true;
            sheet.style.transition = 'none';
        }

        currentY = Math.max(0, deltaY);
        if (currentY > 0) {
            e.preventDefault();
        }
        sheet.style.transform = `translateY(${currentY}px)`;
    };

    const handleTouchEnd = () => {
        if (!isDragging) return;
        isDragging = false;

        if (!hasExceededSlop) {
            currentY = 0;
            return;
        }
        hasExceededSlop = false;

        const duration = Math.max(1, Date.now() - startTime);
        const velocity = currentY / duration;

        if (currentY > 100 || velocity > 0.5) {
            sheet.style.transition = 'transform 0.2s ease-out';
            sheet.style.transform = 'translateY(100%)';
            setTimeout(() => {
                dotNetRef.invokeMethodAsync('CloseSheet').catch(() => { });
            }, 200);
        } else {
            sheet.style.transition = 'transform 0.2s cubic-bezier(0.25, 0.8, 0.25, 1)';
            sheet.style.transform = 'translateY(0)';
        }
        currentY = 0;
    };

    sheet.addEventListener('pointerdown', markSheetInteraction, { capture: true, passive: true });
    sheet.addEventListener('click', guardSheetClick, true);
    sheet.addEventListener('touchstart', handleTouchStart, { passive: true });
    sheet.addEventListener('touchmove', handleTouchMove, { passive: false });
    sheet.addEventListener('touchend', handleTouchEnd, { passive: true });
    sheet.addEventListener('touchcancel', handleTouchEnd, { passive: true });

    if (backdrop) {
        backdrop.addEventListener('pointerdown', markBackdropInteraction, { capture: true, passive: true });
        backdrop.addEventListener('touchstart', markBackdropInteraction, { capture: true, passive: true });
        backdrop.addEventListener('click', guardBackdropClick, true);
    }

    activeCleanups.set(elementId, () => {
        sheet.removeEventListener('pointerdown', markSheetInteraction, true);
        sheet.removeEventListener('click', guardSheetClick, true);
        sheet.removeEventListener('touchstart', handleTouchStart);
        sheet.removeEventListener('touchmove', handleTouchMove);
        sheet.removeEventListener('touchend', handleTouchEnd);
        sheet.removeEventListener('touchcancel', handleTouchEnd);
        if (backdrop) {
            backdrop.removeEventListener('pointerdown', markBackdropInteraction, true);
            backdrop.removeEventListener('touchstart', markBackdropInteraction, true);
            backdrop.removeEventListener('click', guardBackdropClick, true);
        }
    });
}

export function disposeSwipeToDismiss(elementId) {
    const cleanup = activeCleanups.get(elementId);
    if (cleanup) {
        cleanup();
        activeCleanups.delete(elementId);
    }
}

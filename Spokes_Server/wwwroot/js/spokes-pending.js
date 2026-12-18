// Live approval polling & mobile 90-day refresh-token claim for /access-pending
(function () {
    const POLL_INTERVAL_MS = 4000;
    let timerId = null;
    let checking = false;
    let finished = false;
    let initialized = false;

    async function checkStatusOnce() {
        if (checking || finished) return;
        const root = document.getElementById('spokes-pending-root');
        if (!root) return;
        if (root.dataset.rejected === '1') return;

        checking = true;
        try {
            const isMobile = typeof window.isCapacitorNative === 'function'
                ? window.isCapacitorNative()
                : Boolean(window.Capacitor?.isNativePlatform?.());
            const deviceId = (isMobile && window.spokesAuth?.resolveMobileDeviceIdAsync)
                ? await window.spokesAuth.resolveMobileDeviceIdAsync({ createIfMissing: false })
                : '';

            const res = await fetch('/spokesapi/auth/pending-status', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                credentials: 'same-origin',
                body: JSON.stringify({ isMobile: isMobile, deviceId: deviceId })
            });

            if (res.status === 401) {
                finished = true;
                stopPolling();
                window.location.replace(isMobile ? '/mobile-login' : '/authentication/login');
                return;
            }

            if (!res.ok) return;
            const data = await res.json();

            if (data.status === 'approved') {
                finished = true;
                stopPolling();

                if (isMobile && data.refreshToken) {
                    try {
                        if (window.spokesAuth?.setRefreshToken) {
                            await window.spokesAuth.setRefreshToken(data.refreshToken);
                        }
                        if (window.spokesAuth?.refreshSessionAsync) {
                            await window.spokesAuth.refreshSessionAsync();
                        }
                    } catch (e) {
                        console.warn('[AccessPending] Mobile refresh-token handoff warning:', e);
                    }
                }

                window.location.replace(data.redirectUrl || (isMobile ? '/chat?client=mobile' : '/'));
                return;
            }

            if (data.status === 'banned') {
                finished = true;
                stopPolling();
                window.location.replace(data.redirectUrl || '/banned');
                return;
            }

            if (data.status === 'rejected') {
                finished = true;
                stopPolling();
                window.location.reload();
            }
        } catch (e) {
            // Silent network retry on next tick
        } finally {
            checking = false;
        }
    }

    function startPolling() {
        if (timerId !== null || finished) return;
        timerId = window.setInterval(function () {
            if (document.visibilityState !== 'hidden') {
                checkStatusOnce();
            }
        }, POLL_INTERVAL_MS);
    }

    function stopPolling() {
        if (timerId !== null) {
            window.clearInterval(timerId);
            timerId = null;
        }
    }

    function init() {
        if (initialized) return;
        const root = document.getElementById('spokes-pending-root');
        if (!root || root.dataset.rejected === '1') return;
        initialized = true;

        // Immediate check on load (handles auto-claim when already approved on mobile)
        checkStatusOnce();
        startPolling();

        document.addEventListener('visibilitychange', function () {
            if (document.visibilityState === 'visible') {
                checkStatusOnce();
            }
        });

        window.addEventListener('spokes:host-view-active', function () {
            checkStatusOnce();
        });
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', init);
    } else {
        init();
    }
})();

// Unified Static SSR Landing Page client helper (Web, Desktop, and Capacitor Mobile)
(function () {
    let latestTurnstileToken = '';

    function applyTurnstileState(token, statusKind) {
        latestTurnstileToken = token || '';
        document.querySelectorAll('input[name="cf-turnstile-response"]').forEach(function (inp) {
            inp.value = latestTurnstileToken;
        });

        const root = document.getElementById('spokes-login-root');
        const gated = !!(root && root.dataset.localTurnstile === '1');
        if (!gated) return;

        const ready = latestTurnstileToken.length > 0;
        document.querySelectorAll('[data-turnstile-gated="1"]').forEach(function (btn) {
            btn.disabled = !ready;
        });

        const statusEl = document.getElementById('spokes-turnstile-status');
        if (statusEl) {
            if (ready) {
                statusEl.textContent = '';
                statusEl.classList.remove('is-error');
            } else if (statusKind === 'error') {
                statusEl.textContent = root.dataset.turnstileError || 'Security check could not load. Please refresh the page.';
                statusEl.classList.add('is-error');
            } else if (statusKind === 'expired') {
                statusEl.textContent = root.dataset.turnstileExpired || 'Security check expired. Refreshing...';
                statusEl.classList.remove('is-error');
            } else {
                statusEl.textContent = root.dataset.turnstileChecking || 'Completing security check...';
                statusEl.classList.remove('is-error');
            }
        }
    }

    window.onSpokesLocalTurnstileSuccess = function (token) {
        applyTurnstileState(token, 'ready');
    };

    window.onSpokesLocalTurnstileExpired = function () {
        applyTurnstileState('', 'expired');
    };

    window.onSpokesLocalTurnstileError = function () {
        applyTurnstileState('', 'error');
    };

    function isCapacitorNative() {
        return navigator.userAgent.indexOf('Capacitor') >= 0 ||
            !!(window.Capacitor && typeof window.Capacitor.isNativePlatform === 'function' && window.Capacitor.isNativePlatform());
    }

    function getDesktopExternalAuth() {
        if (window.SpokesBridge && typeof window.SpokesBridge.getExternalAuth === 'function') {
            const resolved = window.SpokesBridge.getExternalAuth();
            if (resolved) return resolved;
        }
        const ext = (window.SpokesBridge && window.SpokesBridge.externalAuth)
            || (window.SpokesDesktopNative && window.SpokesDesktopNative.externalAuth);
        return (ext && typeof ext.beginSession === 'function' && typeof ext.launchAndAwait === 'function') ? ext : null;
    }

    function hasDesktopExternalAuth() {
        return Boolean(getDesktopExternalAuth());
    }

    async function resolveDeviceId() {
        try {
            const getDevId = (window.SpokesBridge && typeof window.SpokesBridge.getDeviceId === 'function')
                ? window.SpokesBridge.getDeviceId.bind(window.SpokesBridge)
                : ((window.SpokesDesktopNative && typeof window.SpokesDesktopNative.getDeviceId === 'function')
                    ? window.SpokesDesktopNative.getDeviceId.bind(window.SpokesDesktopNative)
                    : null);
            if (getDevId) {
                const bridgeId = await getDevId();
                if (bridgeId) return bridgeId;
            }
        } catch (e) { }
        try {
            if (window.pushNotifications && typeof window.pushNotifications.getDeviceId === 'function') {
                return (await window.pushNotifications.getDeviceId()) || '';
            }
        } catch (e) { }
        return '';
    }

    document.addEventListener('DOMContentLoaded', async function () {
        const recoveryRoot = document.getElementById('spokes-recovery-root');
        if (recoveryRoot) {
            const recoveryReturnUrl = recoveryRoot.dataset.returnUrl || '/';
            document.querySelectorAll('.spokes-recovery-signin-form').forEach(function (form) {
                let submitting = false;
                window.addEventListener('pageshow', function () { submitting = false; });

                form.addEventListener('submit', async function (ev) {
                    try { sessionStorage.removeItem('spokes_auto_login_attempts'); } catch (e) { }

                    if (isCapacitorNative() && typeof window.openSsoAuth === 'function') {
                        ev.preventDefault();
                        const devId = await resolveDeviceId();
                        const url = '/sso/login/auto?deviceId=' + encodeURIComponent(devId) + '&returnUrl=' + encodeURIComponent(recoveryReturnUrl);
                        window.openSsoAuth(url);
                        return;
                    }

                    const deviceInput = form.querySelector('input[name="deviceId"]');
                    if (!deviceInput || submitting || deviceInput.value) return;

                    if (window.pushNotifications && typeof window.pushNotifications.getDeviceId === 'function') {
                        ev.preventDefault();
                        submitting = true;
                        deviceInput.value = await resolveDeviceId();
                        form.submit();
                    }
                });
            });
        }

        const root = document.getElementById('spokes-login-root');
        if (!root) return;

        const returnUrl = root.dataset.returnUrl || '/';
        const inviteToken = root.dataset.inviteToken || '';
        const localTurnstileActive = root.dataset.localTurnstile === '1';
        const urlParams = new URLSearchParams(window.location.search);
        const noAuto = urlParams.get('no_auto') === '1';
        const hasError = urlParams.get('sso_error') === '1' || !!urlParams.get('auth_error');

        // Re-apply token state if Turnstile already solved before DOMContentLoaded fired
        if (localTurnstileActive && latestTurnstileToken) {
            applyTurnstileState(latestTurnstileToken, 'ready');
        }

        // Reset Turnstile (or reload a consumed Turnstile-pass page) on bfcache back-navigation
        // so a spent single-use token or pass is never resubmitted
        window.addEventListener('pageshow', function (ev) {
            if (!ev.persisted) return;
            if (localTurnstileActive) {
                applyTurnstileState('', 'checking');
                try {
                    if (window.turnstile && typeof window.turnstile.reset === 'function') {
                        window.turnstile.reset();
                    }
                } catch (e) { }
            } else if (root.dataset.turnstilePass === '1') {
                window.location.reload();
            }
        });

        // 1. Mobile silent session recovery (same behavior as previous /mobile-login)
        if (isCapacitorNative() && !noAuto && !hasError) {
            try {
                let attempts = 0;
                while (!window.spokesAuth?.refreshSessionAsync && attempts < 10) {
                    await new Promise(function (r) { setTimeout(r, 50); });
                    attempts++;
                }
                if (window.spokesAuth?.refreshSessionAsync) {
                    const refreshed = await window.spokesAuth.refreshSessionAsync();
                    if (refreshed) {
                        window.location.replace(returnUrl || '/');
                        return;
                    }
                }
            } catch (e) {
                console.warn('[Login] Silent mobile session refresh failed:', e);
            }
        }

        // 2. Primary OIDC / Casdoor form handler (desktop device ID + Local Turnstile + native mobile SsoAuth PKCE)
        const primaryForms = document.querySelectorAll('.spokes-primary-oidc-form');
        primaryForms.forEach(function (form) {
            let submitting = false;
            window.addEventListener('pageshow', function () { submitting = false; });

            form.addEventListener('submit', async function (ev) {
                const turnstileInput = form.querySelector('input[name="cf-turnstile-response"]');
                if (turnstileInput && !turnstileInput.value && latestTurnstileToken) {
                    turnstileInput.value = latestTurnstileToken;
                }
                const effectiveToken = turnstileInput ? turnstileInput.value : latestTurnstileToken;
                if (localTurnstileActive && !effectiveToken) {
                    ev.preventDefault();
                    return;
                }

                if (isCapacitorNative() && typeof window.openSsoAuth === 'function') {
                    ev.preventDefault();
                    const devId = await resolveDeviceId();
                    let url = '/sso/login?deviceId=' + encodeURIComponent(devId) + '&returnUrl=' + encodeURIComponent(returnUrl);
                    if (inviteToken) {
                        url += '&inviteToken=' + encodeURIComponent(inviteToken);
                    }
                    window.openSsoAuth(url, { returnUrl: returnUrl, turnstileToken: effectiveToken, inviteToken: inviteToken });
                    return;
                }

                const deviceInput = form.querySelector('input[name="deviceId"]');
                if (!deviceInput || submitting || deviceInput.value) return;

                if (window.pushNotifications && typeof window.pushNotifications.getDeviceId === 'function') {
                    ev.preventDefault();
                    submitting = true;
                    deviceInput.value = await resolveDeviceId();
                    form.submit();
                }
            });
        });

        // 2b. Access code unlock form (ensure Turnstile token is populated before submit)
        const unlockForm = document.getElementById('spokes-unlock-code-form');
        if (unlockForm) {
            unlockForm.addEventListener('submit', function (ev) {
                const turnstileInput = unlockForm.querySelector('input[name="cf-turnstile-response"]');
                if (turnstileInput && !turnstileInput.value && latestTurnstileToken) {
                    turnstileInput.value = latestTurnstileToken;
                }
                const effectiveToken = turnstileInput ? turnstileInput.value : latestTurnstileToken;
                if (localTurnstileActive && !effectiveToken) {
                    ev.preventDefault();
                }
            });
        }

        // 3. Relayed Social Provider forms (native mobile SsoAuth, Desktop RFC 8252 system browser, and web form POST)
        const desktopBanner = document.getElementById('spokes-desktop-auth-banner');
        const desktopCancelBtn = document.getElementById('spokes-desktop-auth-cancel');
        let activeDesktopAuthSessionId = null;

        function setDesktopAuthPending(isPending) {
            if (desktopBanner) {
                desktopBanner.style.display = isPending ? 'flex' : 'none';
            }
            document.querySelectorAll('.spokes-social-start-form button[type="submit"]').forEach(function (btn) {
                btn.disabled = isPending || (localTurnstileActive && !latestTurnstileToken);
            });
        }

        if (desktopCancelBtn) {
            desktopCancelBtn.addEventListener('click', function () {
                const sessionToCancel = activeDesktopAuthSessionId;
                activeDesktopAuthSessionId = null;
                setDesktopAuthPending(false);
                const extAuth = getDesktopExternalAuth();
                if (extAuth && typeof extAuth.cancelSession === 'function') {
                    Promise.resolve(extAuth.cancelSession(sessionToCancel || undefined)).catch(function () { });
                }
            });
        }

        document.querySelectorAll('.spokes-social-start-form').forEach(function (form) {
            let submitting = false;
            window.addEventListener('pageshow', function () {
                submitting = false;
                setDesktopAuthPending(false);
            });

            form.addEventListener('submit', async function (ev) {
                const provider = form.dataset.provider || '';
                const returningFlag = form.querySelector('input[name="returningMember"]')?.value === '1';
                const turnstileInput = form.querySelector('input[name="cf-turnstile-response"]');
                if (turnstileInput && !turnstileInput.value && latestTurnstileToken) {
                    turnstileInput.value = latestTurnstileToken;
                }
                const effectiveToken = turnstileInput ? turnstileInput.value : latestTurnstileToken;
                if (localTurnstileActive && !effectiveToken) {
                    ev.preventDefault();
                    return;
                }

                if (isCapacitorNative() && typeof window.openSocialRelayAuth === 'function') {
                    ev.preventDefault();
                    const formInviteToken = form.querySelector('input[name="inviteToken"]')?.value || inviteToken;
                    await window.openSocialRelayAuth(provider, {
                        returnUrl: returnUrl,
                        returningMember: returningFlag,
                        turnstileToken: effectiveToken,
                        inviteToken: formInviteToken
                    });
                    return;
                }

                if (hasDesktopExternalAuth() && typeof window.openSocialRelayAuth === 'function') {
                    ev.preventDefault();
                    const formInviteToken = form.querySelector('input[name="inviteToken"]')?.value || inviteToken;
                    setDesktopAuthPending(true);
                    try {
                        const res = await window.openSocialRelayAuth(provider, {
                            returnUrl: returnUrl,
                            returningMember: returningFlag,
                            turnstileToken: effectiveToken,
                            inviteToken: formInviteToken,
                            onSessionStarted: function (sessionId) {
                                activeDesktopAuthSessionId = sessionId;
                            }
                        });
                        if (res && res.cancelled) {
                            activeDesktopAuthSessionId = null;
                            setDesktopAuthPending(false);
                        }
                    } catch (e) {
                        activeDesktopAuthSessionId = null;
                        setDesktopAuthPending(false);
                    }
                    return;
                }

                const deviceInput = form.querySelector('input[name="deviceId"]');
                if (deviceInput && !deviceInput.value && !submitting &&
                    window.pushNotifications && typeof window.pushNotifications.getDeviceId === 'function') {
                    ev.preventDefault();
                    submitting = true;
                    deviceInput.value = await resolveDeviceId();
                    form.submit();
                }
            });
        });

        // 4. Returning-member bypass toggle on gated servers
        const toggleBtn = document.getElementById('spokes-returning-toggle');
        const returningPanel = document.getElementById('spokes-returning-panel');
        if (toggleBtn && returningPanel) {
            toggleBtn.addEventListener('click', function () {
                const isHidden = returningPanel.style.display === 'none' || !returningPanel.style.display;
                returningPanel.style.display = isHidden ? 'block' : 'none';
                toggleBtn.setAttribute('aria-expanded', isHidden ? 'true' : 'false');
            });
        }

        // 5. iOS Safari copy-on-tap helper for App Store / Universal Link install handoff
        document.querySelectorAll('[data-copy-on-tap]').forEach(function (el) {
            if (!el.dataset.copyOnTap) return;
            el.addEventListener('click', function () {
                try {
                    if (navigator.clipboard && navigator.clipboard.writeText) {
                        Promise.resolve(navigator.clipboard.writeText(el.dataset.copyOnTap)).catch(function () { });
                    }
                } catch (e) { }
            });
        });

        // 6. Compact join-code copy button on mobile invite card
        const copyCodeBtn = document.getElementById('spokes-copy-invite-code-btn');
        if (copyCodeBtn && copyCodeBtn.dataset.code) {
            copyCodeBtn.addEventListener('click', function () {
                try {
                    if (navigator.clipboard && navigator.clipboard.writeText) {
                        Promise.resolve(navigator.clipboard.writeText(copyCodeBtn.dataset.code)).catch(function () { });
                    }
                } catch (e) { }
                const copyLabel = copyCodeBtn.dataset.copyLabel || 'Copy Code';
                const copiedLabel = copyCodeBtn.dataset.copiedLabel || 'Copied!';
                copyCodeBtn.textContent = copiedLabel;
                setTimeout(function () { copyCodeBtn.textContent = copyLabel; }, 1800);
            });
        }

        // 7. Mobile browser switch: collapse app-download block so web sign-in sits cleanly at the top
        const handoffSection = document.getElementById('spokes-mobile-handoff-section');
        const webSignInToggle = document.getElementById('spokes-mobile-web-signin-toggle');
        const webSignInSection = document.getElementById('spokes-web-signin-section');
        const backToAppBtn = document.getElementById('spokes-mobile-back-to-app-btn');
        if (webSignInToggle && webSignInSection) {
            webSignInToggle.addEventListener('click', function () {
                if (handoffSection) handoffSection.style.display = 'none';
                webSignInSection.style.display = 'block';
                webSignInToggle.setAttribute('aria-expanded', 'true');
            });
        }
        if (backToAppBtn && webSignInSection && handoffSection) {
            backToAppBtn.addEventListener('click', function () {
                webSignInSection.style.display = 'none';
                handoffSection.style.display = 'block';
                if (webSignInToggle) webSignInToggle.setAttribute('aria-expanded', 'false');
            });
        }

        // 8. Desktop "Joining on your phone? Scan QR code" expander
        const qrToggle = document.getElementById('spokes-desktop-qr-toggle');
        const qrPanel = document.getElementById('spokes-desktop-qr-panel');
        if (qrToggle && qrPanel) {
            qrToggle.addEventListener('click', function () {
                const isHidden = qrPanel.style.display === 'none' || !qrPanel.style.display;
                qrPanel.style.display = isHidden ? 'flex' : 'none';
                qrToggle.setAttribute('aria-expanded', isHidden ? 'true' : 'false');
            });
        }
    });
})();

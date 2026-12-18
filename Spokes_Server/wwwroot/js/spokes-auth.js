/**
 * Shared authentication helper for Spokes API calls.
 * Centralizes mobile Bearer token injection so it's defined once.
 */
window.spokesAuth = window.spokesAuth || {};

window.spokesAuth._getOriginPrefAsync = async function(Prefs, baseKey, currentOrigin) {
    if (!Prefs || !baseKey || !currentOrigin) {
        return null;
    }
    const scopedKey = baseKey + '::' + currentOrigin;
    const res = await Prefs.get({ key: scopedKey });
    if (res && res.value) {
        return res.value;
    }
    return null;
};

/**
 * Build request headers with mobile auth if running in Capacitor.
 * @param {Object} [extraHeaders] - Additional headers to merge
 *        e.g. { 'Content-Type': 'application/json' }
 * @param {string} [targetHostname] - Optional target hostname, used when fetching cross-origin APIs.
 * @returns {Promise<Object>} Headers object ready for fetch()
 */
window.spokesAuth.getHeaders = async function(extraHeaders, targetHostname) {
    var hdrs = Object.assign({}, extraHeaders || {});
    if (typeof window.isCapacitorNative === 'function' ? window.isCapacitorNative() : Boolean(window.Capacitor?.isNativePlatform?.())) {
        const currentOrigin = window.spokesAuth.getCanonicalOrigin();
        if (!currentOrigin) {
            return hdrs;
        }
        if (targetHostname !== undefined && targetHostname !== null && String(targetHostname).trim() !== '') {
            const targetOrigin = window.spokesAuth.getCanonicalOrigin(targetHostname);
            if (!targetOrigin || targetOrigin !== currentOrigin) {
                return hdrs;
            }
        }
        hdrs['X-Spokes-Client'] = 'mobile';
        try {
            const Prefs = window.Capacitor?.Plugins?.Preferences;
            if (!Prefs) {
                return hdrs;
            }
            const [refreshToken, deviceId] = await Promise.all([
                window.spokesAuth._getOriginPrefAsync(Prefs, 'spokes_refresh', currentOrigin),
                window.spokesAuth._getOriginPrefAsync(Prefs, 'spokes_device_id', currentOrigin)
            ]);
            if (refreshToken) {
                hdrs['Authorization'] = 'Bearer ' + refreshToken;
            }
            if (deviceId) {
                hdrs['X-Device-Id'] = deviceId;
            }
        } catch (e) {
            console.warn('[SpokesAuth] Failed to read mobile auth token:', e);
        }
    }
    return hdrs;
};

/**
 * Polls /spokesapi/auth/current-session?strict=1 to verify WKWebView has attached the session cookie.
 * @param {number} [maxRetries=20]
 * @param {number} [intervalMs=100]
 * @returns {Promise<boolean>}
 */
window.spokesAuth.waitForCookieSyncAsync = async function(maxRetries, intervalMs) {
    var retries = maxRetries || 20;
    var interval = intervalMs || 100;
    for (var i = 0; i < retries; i++) {
        try {
            var r = await fetch('/spokesapi/auth/current-session?strict=1', { cache: 'no-store' });
            if (r.ok) {
                var text = await r.text();
                if (text.includes('active') || text.includes('sessionId')) {
                    return true;
                }
            }
        } catch (e) {}
        await new Promise(function(res) { setTimeout(res, interval); });
    }
    return false;
};

/**
 * Get the raw refresh token for native HTTP requests (uploads, downloads).
 * Native plugins (OkHttp/URLSession) can't access Capacitor Preferences directly,
 * so JS reads the token and passes it to the native call.
 * @returns {Promise<string|null>} The raw refresh token, or null on desktop/if not stored.
 */
window.spokesAuth.getCanonicalOrigin = function(urlOrHost) {
    try {
        if (urlOrHost === undefined || urlOrHost === null || String(urlOrHost).trim() === '') {
            const current = new URL(window.location.href);
            if (current.protocol === 'http:' || current.protocol === 'https:') {
                return current.origin.toLowerCase();
            }
            return '';
        }
        const raw = String(urlOrHost).trim();
        let parsed;
        if (/^[a-zA-Z][a-zA-Z0-9+.-]*:\/\//.test(raw)) {
            parsed = new URL(raw);
        } else {
            const scheme = (window.location && (window.location.protocol === 'http:' || window.location.protocol === 'https:'))
                ? window.location.protocol
                : 'https:';
            parsed = new URL(scheme + '//' + raw);
        }
        if (parsed.protocol === 'http:' || parsed.protocol === 'https:') {
            return parsed.origin.toLowerCase();
        }
    } catch (e) {}
    return '';
};

window.spokesAuth.setRefreshToken = async function(token, targetOrigin) {
    if (!window.Capacitor?.Plugins?.Preferences) return false;
    const currentOrigin = window.spokesAuth.getCanonicalOrigin();
    const resolvedOrigin = targetOrigin ? window.spokesAuth.getCanonicalOrigin(targetOrigin) : currentOrigin;
    if (!resolvedOrigin) return false;
    if (currentOrigin && resolvedOrigin !== currentOrigin) {
        return false;
    }
    const key = 'spokes_refresh::' + resolvedOrigin;
    if (!token) {
        await window.Capacitor.Plugins.Preferences.remove({ key });
        if (window.location && window.location.hostname) {
            await window.Capacitor.Plugins.Preferences.remove({ key: 'spokes_refresh_' + window.location.hostname }).catch(() => {});
        }
        // Intentionally preserve the unscoped legacy global 'spokes_refresh' key:
        // _getOriginPrefAsync never reads it, and older multi-server mobile builds without
        // OriginPreferencesPlugin share Preferences across servers.
    } else {
        await window.Capacitor.Plugins.Preferences.set({ key, value: token });
    }
    return true;
};

window.spokesAuth.getRefreshToken = async function() {
    if (!window.Capacitor?.isNativePlatform?.()) return null;
    try {
        const Prefs = window.Capacitor.Plugins.Preferences;
        const currentOrigin = window.spokesAuth.getCanonicalOrigin();
        if (!Prefs || !currentOrigin) return null;

        return await window.spokesAuth._getOriginPrefAsync(Prefs, 'spokes_refresh', currentOrigin);
    } catch (e) {
        console.warn('[SpokesAuth] Failed to read refresh token:', e);
        return null;
    }
};

/**
 * Resolve the stable mobile device ID for the current origin.
 * Tries pushNotifications.getDeviceId(), then falls back to origin-scoped Preferences.
 * Generates and persists a new UUID only when options.createIfMissing === true.
 * @param {{ createIfMissing?: boolean }} [options]
 * @returns {Promise<string>}
 */
window.spokesAuth.resolveMobileDeviceIdAsync = async function(options) {
    const createIfMissing = Boolean(options && options.createIfMissing === true);
    let deviceId = '';
    try {
        if (window.pushNotifications && typeof window.pushNotifications.getDeviceId === 'function') {
            deviceId = (await window.pushNotifications.getDeviceId()) || '';
        }
    } catch (e) {}

    if (!deviceId) {
        const origin = window.spokesAuth.getCanonicalOrigin();
        const Prefs = window.Capacitor && window.Capacitor.Plugins && window.Capacitor.Plugins.Preferences;
        if (origin && Prefs) {
            const devPrefKey = 'spokes_device_id::' + origin;
            try {
                const existing = await Prefs.get({ key: devPrefKey });
                deviceId = (existing && existing.value) || '';
            } catch (e) {}
            if (!deviceId && createIfMissing) {
                deviceId = (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function')
                    ? crypto.randomUUID()
                    : (Date.now().toString(36) + Math.random().toString(36).slice(2));
                try { await Prefs.set({ key: devPrefKey, value: deviceId }); } catch (e) {}
            }
        }
    }

    return deviceId || '';
};

/**
 * Generate a random PKCE Code Verifier.
 * @returns {string} 43-128 character base64url encoded random string
 */
window.spokesAuth.generateCodeVerifier = function() {
    const array = new Uint8Array(32);
    window.crypto.getRandomValues(array);
    let base64 = btoa(String.fromCharCode.apply(null, array));
    return base64.replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
};


/**
 * Generate a PKCE Code Challenge from a Verifier.
 * @param {string} verifier 
 * @returns {Promise<string>} base64url encoded SHA-256 hash
 */
window.spokesAuth.generateCodeChallenge = async function(verifier) {
    const encoder = new TextEncoder();
    const data = encoder.encode(verifier);
    const digest = await window.crypto.subtle.digest('SHA-256', data);
    let base64 = btoa(String.fromCharCode.apply(null, new Uint8Array(digest)));
    return base64.replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
};

/**
 * Refresh the session using the stored refresh token.
 * Enforces bounded timeouts on Capacitor Preferences and fetch() so post-sleep
 * network/bridge stalls can never leave _refreshPromise permanently pending.
 * @returns {Promise<boolean>} True if successfully refreshed.
 */
window.spokesAuth.refreshSessionAsync = async function() {
    if (!window.Capacitor || !window.Capacitor.Plugins || !window.Capacitor.Plugins.Preferences) {
        return false;
    }

    if (window.spokesAuth._refreshPromise) {
        return window.spokesAuth._refreshPromise;
    }

    const PREFS_TIMEOUT_MS = 3000;
    const REFRESH_FETCH_TIMEOUT_MS = 10000;
    const withTimeout = (promise, ms, fallbackValue) => {
        let timerId = null;
        return Promise.race([
            Promise.resolve(promise).catch(() => fallbackValue),
            new Promise(resolve => {
                timerId = setTimeout(() => resolve(fallbackValue), ms);
            })
        ]).finally(() => {
            if (timerId) clearTimeout(timerId);
        });
    };

    window.spokesAuth._refreshPromise = (async () => {
        try {
            const Prefs = window.Capacitor.Plugins.Preferences;
            const currentOrigin = window.spokesAuth.getCanonicalOrigin();
            if (!currentOrigin) {
                return false;
            }
            const deviceIdKey = 'spokes_device_id::' + currentOrigin;
            const [refreshToken, initialDeviceId] = await Promise.all([
                withTimeout(window.spokesAuth._getOriginPrefAsync(Prefs, 'spokes_refresh', currentOrigin), PREFS_TIMEOUT_MS, null),
                withTimeout(window.spokesAuth._getOriginPrefAsync(Prefs, 'spokes_device_id', currentOrigin), PREFS_TIMEOUT_MS, null)
            ]);

            if (!refreshToken) {
                return false;
            }

            // Fall back to pushNotifications.getDeviceId() if Preferences device ID is missing
            let deviceId = initialDeviceId || '';
            if (!deviceId || deviceId.startsWith('dev_')) {
                try {
                    if (window.pushNotifications && window.pushNotifications.getDeviceId) {
                        deviceId = await withTimeout(window.pushNotifications.getDeviceId(), PREFS_TIMEOUT_MS, '');
                    }
                } catch(e) {}
            }
            if (!deviceId || deviceId.startsWith('dev_')) {
                try {
                    deviceId = localStorage.getItem('spokes_device_id') || '';
                } catch(e) {}
            }
            if (!deviceId || deviceId.startsWith('dev_')) {
                try {
                    deviceId = crypto.randomUUID ? crypto.randomUUID() : (Math.random().toString(36).substring(2, 15) + Math.random().toString(36).substring(2, 15));
                    Prefs.set({ key: deviceIdKey, value: deviceId }).catch(()=>{});
                    localStorage.setItem('spokes_device_id', deviceId);
                } catch(e) {}
            }
            if (!deviceId) {
                console.warn('[spokesAuth] Device ID not ready; deferring session refresh.');
                return false;
            }

            const isNative = typeof window.isCapacitorNative === 'function' ? window.isCapacitorNative() : Boolean(window.Capacitor?.isNativePlatform?.());

            // A single fetch() is enough: with CapacitorHttp's fetch patch disabled, fetch, navigation
            // and the Blazor WebSocket all share the WebView cookie store, and the session cookie value
            // is stable (server-side ticket store), so no native-jar priming or iframe sync is needed.
            const controller = typeof AbortController === 'function' ? new AbortController() : null;
            const fetchTimer = controller ? setTimeout(() => { try { controller.abort(); } catch (e) {} }, REFRESH_FETCH_TIMEOUT_MS) : null;
            let r;
            try {
                const fetchOpts = {
                    method: 'POST',
                    headers: {
                        'Content-Type': 'application/json',
                        'X-Spokes-Client': isNative ? 'mobile' : 'web'
                    },
                    body: JSON.stringify({
                        refreshToken: refreshToken,
                        deviceId: deviceId
                    }),
                    cache: 'no-store'
                };
                if (controller) {
                    fetchOpts.signal = controller.signal;
                }
                r = await fetch('/spokesapi/auth/refresh', fetchOpts);
            } finally {
                if (fetchTimer) clearTimeout(fetchTimer);
            }

            if (r.ok) {
                try {
                    const data = await r.json();
                    if (window.__spokesSession) {
                        window.__spokesSession.authenticated = true;
                        if (data && data.expiresInSeconds) {
                            // Read by the resume logic in spokes-boot.js to decide whether a refresh is needed before reconnecting.
                            window.__spokesSession.expiresAt = Date.now() + (data.expiresInSeconds * 1000);
                        }
                        if (data && typeof data.userScope === 'string' && data.userScope.length > 0) {
                            window.__spokesSession.userScope = data.userScope;
                        }
                        if (data && typeof data.hasVaultKey === 'boolean') {
                            window.__spokesSession.hasVaultKey = data.hasVaultKey;
                        }
                    }
                    if (window.spokesMediaLoader && typeof window.spokesMediaLoader.reconcileSession === 'function') {
                        window.spokesMediaLoader.reconcileSession();
                    }
                } catch (jsonErr) {
                    console.warn('[spokesAuth] Failed to parse refresh response:', jsonErr);
                }
                return true;
            } else {
                // Only wipe the token if the server explicitly rejected credentials as unauthorized
                if (r.status === 401) {
                    const scopedRefreshKey = 'spokes_refresh::' + currentOrigin;
                    try { await Prefs.remove({ key: scopedRefreshKey }); } catch(e) {}
                    if (window.location && window.location.hostname) {
                        try { await Prefs.remove({ key: 'spokes_refresh_' + window.location.hostname }); } catch(e) {}
                    }
                    try { await Prefs.remove({ key: 'spokes_refresh' }); } catch(e) {}
                } else {
                    console.warn('[spokesAuth] Server returned transient or request error during refresh:', r.status);
                }
                return false;
            }
        } catch (e) {
            console.warn('[spokesAuth] Preferences-based session refresh failed:', e);
            return false;
        } finally {
            window.spokesAuth._refreshPromise = null;
        }
    })();

    return window.spokesAuth._refreshPromise;
};

/**
 * Validate a return URL to prevent Open Redirect and malicious scheme attacks.
 * Mirrors Spokes_Server.Core.Security.RedirectHelper.
 * @param {string|null} returnUrl
 * @param {string} [fallbackUrl='/']
 * @returns {string} Safe local URL
 */
window.spokesAuth.getSafeRedirectUrl = function(returnUrl, fallbackUrl) {
    var fallback = fallbackUrl || '/';
    if (!returnUrl || typeof returnUrl !== 'string') return fallback;
    
    // Explicitly reject protocol-relative URLs
    if (returnUrl.trim().startsWith('//') || returnUrl.trim().startsWith('/\\')) return fallback;

    try {
        var parsed = new URL(returnUrl, window.location.origin);
        var isSafeScheme = parsed.protocol === 'https:' || parsed.protocol === 'http:';
        var isSameOrigin = parsed.origin === window.location.origin;
        
        if (isSafeScheme && isSameOrigin) {
            // Prevent redirecting back to login routes
            const lowerPath = parsed.pathname.toLowerCase();
            if (lowerPath.startsWith('/mobile-login') || lowerPath.startsWith('/sso/login') || lowerPath.startsWith('/session-expired') || lowerPath.startsWith('/authentication/')) {
                return fallback;
            }
            return parsed.pathname + parsed.search + parsed.hash;
        }
    } catch (e) {}
    return fallback;
};

window.spokesAuth.isCapacitorNative = function() {
    return Boolean(window.Capacitor && window.Capacitor.isNativePlatform && window.Capacitor.isNativePlatform());
};

const AUTO_LOGIN_LOOP_KEY = 'spokes_auto_login_attempts';
const AUTO_LOGIN_LOOP_WINDOW_MS = 15000;
const AUTO_LOGIN_LOOP_MAX_ATTEMPTS = 2;

window.spokesAuth.clearAutoLoginLoopState = function() {
    try {
        sessionStorage.removeItem(AUTO_LOGIN_LOOP_KEY);
    } catch (e) {}
};

/**
 * Resolves the canonical navigation target when an interactive Blazor circuit renders
 * <RedirectToLogin /> as unauthenticated. Deterministically catches HTTP-on-HTTPS mismatches,
 * reverse-proxy WebSocket cookie drops (HTTP authenticated, /_blazor unauthenticated), and
 * rapid redirect loops (via sessionStorage so it still breaks loops when cookies are blocked).
 *
 * @param {string|null} rawReturnUrl
 * @param {string|null} deviceId
 * @param {{ now?: number, protocol?: string }} [options]
 * @returns {string} Relative redirect target URL
 */
window.spokesAuth.resolveUnauthenticatedRedirectTarget = function(rawReturnUrl, deviceId, options) {
    var safeReturnUrl = window.spokesAuth.getSafeRedirectUrl(rawReturnUrl, '/');
    var buildRecoveryUrl = function(reason) {
        var params = [];
        if (reason && reason !== 'session_expired') {
            params.push('reason=' + encodeURIComponent(reason));
        }
        if (safeReturnUrl && safeReturnUrl !== '/') {
            params.push('returnUrl=' + encodeURIComponent(safeReturnUrl));
        }
        return '/session-expired' + (params.length > 0 ? '?' + params.join('&') : '');
    };

    var session = window.__spokesSession || {};
    var bootSession = (window.__spokesBootConfig && window.__spokesBootConfig.session) || {};
    var httpsRequiredMismatch = Boolean(session.httpsRequiredMismatch || bootSession.httpsRequiredMismatch);
    var isHttpAuthenticated = Boolean(session.authenticated || bootSession.authenticated);
    var protocol = (options && typeof options.protocol === 'string')
        ? options.protocol
        : (window.location ? window.location.protocol : '');

    if (httpsRequiredMismatch && protocol === 'http:') {
        window.spokesAuth.clearAutoLoginLoopState();
        console.warn('[SSO] Plain HTTP detected against HTTPS-configured server; routing to diagnostic page.');
        return buildRecoveryUrl('http_required');
    }

    if (isHttpAuthenticated) {
        window.spokesAuth.clearAutoLoginLoopState();
        console.warn('[SSO] HTTP page request was authenticated, but /_blazor circuit was unauthenticated; routing to diagnostic page.');
        return buildRecoveryUrl('ws_auth_missing');
    }

    var now = (options && typeof options.now === 'number') ? options.now : Date.now();
    try {
        var rawState = sessionStorage.getItem(AUTO_LOGIN_LOOP_KEY);
        var state = rawState ? JSON.parse(rawState) : null;
        if (state && typeof state.count === 'number' && typeof state.firstAt === 'number' &&
            (now - state.firstAt) >= 0 && (now - state.firstAt) < AUTO_LOGIN_LOOP_WINDOW_MS) {
            if (state.count >= AUTO_LOGIN_LOOP_MAX_ATTEMPTS) {
                window.spokesAuth.clearAutoLoginLoopState();
                console.warn('[SSO] Rapid auto-login redirect loop detected; routing to diagnostic page.');
                return buildRecoveryUrl('cookie_loop');
            }
            sessionStorage.setItem(AUTO_LOGIN_LOOP_KEY, JSON.stringify({
                count: state.count + 1,
                firstAt: state.firstAt
            }));
        } else {
            sessionStorage.setItem(AUTO_LOGIN_LOOP_KEY, JSON.stringify({
                count: 1,
                firstAt: now
            }));
        }
    } catch (e) {}

    return '/sso/login/auto?deviceId=' + encodeURIComponent(deviceId || '') + '&returnUrl=' + encodeURIComponent(safeReturnUrl);
};

window.spokesAuth.completeDemoAccountDeletionLogout = function(isCapacitor) {
    document.cookie = 'Spokes_Session_v3=; Max-Age=0; path=/';
    document.cookie = 'Spokes_Refresh=; Max-Age=0; path=/';
    var suffix = isCapacitor ? '&client=mobile' : '';
    window.location.href = '/sso/login?admin_login=1' + suffix;
};

window.spokesAuth.submitDeleteAccountLogoutForm = function(isCapacitor) {
    var form = document.getElementById('delete-account-logout-form');
    if (form) {
        if (isCapacitor) {
            var clientInput = document.getElementById('delete-account-client-input');
            if (clientInput) {
                clientInput.value = 'mobile';
            }
        }
        form.submit();
    }
};

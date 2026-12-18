// spokes-vault.js
// Static JS functions for Capacitor and web vault key persistence.
// Centralizes reading/writing the encrypted chat password and calling /spokesapi/vault/* endpoints.

window.spokesVault = {

    _getCurrentOrigin: function () {
        if (window.spokesAuth && typeof window.spokesAuth.getCanonicalOrigin === 'function') {
            return window.spokesAuth.getCanonicalOrigin();
        }
        try {
            const parsed = new URL(window.location.href);
            if (parsed.protocol === 'http:' || parsed.protocol === 'https:') {
                return parsed.origin.toLowerCase();
            }
        } catch (e) {}
        return '';
    },

    /**
     * Reads the stored encrypted vault key from Capacitor Preferences.
     * Returns { key: string } if found, or null if not available.
     * On web, returns null (vault key comes from HttpOnly cookie, handled server-side).
     */
    getStoredVaultKey: async function () {
        if (window.Capacitor?.Plugins?.Preferences) {
            try {
                const currentOrigin = this._getCurrentOrigin();
                if (!currentOrigin) return null;
                const prefs = window.Capacitor.Plugins.Preferences;
                const value = (await prefs.get({ key: 'chat_vault_key::' + currentOrigin }))?.value;

                if (value) {
                    return { key: value };
                }
            } catch (e) {
                console.warn('[Vault] Failed to read from Preferences:', e);
            }
            return null;
        }
        // Web: vault key comes from HttpOnly cookie, handled server-side via TryInitializeFromVaultCookie.
        return null;
    },

    /**
     * Stores the encrypted vault key to Capacitor Preferences.
     * Only operates on native mobile platforms.
     * @param {string} encryptedKey - The Data Protection-encrypted vault password.
     * @returns {Promise<boolean>} True only after Preferences.set resolves cleanly.
     */
    storeVaultKey: async function (encryptedKey) {
        if (!encryptedKey || !window.Capacitor?.Plugins?.Preferences) {
            return false;
        }
        const currentOrigin = this._getCurrentOrigin();
        if (!currentOrigin) {
            return false;
        }
        try {
            const key = 'chat_vault_key::' + currentOrigin;
            await window.Capacitor.Plugins.Preferences.set({ key, value: encryptedKey });
            return true;
        } catch (e) {
            console.warn('[Vault] Failed to persist vault key to Preferences:', e);
            return false;
        }
    },

    /**
     * Clears all stored vault keys (origin-scoped and legacy fallbacks) from Capacitor Preferences
     * for the current origin so _getOriginPrefAsync cannot resurrect stale fallback entries.
     */
    clearStoredVaultKey: async function () {
        if (window.spokesMediaLoader && typeof window.spokesMediaLoader.clearEncryptedCache === 'function') {
            try { await window.spokesMediaLoader.clearEncryptedCache(); } catch (e) {}
        }
        if (window.Capacitor?.isNativePlatform?.() && window.Capacitor?.Plugins?.Preferences) {
            const prefs = window.Capacitor.Plugins.Preferences;
            const currentOrigin = this._getCurrentOrigin();
            const keysToRemove = [];
            if (currentOrigin) {
                keysToRemove.push('chat_vault_key::' + currentOrigin);
            }
            if (window.location && window.location.hostname) {
                keysToRemove.push('chat_vault_key_' + window.location.hostname);
            }
            keysToRemove.push('chat_vault_key');

            for (const key of keysToRemove) {
                try {
                    await prefs.remove({ key });
                } catch (e) {
                    console.warn('[Vault] Failed to remove vault key from Preferences:', key, e);
                }
            }
        }
    },

    _postVaultSession: async function (url, { baseHeaders, fetchOptions, logLabel, markMediaPersisted = false }) {
        try {
            const headers = window.spokesAuth?.getHeaders
                ? await window.spokesAuth.getHeaders(baseHeaders)
                : (baseHeaders || {});
            const response = await fetch(url, {
                method: 'POST',
                headers: headers,
                ...fetchOptions
            });
            if (!response.ok) {
                return { success: false };
            }
            const data = await response.json();
            if (data && data.vaultKey) {
                await this.storeVaultKey(data.vaultKey);
            }
            if (markMediaPersisted && data && data.success !== false) {
                if (window.spokesMediaLoader && typeof window.spokesMediaLoader.setVaultPersisted === 'function') {
                    window.spokesMediaLoader.setVaultPersisted(true);
                }
                if (typeof window.dispatchEvent === 'function' && typeof CustomEvent === 'function') {
                    try {
                        window.dispatchEvent(new CustomEvent('spokes:vault-unlocked'));
                    } catch (e) {}
                }
            }
            return data;
        } catch (e) {
            console.warn(`[Vault] ${logLabel} failed:`, e);
            return { success: false };
        }
    },

    /**
     * Authenticates with /spokesapi/vault/login to set the HttpOnly cookie (on web),
     * mark DeviceSession.HasVaultCookie = true, and persist the encrypted key in
     * Capacitor Preferences (on native mobile).
     * @param {string} password - The user's vault password.
     * @returns {Promise<{success: boolean, vaultKey?: string}>}
     */
    login: async function (password) {
        return this._postVaultSession('/spokesapi/vault/login', {
            baseHeaders: { 'Content-Type': 'application/json' },
            fetchOptions: { body: JSON.stringify({ Password: password }) },
            logLabel: 'Login',
            markMediaPersisted: true
        });
    },

    /**
     * Silently renews (sliding expiry) or upgrades (v1 -> v2) an active vault session via
     * /spokesapi/vault/renew without exposing the plaintext password to JavaScript.
     * @returns {Promise<{success: boolean, vaultKey?: string}>}
     */
    renew: async function () {
        return this._postVaultSession('/spokesapi/vault/renew', {
            fetchOptions: { credentials: 'include', cache: 'no-store' },
            logLabel: 'Renewal'
        });
    },

    /**
     * Logs out of /spokesapi/vault/logout (deleting the HttpOnly cookie and clearing
     * DeviceSession.HasVaultCookie) and removes any stored Capacitor Preferences key.
     */
    logout: async function () {
        if (window.spokesMediaLoader && typeof window.spokesMediaLoader.clearEncryptedCache === 'function') {
            try { await window.spokesMediaLoader.clearEncryptedCache(); } catch (e) {}
        }
        try {
            const headers = window.spokesAuth?.getHeaders
                ? await window.spokesAuth.getHeaders()
                : {};
            await fetch('/spokesapi/vault/logout', {
                method: 'POST',
                headers: headers
            });
        } catch (e) {
            console.warn('[Vault] Logout request failed:', e);
        }
        await this.clearStoredVaultKey();
    },

    /**
     * Queries /spokesapi/vault/status for whether the current device has an active vault cookie.
     * @returns {Promise<{hasCookie: boolean}>}
     */
    getStatus: async function () {
        try {
            const headers = window.spokesAuth?.getHeaders
                ? await window.spokesAuth.getHeaders()
                : {};
            const response = await fetch('/spokesapi/vault/status', {
                credentials: 'include',
                cache: 'no-store',
                headers: headers
            });
            if (response.ok) {
                return await response.json();
            }
        } catch (e) {
            console.warn('[Vault] Status check failed:', e);
        }
        return { hasCookie: false };
    }
};

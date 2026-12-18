using System.Diagnostics;
using System.IO;
using System.Text;

namespace Spokes_Server.Tests.Core.Security;

/// <summary>
/// Executes the real browser/Capacitor JS helpers (spokes-auth.js, spokes-vault.js, push-notifications.js)
/// in Node.js to verify multi-server safe logout key cleanup and VAULT_VERIFICATION_REQUIRED auto-retry.
/// </summary>
public sealed class AuthAndPushVaultJsTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task AuthVaultAndPushJs_MultiServerLogoutSafety_AndVaultUnlockPushAutoRetry()
    {
        var serverRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Spokes_Server"));
        var authJs = Path.Combine(serverRoot, "wwwroot", "js", "spokes-auth.js");
        var vaultJs = Path.Combine(serverRoot, "wwwroot", "js", "spokes-vault.js");
        var pushJs = Path.Combine(serverRoot, "wwwroot", "js", "push-notifications.js");
        Assert.True(File.Exists(authJs), $"Missing {authJs}");
        Assert.True(File.Exists(vaultJs), $"Missing {vaultJs}");
        Assert.True(File.Exists(pushJs), $"Missing {pushJs}");

        var tempDir = Path.Combine(Path.GetTempPath(), $"spokes_auth_push_js_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        _tempDirs.Add(tempDir);

        var script = $$"""
            const assert = require('node:assert/strict');
            const fs = require('node:fs');
            const vm = require('node:vm');

            function createHarness() {
                const store = new Map([
                    ['spokes_refresh::https://alpha.example.test', 'tok-alpha'],
                    ['spokes_refresh_alpha.example.test', 'tok-host'],
                    ['spokes_refresh', 'tok-other-server-global']
                ]);
                const listeners = new Map();
                const dispatched = [];
                const fetchCalls = [];
                let subscribeAttempt = 0;

                const windowObj = {
                    location: { href: 'https://alpha.example.test/chat', origin: 'https://alpha.example.test', hostname: 'alpha.example.test', protocol: 'https:' },
                    navigator: { userAgent: 'Mozilla/5.0' },
                    Capacitor: {
                        isNativePlatform: () => true,
                        Plugins: {
                            Preferences: {
                                get: async ({ key }) => ({ value: store.has(key) ? store.get(key) : null }),
                                set: async ({ key, value }) => { store.set(key, value); },
                                remove: async ({ key }) => { store.delete(key); }
                            }
                        }
                    },
                    addEventListener: (type, fn) => {
                        if (!listeners.has(type)) listeners.set(type, []);
                        listeners.get(type).push(fn);
                    },
                    dispatchEvent: (ev) => {
                        dispatched.push(ev.type);
                        const fns = listeners.get(ev.type) || [];
                        for (const fn of fns) fn(ev);
                        return true;
                    }
                };

                const localStorageMap = new Map([['spokes_native_device_id', 'android-device-001']]);
                const context = vm.createContext({
                    window: windowObj,
                    self: windowObj,
                    navigator: windowObj.navigator,
                    location: windowObj.location,
                    URL,
                    crypto: require('node:crypto').webcrypto,
                    CustomEvent: class CustomEvent { constructor(type, init) { this.type = type; this.detail = init?.detail; } },
                    localStorage: {
                        getItem: k => localStorageMap.get(k) ?? null,
                        setItem: (k, v) => localStorageMap.set(k, String(v)),
                        removeItem: k => localStorageMap.delete(k)
                    },
                    sessionStorage: {
                        getItem: () => null,
                        setItem: () => {},
                        removeItem: () => {}
                    },
                    console: { log: () => {}, warn: () => {}, error: () => {} },
                    setTimeout,
                    clearTimeout,
                    fetch: async (url, opts) => {
                        fetchCalls.push({ url, opts });
                        if (url === '/spokesapi/push/subscribe') {
                            subscribeAttempt++;
                            if (subscribeAttempt === 1) {
                                return {
                                    ok: false,
                                    status: 403,
                                    redirected: false,
                                    url,
                                    headers: { get: () => 'application/json' },
                                    json: async () => ({ code: 'VAULT_VERIFICATION_REQUIRED', error: 'Vault verification required' })
                                };
                            }
                            return {
                                ok: true,
                                status: 200,
                                redirected: false,
                                url,
                                headers: { get: () => 'application/json' },
                                json: async () => ({ success: true })
                            };
                        }
                        if (url === '/spokesapi/vault/login') {
                            return {
                                ok: true,
                                status: 200,
                                json: async () => ({ success: true, vaultKey: 'vk-fresh-after-unlock' })
                            };
                        }
                        throw new Error('Unexpected fetch: ' + url);
                    }
                });

                vm.runInContext(fs.readFileSync({{System.Text.Json.JsonSerializer.Serialize(authJs)}}, 'utf8'), context);
                vm.runInContext(fs.readFileSync({{System.Text.Json.JsonSerializer.Serialize(vaultJs)}}, 'utf8'), context);
                vm.runInContext(fs.readFileSync({{System.Text.Json.JsonSerializer.Serialize(pushJs)}}, 'utf8'), context);

                return { windowObj, store, dispatched, fetchCalls };
            }

            (async () => {
                // 1. Logout removes origin-scoped and host-scoped refresh keys while preserving unscoped global spokes_refresh
                //    so older multi-server mobile builds without OriginPreferencesPlugin do not wipe other servers' tokens.
                const logout = createHarness();
                await logout.windowObj.spokesAuth.setRefreshToken(null);
                assert.equal(logout.store.has('spokes_refresh::https://alpha.example.test'), false);
                assert.equal(logout.store.has('spokes_refresh_alpha.example.test'), false);
                assert.equal(logout.store.get('spokes_refresh'), 'tok-other-server-global');

                // 2. 403 VAULT_VERIFICATION_REQUIRED queues pending sync & auto-retries after spokesVault.login()
                const retry = createHarness();
                const sub = { endpoint: 'fcm-token-1', subscriptionType: 'NativeRelay', publicKey: 'MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8A' };
                const firstOk = await retry.windowObj.pushNotifications.sendSubscriptionToServer(sub, 'Mobile', 'Phone');
                assert.equal(firstOk, false);
                assert.equal(retry.windowObj.pushNotifications.getLastSubscriptionError().code, 'VAULT_VERIFICATION_REQUIRED');
                assert.ok(retry.dispatched.includes('spokes:push-vault-verification-required'));
                assert.ok(retry.windowObj.pushNotifications._pendingVaultPushSync);

                const unlockRes = await retry.windowObj.spokesVault.login('test-vault-pass');
                assert.equal(unlockRes.success, true);
                await new Promise(r => setTimeout(r, 20));
                assert.ok(retry.dispatched.includes('spokes:vault-unlocked'));
                const subscribeCalls = retry.fetchCalls.filter(c => c.url === '/spokesapi/push/subscribe');
                assert.equal(subscribeCalls.length, 2, 'Expected automatic retry after vault unlock');
                assert.equal(subscribeCalls[1].opts.headers['X-Chat-Vault-Key'], 'vk-fresh-after-unlock');
                assert.equal(retry.windowObj.pushNotifications._pendingVaultPushSync, null);
            })().catch(err => {
                console.error(err);
                process.exit(1);
            });
            """;

        var runnerPath = Path.Combine(tempDir, "runner.cjs");
        await File.WriteAllTextAsync(runnerPath, script, Encoding.UTF8);

        var psi = new ProcessStartInfo("node", $"\"{runnerPath}\"")
        {
            WorkingDirectory = tempDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        using var proc = Process.Start(psi);
        Assert.NotNull(proc);
        var stdout = await proc!.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        Assert.True(proc.ExitCode == 0, $"Node JS test failed (exit {proc.ExitCode}).\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
    }
}

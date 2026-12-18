using Microsoft.AspNetCore.Http;
using Spokes_Server.Core.Security;
using Xunit;

namespace Spokes_Server.Tests.Core.Security;

public class MobileSsoHelperTests
{
    [Fact]
    public void CreateJsRedirectPage_ValidUrl_GeneratesHtmlWithExpectedScript()
    {
        // Arrange
        const string targetUrl = "https://spokes.company.com/dashboard";

        // Act
        var html = MobileSsoHelper.CreateJsRedirectPage(targetUrl);

        // Assert
        Assert.Contains($"window.location.replace('{targetUrl}');", html);
        Assert.DoesNotContain("mobile_auto_login_attempts", html);
    }

    [Fact]
    public void CreateJsRedirectPage_EscapesSpecialCharacters_Safely()
    {
        // Arrange
        const string targetUrl = "https://spokes.company.com/path?foo=1&bar='baz'\"qux\"";

        // Act
        var html = MobileSsoHelper.CreateJsRedirectPage(targetUrl);

        // Assert
        Assert.Contains($"window.location.replace('{targetUrl}');", html);
        Assert.DoesNotContain("mobile_auto_login_attempts", html);
    }

    [Fact]
    public void CreateMobileLogoutPage_ValidContextAndReqId_UsesSchemeAndHostFromContext()
    {
        // Arrange
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("spokes.company.com");
        var reqId = "req-456-test";

        // Act
        var html = MobileSsoHelper.CreateMobileLogoutPage(context, reqId);

        // Assert
        Assert.NotNull(html);
        Assert.Contains("data-spokes-mobile-mode='idp-logout'", html);
        Assert.Contains("data-spokes-logout-post-url='https://spokes.company.com/sso/mobile-logout-post?reqId=req-456-test'", html);
        Assert.Contains("data-spokes-post-logout-login-url='https://spokes.company.com/sso/login/auto?client=mobile'", html);
        Assert.Contains("/js/spokes-mobile-sso.js", html);
    }

    [Fact]
    public void CreateMobileLogoutPage_CustomPortAndHttpScheme_ConstructsExpectedUrls()
    {
        // Arrange
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("localhost", 5000);
        var reqId = "req-local-789";

        // Act
        var html = MobileSsoHelper.CreateMobileLogoutPage(context, reqId);

        // Assert
        Assert.NotNull(html);
        Assert.Contains("data-spokes-logout-post-url='http://localhost:5000/sso/mobile-logout-post?reqId=req-local-789'", html);
        Assert.Contains("data-spokes-post-logout-login-url='http://localhost:5000/sso/login/auto?client=mobile'", html);
    }

    [Fact]
    public void ExternalizedMobileSsoScript_OnIdpLogout_ClearsPreferencesCookiesAndMarksExplicitLogout()
    {
        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..", "Spokes_Server", "wwwroot", "js", "spokes-mobile-sso.js"));
        Assert.True(File.Exists(scriptPath), $"Expected script at {scriptPath}");

        var tempDir = Path.Combine(Path.GetTempPath(), $"Spokes_MobileSsoJs_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var runnerPath = Path.Combine(tempDir, "test-mobile-sso.mjs");
            File.WriteAllText(runnerPath, """
                import fs from 'node:fs';
                import vm from 'node:vm';
                import assert from 'node:assert/strict';

                const src = fs.readFileSync(process.argv[2], 'utf8');
                const removedPrefs = [];
                const deletedCookies = [];
                const openedLogoutUrls = [];
                const localStore = new Map([
                    ['spokes_is_dark_mode', 'true'],
                    ['stale_user_pref', 'secret']
                ]);
                let sessionCleared = false;
                let domLoadedHandler = null;

                const localStorage = {
                    getItem: (k) => localStore.has(k) ? localStore.get(k) : null,
                    setItem: (k, v) => localStore.set(k, String(v)),
                    clear: () => localStore.clear()
                };
                const sessionStorage = {
                    clear: () => { sessionCleared = true; }
                };
                const windowObj = {
                    location: {
                        href: 'https://spokes.example.test/sso/logout',
                        origin: 'https://spokes.example.test',
                        hostname: 'spokes.example.test'
                    },
                    openSsoLogout: async (url) => { openedLogoutUrls.push(url); },
                    Capacitor: {
                        Plugins: {
                            Preferences: {
                                remove: async ({ key }) => { removedPrefs.push(key); }
                            },
                            CapacitorCookies: {
                                deleteCookie: async (opts) => { deletedCookies.push(opts); }
                            }
                        }
                    }
                };
                const documentObj = {
                    cookie: '',
                    body: {
                        dataset: {
                            spokesMobileMode: 'idp-logout',
                            spokesLogoutPostUrl: 'https://spokes.example.test/sso/mobile-logout-post?reqId=req-1',
                            spokesPostLogoutLoginUrl: 'https://spokes.example.test/sso/login/auto?client=mobile'
                        }
                    },
                    addEventListener: (ev, fn) => {
                        if (ev === 'DOMContentLoaded') domLoadedHandler = fn;
                    }
                };

                const sandbox = {
                    console,
                    setTimeout: (fn) => fn(),
                    localStorage,
                    sessionStorage,
                    window: windowObj,
                    document: documentObj
                };
                sandbox.globalThis = sandbox;
                vm.createContext(sandbox);
                vm.runInContext(src, sandbox);

                assert.equal(typeof domLoadedHandler, 'function');
                await domLoadedHandler();

                assert.ok(removedPrefs.includes('spokes_refresh::https://spokes.example.test'));
                assert.ok(removedPrefs.includes('chat_vault_key::https://spokes.example.test'));
                assert.ok(removedPrefs.includes('spokes_refresh_spokes.example.test'));
                assert.ok(removedPrefs.includes('chat_vault_key_spokes.example.test'));
                assert.ok(removedPrefs.includes('spokes_refresh'));
                assert.ok(removedPrefs.includes('chat_vault_key'));

                assert.ok(deletedCookies.some(c => c.key === 'Spokes_Refresh' && c.url === 'https://spokes.example.test'));
                assert.ok(deletedCookies.some(c => c.key === 'Spokes_Session_v3' && c.url === 'https://spokes.example.test'));
                assert.ok(deletedCookies.some(c => c.key === 'chat_vault_key' && c.url === 'https://spokes.example.test'));

                assert.equal(sessionCleared, true);
                assert.equal(localStore.get('spokes_explicit_logout'), 'true');
                assert.equal(localStore.get('spokes_is_dark_mode'), 'true');
                assert.equal(localStore.has('stale_user_pref'), false);
                assert.deepEqual(openedLogoutUrls, ['https://spokes.example.test/sso/mobile-logout-post?reqId=req-1']);
                assert.equal(windowObj.location.href, 'https://spokes.example.test/sso/login/auto?client=mobile');
                """);

            var psi = new System.Diagnostics.ProcessStartInfo("node", $"\"{runnerPath}\" \"{scriptPath}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = System.Diagnostics.Process.Start(psi)!;
            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            Assert.True(proc.WaitForExit(15000), "Node test for spokes-mobile-sso.js timed out.");
            Assert.True(proc.ExitCode == 0, $"Node test failed (exit {proc.ExitCode}): {stderr}\n{stdout}");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }
}

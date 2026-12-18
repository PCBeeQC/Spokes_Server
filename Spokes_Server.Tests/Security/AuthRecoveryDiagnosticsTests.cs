using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using Microsoft.AspNetCore.Http;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Security;
using Xunit;

namespace Spokes_Server.Tests.Security;

public class AuthRecoveryDiagnosticsTests
{
    [Theory]
    [InlineData(null, AuthRecoveryDiagnostics.ReasonSessionExpired, false)]
    [InlineData("", AuthRecoveryDiagnostics.ReasonSessionExpired, false)]
    [InlineData("unknown_code", AuthRecoveryDiagnostics.ReasonSessionExpired, false)]
    [InlineData("session_expired", AuthRecoveryDiagnostics.ReasonSessionExpired, false)]
    [InlineData("http_required", AuthRecoveryDiagnostics.ReasonHttpRequired, true)]
    [InlineData("HTTP_REQUIRED", AuthRecoveryDiagnostics.ReasonHttpRequired, true)]
    [InlineData("ws_auth_missing", AuthRecoveryDiagnostics.ReasonWsAuthMissing, true)]
    [InlineData("cookie_loop", AuthRecoveryDiagnostics.ReasonCookieLoop, true)]
    [InlineData("sso_error", AuthRecoveryDiagnostics.ReasonSsoError, true)]
    public void NormalizeReason_AndIsDiagnosticError_MapsCanonicalValues(
        string? raw,
        string expectedReason,
        bool expectedIsDiagnostic)
    {
        Assert.Equal(expectedReason, AuthRecoveryDiagnostics.NormalizeReason(raw));
        Assert.Equal(expectedIsDiagnostic, AuthRecoveryDiagnostics.IsDiagnosticErrorReason(raw));
    }

    [Theory]
    [InlineData(null, "/", "/session-expired")]
    [InlineData("session_expired", "/chat/general", "/session-expired?returnUrl=%2Fchat%2Fgeneral")]
    [InlineData("http_required", "/", "/session-expired?reason=http_required")]
    [InlineData("ws_auth_missing", "/albums", "/session-expired?reason=ws_auth_missing&returnUrl=%2Falbums")]
    [InlineData("cookie_loop", "/accounting", "/session-expired?reason=cookie_loop&returnUrl=%2Faccounting")]
    [InlineData("sso_error", "/projects", "/session-expired?reason=sso_error&returnUrl=%2Fprojects")]
    public void BuildSessionExpiredUrl_ComposesCanonicalQuery(string? reason, string returnUrl, string expected)
    {
        Assert.Equal(expected, AuthRecoveryDiagnostics.BuildSessionExpiredUrl(reason, returnUrl));
    }

    [Theory]
    [InlineData(false, "192.168.1.50", "team.example.test", "https://team.example.test", true, true)]
    [InlineData(false, "10.0.0.12", "192.168.1.10", "https://team.example.test", true, true)]
    [InlineData(true, "192.168.1.50", "team.example.test", "https://team.example.test", true, false)]
    [InlineData(false, "127.0.0.1", "localhost", "https://team.example.test", true, false)]
    [InlineData(false, "::1", "localhost", "https://team.example.test", true, false)]
    [InlineData(false, "192.168.1.50", "localhost", "https://team.example.test", true, false)]
    [InlineData(false, null, "team.example.test", "https://team.example.test", true, false)]
    [InlineData(false, "192.168.1.50", "team.example.test", "http://team.example.test", true, false)]
    [InlineData(false, "192.168.1.50", "team.example.test", "https://team.example.test", false, false)]
    public void IsHttpsTransportMismatch_DetectsNonLoopbackPlainHttpOnHttpsServerOnly(
        bool transportIsHttps,
        string? remoteIp,
        string host,
        string publicUrl,
        bool isSetupComplete,
        bool expectedMismatch)
    {
        var ip = string.IsNullOrEmpty(remoteIp) ? null : IPAddress.Parse(remoteIp);
        var actual = AuthRecoveryDiagnostics.IsHttpsTransportMismatch(
            transportIsHttps,
            ip,
            host,
            publicUrl,
            isSetupComplete);

        Assert.Equal(expectedMismatch, actual);
    }

    [Fact]
    public void IsHttpsTransportMismatch_HttpContextOverload_ReadsTransportItemAndRawRemoteIp()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Scheme = "https"; // Simulates SpokesServerHost scheme override after TransportIsHttps capture
        ctx.Request.Host = new HostString("team.example.test");
        ctx.Items["Spokes.TransportIsHttps"] = false;
        ctx.Items["Spokes.RawRemoteIp"] = IPAddress.Parse("192.168.1.44");

        var sysConfig = new SystemConfig
        {
            IsSetupComplete = true,
            ServerPublicUrl = "https://team.example.test"
        };

        Assert.True(AuthRecoveryDiagnostics.IsHttpsTransportMismatch(ctx, sysConfig));
    }

    [Theory]
    [InlineData("https://team.example.test", "/", "https://team.example.test")]
    [InlineData("https://team.example.test:8443/", "/chat/123", "https://team.example.test:8443/chat/123")]
    [InlineData("https://team.example.test", "//evil.test/phish", "https://team.example.test")]
    [InlineData("http://team.example.test", "/chat", null)]
    [InlineData("", "/chat", null)]
    public void BuildHttpsUpgradeUrl_OnlyProducesSafeHttpsOrigins(string publicUrl, string returnUrl, string? expected)
    {
        var sysConfig = new SystemConfig { ServerPublicUrl = publicUrl };
        Assert.Equal(expected, AuthRecoveryDiagnostics.BuildHttpsUpgradeUrl(sysConfig, returnUrl));
    }

    [Fact]
    public void SpokesAuthJs_ResolveUnauthenticatedRedirectTarget_DetectsMismatchAndLoops()
    {
        var authJsPath = FindWwwrootFile("js", "spokes-auth.js");
        Assert.True(File.Exists(authJsPath), $"Could not locate spokes-auth.js at {authJsPath}");

        var tempDir = Path.Combine(Path.GetTempPath(), "spokes-auth-js-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var runnerPath = Path.Combine(tempDir, "runner.mjs");
            var script = $$"""
                import assert from 'node:assert/strict';
                import fs from 'node:fs';
                import vm from 'node:vm';

                const src = fs.readFileSync({{System.Text.Json.JsonSerializer.Serialize(authJsPath)}}, 'utf8');

                const store = new Map();
                const sessionStorage = {
                    getItem: (k) => (store.has(k) ? store.get(k) : null),
                    setItem: (k, v) => { store.set(k, String(v)); },
                    removeItem: (k) => { store.delete(k); }
                };

                const sandbox = {
                    window: {
                        location: {
                            origin: 'https://team.example.test',
                            protocol: 'https:',
                            href: 'https://team.example.test/chat/general'
                        },
                        __spokesSession: { authenticated: false, httpsRequiredMismatch: false }
                    },
                    sessionStorage,
                    URL,
                    console: { log: () => {}, warn: () => {}, error: () => {} }
                };
                sandbox.window.window = sandbox.window;
                sandbox.globalThis = sandbox;
                vm.runInNewContext(src, sandbox);

                const auth = sandbox.window.spokesAuth;

                // 1. Normal unauthenticated redirect increments sliding window counter
                const r1 = auth.resolveUnauthenticatedRedirectTarget('/chat/general', 'dev-1', { now: 1000 });
                assert.equal(r1, '/sso/login/auto?deviceId=dev-1&returnUrl=%2Fchat%2Fgeneral');

                const r2 = auth.resolveUnauthenticatedRedirectTarget('/chat/general', 'dev-1', { now: 3000 });
                assert.equal(r2, '/sso/login/auto?deviceId=dev-1&returnUrl=%2Fchat%2Fgeneral');

                // 2. Third attempt within 15s breaks the loop cleanly to cookie_loop diagnostic
                const r3 = auth.resolveUnauthenticatedRedirectTarget('/chat/general', 'dev-1', { now: 5000 });
                assert.equal(r3, '/session-expired?reason=cookie_loop&returnUrl=%2Fchat%2Fgeneral');

                // 3. Clearing loop state resets counter
                auth.clearAutoLoginLoopState();
                const rAfterClear = auth.resolveUnauthenticatedRedirectTarget('/', 'dev-1', { now: 6000 });
                assert.equal(rAfterClear, '/sso/login/auto?deviceId=dev-1&returnUrl=%2F');

                // 4. Sliding window expiration (>15s) resets counter
                const rAfterWindow = auth.resolveUnauthenticatedRedirectTarget('/albums', 'dev-1', { now: 25000 });
                assert.equal(rAfterWindow, '/sso/login/auto?deviceId=dev-1&returnUrl=%2Falbums');

                // 5. HTTP authenticated but Blazor /_blazor unauthenticated -> immediate ws_auth_missing diagnostic
                sandbox.window.__spokesSession = { authenticated: true, httpsRequiredMismatch: false };
                const rWs = auth.resolveUnauthenticatedRedirectTarget('/chat/general', 'dev-1', { now: 26000 });
                assert.equal(rWs, '/session-expired?reason=ws_auth_missing&returnUrl=%2Fchat%2Fgeneral');

                // 6. Plain HTTP on HTTPS server -> immediate http_required diagnostic
                sandbox.window.__spokesSession = { authenticated: false, httpsRequiredMismatch: true };
                const rHttp = auth.resolveUnauthenticatedRedirectTarget('/albums', 'dev-1', { now: 27000, protocol: 'http:' });
                assert.equal(rHttp, '/session-expired?reason=http_required&returnUrl=%2Falbums');

                // 7. Open-redirect returnUrl is sanitized back to /
                const rOpen = auth.resolveUnauthenticatedRedirectTarget('//evil.test/steal', 'dev-1', { now: 28000, protocol: 'http:' });
                assert.equal(rOpen, '/session-expired?reason=http_required');
                """;
            File.WriteAllText(runnerPath, script);

            var psi = new ProcessStartInfo("node", runnerPath)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi)!;
            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(15000);
            Assert.True(proc.ExitCode == 0, $"Node runner failed ({proc.ExitCode}): {stderr}\n{stdout}");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static string FindWwwrootFile(params string[] segments)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(new[] { dir.FullName, "Spokes_Server", "wwwroot" }.Concat(segments).ToArray());
            if (File.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        return Path.Combine(new[] { AppContext.BaseDirectory, "wwwroot" }.Concat(segments).ToArray());
    }
}

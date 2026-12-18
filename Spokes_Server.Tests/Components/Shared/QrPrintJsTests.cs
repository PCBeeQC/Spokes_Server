using System.Diagnostics;
using System.IO;
using System.Text;

namespace Spokes_Server.Tests.Components.Shared;

/// <summary>
/// Executes the real client-side QR &amp; event-sign module (wwwroot/js/qrPrint.js) in Node.js
/// to defend cross-platform printing and mobile share/export behavior without relying on window.open
/// or destructive document.write on the live WebView.
/// </summary>
public sealed class QrPrintJsTests : IDisposable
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
    public async Task QrPrintJs_UsesHiddenIframeOnWebDesktop_AndCanvasShareExportOnMobile_NeverCallingWindowOpen()
    {
        var serverRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Spokes_Server"));
        var modulePath = Path.Combine(serverRoot, "wwwroot", "js", "qrPrint.js");
        Assert.True(File.Exists(modulePath), $"Missing {modulePath}");

        var tempDir = Path.Combine(Path.GetTempPath(), $"spokes_qrprint_js_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        _tempDirs.Add(tempDir);
        File.Copy(modulePath, Path.Combine(tempDir, "qrPrint.js"));

        const string runnerScript = """
            import assert from 'node:assert/strict';

            function makeEl(tag, ownerDoc) {
                const listeners = new Map();
                const attrs = new Map();
                const el = {
                    tagName: tag.toUpperCase(),
                    ownerDocument: ownerDoc,
                    style: {},
                    children: [],
                    parentNode: null,
                    className: '',
                    textContent: '',
                    src: '',
                    alt: '',
                    complete: true,
                    naturalWidth: 290,
                    naturalHeight: 290,
                    setAttribute(k, v) { attrs.set(k, String(v)); },
                    getAttribute(k) { return attrs.get(k) ?? null; },
                    appendChild(child) {
                        child.parentNode = el;
                        el.children.push(child);
                        return child;
                    },
                    removeChild(child) {
                        const idx = el.children.indexOf(child);
                        if (idx >= 0) el.children.splice(idx, 1);
                        child.parentNode = null;
                        return child;
                    },
                    addEventListener(type, fn) {
                        if (!listeners.has(type)) listeners.set(type, []);
                        listeners.get(type).push(fn);
                    },
                    emit(type) {
                        for (const fn of (listeners.get(type) || [])) fn();
                    }
                };
                return el;
            }

            function collectText(node) {
                let out = node.textContent || '';
                for (const c of (node.children || [])) {
                    out += ' ' + collectText(c);
                }
                return out;
            }

            let iframePrintCalls = 0;
            let lastIframeDoc = null;
            let lastIframeWin = null;
            const canvasOps = [];
            const downloadedFiles = [];

            const mockDocument = {
                body: makeEl('body', null),
                open() { throw new Error('Main document.open must never be called'); },
                write() { throw new Error('Main document.write must never be called'); },
                createElement(tag) {
                    if (tag === 'iframe') {
                        const iframeEl = makeEl('iframe', mockDocument);
                        const frameDoc = {
                            title: '',
                            head: makeEl('head', null),
                            body: makeEl('body', null),
                            createElement(t) { return makeEl(t, frameDoc); }
                        };
                        const winListeners = new Map();
                        const frameWin = {
                            document: frameDoc,
                            focus() {},
                            print() { iframePrintCalls++; },
                            addEventListener(type, fn) {
                                if (!winListeners.has(type)) winListeners.set(type, []);
                                winListeners.get(type).push(fn);
                            },
                            emit(type) {
                                for (const fn of (winListeners.get(type) || [])) fn();
                            }
                        };
                        iframeEl.contentDocument = frameDoc;
                        iframeEl.contentWindow = frameWin;
                        lastIframeDoc = frameDoc;
                        lastIframeWin = frameWin;
                        return iframeEl;
                    }
                    if (tag === 'canvas') {
                        const canvasEl = {
                            width: 0,
                            height: 0,
                            getContext(type) {
                                assert.equal(type, '2d');
                                return {
                                    fillStyle: '',
                                    strokeStyle: '',
                                    lineWidth: 1,
                                    font: '',
                                    textAlign: '',
                                    textBaseline: '',
                                    imageSmoothingEnabled: true,
                                    fillRect: (...a) => canvasOps.push(['fillRect', ...a]),
                                    drawImage: (...a) => canvasOps.push(['drawImage', a[1], a[2], a[3], a[4]]),
                                    beginPath() {},
                                    moveTo() {},
                                    lineTo() {},
                                    quadraticCurveTo() {},
                                    closePath() {},
                                    fill() {},
                                    stroke() {},
                                    measureText: (txt) => ({ width: String(txt).length * 16 }),
                                    fillText: (txt) => canvasOps.push(['fillText', String(txt)])
                                };
                            },
                            toBlob(cb, mime) {
                                cb(new Blob(['fake-png-bytes'], { type: mime || 'image/png' }));
                            }
                        };
                        return canvasEl;
                    }
                    return makeEl(tag, mockDocument);
                }
            };

            class MockImage {
                constructor() {
                    this.complete = false;
                    this.naturalWidth = 290;
                    this.naturalHeight = 290;
                    this._src = '';
                }
                set src(val) {
                    this._src = val;
                    this.complete = true;
                    queueMicrotask(() => this.onload && this.onload());
                }
                get src() { return this._src; }
            }

            globalThis.document = mockDocument;
            globalThis.Image = MockImage;
            globalThis.window = {
                SpokesBridge: { isMobile: false },
                open() { throw new Error('window.open must never be called by qrPrint.js'); },
                downloadFile: async (fileName, contentType, blob) => {
                    downloadedFiles.push({ fileName, contentType, size: blob.size });
                }
            };

            const mod = await import('./qrPrint.js');

            // 1. Web / Desktop path: prints via isolated hidden iframe, never window.open or main document.write
            const webRes = await mod.printEventCard({
                svgDataUri: 'data:image/svg+xml;base64,PHN2Zz48L3N2Zz4=',
                title: 'Summer Picnic <script>alert(1)</script>',
                subtitle: 'Drop your best photos!',
                url: 'https://acme.test/s/demo-123',
                fileName: 'Summer-Picnic',
                serverName: 'Acme Demo Inc.',
                passcodeHint: 'Passcode required — ask the host',
                ctaLabel: 'Scan to upload your photos & videos'
            });

            assert.deepEqual(webRes, { ok: true, mode: 'print' });
            assert.equal(iframePrintCalls, 1);
            assert.equal(mockDocument.body.children.length, 1);
            assert.equal(mockDocument.body.children[0].getAttribute('data-spokes-print-frame'), 'true');
            const renderedText = collectText(lastIframeDoc.body);
            assert.ok(renderedText.includes('Summer Picnic <script>alert(1)</script>'));
            assert.ok(renderedText.includes('Passcode required — ask the host'));
            // Verify afterprint removes the hidden iframe cleanly
            lastIframeWin.emit('afterprint');
            assert.equal(mockDocument.body.children.length, 0);

            // 2. Mobile Capacitor path: renders high-DPI canvas PNG and delegates to window.downloadFile
            globalThis.window.SpokesBridge.isMobile = true;
            canvasOps.length = 0;
            const mobileRes = await mod.printEventCard({
                svgDataUri: 'data:image/svg+xml;base64,PHN2Zz48L3N2Zz4=',
                title: 'Summer Picnic',
                subtitle: 'Drop your best photos!',
                url: 'https://acme.test/s/demo-123',
                fileName: 'Summer Picnic',
                serverName: 'Acme Demo Inc.',
                passcodeHint: 'Passcode required — ask the host',
                ctaLabel: 'Scan to upload your photos & videos'
            });

            assert.deepEqual(mobileRes, { ok: true, mode: 'share' });
            assert.equal(iframePrintCalls, 1, 'Mobile must not call iframe print');
            assert.equal(downloadedFiles.length, 1);
            assert.equal(downloadedFiles[0].fileName, 'Summer-Picnic-sign.png');
            assert.equal(downloadedFiles[0].contentType, 'image/png');
            assert.ok(downloadedFiles[0].size > 0);
            assert.ok(canvasOps.some(op => op[0] === 'fillText' && op[1].includes('Summer Picnic')));
            assert.ok(canvasOps.some(op => op[0] === 'fillText' && op[1].includes('Passcode required')));

            // 3. downloadQrPng delegates to window.downloadFile (fixes Capacitor mobile WebView download)
            const dlOk = await mod.downloadQrPng('data:image/svg+xml;base64,PHN2Zz48L3N2Zz4=', 'Summer Picnic!');
            assert.equal(dlOk, true);
            assert.equal(downloadedFiles.length, 2);
            assert.equal(downloadedFiles[1].fileName, 'Summer-Picnic.png');
            assert.equal(downloadedFiles[1].contentType, 'image/png');

            console.log('QR_PRINT_JS_OK');
            """;

        var runnerPath = Path.Combine(tempDir, "runner.mjs");
        await File.WriteAllTextAsync(runnerPath, runnerScript, Encoding.UTF8);

        var psi = new ProcessStartInfo("node", runnerPath)
        {
            WorkingDirectory = tempDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        Assert.True(proc.ExitCode == 0, $"Node runner failed ({proc.ExitCode}):\nSTDOUT: {stdout}\nSTDERR: {stderr}");
        Assert.Contains("QR_PRINT_JS_OK", stdout);
    }

    [Theory]
    [InlineData("https://spokes.acme.test/", null, "spokes.acme.test")]
    [InlineData("https://spokes.acme.test:443/some/path", null, "spokes.acme.test")]
    [InlineData("https://spokes.acme.test:8443/", null, "spokes.acme.test:8443")]
    [InlineData("spokes.acme.test", null, "spokes.acme.test")]
    [InlineData(null, "http://localhost:5298/", "localhost:5298")]
    [InlineData("   ", "https://fallback.acme.test/join/abc", "fallback.acme.test")]
    [InlineData(null, null, "")]
    public void QrCodeDisplay_FormatDisplayHost_FormatsCanonicalHostCleanly(
        string? configuredPublicUrl,
        string? fallbackBaseUri,
        string expectedHost)
    {
        var actual = Spokes_Server.Components.Shared.QrCodeDisplay.FormatDisplayHost(configuredPublicUrl, fallbackBaseUri);
        Assert.Equal(expectedHost, actual);
    }
}

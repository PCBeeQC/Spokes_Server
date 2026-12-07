using System.Diagnostics;
using System.IO;
using System.Text;

namespace Spokes_Server.Tests.Components.UI;

/// <summary>
/// Executes the real client-side reusable pane resizer script (wwwroot/js/spokes-pane-resizer.js) in Node.js
/// to verify clamping, container-ratio caps, start/end drag direction, boot hydration safety, pointer/keyboard
/// delegation, cancel rollback, and double-click reset behavior.
/// </summary>
public sealed class PaneResizerJsTests : IDisposable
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
    public async Task PaneResizerJs_ClampingHydrationDragKeyboardAndReset_BehaveCorrectly()
    {
        var serverRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Spokes_Server"));
        var scriptPath = Path.Combine(serverRoot, "wwwroot", "js", "spokes-pane-resizer.js");
        Assert.True(File.Exists(scriptPath), $"Missing {scriptPath}");

        var tempDir = Path.Combine(Path.GetTempPath(), $"spokes_pane_resizer_js_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        _tempDirs.Add(tempDir);
        File.Copy(scriptPath, Path.Combine(tempDir, "spokes-pane-resizer.js"));

        const string runnerScript = """
            import assert from 'node:assert/strict';
            import { createRequire } from 'node:module';

            const require = createRequire(import.meta.url);
            const api = require('./spokes-pane-resizer.js');

            // 1. Clamping respects min, optional max/maxRatio, and unbounded minRemaining (keeping handle reachable).
            assert.equal(api.clampPaneWidth(120, { min: 180, max: 420, containerWidth: 1400, maxRatio: 0.45 }), 180);
            assert.equal(api.clampPaneWidth(500, { min: 180, max: 420, containerWidth: 1400, maxRatio: 0.45 }), 420);
            assert.equal(api.clampPaneWidth(420, { min: 180, max: 420, containerWidth: 800, maxRatio: 0.45 }), 360, '45% of 800px caps at 360px');
            assert.equal(api.clampPaneWidth(250, { min: 180, max: 420, containerWidth: 300, maxRatio: 0.45 }), 180, 'never drops below min even if ratio cap is smaller');
            assert.equal(api.clampPaneWidth(1100, { min: 180, containerWidth: 1400, minRemaining: 64 }), 1100, 'unbounded max allows arbitrary wide sidebar');
            assert.equal(api.clampPaneWidth(1390, { min: 180, containerWidth: 1400, minRemaining: 64 }), 1336, 'minRemaining keeps resizer handle on-screen');

            // 2. Start vs end pane drag directions.
            const bounds = { min: 180, max: 420, containerWidth: 1200, maxRatio: 0.45 };
            assert.equal(api.computeNextPaneWidth(260, 40, 'start', bounds), 300);
            assert.equal(api.computeNextPaneWidth(260, -50, 'start', bounds), 210);
            assert.equal(api.computeNextPaneWidth(300, -40, 'end', bounds), 340, 'dragging left widens a right-side pane');
            assert.equal(api.computeNextPaneWidth(300, 50, 'end', bounds), 250, 'dragging right narrows a right-side pane');

            // 3. Stored width parsing rejects malformed/corrupt values and accepts valid widths.
            assert.equal(api.parseStoredPaneWidth('240'), 240);
            assert.equal(api.parseStoredPaneWidth('240.6'), 241);
            assert.equal(api.parseStoredPaneWidth('NaN'), null);
            assert.equal(api.parseStoredPaneWidth('240px; color: red'), null);
            assert.equal(api.parseStoredPaneWidth('-50'), null);
            assert.equal(api.parseStoredPaneWidth('50'), null, 'below safe hydration floor');
            assert.equal(api.parseStoredPaneWidth('1500'), 1500, 'wide desktop widths hydrate cleanly');
            assert.equal(api.parseStoredPaneWidth('99999'), null, 'above safe hydration ceiling');
            assert.equal(api.parseStoredPaneWidth('100', bounds), 180, 'clamps when bounds provided');

            // 4. Boot hydration applies valid stored widths and ignores unrelated/unsafe keys.
            function createFakeStorage(initial = {}) {
                const map = new Map(Object.entries(initial));
                return {
                    get length() { return map.size; },
                    key(i) { return Array.from(map.keys())[i] ?? null; },
                    getItem(k) { return map.has(k) ? map.get(k) : null; },
                    setItem(k, v) { map.set(k, String(v)); },
                    removeItem(k) { map.delete(k); },
                    _map: map
                };
            }

            function createFakeRootStyle() {
                const props = new Map();
                return {
                    setProperty(k, v) { props.set(k, v); },
                    getPropertyValue(k) { return props.get(k) || ''; },
                    removeProperty(k) { props.delete(k); },
                    _props: props
                };
            }

            const storage = createFakeStorage({
                'spokes.paneWidth.chat-sidebar-width': '220',
                'spokes.paneWidth.BAD_KEY;injection': '300',
                'spokes.paneWidth.corrupt-pane': 'not-a-number',
                'unrelated.key': '250'
            });
            const rootStyle = createFakeRootStyle();
            const hydrated = api.hydrateStoredPaneWidths(storage, rootStyle);
            assert.deepEqual(hydrated, { '--chat-sidebar-width': 220 });
            assert.equal(rootStyle.getPropertyValue('--chat-sidebar-width'), '220px');
            assert.equal(rootStyle._props.size, 1);

            // 5. Full delegated browser drag, cancel rollback, keyboard resize, and double-click reset.
            const listeners = new Map();
            const classSet = new Set();
            const fakeRootStyle = createFakeRootStyle();
            const fakeStorage = createFakeStorage({ 'spokes.paneWidth.chat-sidebar-width': '230' });

            let currentPaneWidth = 230;
            const fakePane = {
                getBoundingClientRect: () => ({ width: currentPaneWidth })
            };
            const fakeParent = {
                getBoundingClientRect: () => ({ width: 1200 }),
                querySelector: () => null
            };
            const attrs = new Map([
                ['data-spokes-pane-resizer', ''],
                ['data-resize-var', '--chat-sidebar-width'],
                ['data-resize-storage-key', 'chat-sidebar-width'],
                ['data-resize-default', '260'],
                ['data-resize-min', '180'],
                ['data-resize-min-remaining', '64'],
                ['data-resize-side', 'start'],
                ['aria-valuenow', '260']
            ]);
            let capturedPointerId = null;
            const fakeHandle = {
                dataset: {},
                parentElement: fakeParent,
                previousElementSibling: fakePane,
                nextElementSibling: null,
                closest: (sel) => (sel === '[data-spokes-pane-resizer]' ? fakeHandle : null),
                getAttribute: (k) => (attrs.has(k) ? attrs.get(k) : null),
                setAttribute: (k, v) => attrs.set(k, String(v)),
                setPointerCapture: (id) => { capturedPointerId = id; },
                hasPointerCapture: (id) => capturedPointerId === id,
                releasePointerCapture: (id) => { if (capturedPointerId === id) capturedPointerId = null; }
            };

            const fakeDoc = {
                documentElement: {
                    style: fakeRootStyle,
                    classList: {
                        add: (c) => classSet.add(c),
                        remove: (c) => classSet.delete(c)
                    }
                },
                addEventListener: (type, fn) => listeners.set(type, fn)
            };
            const fakeWin = { localStorage: fakeStorage };

            api.initBrowserDelegates(fakeWin, fakeDoc);
            assert.equal(fakeRootStyle.getPropertyValue('--chat-sidebar-width'), '230px', 'hydrates saved width on init');

            // Drag right far past 420px (e.g. +670px -> 900px) and commit on pointerup.
            let prevented = false;
            listeners.get('pointerdown')({ target: fakeHandle, pointerType: 'mouse', button: 0, pointerId: 1, clientX: 230, preventDefault: () => { prevented = true; } });
            assert.equal(prevented, true);
            assert.equal(fakeHandle.dataset.resizing, 'true');
            assert.ok(classSet.has('spokes-pane-resizing'));
            assert.equal(capturedPointerId, 1);

            listeners.get('pointermove')({ pointerId: 1, clientX: 900 });
            assert.equal(fakeRootStyle.getPropertyValue('--chat-sidebar-width'), '900px');
            assert.equal(attrs.get('aria-valuenow'), '900');
            assert.equal(attrs.get('aria-valuemax'), '1136');
            currentPaneWidth = 900;

            listeners.get('pointerup')({ type: 'pointerup', pointerId: 1 });
            assert.equal(fakeHandle.dataset.resizing, undefined);
            assert.ok(!classSet.has('spokes-pane-resizing'));
            assert.equal(fakeStorage.getItem('spokes.paneWidth.chat-sidebar-width'), '900');

            // Cancelled drag rolls back to previous 900px without overwriting storage.
            listeners.get('pointerdown')({ target: fakeHandle, pointerType: 'mouse', button: 0, pointerId: 2, clientX: 900, preventDefault: () => {} });
            listeners.get('pointermove')({ pointerId: 2, clientX: 200 });
            assert.equal(fakeRootStyle.getPropertyValue('--chat-sidebar-width'), '200px');
            listeners.get('pointercancel')({ type: 'pointercancel', pointerId: 2 });
            assert.equal(fakeRootStyle.getPropertyValue('--chat-sidebar-width'), '900px');
            assert.equal(fakeStorage.getItem('spokes.paneWidth.chat-sidebar-width'), '900');

            // Keyboard ArrowLeft nudges by -16px -> 884px and persists.
            listeners.get('keydown')({ target: fakeHandle, key: 'ArrowLeft', shiftKey: false, preventDefault: () => {} });
            assert.equal(fakeRootStyle.getPropertyValue('--chat-sidebar-width'), '884px');
            assert.equal(fakeStorage.getItem('spokes.paneWidth.chat-sidebar-width'), '884');
            assert.equal(attrs.get('aria-valuenow'), '884');

            // Double-click resets to default 260px and clears localStorage override.
            listeners.get('dblclick')({ target: fakeHandle, preventDefault: () => {} });
            assert.equal(fakeRootStyle.getPropertyValue('--chat-sidebar-width'), '');
            assert.equal(fakeStorage.getItem('spokes.paneWidth.chat-sidebar-width'), null);
            assert.equal(attrs.get('aria-valuenow'), '260');

            console.log('PANE_RESIZER_JS_OK');
            """;

        var runnerPath = Path.Combine(tempDir, "runner.mjs");
        await File.WriteAllTextAsync(runnerPath, runnerScript, Encoding.UTF8);

        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "node",
                Arguments = $"\"{runnerPath}\"",
                WorkingDirectory = tempDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        proc.Start();
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        Assert.True(proc.ExitCode == 0, $"Node runner failed (exit {proc.ExitCode}):\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        Assert.Contains("PANE_RESIZER_JS_OK", stdout);
    }
}

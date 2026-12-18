using System.Diagnostics;
using System.IO;
using System.Text;

namespace Spokes_Server.Tests.Components.UI;

/// <summary>
/// Executes the real client-side MediaZoomGestureController (wwwroot/js/mediaZoomGesture.js) in Node.js
/// to verify touch gesture disambiguation between tapping (fullscreen/HUD), horizontal paging swipes/flicks,
/// downward swipe-to-dismiss, double-tap zoom in/out, pinch-to-1x release, and timer cleanup.
/// </summary>
public sealed class MediaZoomGestureJsTests : IDisposable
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
    public async Task MediaZoomGestureJs_TouchStateMachineAndSwipeCommit_BehaveCorrectly()
    {
        var serverRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Spokes_Server"));
        var scriptPath = Path.Combine(serverRoot, "wwwroot", "js", "mediaZoomGesture.js");
        Assert.True(File.Exists(scriptPath), $"Missing {scriptPath}");

        var tempDir = Path.Combine(Path.GetTempPath(), $"spokes_media_zoom_gesture_js_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        _tempDirs.Add(tempDir);
        File.Copy(scriptPath, Path.Combine(tempDir, "mediaZoomGesture.mjs"));

        const string runnerScript = """
            import assert from 'node:assert/strict';
            import {
                MediaZoomGestureController,
                TAP_SLOP_PX,
                TAP_MAX_DURATION_MS,
                DOUBLE_TAP_DELAY_MS,
                resolveTouchAxisLock,
                shouldCommitHorizontalSwipe,
                shouldCommitSwipeDown,
                computeSampleVelocity
            } from './mediaZoomGesture.mjs';

            // Deterministic virtual clock + timer scheduler so tests run fast with zero timing flakiness.
            let fakeNow = 1000;
            let nextTimerId = 1;
            const timers = new Map();

            globalThis.setTimeout = (fn, delay = 0) => {
                const id = nextTimerId++;
                timers.set(id, { id, fn, dueAt: fakeNow + Math.max(0, Number(delay) || 0) });
                return id;
            };
            globalThis.clearTimeout = (id) => {
                timers.delete(id);
            };

            function advanceTime(ms) {
                const target = fakeNow + ms;
                while (true) {
                    let next = null;
                    for (const t of timers.values()) {
                        if (t.dueAt <= target && (!next || t.dueAt < next.dueAt)) {
                            next = t;
                        }
                    }
                    if (!next) break;
                    fakeNow = next.dueAt;
                    timers.delete(next.id);
                    next.fn();
                }
                fakeNow = target;
            }

            // Minimal browser globals required by MediaZoomGestureController.
            const windowListeners = new Map();
            const docListeners = new Map();
            globalThis.window = {
                innerWidth: 390,
                innerHeight: 844,
                addEventListener: (type, fn) => windowListeners.set(type, fn),
                removeEventListener: (type, fn) => {
                    if (windowListeners.get(type) === fn) windowListeners.delete(type);
                }
            };
            globalThis.document = {
                hidden: false,
                addEventListener: (type, fn) => docListeners.set(type, fn),
                removeEventListener: (type, fn) => {
                    if (docListeners.get(type) === fn) docListeners.delete(type);
                },
                getElementById: () => null
            };
            globalThis.getComputedStyle = () => ({ getPropertyValue: () => '' });

            // --- 1. Pure helper assertions ---
            assert.equal(resolveTouchAxisLock(5, 5, { canSwipeHorizontal: true }), 'UNDECIDED');
            assert.equal(resolveTouchAxisLock(18, 12, { canSwipeHorizontal: true }), 'SWIPING_X', 'diagonal horizontal swipe locks to SWIPING_X');
            assert.equal(resolveTouchAxisLock(10, 20, { canSwipeHorizontal: true, enableSwipeDownClose: true }), 'SWIPING_Y', 'steep downward drag locks to SWIPING_Y');
            assert.equal(resolveTouchAxisLock(6, -24, { canSwipeHorizontal: true }), 'IGNORE', 'upward drag is ignored');
            assert.equal(resolveTouchAxisLock(20, 4, { canSwipeHorizontal: false }), 'IGNORE', 'horizontal drag ignored when single photo');
            assert.equal(resolveTouchAxisLock(10, 14, { canSwipeHorizontal: false, enableSwipeDownClose: true }), 'SWIPING_Y', 'downward drag works when single photo');

            // Horizontal swipe commit: 22% of 390px = 85.8px; fast flick >= 0.35 px/ms over >= 30px
            assert.equal(shouldCommitHorizontalSwipe(-55, -0.1, 390), null, 'slow partial swipe under threshold snaps back');
            assert.equal(shouldCommitHorizontalSwipe(-90, -0.1, 390), 'left', 'drag past 22% of 390px commits left');
            assert.equal(shouldCommitHorizontalSwipe(90, 0.1, 390), 'right', 'drag past 22% of 390px commits right');
            assert.equal(shouldCommitHorizontalSwipe(-42, -0.6, 390), 'left', 'fast flick >= 30px commits even under 100px');
            assert.equal(shouldCommitHorizontalSwipe(-20, -0.8, 390), null, 'tiny flick under 30px does not commit');
            assert.equal(shouldCommitHorizontalSwipe(-95, 0.4, 390), null, 'reversing direction back toward center cancels commit');
            assert.equal(shouldCommitHorizontalSwipe(-105, -0.1, 1200), 'left', 'large viewport threshold caps at 100px');
            assert.equal(shouldCommitHorizontalSwipe(-95, -0.1, 1200), null, 'under 100px slow drag on desktop does not commit');

            // Vertical swipe-down commit
            assert.equal(shouldCommitSwipeDown(50, 0.1, 844), false);
            assert.equal(shouldCommitSwipeDown(125, 0.1, 844), true);
            assert.equal(shouldCommitSwipeDown(70, 0.7, 844), true);
            assert.equal(shouldCommitSwipeDown(125, -0.4, 844), false, 'reversing upward cancels dismiss');

            // Sample velocity ignores stale samples outside the 80ms trailing window
            assert.equal(computeSampleVelocity([{ x: 0, y: 0, t: 100 }, { x: 100, y: 0, t: 120 }], 'x', 80, 250), 0);
            assert.equal(computeSampleVelocity([{ x: 100, y: 0, t: 200 }, { x: 60, y: 0, t: 240 }], 'x', 80, 250), -1);

            // --- 2. Controller harness ---
            function createHarness({ canSwipeHorizontal = true, enableSwipeDownClose = true, width = 390, height = 844 } = {}) {
                const containerListeners = new Map();
                const targetEl = {
                    id: 'lightbox-image',
                    tagName: 'IMG',
                    isConnected: true,
                    complete: true,
                    naturalWidth: 1200,
                    naturalHeight: 900,
                    offsetWidth: width,
                    offsetHeight: Math.round(width * 0.75),
                    style: { transform: '', transition: '', cursor: '' },
                    getAttribute: () => '/media/1.jpg',
                    addEventListener: () => {}
                };
                const containerEl = {
                    clientWidth: width,
                    clientHeight: height,
                    style: { cursor: '' },
                    getBoundingClientRect: () => ({ left: 0, top: 0, width, height }),
                    addEventListener: (type, fn) => containerListeners.set(type, fn),
                    removeEventListener: (type, fn) => {
                        if (containerListeners.get(type) === fn) containerListeners.delete(type);
                    }
                };

                const events = {
                    singleTaps: 0,
                    swipes: [],
                    swipeDowns: 0
                };

                const controller = new MediaZoomGestureController({
                    container: containerEl,
                    getTargetElement: () => targetEl,
                    canSwipeHorizontal,
                    enableSwipeDownClose,
                    now: () => fakeNow,
                    onSingleTap: () => { events.singleTaps += 1; },
                    onSwipeHorizontal: (dir) => { events.swipes.push(dir); },
                    onSwipeDownClose: () => { events.swipeDowns += 1; }
                });

                const makeTouchEvent = (touches, target = targetEl) => ({
                    touches,
                    target: { closest: (sel) => (target && target._ignored ? {} : null) },
                    preventDefault: () => {}
                });

                const touchStart = (pts, target = targetEl) =>
                    containerListeners.get('touchstart')(makeTouchEvent(pts, target));
                const touchMove = (pts, target = targetEl) =>
                    containerListeners.get('touchmove')(makeTouchEvent(pts, target));
                const touchEnd = (pts = [], target = targetEl) =>
                    containerListeners.get('touchend')(makeTouchEvent(pts, target));
                const touchCancel = () =>
                    containerListeners.get('touchcancel')({});

                return { controller, targetEl, events, touchStart, touchMove, touchEnd, touchCancel };
            }

            // Test A: Incomplete horizontal swipe snaps back and NEVER fires onSingleTap (primary user bug).
            {
                const h = createHarness();
                h.touchStart([{ clientX: 200, clientY: 400 }]);
                advanceTime(60);
                h.touchMove([{ clientX: 165, clientY: 402 }]);
                advanceTime(120);
                h.touchMove([{ clientX: 145, clientY: 403 }]); // -55px slow drag
                advanceTime(100); // pause before lift so velocity is 0
                h.touchEnd([]);

                advanceTime(500);
                assert.equal(h.events.singleTaps, 0, 'incomplete horizontal swipe must NEVER trigger fullscreen single-tap');
                assert.deepEqual(h.events.swipes, [], 'incomplete horizontal swipe must NOT change picture');
                assert.equal(h.controller.currentX, 0, 'image snaps back to X=0');
                assert.equal(h.controller.gestureState, 'IDLE');
                h.controller.destroy();
            }

            // Test B: Incomplete downward swipe snaps back and NEVER fires onSingleTap.
            {
                const h = createHarness();
                h.touchStart([{ clientX: 200, clientY: 300 }]);
                advanceTime(80);
                h.touchMove([{ clientX: 202, clientY: 360 }]); // +60px slow downward drag
                advanceTime(120);
                h.touchEnd([]);

                advanceTime(500);
                assert.equal(h.events.singleTaps, 0, 'incomplete swipe-down must NEVER trigger fullscreen single-tap');
                assert.equal(h.events.swipeDowns, 0);
                assert.equal(h.controller.currentY, 0);
                h.controller.destroy();
            }

            // Test C: Complete slow horizontal drag commits picture change without firing onSingleTap.
            {
                const h = createHarness();
                h.touchStart([{ clientX: 260, clientY: 400 }]);
                advanceTime(100);
                h.touchMove([{ clientX: 160, clientY: 402 }]); // -100px
                advanceTime(100);
                h.touchEnd([]);

                advanceTime(500);
                assert.deepEqual(h.events.swipes, ['left']);
                assert.equal(h.events.singleTaps, 0);
                h.controller.destroy();
            }

            // Test D: Fast short thumb flick (-45px in 40ms) commits picture change; opposite reversal cancels cleanly.
            {
                const h = createHarness();
                h.touchStart([{ clientX: 240, clientY: 400 }]);
                advanceTime(20);
                h.touchMove([{ clientX: 215, clientY: 400 }]);
                advanceTime(20);
                h.touchMove([{ clientX: 195, clientY: 400 }]); // -45px, velocity ~ -1.1 px/ms
                h.touchEnd([]);

                advanceTime(500);
                assert.deepEqual(h.events.swipes, ['left'], 'fast flick under 100px commits photo change');
                assert.equal(h.events.singleTaps, 0);

                // Reversal back toward center cancels commit
                h.controller.updateMediaTarget('lightbox-image');
                h.touchStart([{ clientX: 250, clientY: 400 }]);
                advanceTime(40);
                h.touchMove([{ clientX: 130, clientY: 400 }]); // -120px
                advanceTime(20);
                h.touchMove([{ clientX: 155, clientY: 400 }]); // reversing right (+1.25 px/ms)
                h.touchEnd([]);

                advanceTime(500);
                assert.deepEqual(h.events.swipes, ['left'], 'direction reversal cancels second swipe');
                assert.equal(h.events.singleTaps, 0);
                assert.equal(h.controller.currentX, 0);
                h.controller.destroy();
            }

            // Test E: Clean single tap toggles fullscreen; long press does NOT.
            {
                const h = createHarness();
                h.touchStart([{ clientX: 190, clientY: 410 }]);
                advanceTime(50);
                h.touchMove([{ clientX: 193, clientY: 412 }]); // 3.6px <= TAP_SLOP_PX
                h.touchEnd([]);

                advanceTime(DOUBLE_TAP_DELAY_MS - 10);
                assert.equal(h.events.singleTaps, 0, 'waits for double-tap window before firing single tap');
                advanceTime(20);
                assert.equal(h.events.singleTaps, 1, 'clean single tap fires onSingleTap');

                // Long press (> TAP_MAX_DURATION_MS) with zero movement
                advanceTime(100);
                h.touchStart([{ clientX: 190, clientY: 410 }]);
                advanceTime(TAP_MAX_DURATION_MS + 50);
                h.touchEnd([]);
                advanceTime(500);
                assert.equal(h.events.singleTaps, 1, 'long press must NOT fire onSingleTap');
                h.controller.destroy();
            }

            // Test F: Double-tap zooms IN (2.5x) and second double-tap zooms OUT (1.0x) without EVER firing onSingleTap.
            {
                const h = createHarness();
                // Tap 1
                h.touchStart([{ clientX: 200, clientY: 400 }]);
                advanceTime(40);
                h.touchEnd([]);
                // Tap 2 within DOUBLE_TAP_DELAY_MS
                advanceTime(120);
                h.touchStart([{ clientX: 206, clientY: 404 }]);
                advanceTime(40);
                h.touchEnd([]);
                advanceTime(500);

                assert.equal(h.controller.currentScale, 2.5, 'double-tap zooms in to 2.5x');
                assert.equal(h.events.singleTaps, 0, 'double-tap zoom-in must NOT fire onSingleTap');

                // Single tap while zoomed in must be ignored (per agreed design decision)
                h.touchStart([{ clientX: 200, clientY: 400 }]);
                advanceTime(40);
                h.touchEnd([]);
                advanceTime(500);
                assert.equal(h.controller.currentScale, 2.5, 'single tap while zoomed stays zoomed');
                assert.equal(h.events.singleTaps, 0, 'single tap while zoomed must NOT trigger fullscreen');

                // Double-tap while zoomed in resets to 1.0x and must NEVER fire onSingleTap
                h.touchStart([{ clientX: 200, clientY: 400 }]);
                advanceTime(40);
                h.touchEnd([]);
                advanceTime(110);
                h.touchStart([{ clientX: 203, clientY: 402 }]);
                advanceTime(40);
                h.touchEnd([]);
                advanceTime(500);

                assert.equal(h.controller.currentScale, 1, 'double-tap while zoomed resets to 1x');
                assert.equal(h.events.singleTaps, 0, 'double-tap zoom-out must NEVER trigger fullscreen');
                h.controller.destroy();
            }

            // Test G: Rapid consecutive swipes within 200ms NEVER falsely trigger double-tap zoom.
            {
                const h = createHarness();
                // Swipe 1 (incomplete or complete)
                h.touchStart([{ clientX: 240, clientY: 400 }]);
                advanceTime(30);
                h.touchMove([{ clientX: 200, clientY: 400 }]);
                advanceTime(60);
                h.touchEnd([]);

                // Swipe 2 starts 80ms later from the same spot
                advanceTime(80);
                h.touchStart([{ clientX: 240, clientY: 400 }]);
                advanceTime(30);
                h.touchMove([{ clientX: 195, clientY: 400 }]);
                h.touchEnd([]);
                advanceTime(500);

                assert.equal(h.controller.currentScale, 1, 'rapid consecutive swipes must NEVER falsely double-tap zoom');
                assert.equal(h.events.singleTaps, 0);
                h.controller.destroy();
            }

            // Test H: Two distant taps (> 40px apart within 200ms) do NOT trigger double-tap zoom.
            {
                const h = createHarness();
                h.touchStart([{ clientX: 50, clientY: 200 }]);
                advanceTime(30);
                h.touchEnd([]);
                advanceTime(100);
                h.touchStart([{ clientX: 300, clientY: 600 }]);
                advanceTime(30);
                h.touchEnd([]);
                advanceTime(500);

                assert.equal(h.controller.currentScale, 1, 'distant taps must NOT trigger double-tap zoom');
                assert.equal(h.events.singleTaps, 1, 'second distinct tap registers cleanly as single tap');
                h.controller.destroy();
            }

            // Test I: Pinch-to-1x followed by holding remaining finger 500ms before lift NEVER triggers onSingleTap.
            {
                const h = createHarness();
                h.touchStart([{ clientX: 100, clientY: 400 }, { clientX: 300, clientY: 400 }]);
                advanceTime(40);
                h.touchMove([{ clientX: 80, clientY: 400 }, { clientX: 320, clientY: 400 }]); // zoom in
                advanceTime(40);
                h.touchMove([{ clientX: 120, clientY: 400 }, { clientX: 280, clientY: 400 }]); // pinch back to 1x
                assert.equal(h.controller.currentScale, 1);

                // Lift 1st finger, hold 2nd finger for 500ms, then lift
                h.touchEnd([{ clientX: 280, clientY: 400 }]);
                advanceTime(500);
                h.touchEnd([]);
                advanceTime(500);

                assert.equal(h.events.singleTaps, 0, 'slow pinch-to-1x release must NEVER trigger fullscreen');
                h.controller.destroy();
            }

            // Test J: Upward drag and diagonal horizontal drag disambiguate cleanly.
            {
                const h = createHarness();
                // Upward drag enters IGNORE and never taps
                h.touchStart([{ clientX: 200, clientY: 500 }]);
                advanceTime(40);
                h.touchMove([{ clientX: 202, clientY: 440 }]);
                h.touchEnd([]);
                advanceTime(500);
                assert.equal(h.events.singleTaps, 0);
                assert.equal(h.events.swipeDowns, 0);

                // Slightly diagonal horizontal swipe locks into SWIPING_X, NOT SWIPING_Y
                h.touchStart([{ clientX: 280, clientY: 400 }]);
                advanceTime(30);
                h.touchMove([{ clientX: 250, clientY: 418 }]); // dx=-30, dy=+18 -> horizontal wins
                assert.equal(h.controller.gestureState, 'SWIPING_X');
                h.touchEnd([]);
                advanceTime(500);
                assert.equal(h.events.swipeDowns, 0);
                assert.equal(h.events.singleTaps, 0);
                h.controller.destroy();
            }

            // Test K: destroy() cancels both singleTapTimeout and swipeCommitTimeout (no stale callbacks).
            {
                const h = createHarness();
                h.touchStart([{ clientX: 200, clientY: 400 }]);
                advanceTime(30);
                h.touchEnd([]);
                h.controller.destroy();
                advanceTime(500);
                assert.equal(h.events.singleTaps, 0, 'destroy cancels pending single tap');

                const h2 = createHarness();
                h2.touchStart([{ clientX: 280, clientY: 400 }]);
                advanceTime(30);
                h2.touchMove([{ clientX: 140, clientY: 400 }]);
                h2.touchEnd([]);
                h2.controller.destroy();
                advanceTime(500);
                assert.deepEqual(h2.events.swipes, [], 'destroy cancels pending swipe commit timer');
            }

            console.log('MEDIA_ZOOM_GESTURE_JS_OK');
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
        Assert.Contains("MEDIA_ZOOM_GESTURE_JS_OK", stdout);
    }
}

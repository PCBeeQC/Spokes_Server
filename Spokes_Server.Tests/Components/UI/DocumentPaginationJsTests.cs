using System.Diagnostics;
using System.IO;
using System.Text;

namespace Spokes_Server.Tests.Components.UI;

/// <summary>
/// Executes the real client-side document pagination helpers (wwwroot/js/spokes-app.js) in Node.js
/// to verify CSS-derived content budgets, override clamping, leading top-margin normalization,
/// orphan-safe overflow spilling, force-break preservation, and multi-pass page re-numbering.
/// </summary>
public sealed class DocumentPaginationJsTests : IDisposable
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
    public async Task DocumentPaginationJs_BudgetNormalizationOverflowGuardAndPageNumbering_BehaveCorrectly()
    {
        var serverRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Spokes_Server"));
        var scriptPath = Path.Combine(serverRoot, "wwwroot", "js", "spokes-app.js");
        Assert.True(File.Exists(scriptPath), $"Missing {scriptPath}");

        var tempDir = Path.Combine(Path.GetTempPath(), $"spokes_pagination_js_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        _tempDirs.Add(tempDir);
        File.Copy(scriptPath, Path.Combine(tempDir, "spokes-app.js"));

        const string runnerScript = """
            import assert from 'node:assert/strict';
            import fs from 'node:fs';
            import vm from 'node:vm';

            // Minimal DOM element implementation to exercise real SpokesPagination and paginateSections code.
            class FakeClassList {
                constructor(el) {
                    this.el = el;
                    this.set = new Set();
                }
                add(...names) { names.forEach(n => n && this.set.add(n)); }
                remove(...names) { names.forEach(n => this.set.delete(n)); }
                contains(name) { return this.set.has(name); }
                toString() { return Array.from(this.set).join(' '); }
            }

            class FakeElement {
                constructor(tagName, classNames = '', textContent = '') {
                    this.tagName = tagName.toUpperCase();
                    this.classList = new FakeClassList(this);
                    classNames.split(/\s+/).filter(Boolean).forEach(c => this.classList.add(c));
                    this._textContent = textContent;
                    this.children = [];
                    this.parentElement = null;
                    this.attributes = new Map();
                    this.style = {};
                    this._rect = { top: 0, bottom: 0, height: 0, width: 816 };
                    this._marginBottom = 0;
                    this.complete = true;
                }
                get className() { return this.classList.toString(); }
                set className(val) {
                    this.classList.set.clear();
                    String(val || '').split(/\s+/).filter(Boolean).forEach(c => this.classList.add(c));
                }
                get firstElementChild() { return this.children[0] || null; }
                get textContent() {
                    if (this.children.length === 0) return this._textContent;
                    return this.children.map(c => c.textContent).join('');
                }
                set textContent(v) {
                    this._textContent = String(v ?? '');
                    this.children = [];
                }
                appendChild(child) {
                    if (child.parentElement) child.remove();
                    child.parentElement = this;
                    this.children.push(child);
                    return child;
                }
                remove() {
                    if (!this.parentElement) return;
                    const idx = this.parentElement.children.indexOf(this);
                    if (idx >= 0) this.parentElement.children.splice(idx, 1);
                    this.parentElement = null;
                }
                replaceWith(newEl) {
                    if (!this.parentElement) return;
                    const parent = this.parentElement;
                    const idx = parent.children.indexOf(this);
                    if (idx >= 0) {
                        newEl.parentElement = parent;
                        parent.children[idx] = newEl;
                        this.parentElement = null;
                    }
                }
                insertAdjacentElement(pos, el) {
                    if (pos !== 'afterend' || !this.parentElement) return;
                    const parent = this.parentElement;
                    const idx = parent.children.indexOf(this);
                    el.parentElement = parent;
                    parent.children.splice(idx + 1, 0, el);
                }
                setAttribute(k, v) { this.attributes.set(k, String(v)); }
                getAttribute(k) { return this.attributes.has(k) ? this.attributes.get(k) : null; }
                removeAttribute(k) { this.attributes.delete(k); }
                closest(selector) {
                    let cur = this;
                    while (cur) {
                        if (matchesSelector(cur, selector)) return cur;
                        cur = cur.parentElement;
                    }
                    return null;
                }
                querySelectorAll(selector) {
                    const selectors = selector.split(',').map(s => s.trim()).filter(Boolean);
                    const result = [];
                    const walk = (node) => {
                        for (const child of node.children) {
                            if (selectors.some(sel => matchesSelector(child, sel))) {
                                result.push(child);
                            }
                            walk(child);
                        }
                    };
                    walk(this);
                    return result;
                }
                querySelector(selector) {
                    return this.querySelectorAll(selector)[0] || null;
                }
                contains(target) {
                    let cur = target;
                    while (cur) {
                        if (cur === this) return true;
                        cur = cur.parentElement;
                    }
                    return false;
                }
                cloneNode(deep = false) {
                    const clone = new FakeElement(this.tagName, this.className, this._textContent);
                    for (const [k, v] of this.attributes.entries()) clone.attributes.set(k, v);
                    clone.style = { ...this.style };
                    clone._rect = { ...this._rect };
                    clone._marginBottom = this._marginBottom;
                    if (deep) {
                        for (const child of this.children) {
                            clone.appendChild(child.cloneNode(true));
                        }
                    }
                    return clone;
                }
                getBoundingClientRect() {
                    return { ...this._rect };
                }
                addEventListener() {}
            }

            function matchesSelector(el, sel) {
                if (/^[a-zA-Z][a-zA-Z0-9]*$/.test(sel)) {
                    return el.tagName === sel.toUpperCase();
                }
                if (sel.startsWith('.')) {
                    const m = sel.match(/^\.([a-zA-Z0-9_-]+)(?:\[([a-zA-Z0-9_-]+)\])?$/);
                    if (m) {
                        return el.classList.contains(m[1]) && (!m[2] || el.attributes.has(m[2]));
                    }
                    // e.g. ".fill-remaining-space img"
                    if (sel === '.fill-remaining-space img') {
                        return el.tagName === 'IMG' && Boolean(el.closest('.fill-remaining-space'));
                    }
                }
                const attrEq = sel.match(/^\[([a-zA-Z0-9_-]+)="([^"]*)"\]$/);
                if (attrEq) {
                    return el.getAttribute(attrEq[1]) === attrEq[2];
                }
                const attrOnly = sel.match(/^\[([a-zA-Z0-9_-]+)\]$/);
                if (attrOnly) {
                    return el.attributes.has(attrOnly[1]);
                }
                return false;
            }

            const body = new FakeElement('body');
            const fakeDocument = {
                body,
                fonts: { ready: Promise.resolve() },
                createElement: (tag) => new FakeElement(tag),
                getElementById: (id) => body.querySelectorAll('div').find(e => e.getAttribute('id') === id) || null,
                querySelector: (sel) => body.querySelector(sel),
                querySelectorAll: (sel) => body.querySelectorAll(sel),
                addEventListener: () => {},
                removeEventListener: () => {},
                documentElement: { style: { setProperty: () => {} } }
            };

            const sandbox = {
                window: null,
                document: fakeDocument,
                navigator: { userAgent: 'NodeTest', platform: 'Win32', maxTouchPoints: 0 },
                console,
                setTimeout,
                clearTimeout,
                setInterval,
                clearInterval,
                Promise,
                Math,
                Number,
                Array,
                Set,
                Map,
                Object,
                String,
                Boolean,
                parseInt,
                parseFloat
            };
            sandbox.window = sandbox;
            sandbox.getComputedStyle = (el) => ({
                marginBottom: String(el._marginBottom || 0),
                getPropertyValue: (prop) => prop === '--print-safety-buffer' ? '24px' : ''
            });
            sandbox.addEventListener = () => {};
            sandbox.removeEventListener = () => {};

            const source = fs.readFileSync('./spokes-app.js', 'utf8');
            vm.runInNewContext(source, sandbox, { filename: 'spokes-app.js' });

            const api = sandbox.window.SpokesPagination;
            assert.ok(api, 'SpokesPagination namespace must be exported on window');

            // 1. CSS-derived content budget & override clamping
            assert.equal(api.computeEffectiveAvailableHeight(904.82, 24, null), 880, 'US Letter compact margins minus 24px buffer');
            assert.equal(api.computeEffectiveAvailableHeight(904.82, 24, 940), 880, 'oversized override (940) must clamp to physical CSS box budget');
            assert.equal(api.computeEffectiveAvailableHeight(904.82, 24, 800), 800, 'smaller explicit override must be respected');
            assert.equal(api.computeEffectiveAvailableHeight(965.3, 24, null), 941, 'footerless page expands budget automatically');
            assert.equal(api.computeEffectiveAvailableHeight(0, 24, null), 881, 'fallback body height used if probe height is 0');

            // 2. Leading top-margin normalization (.pg-page-top)
            // 2a. Quote Page 2 pattern: .allow-break > h5.mt-6
            const bodyA = new FakeElement('div', 'print-body');
            const wrapA = new FakeElement('div', 'allow-break');
            const headingA = new FakeElement('h5', 'mt-6 mb-4', 'Présentation');
            const paraA = new FakeElement('p', '', 'Body text');
            wrapA.appendChild(headingA);
            wrapA.appendChild(paraA);
            bodyA.appendChild(wrapA);
            api.normalizeLeadingTopMargins(bodyA);
            assert.ok(wrapA.classList.contains('pg-page-top'));
            assert.ok(headingA.classList.contains('pg-page-top'));
            assert.ok(!paraA.classList.contains('pg-page-top'), 'second sibling must not receive pg-page-top');

            // 2b. Split list pattern: .allow-break > .markdown-content > ul > li > p
            const bodyB = new FakeElement('div', 'print-body');
            const wrapB = new FakeElement('div', 'allow-break');
            const mdB = new FakeElement('div', 'markdown-content allow-break');
            const ulB = new FakeElement('ul');
            const li1 = new FakeElement('li');
            const li1p = new FakeElement('p', '', 'Item 1');
            li1.appendChild(li1p);
            const li2 = new FakeElement('li', '', 'Item 2');
            ulB.appendChild(li1);
            ulB.appendChild(li2);
            mdB.appendChild(ulB);
            wrapB.appendChild(mdB);
            bodyB.appendChild(wrapB);
            api.normalizeLeadingTopMargins(bodyB);
            assert.ok(ulB.classList.contains('pg-page-top'));
            assert.ok(li1.classList.contains('pg-page-top'));
            assert.ok(li1p.classList.contains('pg-page-top'));
            assert.ok(!li2.classList.contains('pg-page-top'));

            // 2c. Atomic keep-together card (e.g. Signature card mt-8 pa-6) stops before inner children
            const bodyC = new FakeElement('div', 'print-body');
            const sigCard = new FakeElement('div', 'mt-8 pa-6 keep-together');
            const sigInner = new FakeElement('p', 'mt-4', 'Acceptance text');
            sigCard.appendChild(sigInner);
            bodyC.appendChild(sigCard);
            api.normalizeLeadingTopMargins(bodyC);
            assert.ok(sigCard.classList.contains('pg-page-top'));
            assert.ok(!sigInner.classList.contains('pg-page-top'), 'internal children of keep-together card must keep their margins');

            // 2d. Table at top of page stops before thead/tr
            const bodyD = new FakeElement('div', 'print-body');
            const tableD = new FakeElement('table');
            const theadD = new FakeElement('thead');
            tableD.appendChild(theadD);
            bodyD.appendChild(tableD);
            api.normalizeLeadingTopMargins(bodyD);
            assert.ok(tableD.classList.contains('pg-page-top'));
            assert.ok(!theadD.classList.contains('pg-page-top'));

            // 3. Orphan-safe spill count calculation
            assert.equal(api.computeSpillCountForOverflow([0], { 0: { keepWithNext: false } }), 0, 'single-block page cannot spill');
            assert.equal(api.computeSpillCountForOverflow([0, 1, 2], {
                0: { keepWithNext: false, isEmpty: false },
                1: { keepWithNext: false, isEmpty: false },
                2: { keepWithNext: false, isEmpty: false }
            }), 1, 'normal page spills trailing block only');
            assert.equal(api.computeSpillCountForOverflow([0, 1, 2], {
                0: { keepWithNext: false, isEmpty: false },
                1: { keepWithNext: true, isEmpty: false },
                2: { keepWithNext: false, isEmpty: false }
            }), 2, 'trailing block pulls preceding keepWithNext heading with it');
            assert.equal(api.computeSpillCountForOverflow([0, 1, 2, 3], {
                0: { keepWithNext: false, isEmpty: false },
                1: { keepWithNext: true, isEmpty: false },
                2: { keepWithNext: false, isEmpty: true },
                3: { keepWithNext: false, isEmpty: false }
            }), 3, 'trailing block pulls spacer + heading together');
            assert.equal(api.computeSpillCountForOverflow([0, 1], {
                0: { keepWithNext: true, isEmpty: false },
                1: { keepWithNext: false, isEmpty: false }
            }), 0, 'entire page as single heading+content chain must not strand orphan heading');

            // 4. Multi-pass page numbering preserves template when page count changes
            const container = new FakeElement('div', 'viewer-page-container');
            const makePageWithNum = () => {
                const p = new FakeElement('div', 'viewer-page');
                const f = new FakeElement('div', 'print-footer-custom');
                const num = new FakeElement('span', '', '{page} / {pages}');
                num.setAttribute('data-page-number', '');
                num.style.display = 'none';
                f.appendChild(num);
                p.appendChild(f);
                return { p, num };
            };
            const pg1 = makePageWithNum();
            const pg2 = makePageWithNum();
            container.appendChild(pg1.p);
            container.appendChild(pg2.p);
            api.updatePageNumbers(container);
            assert.equal(pg1.num.textContent, '1 / 2');
            assert.equal(pg2.num.textContent, '2 / 2');
            assert.equal(pg1.num.style.display, '');

            // Adding a 3rd page and re-running updatePageNumbers must update all pages from stored template
            const pg3 = makePageWithNum();
            container.appendChild(pg3.p);
            api.updatePageNumbers(container);
            assert.equal(pg1.num.textContent, '1 / 3');
            assert.equal(pg2.num.textContent, '2 / 3');
            assert.equal(pg3.num.textContent, '3 / 3');

            // 5. End-to-end paginateSections post-clone overflow guard + force-break preservation
            const paper = new FakeElement('div');
            paper.setAttribute('id', 'printable-area');
            const srcFooter = new FakeElement('div', 'print-footer-custom');
            const srcNum = new FakeElement('span', '', '{page} / {pages}');
            srcNum.setAttribute('data-page-number', '');
            srcNum.style.display = 'none';
            srcFooter.appendChild(srcNum);
            paper.appendChild(srcFooter);

            const srcBody = new FakeElement('div', 'print-body');
            // Page 1 blocks: 3 items that look like 860px total before cloning (fit inside 880px),
            // followed by a force-break Terms block on Page 2.
            const b0 = new FakeElement('p', '', 'Block 0'); b0._rect = { top: 0, bottom: 400, height: 400 };
            const b1 = new FakeElement('p', '', 'Block 1'); b1._rect = { top: 400, bottom: 800, height: 400 };
            const b2 = new FakeElement('p', '', 'Block 2 (overflows after clone)'); b2._rect = { top: 800, bottom: 860, height: 60 };
            const bNaturalSpacer = new FakeElement('p', '', '\u00a0'); bNaturalSpacer._rect = { top: 860, bottom: 882, height: 22 };
            const bNextHeading = new FakeElement('h3', '', 'Modele Cost+'); bNextHeading._rect = { top: 898, bottom: 922, height: 24 };
            const bNextPara = new FakeElement('p', '', 'Cost+ body paragraph'); bNextPara._rect = { top: 930, bottom: 1010, height: 80 };
            const b3 = new FakeElement('h6', 'force-break', 'Terms and Conditions'); b3._rect = { top: 1020, bottom: 1060, height: 40 };
            srcBody.appendChild(b0);
            srcBody.appendChild(b1);
            srcBody.appendChild(b2);
            srcBody.appendChild(bNaturalSpacer);
            srcBody.appendChild(bNextHeading);
            srcBody.appendChild(bNextPara);
            srcBody.appendChild(b3);
            paper.appendChild(srcBody);
            body.appendChild(paper);

            // Simulate live layout: probe body = 905px, cloned page body = 905px (bottom = 905),
            // and when all 3 blocks (b0+b1+b2) render together, b2's bottom hits 920 (> 903) triggering spill!
            const origGetRect = FakeElement.prototype.getBoundingClientRect;
            FakeElement.prototype.getBoundingClientRect = function() {
                if (this.classList.contains('print-body') && this.parentElement?.classList.contains('viewer-page')) {
                    return { top: 0, bottom: 905, height: 905, width: 816 };
                }
                if (this.getAttribute('data-pg-rendered') === 'true') {
                    const parentBody = this.parentElement;
                    if (parentBody && parentBody.textContent.includes('Block 0') && this._textContent.includes('Block 2')) {
                        return { top: 860, bottom: 920, height: 60, width: 665 };
                    }
                    return { top: 0, bottom: 400, height: 400, width: 665 };
                }
                return origGetRect.call(this);
            };

            await sandbox.window.paginateSections('printable-area', null);

            const paginated = fakeDocument.querySelector('[data-paginated-for="printable-area"]');
            assert.ok(paginated, 'paginated container must be created');
            assert.equal(paper.getAttribute('data-pagination-complete'), 'true');
            assert.equal(paper.style.display, 'none');

            const finalPages = paginated.querySelectorAll('.viewer-page');
            assert.equal(finalPages.length, 3, 'Block 2 spills onto Modele Cost+ page while force-break Terms stays separate');
            assert.ok(finalPages[0].querySelector('.print-body').textContent.includes('Block 0'));
            assert.ok(finalPages[0].querySelector('.print-body').textContent.includes('Block 1'));
            assert.ok(!finalPages[0].querySelector('.print-body').textContent.includes('Block 2'));
            assert.ok(finalPages[1].querySelector('.print-body').textContent.includes('Block 2'), 'spilled block goes to page 2');
            assert.ok(finalPages[1].querySelector('.print-body').textContent.includes('Modele Cost+'), 'heading follows spilled block without leading &nbsp; spacer');
            assert.ok(!finalPages[1].querySelector('.print-body').textContent.includes('\u00a0'), 'leading &nbsp; spacer stripped on natural page break');
            assert.ok(!finalPages[1].querySelector('.print-body').textContent.includes('Terms'), 'force-break page stays separate');
            assert.ok(finalPages[2].querySelector('.print-body').textContent.includes('Terms'), 'Terms stays on page 3');
            assert.equal(finalPages[2].querySelector('.print-body').firstElementChild.tagName, 'H6');
            assert.ok(finalPages[2].querySelector('.print-body').firstElementChild.classList.contains('pg-page-top'));

            // Verify flex-column DOM order (.print-body BEFORE .print-footer-custom) and final page numbers
            finalPages.forEach((pg, idx) => {
                assert.equal(pg.children[0].classList.contains('print-body'), true, 'print-body must precede footer in flex column');
                assert.equal(pg.children[1].classList.contains('print-footer-custom'), true, 'footer must follow print-body');
                assert.equal(pg.querySelector('[data-page-number]').textContent, `${idx + 1} / 3`);
            });
            assert.equal(paginated.querySelectorAll('[data-pg-rendered]').length, 0, 'temporary markers cleaned up');

            console.log('DOCUMENT_PAGINATION_JS_OK');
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
        Assert.Contains("DOCUMENT_PAGINATION_JS_OK", stdout);
    }
}

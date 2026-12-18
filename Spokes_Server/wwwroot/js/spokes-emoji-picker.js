// Spokes client-side emoji & GIF picker (ES module).
//
// Interaction latency budget: opening, searching, scrolling and inserting emoji never touch the
// Blazor circuit. The only network traffic is background HTTP to /spokesapi/chat/picker
// (recents + GIF search) and a single Blazor event / JS-invokable call when the pick changes
// server-owned state (reactions, pending GIF chips, poll option emoji).
//
// Pure helpers (buildEmojiIndex, searchEmojis, findEmojiAutocompleteToken, applyEmojiAutocomplete,
// emojiShortcode, promoteRecent) never touch the DOM so they can be unit-tested in Node.

export const MAX_RECENT_EMOJIS = 27;
export const MAX_RECENT_GIFS = 20;
export const AUTOCOMPLETE_LIMIT = 10;
export const AUTOCOMPLETE_MIN_QUERY = 2;
export const GIF_AUTO_SEARCH_MIN_QUERY = 2;

const API_BASE = '/spokesapi/chat/picker';
const GIF_SEARCH_DEBOUNCE_MS = 400;
const GIF_CACHE_MAX_ENTRIES = 50;
const GIF_CACHE_TTL_MS = 10 * 60 * 1000;
const BACKSTACK_KEY = 'emojiPicker';
const RECENT_CATEGORY = 'Recent';

// ---------------------------------------------------------------------------------------------
// Pure helpers
// ---------------------------------------------------------------------------------------------

/**
 * Builds the in-memory search index from gemoji entries ({ emoji, description, category, aliases, tags }).
 * Keywords mirror the historical server behaviour: description + aliases + tags (lower-cased) + glyph.
 */
export function buildEmojiIndex(entries) {
    const categories = [];
    const byName = new Map();
    const all = [];
    const seen = new Set();

    for (const entry of Array.isArray(entries) ? entries : []) {
        const glyph = entry && typeof entry.emoji === 'string' ? entry.emoji : '';
        if (!glyph || seen.has(glyph)) continue;
        seen.add(glyph);

        const categoryName = entry.category || 'Symbols';
        let category = byName.get(categoryName);
        if (!category) {
            category = { name: categoryName, items: [] };
            byName.set(categoryName, category);
            categories.push(category);
        }

        const aliases = Array.isArray(entry.aliases) ? entry.aliases.filter(Boolean) : [];
        const tags = Array.isArray(entry.tags) ? entry.tags.filter(Boolean) : [];
        const words = [entry.description || '', ...aliases, ...tags].filter(Boolean);
        const item = {
            emoji: glyph,
            keywords: `${words.join(' ').toLowerCase()} ${glyph}`,
            shortcode: aliases[0] || (entry.description || '').split(' ')[0] || ''
        };
        category.items.push(item);
        all.push(item);
    }

    return { categories, all, byEmoji: new Map(all.map((i) => [i.emoji, i])) };
}

/** Returns matching emoji glyphs in category order (case-insensitive substring match on keywords). */
export function searchEmojis(index, query, limit = Number.POSITIVE_INFINITY) {
    const q = (query || '').trim().toLowerCase();
    if (!index || !q) return [];
    const results = [];
    for (const item of index.all) {
        if (item.keywords.includes(q)) {
            results.push(item.emoji);
            if (results.length >= limit) break;
        }
    }
    return results;
}

/** ":grinning:" style label for an emoji (first gemoji alias), or '' when unknown. */
export function emojiShortcode(index, emoji) {
    const item = index && index.byEmoji ? index.byEmoji.get(emoji) : null;
    return item && item.shortcode ? `:${item.shortcode}:` : '';
}

/**
 * Finds the ":query" token immediately before the caret. The colon must start the text or follow
 * whitespace, the query must be at least AUTOCOMPLETE_MIN_QUERY characters and contain no
 * whitespace or further colons. Returns { start, end, query } or null.
 */
export function findEmojiAutocompleteToken(text, caret) {
    if (typeof text !== 'string') return null;
    const end = Math.max(0, Math.min(typeof caret === 'number' ? caret : text.length, text.length));
    const before = text.slice(0, end);
    const colon = before.lastIndexOf(':');
    if (colon < 0) return null;
    if (colon > 0 && !/\s/.test(before[colon - 1])) return null;
    const query = before.slice(colon + 1);
    if (query.length < AUTOCOMPLETE_MIN_QUERY || /[\s:]/.test(query)) return null;
    return { start: colon, end, query: query.toLowerCase() };
}

/**
 * Replaces only the autocomplete token with the emoji (plus a trailing space when the next
 * character is not already whitespace). Text after the caret is preserved.
 */
export function applyEmojiAutocomplete(text, token, emoji) {
    const source = typeof text === 'string' ? text : '';
    if (!token) return { text: source, caret: source.length };
    const after = source.slice(token.end);
    const spacer = after.length > 0 && /^\s/.test(after) ? '' : ' ';
    const insertion = `${emoji}${spacer}`;
    return {
        text: source.slice(0, token.start) + insertion + after,
        caret: token.start + insertion.length
    };
}

/** Moves value to the front, removes duplicates and caps the list. */
export function promoteRecent(list, value, max) {
    const result = [value];
    for (const item of Array.isArray(list) ? list : []) {
        if (result.length >= max) break;
        if (item !== value) result.push(item);
    }
    return result;
}

// ---------------------------------------------------------------------------------------------
// Module state
// ---------------------------------------------------------------------------------------------

/** Normalizes a GIF search query to match server/relay cache key normalization. */
export function normalizeGifQuery(query) {
    return (query || '').trim().replace(/\s+/g, ' ').toLowerCase();
}

/** Returns true when a query is long enough to trigger automatic search-as-you-type. */
export function shouldAutoSearchGif(query, minLength = GIF_AUTO_SEARCH_MIN_QUERY) {
    return normalizeGifQuery(query).length >= minLength;
}

/** Bounded LRU + TTL cache for client-side GIF search pages. */
export function createGifSearchCache(maxEntries = GIF_CACHE_MAX_ENTRIES, ttlMs = GIF_CACHE_TTL_MS) {
    const entries = new Map();
    return {
        get(key, now = Date.now()) {
            const entry = entries.get(key);
            if (!entry) return null;
            if (now - entry.storedAt > ttlMs) {
                entries.delete(key);
                return null;
            }
            // Promote to most-recently-used.
            entries.delete(key);
            entries.set(key, entry);
            return entry.value;
        },
        set(key, value, now = Date.now()) {
            if (entries.has(key)) entries.delete(key);
            entries.set(key, { value, storedAt: now });
            while (entries.size > maxEntries) {
                const oldestKey = entries.keys().next().value;
                entries.delete(oldestKey);
            }
        },
        clear() {
            entries.clear();
        },
        get size() {
            return entries.size;
        }
    };
}

const state = {
    config: { strings: {}, categories: {}, gifs: { enabled: false, provider: '' } },
    dataUrl: '/data/emoji.json',
    index: null,
    indexPromise: null,
    recents: { emojis: [], gifs: [] },
    recentsPromise: null,
    gifCache: createGifSearchCache(),
    picker: null,
    escapeBound: false
};

export function configure(config, dataUrl) {
    if (config && typeof config === 'object') {
        const prevProvider = state.config.gifs && state.config.gifs.provider;
        const nextGifs = config.gifs || { enabled: false, provider: '' };
        if (prevProvider !== nextGifs.provider) {
            state.gifCache.clear();
        }
        state.config = {
            strings: config.strings || {},
            categories: config.categories || {},
            gifs: nextGifs
        };
    }
    if (dataUrl) state.dataUrl = dataUrl;
}

function t(key, fallback) {
    const value = state.config.strings ? state.config.strings[key] : null;
    return value || fallback;
}

function categoryLabel(name) {
    return (state.config.categories && state.config.categories[name]) || name;
}

export function loadIndex() {
    if (state.index) return Promise.resolve(state.index);
    if (!state.indexPromise) {
        state.indexPromise = fetch(state.dataUrl, { credentials: 'same-origin' })
            .then((r) => {
                if (!r.ok) throw new Error(`emoji data HTTP ${r.status}`);
                return r.json();
            })
            .then((entries) => {
                state.index = buildEmojiIndex(entries);
                return state.index;
            })
            .catch((err) => {
                state.indexPromise = null;
                throw err;
            });
    }
    return state.indexPromise;
}

export function refreshRecents() {
    if (!state.recentsPromise) {
        state.recentsPromise = fetch(`${API_BASE}/recents`, { credentials: 'same-origin', headers: { Accept: 'application/json' } })
            .then((r) => (r.ok ? r.json() : null))
            .then((dto) => {
                if (dto) {
                    state.recents = {
                        emojis: Array.isArray(dto.emojis) ? dto.emojis : [],
                        gifs: Array.isArray(dto.gifs) ? dto.gifs : []
                    };
                }
                return state.recents;
            })
            .catch(() => state.recents)
            .finally(() => { state.recentsPromise = null; });
    }
    return state.recentsPromise;
}

/** Idle warm-up: downloads the (immutable, cached) emoji dataset and the user's recents. */
export function prewarm() {
    loadIndex().catch(() => {});
    refreshRecents();
}

function postJson(path, body) {
    try {
        fetch(`${API_BASE}/${path}`, {
            method: 'POST',
            credentials: 'same-origin',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(body),
            keepalive: true
        }).catch(() => {});
    } catch (e) { /* best effort */ }
}

function recordEmoji(emoji) {
    state.recents.emojis = promoteRecent(state.recents.emojis, emoji, MAX_RECENT_EMOJIS);
    postJson('recents/emoji', { emoji });
}

function recordGif(url) {
    state.recents.gifs = promoteRecent(state.recents.gifs, url, MAX_RECENT_GIFS);
    postJson('recents/gif', { url });
}

// ---------------------------------------------------------------------------------------------
// DOM helpers
// ---------------------------------------------------------------------------------------------

function el(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined && text !== null) node.textContent = text;
    return node;
}

function resolveTextarea(targetId) {
    if (!targetId) return null;
    const container = document.getElementById(targetId);
    if (!container) return null;
    return container.matches('textarea, input') ? container : container.querySelector('textarea, input');
}

/** Inserts text at the caret of a textarea and lets the owner's existing 'input' pipeline sync it. */
export function insertAtCursor(textarea, text, focus) {
    if (!textarea || !text) return false;
    const value = textarea.value || '';
    const start = typeof textarea.selectionStart === 'number' ? textarea.selectionStart : value.length;
    const end = typeof textarea.selectionEnd === 'number' ? textarea.selectionEnd : value.length;
    textarea.value = value.slice(0, start) + text + value.slice(end);
    const caret = start + text.length;
    try { textarea.setSelectionRange(caret, caret); } catch (e) { /* ignore */ }
    if (focus) textarea.focus();
    textarea.dispatchEvent(new Event('input', { bubbles: true }));
    return true;
}

function parseAspectRatio(url) {
    const idx = typeof url === 'string' ? url.indexOf('#ar=') : -1;
    if (idx < 0) return { src: url, ratio: null };
    const ratio = parseFloat(url.slice(idx + 4));
    return { src: url.slice(0, idx), ratio: Number.isFinite(ratio) && ratio > 0 ? ratio : null };
}

function isNarrowViewport() {
    return typeof window !== 'undefined' && window.innerWidth < 600;
}

function prefersFinePointer() {
    try { return window.matchMedia('(pointer: fine)').matches; } catch (e) { return true; }
}

// ---------------------------------------------------------------------------------------------
// Picker UI
// ---------------------------------------------------------------------------------------------

/**
 * Opens the picker.
 * options: {
 *   onEmoji(emoji), onGif(url), onClear(),   // callbacks
 *   gifs: bool, allowClear: bool, value: string,
 *   presentation: 'anchored' | 'sheet' | 'auto', closeOnEmoji: bool, autoFocusSearch: bool
 * }
 */
export function open(anchor, options) {
    close();
    const opts = Object.assign({ presentation: 'auto', closeOnEmoji: true }, options || {});
    const presentation = opts.presentation === 'auto'
        ? (isNarrowViewport() ? 'sheet' : 'anchored')
        : opts.presentation;
    const gifsEnabled = Boolean(opts.gifs && state.config.gifs && state.config.gifs.enabled);
    const autoFocusSearch = opts.autoFocusSearch !== undefined
        ? Boolean(opts.autoFocusSearch)
        : presentation === 'anchored' && prefersFinePointer();

    const picker = {
        anchor,
        trigger: opts.trigger || anchor,
        opts,
        presentation,
        gifsEnabled,
        tab: 'emoji',
        layer: null,
        panel: null,
        search: null,
        body: null,
        gif: { query: '', results: [], hasMore: false, nextOffset: 0, nextCursor: '', loading: false, error: '', appendError: '', controller: null, timer: null, observer: null }
    };
    state.picker = picker;

    const layer = el('div', `spokes-emoji-layer spokes-emoji-layer-${presentation}`);
    const panel = el('div', 'emoji-picker spokes-emoji-panel mud-paper mud-elevation-6');
    panel.setAttribute('role', 'dialog');
    layer.appendChild(panel);
    picker.layer = layer;
    picker.panel = panel;

    // Click-away: the layer swallows the whole click (no click-through to Blazor handlers underneath).
    layer.addEventListener('click', (e) => {
        e.stopPropagation();
        if (e.target === layer) close();
    });

    if (gifsEnabled) {
        const tabs = el('div', 'spokes-emoji-tabs');
        const emojiTab = el('button', 'spokes-emoji-tab is-active', t('emojis', 'Emojis'));
        emojiTab.type = 'button';
        emojiTab.dataset.tab = 'emoji';
        const gifTab = el('button', 'spokes-emoji-tab', t('gifs', 'GIFs'));
        gifTab.type = 'button';
        gifTab.dataset.tab = 'gif';
        tabs.append(emojiTab, gifTab);
        tabs.addEventListener('click', (e) => {
            const btn = e.target.closest('[data-tab]');
            if (!btn || btn.dataset.tab === picker.tab) return;
            picker.tab = btn.dataset.tab;
            emojiTab.classList.toggle('is-active', picker.tab === 'emoji');
            gifTab.classList.toggle('is-active', picker.tab === 'gif');
            updateSearchPlaceholder(picker);
            renderBody(picker);
            if (autoFocusSearch) picker.search.focus();
        });
        panel.appendChild(tabs);
    }

    if (opts.allowClear && opts.value) {
        const clearRow = el('div', 'spokes-emoji-clear-row');
        const clearBtn = el('button', 'spokes-emoji-clear', t('removeEmoji', 'Remove Emoji'));
        clearBtn.type = 'button';
        clearBtn.addEventListener('click', () => {
            const cb = opts.onClear;
            close();
            if (typeof cb === 'function') cb();
        });
        clearRow.appendChild(clearBtn);
        panel.appendChild(clearRow);
    }

    const search = el('input', 'spokes-emoji-search');
    search.type = 'text';
    search.autocomplete = 'off';
    search.spellcheck = false;
    picker.search = search;
    updateSearchPlaceholder(picker);
    search.addEventListener('input', () => onSearchInput(picker));
    search.addEventListener('keydown', (e) => {
        if (e.key === 'Enter') {
            e.preventDefault();
            if (picker.tab === 'emoji') {
                const first = picker.body.querySelector('.emoji-item');
                if (first) pickEmoji(picker, first.dataset.emoji);
            } else {
                if (picker.gif.timer) {
                    clearTimeout(picker.gif.timer);
                    picker.gif.timer = null;
                }
                runGifSearch(picker, false, true);
            }
        }
    });
    panel.appendChild(search);

    const body = el('div', 'spokes-emoji-body');
    picker.body = body;
    body.addEventListener('click', (e) => onBodyClick(picker, e));
    panel.appendChild(body);

    document.body.appendChild(layer);
    position(picker);
    renderBody(picker);
    bindGlobalListeners();

    if (window.SpokesBridge && window.SpokesBridge.backStack) {
        window.SpokesBridge.backStack.push(BACKSTACK_KEY, () => close({ fromBack: true }), { source: 'emoji-picker' });
    }

    if (autoFocusSearch) {
        search.focus({ preventScroll: true });
    }

    loadIndex().then(() => {
        if (state.picker === picker && picker.tab === 'emoji') renderBody(picker);
    }).catch(() => {});

    refreshRecents().then(() => {
        if (state.picker === picker && !picker.search.value) renderBody(picker);
    });

    return picker;
}

export function close(closeOptions) {
    const picker = state.picker;
    if (!picker) return;
    state.picker = null;
    if (picker.gif.controller) { try { picker.gif.controller.abort(); } catch (e) { /* ignore */ } }
    if (picker.gif.timer) clearTimeout(picker.gif.timer);
    if (picker.gif.observer) picker.gif.observer.disconnect();
    if (picker.layer && picker.layer.parentNode) picker.layer.parentNode.removeChild(picker.layer);
    if (!(closeOptions && closeOptions.fromBack) && window.SpokesBridge && window.SpokesBridge.backStack) {
        window.SpokesBridge.backStack.remove(BACKSTACK_KEY, { popHistory: false });
    }
}

export function isOpen() {
    return Boolean(state.picker);
}

function bindGlobalListeners() {
    if (state.escapeBound) return;
    state.escapeBound = true;
    // Capture phase so Escape closes the picker without also closing a MudDialog behind it.
    document.addEventListener('keydown', (e) => {
        if (e.key === 'Escape' && state.picker) {
            e.preventDefault();
            e.stopPropagation();
            close();
        }
    }, true);
    window.addEventListener('resize', () => { if (state.picker) position(state.picker); });
    if (window.visualViewport) {
        window.visualViewport.addEventListener('resize', () => { if (state.picker) position(state.picker); });
    }
    document.addEventListener('scroll', (e) => {
        const picker = state.picker;
        if (!picker || (picker.panel && picker.panel.contains(e.target))) return;
        position(picker);
    }, true);
}

function position(picker) {
    const panel = picker.panel;
    if (picker.presentation === 'sheet') return;
    const margin = 8;
    const vw = window.innerWidth;
    const vh = window.innerHeight;
    let rect = picker.anchor && picker.anchor.isConnected ? picker.anchor.getBoundingClientRect() : null;
    if (rect && rect.width === 0 && rect.height === 0) rect = null;
    // Anchors can be moved or hidden while the picker is open (e.g. the shared desktop hover toolbar
    // detaches on mouseleave): keep the last known anchor geometry instead of jumping.
    rect = rect || picker.lastRect || { top: vh / 2, bottom: vh / 2, left: vw / 2, right: vw / 2 };
    picker.lastRect = { top: rect.top, bottom: rect.bottom, left: rect.left, right: rect.right };
    const width = Math.min(352, vw - margin * 2);
    const spaceAbove = rect.top - margin;
    const spaceBelow = vh - rect.bottom - margin;
    const placeAbove = spaceAbove >= Math.min(420, spaceBelow) || spaceAbove >= 320;
    const height = Math.max(200, Math.min(420, (placeAbove ? spaceAbove : spaceBelow) - 4));

    let left = rect.right - width;
    left = Math.max(margin, Math.min(left, vw - width - margin));

    panel.style.width = `${width}px`;
    panel.style.maxHeight = `${height}px`;
    panel.style.left = `${left}px`;
    if (placeAbove) {
        panel.style.top = '';
        panel.style.bottom = `${Math.max(margin, vh - rect.top + 4)}px`;
    } else {
        panel.style.bottom = '';
        panel.style.top = `${Math.min(vh - margin - height, rect.bottom + 4)}px`;
    }
}

function updateSearchPlaceholder(picker) {
    if (picker.tab === 'gif') {
        picker.search.placeholder = state.config.gifs && state.config.gifs.provider === 'Klipy'
            ? t('searchKlipy', 'Search KLIPY')
            : t('searchGifs', 'Search GIFs...');
        picker.search.value = picker.gif.query;
    } else {
        picker.search.placeholder = t('searchEmoji', 'Search emoji...');
    }
}

function onSearchInput(picker) {
    if (picker.tab === 'emoji') {
        renderBody(picker);
        return;
    }
    picker.gif.query = picker.search.value;
    if (picker.gif.timer) clearTimeout(picker.gif.timer);
    picker.gif.timer = setTimeout(() => runGifSearch(picker, false), GIF_SEARCH_DEBOUNCE_MS);
}

function onBodyClick(picker, e) {
    const emojiBtn = e.target.closest('.emoji-item');
    if (emojiBtn && picker.body.contains(emojiBtn)) {
        pickEmoji(picker, emojiBtn.dataset.emoji);
        return;
    }
    const gifTile = e.target.closest('[data-gif-url]');
    if (gifTile && picker.body.contains(gifTile)) {
        pickGif(picker, gifTile.dataset.gifUrl);
        return;
    }
    const retry = e.target.closest('[data-gif-retry]');
    if (retry) {
        runGifSearch(picker, retry.dataset.gifRetry === 'append', true, true);
    }
}

function pickEmoji(picker, emoji) {
    if (!emoji) return;
    recordEmoji(emoji);
    const cb = picker.opts.onEmoji;
    if (picker.opts.closeOnEmoji) close();
    if (typeof cb === 'function') cb(emoji);
}

function pickGif(picker, url) {
    if (!url) return;
    recordGif(url);
    const cb = picker.opts.onGif;
    close();
    if (typeof cb === 'function') cb(url);
}

function renderBody(picker) {
    if (picker.gif.observer) {
        picker.gif.observer.disconnect();
        picker.gif.observer = null;
    }
    const body = picker.body;
    body.replaceChildren();
    if (picker.tab === 'gif') {
        renderGifBody(picker);
    } else {
        renderEmojiBody(picker);
    }
}

function emojiButton(emoji) {
    const btn = el('button', 'emoji-item', emoji);
    btn.type = 'button';
    btn.dataset.emoji = emoji;
    btn.title = emoji;
    return btn;
}

function renderEmojiSection(body, label, emojis) {
    const section = el('div', 'spokes-emoji-section');
    if (label) section.appendChild(el('div', 'spokes-emoji-category', label));
    const grid = el('div', 'spokes-emoji-grid');
    const frag = document.createDocumentFragment();
    for (const emoji of emojis) frag.appendChild(emojiButton(emoji));
    grid.appendChild(frag);
    section.appendChild(grid);
    body.appendChild(section);
}

function renderEmojiBody(picker) {
    const body = picker.body;
    const query = picker.search.value.trim();
    const index = state.index;

    if (query) {
        if (!index) return;
        const matches = searchEmojis(index, query);
        if (matches.length === 0) {
            body.appendChild(el('div', 'spokes-emoji-empty', t('noEmojis', 'No emojis found')));
            return;
        }
        renderEmojiSection(body, null, matches);
        return;
    }

    if (state.recents.emojis.length > 0) {
        renderEmojiSection(body, categoryLabel(RECENT_CATEGORY), state.recents.emojis);
    }
    if (!index) return;
    for (const category of index.categories) {
        renderEmojiSection(body, categoryLabel(category.name), category.items.map((i) => i.emoji));
    }
}

function gifTile(url, previewUrl, ratio) {
    const tile = el('div', 'gif-picker-tile');
    tile.dataset.gifUrl = url;
    if (ratio) tile.style.aspectRatio = String(ratio);
    else tile.style.minHeight = '100px';
    const img = el('img', 'gif-item');
    img.src = previewUrl;
    img.alt = 'GIF';
    img.loading = 'lazy';
    img.decoding = 'async';
    if (ratio) {
        img.style.height = '100%';
        img.style.objectFit = 'cover';
    }
    tile.appendChild(img);
    return tile;
}

function renderGifColumns(body, tiles) {
    const row = el('div', 'spokes-gif-columns');
    const left = el('div', 'spokes-gif-column');
    const right = el('div', 'spokes-gif-column');
    tiles.forEach((tile, i) => (i % 2 === 0 ? left : right).appendChild(tile));
    row.append(left, right);
    body.appendChild(row);
}

function renderGifBody(picker) {
    const body = picker.body;
    const g = picker.gif;
    const query = (picker.search.value || '').trim();

    if (g.loading && g.results.length === 0) {
        body.appendChild(el('div', 'spokes-emoji-loading'));
        return;
    }
    if (g.error && g.results.length === 0) {
        const box = el('div', 'spokes-emoji-empty');
        box.appendChild(el('div', 'spokes-emoji-error', g.error));
        const retry = el('button', 'spokes-emoji-retry', t('retry', 'Retry'));
        retry.type = 'button';
        retry.dataset.gifRetry = 'initial';
        box.appendChild(retry);
        body.appendChild(box);
        return;
    }
    if (g.results.length > 0) {
        renderGifColumns(body, g.results.map((r) => {
            const finalUrl = r.aspectRatio ? `${r.url}#ar=${r.aspectRatio}` : r.url;
            return gifTile(finalUrl, r.previewUrl || r.url, r.aspectRatio);
        }));
        if (g.loading) {
            body.appendChild(el('div', 'spokes-emoji-loading'));
        } else if (g.appendError) {
            const box = el('div', 'spokes-emoji-empty');
            box.appendChild(el('div', 'spokes-emoji-error', g.appendError));
            const retry = el('button', 'spokes-emoji-retry', t('retry', 'Retry'));
            retry.type = 'button';
            retry.dataset.gifRetry = 'append';
            box.appendChild(retry);
            body.appendChild(box);
        } else if (g.hasMore) {
            const sentinel = el('div', 'spokes-gif-sentinel');
            body.appendChild(sentinel);
            if (typeof IntersectionObserver === 'function') {
                g.observer = new IntersectionObserver((entries) => {
                    if (!entries.some((en) => en.isIntersecting)) return;
                    // Never eagerly auto-fetch page 2 before the user scrolls when page 1 already fills the viewport.
                    if (body.scrollTop === 0 && body.scrollHeight > body.clientHeight) return;
                    runGifSearch(picker, true);
                }, { root: body, rootMargin: '60px' });
                g.observer.observe(sentinel);
            }
        }
        return;
    }
    if (query && g.lastQuery === query) {
        body.appendChild(el('div', 'spokes-emoji-empty', t('noGifs', 'No GIFs found')));
        return;
    }
    if (state.recents.gifs.length > 0) {
        body.appendChild(el('div', 'spokes-emoji-category', categoryLabel(RECENT_CATEGORY)));
        renderGifColumns(body, state.recents.gifs.map((url) => {
            const parsed = parseAspectRatio(url);
            return gifTile(url, parsed.src, parsed.ratio);
        }));
        return;
    }
    body.appendChild(el('div', 'spokes-emoji-empty', t('typeToSearchGifs', 'Type to search GIFs')));
}

function applyGifSearchPayload(g, payload, append) {
    const seen = new Set(g.results.map((r) => r.url));
    let added = 0;
    for (const item of (payload && payload.results) || []) {
        if (item && item.url && !seen.has(item.url)) {
            seen.add(item.url);
            g.results.push(item);
            added++;
        }
    }
    g.hasMore = Boolean(payload && payload.hasMore) && !(append && added === 0);
    g.nextOffset = (payload && payload.nextOffset) || 0;
    g.nextCursor = (payload && payload.nextCursor) || '';
}

async function runGifSearch(picker, append, force, bypassCache) {
    const g = picker.gif;
    const query = (picker.search.value || '').trim();
    if (!query || (!append && !force && !shouldAutoSearchGif(query))) {
        if (g.controller) g.controller.abort();
        Object.assign(g, { results: [], hasMore: false, nextOffset: 0, nextCursor: '', loading: false, error: '', appendError: '', lastQuery: '' });
        renderBody(picker);
        return;
    }
    if (append && (!g.hasMore || g.loading)) return;
    if (!append && !bypassCache && g.loading && g.lastQuery === query) return;
    if (!append && !force && g.lastQuery === query && g.results.length > 0) return;

    const normalizedQuery = normalizeGifQuery(query);
    const cacheKey = append
        ? `${normalizedQuery}|a|${g.nextCursor || g.nextOffset || 0}`
        : `${normalizedQuery}|p1`;

    if (!bypassCache) {
        const cachedPayload = state.gifCache.get(cacheKey);
        if (cachedPayload) {
            if (g.controller) g.controller.abort();
            g.controller = null;
            g.loading = false;
            g.appendError = '';
            if (!append) {
                Object.assign(g, { results: [], hasMore: false, nextOffset: 0, nextCursor: '', error: '', lastQuery: query });
            }
            applyGifSearchPayload(g, cachedPayload, append);
            renderBody(picker);
            return;
        }
    }

    if (g.controller) g.controller.abort();
    const controller = new AbortController();
    g.controller = controller;
    g.loading = true;
    if (!append) {
        Object.assign(g, { results: [], hasMore: false, nextOffset: 0, nextCursor: '', error: '', lastQuery: query });
    }
    g.appendError = '';
    renderBody(picker);

    const params = new URLSearchParams({ q: query });
    if (append) {
        params.set('append', 'true');
        params.set('offset', String(g.nextOffset || 0));
        if (g.nextCursor) params.set('cursor', g.nextCursor);
    }

    try {
        const response = await fetch(`${API_BASE}/gifs?${params.toString()}`, {
            credentials: 'same-origin',
            headers: { Accept: 'application/json' },
            signal: controller.signal
        });
        let payload = null;
        try { payload = await response.json(); } catch (e) { payload = null; }
        if (state.picker !== picker || g.controller !== controller) return;

        if (!response.ok) {
            const message = (payload && payload.error) || t('gifError', 'Error fetching GIFs. Please check your connection.');
            if (append) g.appendError = message; else g.error = message;
        } else {
            if (payload && Array.isArray(payload.results) && payload.results.length > 0) {
                state.gifCache.set(cacheKey, payload);
            }
            applyGifSearchPayload(g, payload, append);
        }
    } catch (err) {
        if (err && err.name === 'AbortError') return;
        if (state.picker !== picker || g.controller !== controller) return;
        const message = t('gifError', 'Error fetching GIFs. Please check your connection.');
        if (append) g.appendError = message; else g.error = message;
    } finally {
        if (state.picker === picker && g.controller === controller) {
            g.loading = false;
            g.controller = null;
            if (picker.tab === 'gif') renderBody(picker);
        }
    }
}

// ---------------------------------------------------------------------------------------------
// Declarative triggers ([data-spokes-emoji-trigger]) — wired by spokes-boot.js
// ---------------------------------------------------------------------------------------------

/**
 * Opens (or closes, when already open for the same trigger) the picker for a declarative trigger:
 *   data-emoji-mode="insert"   + data-emoji-target="<composer input container id>": inserts at the caret
 *                                 (picker stays open for multiple inserts); GIF picks dispatch
 *                                 'spokes-gif-picked' on the trigger.
 *   data-emoji-mode="event"    (default): dispatches 'spokes-emoji-picked' { emoji } on the trigger
 *                                 (Blazor @onemojipicked) and closes. Clearing dispatches { emoji: null }.
 *   data-emoji-gifs, data-emoji-clear, data-emoji-value, data-emoji-presentation.
 */
export function toggleForTrigger(trigger) {
    if (!trigger) return;
    if (state.picker && state.picker.trigger === trigger) {
        close();
        return;
    }

    const mode = trigger.dataset.emojiMode || 'event';
    const presentation = trigger.dataset.emojiPresentation || 'auto';
    const anchorSelector = trigger.dataset.emojiAnchorSelector;
    const anchor = (anchorSelector && typeof trigger.closest === 'function' && trigger.closest(anchorSelector)) || trigger;
    const dispatch = (name, detail) => trigger.dispatchEvent(new CustomEvent(name, { bubbles: true, detail }));

    if (mode === 'insert') {
        const targetId = trigger.dataset.emojiTarget;
        const effectivePresentation = presentation === 'auto' ? (isNarrowViewport() ? 'sheet' : 'anchored') : presentation;
        if ((effectivePresentation === 'sheet' || !prefersFinePointer() || isNarrowViewport()) &&
            document.activeElement && typeof document.activeElement.blur === 'function') {
            // Dismiss the mobile soft keyboard before the picker opens above the composer.
            document.activeElement.blur();
        }
        open(anchor, {
            trigger,
            presentation: effectivePresentation,
            gifs: trigger.dataset.emojiGifs === 'true',
            closeOnEmoji: false,
            // Focus stays in the picker so several emoji can be inserted in a row.
            onEmoji: (emoji) => insertAtCursor(resolveTextarea(targetId), emoji, false),
            onGif: (url) => dispatch('spokes-gif-picked', { url })
        });
        return;
    }

    open(anchor, {
        trigger,
        presentation,
        gifs: trigger.dataset.emojiGifs === 'true',
        allowClear: trigger.dataset.emojiClear === 'true',
        value: trigger.dataset.emojiValue || '',
        closeOnEmoji: true,
        onEmoji: (emoji) => dispatch('spokes-emoji-picked', { emoji }),
        onGif: (url) => dispatch('spokes-gif-picked', { url }),
        onClear: () => dispatch('spokes-emoji-picked', { emoji: null })
    });
}

// ---------------------------------------------------------------------------------------------
// ":emoji" autocomplete for composer textareas
// ---------------------------------------------------------------------------------------------

/** Attaches client-side ":shortcode" autocomplete to a textarea (idempotent). */
export function attachAutocomplete(textarea) {
    if (!textarea || textarea._spokesEmojiAutocomplete) return;
    loadIndex().catch(() => {});

    const ac = { popover: null, items: [], selected: 0, token: null };
    textarea._spokesEmojiAutocomplete = ac;

    const hide = () => {
        ac.items = [];
        ac.token = null;
        if (ac.popover && ac.popover.parentNode) ac.popover.parentNode.removeChild(ac.popover);
        ac.popover = null;
    };

    const apply = (emoji) => {
        if (!ac.token) return;
        const result = applyEmojiAutocomplete(textarea.value || '', ac.token, emoji);
        hide();
        textarea.value = result.text;
        try { textarea.setSelectionRange(result.caret, result.caret); } catch (e) { /* ignore */ }
        textarea.focus();
        recordEmoji(emoji);
        textarea.dispatchEvent(new Event('input', { bubbles: true }));
    };

    const render = () => {
        if (!ac.popover) {
            ac.popover = el('div', 'spokes-emoji-autocomplete mud-paper mud-elevation-4');
            ac.popover.id = `emoji-autocomplete-popover-container-${textarea.id || 'client'}`;
            ac.popover.setAttribute('role', 'listbox');
            ac.popover.addEventListener('pointerdown', (e) => {
                const item = e.target.closest('[data-index]');
                e.preventDefault(); // keep textarea focus/caret
                if (item) apply(ac.items[parseInt(item.dataset.index, 10)]);
            });
            document.body.appendChild(ac.popover);
        }
        ac.popover.replaceChildren();
        ac.items.forEach((emoji, i) => {
            const row = el('div', `emoji-autocomplete-popover-item${i === ac.selected ? ' is-selected' : ''}`);
            row.dataset.index = String(i);
            row.setAttribute('role', 'option');
            row.appendChild(el('span', 'spokes-emoji-autocomplete-glyph', emoji));
            row.appendChild(el('span', 'spokes-emoji-autocomplete-code', emojiShortcode(state.index, emoji)));
            ac.popover.appendChild(row);
        });
        const rect = textarea.getBoundingClientRect();
        const container = textarea.closest('.composer-box, .mobile-composer') || textarea;
        const crect = container.getBoundingClientRect();
        ac.popover.style.left = `${Math.max(8, crect.left)}px`;
        ac.popover.style.width = `${Math.max(220, crect.width)}px`;
        ac.popover.style.bottom = `${Math.max(8, window.innerHeight - Math.min(rect.top, crect.top) + 4)}px`;
        const selectedRow = ac.popover.querySelector('.is-selected');
        if (selectedRow && typeof selectedRow.scrollIntoView === 'function') selectedRow.scrollIntoView({ block: 'nearest' });
    };

    const update = () => {
        if (document.activeElement !== textarea) { hide(); return; }
        const token = findEmojiAutocompleteToken(textarea.value || '', textarea.selectionStart);
        if (!token) { hide(); return; }
        if (!state.index) {
            loadIndex().then(() => { if (document.activeElement === textarea) update(); }).catch(() => {});
            return;
        }
        const matches = searchEmojis(state.index, token.query, AUTOCOMPLETE_LIMIT);
        if (matches.length === 0) { hide(); return; }
        const sameQuery = ac.token && ac.token.query === token.query;
        ac.token = token;
        ac.items = matches;
        if (!sameQuery) ac.selected = 0;
        render();
    };

    textarea.addEventListener('input', update);
    textarea.addEventListener('click', update);
    textarea.addEventListener('keyup', (e) => {
        if (e.key === 'ArrowLeft' || e.key === 'ArrowRight' || e.key === 'Home' || e.key === 'End') update();
    });
    textarea.addEventListener('blur', () => setTimeout(() => { if (document.activeElement !== textarea) hide(); }, 120));

    // Capture phase: runs before the composer's own keydown listener (send-on-Enter, server key routing).
    textarea.addEventListener('keydown', (e) => {
        if (!ac.popover || ac.items.length === 0) return;
        let handled = true;
        switch (e.key) {
            case 'ArrowDown':
                ac.selected = Math.min(ac.selected + 1, ac.items.length - 1);
                render();
                break;
            case 'ArrowUp':
                ac.selected = Math.max(ac.selected - 1, 0);
                render();
                break;
            case 'Enter':
            case 'Tab':
                apply(ac.items[ac.selected]);
                break;
            case 'Escape':
                hide();
                break;
            default:
                handled = false;
        }
        if (handled) {
            e.preventDefault();
            e.stopImmediatePropagation();
        }
    }, true);
}

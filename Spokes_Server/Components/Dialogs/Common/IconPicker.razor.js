// Zero-RTT client-side Material Icon Picker controller.
// Fetches /spokesapi/ui/material-icons once per browser session and caches it in memory.

const CATALOG_URL = '/spokesapi/ui/material-icons';
const PAGE_SIZE = 160;
const instances = new Map();
let catalogPromise = null;

function loadCatalog() {
    if (!catalogPromise) {
        catalogPromise = fetch(CATALOG_URL, { credentials: 'same-origin' })
            .then((res) => {
                if (!res.ok) throw new Error(`HTTP ${res.status}`);
                return res.json();
            })
            .catch((err) => {
                catalogPromise = null;
                throw err;
            });
    }
    return catalogPromise;
}

export function initIconPicker(rootId, dotNetRef, options) {
    disposeIconPicker(rootId);

    const root = document.getElementById(rootId);
    if (!root) return;

    const searchInput = root.querySelector('[data-ip-search]');
    const clearSearchBtn = root.querySelector('[data-ip-clear-search]');
    const tabButtons = Array.from(root.querySelectorAll('[data-ip-tab]'));
    const grid = root.querySelector('[data-ip-grid]');
    const statusEl = root.querySelector('[data-ip-status]');
    const emptyEl = root.querySelector('[data-ip-empty]');
    const loadingEl = root.querySelector('[data-ip-loading]');

    const selectedIcon = (options?.selectedIcon || '').trim();
    const accentColor = (options?.accentColor || '').trim();
    const disabledMap = options?.disabledIcons || {};
    const labels = options?.labels || {};

    let activeTab = 'suggested';
    let currentQuery = '';
    let catalog = null;
    let filtered = [];
    let renderedCount = 0;
    let destroyed = false;

    if (accentColor) {
        root.style.setProperty('--ip-accent', accentColor);
    }

    const updateTabVisuals = () => {
        const isSearching = currentQuery.length > 0;
        for (const btn of tabButtons) {
            const tab = btn.getAttribute('data-ip-tab');
            const isActive = !isSearching && tab === activeTab;
            btn.classList.toggle('is-active', isActive);
            btn.setAttribute('aria-selected', isActive ? 'true' : 'false');
        }
    };

    const getSourceList = () => {
        if (!catalog) return [];
        if (currentQuery.length > 0) {
            const terms = currentQuery.toLowerCase().split(/\s+/).filter(Boolean);
            const pool = activeTab === 'outlined'
                ? catalog.outlined
                : activeTab === 'filled'
                    ? catalog.filled
                    : catalog.filled.concat(catalog.outlined);
            return pool.filter((item) => {
                for (let i = 0; i < terms.length; i++) {
                    if (!item.k.includes(terms[i])) return false;
                }
                return true;
            });
        }
        if (activeTab === 'filled') return catalog.filled;
        if (activeTab === 'outlined') return catalog.outlined;
        return catalog.suggested;
    };

    const createIconTile = (item) => {
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'spokes-ip-tile';

        const isSelected = selectedIcon.length > 0 && item.s === selectedIcon;
        const disabledReason = Object.prototype.hasOwnProperty.call(disabledMap, item.s)
            ? disabledMap[item.s]
            : null;
        const isDisabled = !isSelected && Boolean(disabledReason);

        if (isSelected) btn.classList.add('is-selected');
        if (isDisabled) {
            btn.classList.add('is-disabled');
            btn.disabled = true;
        }

        const tooltipText = isDisabled
            ? `${item.n} — ${disabledReason}`
            : item.n;
        btn.title = tooltipText;
        btn.setAttribute('aria-label', tooltipText);
        btn.dataset.svg = item.s;
        btn.dataset.name = item.n;
        if (disabledReason) btn.dataset.disabledReason = disabledReason;

        const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
        svg.setAttribute('viewBox', '0 0 24 24');
        svg.setAttribute('focusable', 'false');
        svg.setAttribute('aria-hidden', 'true');
        svg.classList.add('spokes-ip-svg');
        svg.innerHTML = item.s;
        btn.appendChild(svg);

        return btn;
    };

    const appendNextBatch = () => {
        if (!grid || renderedCount >= filtered.length) return;
        const end = Math.min(renderedCount + PAGE_SIZE, filtered.length);
        const frag = document.createDocumentFragment();
        for (let i = renderedCount; i < end; i++) {
            frag.appendChild(createIconTile(filtered[i]));
        }
        grid.appendChild(frag);
        renderedCount = end;
    };

    const renderList = () => {
        if (!grid) return;
        filtered = getSourceList();
        renderedCount = 0;
        grid.innerHTML = '';
        grid.scrollTop = 0;

        if (clearSearchBtn) {
            clearSearchBtn.style.display = currentQuery.length > 0 ? 'inline-flex' : 'none';
        }
        updateTabVisuals();

        if (filtered.length === 0) {
            if (emptyEl) emptyEl.style.display = 'flex';
            if (statusEl) statusEl.textContent = labels.noMatches || 'No icons found';
            return;
        }

        if (emptyEl) emptyEl.style.display = 'none';
        appendNextBatch();
        if (statusEl) {
            const suffix = filtered.length === 1
                ? (labels.iconSingular || 'icon')
                : (labels.iconPlural || 'icons');
            statusEl.textContent = `${filtered.length.toLocaleString()} ${suffix}`;
        }
    };

    const onSearchInput = () => {
        currentQuery = (searchInput?.value || '').trim();
        renderList();
    };

    const onClearSearch = () => {
        if (searchInput) {
            searchInput.value = '';
            searchInput.focus();
        }
        currentQuery = '';
        renderList();
    };

    const onTabClick = (ev) => {
        const tab = ev.currentTarget.getAttribute('data-ip-tab');
        if (!tab || tab === activeTab) return;
        activeTab = tab;
        renderList();
    };

    const onGridScroll = () => {
        if (!grid || renderedCount >= filtered.length) return;
        if (grid.scrollTop + grid.clientHeight >= grid.scrollHeight - 220) {
            appendNextBatch();
        }
    };

    const onGridClick = (ev) => {
        const tile = ev.target?.closest?.('.spokes-ip-tile');
        if (!tile || tile.disabled || !tile.dataset.svg) return;
        dotNetRef.invokeMethodAsync('OnIconPicked', tile.dataset.svg).catch(() => { });
    };

    const onGridPointerOver = (ev) => {
        const tile = ev.target?.closest?.('.spokes-ip-tile');
        if (!tile || !statusEl) return;
        statusEl.textContent = tile.dataset.disabledReason
            ? `${tile.dataset.name} — ${tile.dataset.disabledReason}`
            : (tile.dataset.name || '');
    };

    if (searchInput) searchInput.addEventListener('input', onSearchInput);
    if (clearSearchBtn) clearSearchBtn.addEventListener('click', onClearSearch);
    for (const btn of tabButtons) btn.addEventListener('click', onTabClick);
    if (grid) {
        grid.addEventListener('scroll', onGridScroll, { passive: true });
        grid.addEventListener('click', onGridClick);
        grid.addEventListener('pointerover', onGridPointerOver);
    }

    const cleanup = () => {
        destroyed = true;
        if (searchInput) searchInput.removeEventListener('input', onSearchInput);
        if (clearSearchBtn) clearSearchBtn.removeEventListener('click', onClearSearch);
        for (const btn of tabButtons) btn.removeEventListener('click', onTabClick);
        if (grid) {
            grid.removeEventListener('scroll', onGridScroll);
            grid.removeEventListener('click', onGridClick);
            grid.removeEventListener('pointerover', onGridPointerOver);
        }
    };
    instances.set(rootId, cleanup);

    loadCatalog()
        .then((data) => {
            if (destroyed) return;
            catalog = data;
            if (loadingEl) loadingEl.style.display = 'none';
            renderList();
            if (searchInput && window.innerWidth >= 768) {
                searchInput.focus();
            }
        })
        .catch(() => {
            if (destroyed) return;
            if (loadingEl) loadingEl.style.display = 'none';
            if (emptyEl) {
                emptyEl.style.display = 'flex';
                emptyEl.textContent = labels.loadFailed || 'Could not load icons.';
            }
        });
}

export function disposeIconPicker(rootId) {
    const cleanup = instances.get(rootId);
    if (cleanup) {
        cleanup();
        instances.delete(rootId);
    }
}

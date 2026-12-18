// Locally-vendored, lazy-loaded Leaflet 1.9.4 + OpenStreetMap interactive destination picker
// with fixed center pin and live geographic L.circle arrival zone.
// Coordinates remain strictly inside browser/WebView JS memory and save directly to
// on-device native storage via SpokesBridge.arrival.savePlace without crossing SignalR.

const LEAFLET_CSS_URL = '/lib/leaflet/leaflet.min.css';
const LEAFLET_JS_URL = '/lib/leaflet/leaflet.min.js';
const OSM_TILE_URL = 'https://tile.openstreetmap.org/{z}/{x}/{y}.png';
const MIN_ZOOM = 3;
const MAX_ZOOM = 19;

const instances = new Map();
let leafletLoadPromise = null;

function clamp(val, min, max) {
    return Math.max(min, Math.min(max, val));
}

function ensureLeafletLoaded() {
    if (typeof window !== 'undefined' && window.L && typeof window.L.map === 'function') {
        return Promise.resolve(window.L);
    }
    if (leafletLoadPromise) {
        return leafletLoadPromise;
    }

    leafletLoadPromise = new Promise((resolve, reject) => {
        if (typeof document === 'undefined') {
            reject(new Error('DOM unavailable'));
            return;
        }

        if (!document.querySelector(`link[href="${LEAFLET_CSS_URL}"]`)) {
            const link = document.createElement('link');
            link.rel = 'stylesheet';
            link.href = LEAFLET_CSS_URL;
            document.head.appendChild(link);
        }

        const existingScript = document.querySelector(`script[src="${LEAFLET_JS_URL}"]`);
        if (existingScript) {
            if (window.L && typeof window.L.map === 'function') {
                resolve(window.L);
                return;
            }
            existingScript.addEventListener('load', () => resolve(window.L), { once: true });
            existingScript.addEventListener('error', () => {
                leafletLoadPromise = null;
                reject(new Error('Failed to load Leaflet script.'));
            }, { once: true });
            return;
        }

        const script = document.createElement('script');
        script.src = LEAFLET_JS_URL;
        script.async = true;
        script.onload = () => {
            if (window.L && typeof window.L.map === 'function') {
                resolve(window.L);
            } else {
                leafletLoadPromise = null;
                reject(new Error('Leaflet loaded without window.L.'));
            }
        };
        script.onerror = () => {
            leafletLoadPromise = null;
            reject(new Error('Failed to load Leaflet script.'));
        };
        document.head.appendChild(script);
    });

    return leafletLoadPromise;
}

export async function init(containerId, options) {
    dispose(containerId);

    const container = document.getElementById(containerId);
    if (!container) return false;

    const canvas = container.querySelector('.arrival-map-canvas') || container;
    const L = await ensureLeafletLoaded();

    const initialLat = typeof options?.lat === 'number' ? options.lat : 45.5017;
    const initialLng = typeof options?.lng === 'number' ? options.lng : -73.5673;
    const initialZoom = clamp(typeof options?.zoom === 'number' ? options.zoom : 15, MIN_ZOOM, MAX_ZOOM);
    const radiusMeters = clamp(typeof options?.radiusMeters === 'number' ? options.radiusMeters : 150, 60, 500);

    const map = L.map(canvas, {
        center: [initialLat, initialLng],
        zoom: initialZoom,
        minZoom: MIN_ZOOM,
        maxZoom: MAX_ZOOM,
        zoomControl: false,
        attributionControl: true,
        worldCopyJump: true
    });

    if (map.attributionControl && typeof map.attributionControl.setPrefix === 'function') {
        map.attributionControl.setPrefix(false);
    }

    L.tileLayer(OSM_TILE_URL, {
        maxZoom: MAX_ZOOM,
        attribution: '&copy; <a href="https://www.openstreetmap.org/copyright" target="_blank" rel="noopener">OpenStreetMap</a>'
    }).addTo(map);

    const circle = L.circle([initialLat, initialLng], {
        radius: radiusMeters,
        interactive: false,
        weight: 2,
        opacity: 0.8,
        fillOpacity: 0.18,
        className: 'arrival-map-leaflet-circle'
    }).addTo(map);

    map.on('move', () => {
        circle.setLatLng(map.getCenter());
    });
    map.on('movestart', () => {
        container.classList.add('is-dragging');
    });
    map.on('moveend', () => {
        container.classList.remove('is-dragging');
        circle.setLatLng(map.getCenter());
    });

    let resizeObserver = null;
    if (typeof ResizeObserver !== 'undefined') {
        resizeObserver = new ResizeObserver(() => {
            try { map.invalidateSize(false); } catch { }
        });
        resizeObserver.observe(container);
    }

    // Ensure accurate sizing once MudDialog transition settles
    const invalidateTimer = setTimeout(() => {
        try { map.invalidateSize(false); } catch { }
    }, 220);

    instances.set(containerId, {
        container,
        map,
        circle,
        radiusMeters,
        resizeObserver,
        invalidateTimer,
        searchResults: []
    });

    // Opportunistically center on user's current neighborhood on-device when no explicit coords were passed
    if (options?.autoCenterOnDevice !== false && typeof options?.lat !== 'number') {
        centerOnDevice(containerId, false);
    }

    return true;
}

export function zoomBy(containerId, delta) {
    const state = instances.get(containerId);
    if (!state) return;
    if (delta > 0) {
        state.map.zoomIn(delta);
    } else if (delta < 0) {
        state.map.zoomOut(Math.abs(delta));
    }
}

export function setRadiusMeters(containerId, radiusMeters) {
    const state = instances.get(containerId);
    if (!state) return;
    const clamped = clamp(Number(radiusMeters) || 120, 60, 500);
    state.radiusMeters = clamped;
    state.circle.setRadius(clamped);
}

export function setCenter(containerId, lat, lng, zoom) {
    const state = instances.get(containerId);
    if (!state) return;
    if (typeof lat !== 'number' || Number.isNaN(lat) || typeof lng !== 'number' || Number.isNaN(lng)) return;
    const targetZoom = typeof zoom === 'number' && !Number.isNaN(zoom)
        ? clamp(zoom, MIN_ZOOM, MAX_ZOOM)
        : state.map.getZoom();
    state.map.setView([clamp(lat, -85, 85), lng], targetZoom, { animate: true });
}

export async function centerOnDevice(containerId, requestPermission = true) {
    const state = instances.get(containerId);
    if (!state) return false;

    // 1. Prefer Spokes native plugin on mobile (FusedLocation / CoreLocation directly on-device)
    if (window.SpokesBridge?.arrival) {
        try {
            const caps = await window.SpokesBridge.arrival.getCapabilities();
            if (caps?.isNativeSupported) {
                if (requestPermission && !caps.hasLocationPermission) {
                    const perm = await window.SpokesBridge.arrival.requestPermissions();
                    if (!perm?.granted) return false;
                }
                if (requestPermission || caps.hasLocationPermission) {
                    const snap = await window.SpokesBridge.arrival.captureCurrentPlace();
                    if (typeof snap?.latitude === 'number' && typeof snap?.longitude === 'number') {
                        setCenter(containerId, snap.latitude, snap.longitude, 16);
                        return true;
                    }
                }
            }
        } catch {
            // Fall through to browser geolocation
        }
    }

    // 2. Fallback to browser Geolocation API (strictly client-side)
    if (typeof navigator !== 'undefined' && navigator.geolocation) {
        return await new Promise((resolve) => {
            navigator.geolocation.getCurrentPosition(
                (pos) => {
                    if (!instances.has(containerId)) { resolve(false); return; }
                    setCenter(containerId, pos.coords.latitude, pos.coords.longitude, 16);
                    resolve(true);
                },
                () => resolve(false),
                { enableHighAccuracy: true, timeout: 7000, maximumAge: 60000 }
            );
        });
    }

    return false;
}

export async function searchAddress(containerId, query) {
    const state = instances.get(containerId);
    const trimmed = (query || '').trim();
    if (!trimmed) {
        if (state) state.searchResults = [];
        return [];
    }

    try {
        const url = `https://nominatim.openstreetmap.org/search?format=json&limit=5&q=${encodeURIComponent(trimmed)}`;
        const resp = await fetch(url, {
            headers: { 'Accept': 'application/json' }
        });
        if (!resp.ok) return [];
        const items = await resp.json();
        if (!Array.isArray(items)) return [];
        const parsed = items.map((it) => ({
            displayName: String(it.display_name || ''),
            lat: parseFloat(it.lat),
            lng: parseFloat(it.lon)
        })).filter((it) => !Number.isNaN(it.lat) && !Number.isNaN(it.lng));

        // Keep coordinates strictly in client JS memory; return only display labels + index to Blazor Server.
        if (state) state.searchResults = parsed;
        return parsed.map((it, index) => ({
            index,
            displayName: it.displayName
        }));
    } catch {
        return [];
    }
}

export function jumpToSearchResult(containerId, index) {
    const state = instances.get(containerId);
    if (!state || !Array.isArray(state.searchResults)) return false;
    const item = state.searchResults[index];
    if (!item) return false;
    state.searchResults = [];
    setCenter(containerId, item.lat, item.lng, 16);
    return true;
}

export async function savePinnedPlaceOnDevice(containerId, metadata) {
    const state = instances.get(containerId);
    if (!state) return { saved: false, error: 'Map picker is not initialized.' };

    const name = (metadata?.name || '').trim();
    if (!name) return { saved: false, error: 'Place name is required.' };

    const center = state.map.getCenter();
    const place = {
        id: metadata?.id || `plc_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 8)}`,
        name,
        wifiSsid: null,
        wifiBssid: null,
        latitude: center.lat,
        longitude: center.lng,
        radiusMeters: state.radiusMeters,
        isDefault: Boolean(metadata?.isDefault)
    };

    if (!window.SpokesBridge?.arrival) {
        return { saved: false, error: 'Native device storage is unavailable.' };
    }

    try {
        const caps = await window.SpokesBridge.arrival.getCapabilities();
        if (!caps?.isNativeSupported) {
            return { saved: false, error: 'Pinned arrival zones can only be saved on the Spokes Mobile app.' };
        }
        if (!caps.hasLocationPermission) {
            await window.SpokesBridge.arrival.requestPermissions();
        }
        const saved = await window.SpokesBridge.arrival.savePlace(place);
        return { saved: Boolean(saved), placeId: saved?.id || place.id, placeName: saved?.name || place.name };
    } catch (e) {
        return { saved: false, error: e?.message || 'Failed to save pinned place on this device.' };
    }
}

export function dispose(containerId) {
    const state = instances.get(containerId);
    if (!state) return;
    clearTimeout(state.invalidateTimer);
    try { state.resizeObserver?.disconnect(); } catch { }
    try { state.map?.remove(); } catch { }
    instances.delete(containerId);
}

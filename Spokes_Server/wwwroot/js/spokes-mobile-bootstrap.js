// Externalized Capacitor cold-start bootstrap script (replaces inline C# string script in UseSpokesMobileInterceptors)
(async function () {
    const withTimeout = function (promise, ms) {
        let timerId = null;
        return Promise.race([
            Promise.resolve(promise).catch(function () { return null; }),
            new Promise(function (resolve) { timerId = setTimeout(function () { resolve(null); }, ms); })
        ]).finally(function () {
            if (timerId) clearTimeout(timerId);
        });
    };

    try {
        const sp = new URLSearchParams(window.location.search);
        const sid = sp.get('startup_id');
        const ct = sp.get('c_times');
        if (sid || ct) {
            sessionStorage.setItem('spokes_startup_meta', JSON.stringify({ startupId: sid || '', clientTimings: ct || '' }));
        }
    } catch (e) { }

    const waitDeadline = Date.now() + 60;
    while ((!window.Capacitor || !window.Capacitor.Plugins || !window.Capacitor.Plugins.Preferences) && Date.now() < waitDeadline) {
        await new Promise(function (res) { setTimeout(res, 4); });
    }

    const origin = window.location.origin.toLowerCase();
    const hostname = window.location.hostname;
    const prefs = window.Capacitor && window.Capacitor.Plugins && window.Capacitor.Plugins.Preferences;
    let refreshRes = null;
    let devRes = null;

    if (prefs) {
        try {
            const pair = await Promise.all([
                withTimeout(prefs.get({ key: 'spokes_refresh::' + origin }), 2000),
                withTimeout(prefs.get({ key: 'spokes_device_id::' + origin }), 2000)
            ]);
            refreshRes = pair[0];
            devRes = pair[1];
            if (!refreshRes || !refreshRes.value) {
                refreshRes = await withTimeout(prefs.get({ key: 'spokes_refresh_' + hostname }), 2000);
            }
            if (!refreshRes || !refreshRes.value) {
                refreshRes = await withTimeout(prefs.get({ key: 'spokes_refresh' }), 2000);
            }
            if (!devRes || !devRes.value) {
                devRes = await withTimeout(prefs.get({ key: 'spokes_device_id' }), 2000);
            }
        } catch (e) { }
    }

    if (refreshRes && refreshRes.value) {
        const form = document.createElement('form');
        form.method = 'POST';
        form.action = (document.body && document.body.dataset && document.body.dataset.spokesBootstrapAction) || '/sso/login/mobile-bootstrap';

        const rt = document.createElement('input');
        rt.type = 'hidden';
        rt.name = 'refreshToken';
        rt.value = refreshRes.value;
        form.appendChild(rt);

        const ru = document.createElement('input');
        ru.type = 'hidden';
        ru.name = 'returnUrl';
        ru.value = window.location.pathname + window.location.search + window.location.hash;
        form.appendChild(ru);

        try {
            let devId = (devRes && devRes.value) || localStorage.getItem('spokes_device_id') || '';
            const cryptoPlugin = window.Capacitor && window.Capacitor.Plugins && window.Capacitor.Plugins.NotificationCrypto;
            if ((!devId || devId.startsWith('dev_')) && cryptoPlugin && cryptoPlugin.getStableDeviceId) {
                const cryptoRes = await withTimeout(cryptoPlugin.getStableDeviceId(), 2000);
                if (cryptoRes && cryptoRes.deviceId) {
                    devId = cryptoRes.deviceId;
                    if (prefs) {
                        try { await withTimeout(prefs.set({ key: 'spokes_device_id::' + origin, value: devId }), 1000); } catch (e) { }
                    }
                }
            }
            if (devId) {
                const di = document.createElement('input');
                di.type = 'hidden';
                di.name = 'deviceId';
                di.value = devId;
                form.appendChild(di);
            }
        } catch (e) { }

        // Boot diagnostic: lets the app page report this cookie detour and its cost.
        try { sessionStorage.setItem('spokes_bootstrap', JSON.stringify({ start: Math.round(performance.timeOrigin) })); } catch (e) { }
        document.body.appendChild(form);
        form.submit();
        return;
    }

    window.location.href = '/sso/login/auto?client=mobile&returnUrl=' +
        encodeURIComponent(window.location.pathname + window.location.search + window.location.hash);
})();

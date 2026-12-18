// CSP-safe, cross-platform client helpers for downloading QR codes and printing/sharing event table signs.
// - Web & Electron Desktop: prints via an isolated hidden <iframe> (never calls window.open / never mutates main document).
// - Mobile (Capacitor Android/iOS): renders a high-DPI PNG sign on <canvas> and hands it to window.downloadFile
//   (native Capacitor Filesystem + Share sheet, supporting Print/AirPrint/Save/Share).

function isNativeMobile() {
    if (typeof window === 'undefined') return false;
    return Boolean(
        window.SpokesBridge?.isMobile ||
        (typeof window.isCapacitorNative === 'function' && window.isCapacitorNative()) ||
        window.Capacitor?.isNativePlatform?.()
    );
}

function isMobileWebBrowser() {
    if (typeof navigator === 'undefined') return false;
    const ua = navigator.userAgent || '';
    return /Android|iPhone|iPad|iPod/i.test(ua);
}

export function isMobileSharePreferred() {
    if (isNativeMobile()) return true;
    if (isMobileWebBrowser() && typeof navigator !== 'undefined' && typeof navigator.share === 'function') {
        return true;
    }
    return false;
}

function sanitizeFileStem(raw, fallback = 'spokes-qr') {
    if (typeof raw !== 'string' || !raw.trim()) return fallback;
    const cleaned = raw
        .trim()
        .replace(/[^a-zA-Z0-9-]+/g, '-')
        .replace(/-+/g, '-')
        .replace(/^-+|-+$/g, '');
    return cleaned || fallback;
}

function loadImage(src, timeoutMs = 2000) {
    if (!src) return Promise.resolve(null);
    return new Promise((resolve) => {
        let settled = false;
        const finish = (val) => {
            if (settled) return;
            settled = true;
            clearTimeout(timer);
            resolve(val);
        };
        const img = new Image();
        const timer = setTimeout(() => finish(null), timeoutMs);
        img.onload = () => finish(img);
        img.onerror = () => finish(null);
        img.src = src;
        if (img.complete && img.naturalWidth > 0) {
            finish(img);
        }
    });
}

function canvasToPngBlob(canvas) {
    return new Promise((resolve) => {
        if (!canvas || typeof canvas.toBlob !== 'function') {
            resolve(null);
            return;
        }
        canvas.toBlob((blob) => resolve(blob || null), 'image/png');
    });
}

async function saveBlob(blob, fileName) {
    if (!blob) return false;
    const safeName = fileName || 'spokes-qr.png';
    if (typeof window !== 'undefined' && typeof window.downloadFile === 'function') {
        await window.downloadFile(safeName, blob.type || 'image/png', blob);
        return true;
    }

    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = safeName;
    document.body.appendChild(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
    return true;
}

function drawRoundedRect(ctx, x, y, width, height, radius) {
    const r = Math.min(radius, width / 2, height / 2);
    ctx.beginPath();
    ctx.moveTo(x + r, y);
    ctx.lineTo(x + width - r, y);
    ctx.quadraticCurveTo(x + width, y, x + width, y + r);
    ctx.lineTo(x + width, y + height - r);
    ctx.quadraticCurveTo(x + width, y + height, x + width - r, y + height);
    ctx.lineTo(x + r, y + height);
    ctx.quadraticCurveTo(x, y + height, x, y + height - r);
    ctx.lineTo(x, y + r);
    ctx.quadraticCurveTo(x, y, x + r, y);
    ctx.closePath();
}

function wrapTextLines(ctx, text, maxWidth, maxLines) {
    if (!text) return [];
    const words = String(text).trim().split(/\s+/).filter(Boolean);
    if (words.length === 0) return [];

    const lines = [];
    let current = '';

    for (const word of words) {
        const candidate = current ? `${current} ${word}` : word;
        if (ctx.measureText(candidate).width <= maxWidth) {
            current = candidate;
            continue;
        }

        if (current) {
            lines.push(current);
            if (lines.length >= maxLines) break;
            current = '';
        }

        if (ctx.measureText(word).width <= maxWidth) {
            current = word;
        } else {
            // Hard-break long tokens (e.g., URLs without spaces)
            let chunk = '';
            for (const ch of word) {
                if (ctx.measureText(chunk + ch).width > maxWidth && chunk) {
                    lines.push(chunk);
                    if (lines.length >= maxLines) break;
                    chunk = ch;
                } else {
                    chunk += ch;
                }
            }
            if (lines.length >= maxLines) {
                current = '';
                break;
            }
            current = chunk;
        }
    }

    if (current && lines.length < maxLines) {
        lines.push(current);
    }

    return lines;
}

async function renderEventCardPngBlob(options) {
    const {
        svgDataUri,
        title,
        subtitle,
        url,
        serverName,
        logoUrl,
        passcodeHint,
        ctaLabel
    } = options || {};

    const qrImg = await loadImage(svgDataUri, 4000);
    if (!qrImg) return null;

    const logoImg = logoUrl ? await loadImage(logoUrl, 1500) : null;

    const width = 1600;
    const height = 2100;
    const canvas = document.createElement('canvas');
    canvas.width = width;
    canvas.height = height;
    const ctx = canvas.getContext('2d');
    if (!ctx) return null;

    // White print page background
    ctx.fillStyle = '#ffffff';
    ctx.fillRect(0, 0, width, height);

    // Outer card frame
    const cardMargin = 90;
    const cardX = cardMargin;
    const cardY = cardMargin;
    const cardW = width - cardMargin * 2;
    const cardH = height - cardMargin * 2;
    drawRoundedRect(ctx, cardX, cardY, cardW, cardH, 52);
    ctx.fillStyle = '#ffffff';
    ctx.fill();
    ctx.lineWidth = 4;
    ctx.strokeStyle = '#d7dae4';
    ctx.stroke();

    const centerX = width / 2;
    const maxTextW = cardW - 180;
    const fontSans = '-apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif';
    const fontMono = 'ui-monospace, SFMono-Regular, Menlo, Consolas, monospace';

    let y = cardY + 110;
    ctx.textAlign = 'center';
    ctx.textBaseline = 'top';

    // Optional server brand row (logo + server name)
    if (logoImg || serverName) {
        ctx.font = `600 34px ${fontSans}`;
        ctx.fillStyle = '#555770';
        const nameText = serverName ? String(serverName).trim() : '';
        const nameW = nameText ? ctx.measureText(nameText).width : 0;

        let logoDrawW = 0;
        let logoDrawH = 0;
        if (logoImg && logoImg.naturalWidth > 0 && logoImg.naturalHeight > 0) {
            const scale = Math.min(84 / logoImg.naturalHeight, 260 / logoImg.naturalWidth, 1);
            logoDrawW = Math.round(logoImg.naturalWidth * scale);
            logoDrawH = Math.round(logoImg.naturalHeight * scale);
        }

        const gap = logoDrawW > 0 && nameW > 0 ? 22 : 0;
        const totalBrandW = logoDrawW + gap + nameW;
        const rowH = Math.max(logoDrawH, 42);
        let startX = centerX - totalBrandW / 2;

        if (logoImg && logoDrawW > 0) {
            try {
                ctx.drawImage(logoImg, startX, y + (rowH - logoDrawH) / 2, logoDrawW, logoDrawH);
            } catch {
                // Ignore tainted/unreadable logo
            }
            startX += logoDrawW + gap;
        }
        if (nameText) {
            ctx.textAlign = 'left';
            ctx.textBaseline = 'middle';
            ctx.fillText(nameText, startX, y + rowH / 2);
            ctx.textAlign = 'center';
            ctx.textBaseline = 'top';
        }
        y += rowH + 56;
    }

    // Event title
    ctx.font = `800 70px ${fontSans}`;
    ctx.fillStyle = '#111118';
    const titleLines = wrapTextLines(ctx, title || 'Event Photo Album', maxTextW, 3);
    for (const line of titleLines) {
        ctx.fillText(line, centerX, y);
        y += 84;
    }
    y += 16;

    // Optional subtitle
    if (subtitle) {
        ctx.font = `400 34px ${fontSans}`;
        ctx.fillStyle = '#555770';
        const subLines = wrapTextLines(ctx, subtitle, maxTextW, 3);
        for (const line of subLines) {
            ctx.fillText(line, centerX, y);
            y += 48;
        }
        y += 32;
    } else {
        y += 28;
    }

    // Centered QR frame
    const qrBoxSize = 780;
    const qrPad = 46;
    const qrBoxX = centerX - qrBoxSize / 2;
    const qrBoxY = y;
    drawRoundedRect(ctx, qrBoxX, qrBoxY, qrBoxSize, qrBoxSize, 42);
    ctx.fillStyle = '#ffffff';
    ctx.fill();
    ctx.lineWidth = 4;
    ctx.strokeStyle = '#eceef5';
    ctx.stroke();

    ctx.imageSmoothingEnabled = false;
    ctx.drawImage(qrImg, qrBoxX + qrPad, qrBoxY + qrPad, qrBoxSize - qrPad * 2, qrBoxSize - qrPad * 2);
    ctx.imageSmoothingEnabled = true;

    y = qrBoxY + qrBoxSize + 64;

    // CTA label
    if (ctaLabel) {
        ctx.font = `700 42px ${fontSans}`;
        ctx.fillStyle = '#111118';
        const ctaLines = wrapTextLines(ctx, ctaLabel, maxTextW, 2);
        for (const line of ctaLines) {
            ctx.fillText(line, centerX, y);
            y += 54;
        }
        y += 26;
    }

    // URL pill
    if (url) {
        ctx.font = `600 28px ${fontMono}`;
        const urlLines = wrapTextLines(ctx, url, maxTextW - 72, 2);
        const longestLineW = urlLines.reduce((max, l) => Math.max(max, ctx.measureText(l).width), 0);
        const pillW = Math.min(maxTextW, Math.max(360, longestLineW + 72));
        const pillH = urlLines.length * 40 + 36;
        drawRoundedRect(ctx, centerX - pillW / 2, y, pillW, pillH, 22);
        ctx.fillStyle = '#f5f6ff';
        ctx.fill();
        ctx.fillStyle = '#4f46e5';
        let lineY = y + 20;
        for (const line of urlLines) {
            ctx.fillText(line, centerX, lineY);
            lineY += 40;
        }
        y += pillH + 34;
    }

    // Passcode hint
    if (passcodeHint) {
        ctx.font = `600 32px ${fontSans}`;
        ctx.fillStyle = '#555770';
        const hintLines = wrapTextLines(ctx, passcodeHint, maxTextW, 2);
        for (const line of hintLines) {
            ctx.fillText(line, centerX, y);
            y += 44;
        }
    }

    return await canvasToPngBlob(canvas);
}

function buildPrintableCardDom(doc, options) {
    const {
        svgDataUri,
        title,
        subtitle,
        url,
        serverName,
        logoUrl,
        passcodeHint,
        ctaLabel
    } = options || {};

    doc.title = title || 'Event Photo Album';

    const style = doc.createElement('style');
    style.textContent =
        '*{box-sizing:border-box}' +
        'body{margin:0;padding:36px;font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,sans-serif;background:#ffffff;color:#14141f;display:flex;align-items:center;justify-content:center;min-height:100vh;-webkit-print-color-adjust:exact;print-color-adjust:exact}' +
        '.card{background:#fff;border:2px solid #d7dae4;border-radius:24px;padding:44px 40px;max-width:560px;width:100%;text-align:center;margin:auto}' +
        '.brand{display:flex;align-items:center;justify-content:center;gap:10px;margin-bottom:20px;color:#555770;font-size:15px;font-weight:600}' +
        '.brand img{max-height:36px;max-width:160px;object-fit:contain;border-radius:8px}' +
        'h1{margin:0 0 10px 0;font-size:30px;line-height:1.2;font-weight:800;color:#111118;word-break:break-word}' +
        '.sub{margin:0 0 26px 0;font-size:16px;line-height:1.5;color:#555770;word-break:break-word}' +
        '.qr-wrap{display:inline-block;padding:18px;background:#fff;border:2px solid #eceef5;border-radius:20px;margin-bottom:22px}' +
        '.qr-wrap img{display:block;width:290px;height:290px}' +
        '.cta{font-size:18px;font-weight:700;color:#111118;margin:0 0 8px 0}' +
        '.url{font-family:ui-monospace,SFMono-Regular,Menlo,monospace;font-size:13px;color:#4f46e5;word-break:break-all;margin:0 0 12px 0;padding:8px 12px;background:#f5f6ff;border-radius:10px;display:inline-block}' +
        '.hint{font-size:14px;color:#555770;margin:8px 0 0 0;font-weight:600}' +
        '@media print{body{background:#fff;padding:0}.card{box-shadow:none;border:2px solid #d7dae4;margin:auto}}';
    doc.head.appendChild(style);

    const card = doc.createElement('div');
    card.className = 'card';

    let logoImg = null;
    if (logoUrl || serverName) {
        const brand = doc.createElement('div');
        brand.className = 'brand';
        if (logoUrl) {
            logoImg = doc.createElement('img');
            logoImg.src = logoUrl;
            logoImg.alt = serverName || '';
            brand.appendChild(logoImg);
        }
        if (serverName) {
            const span = doc.createElement('span');
            span.textContent = serverName;
            brand.appendChild(span);
        }
        card.appendChild(brand);
    }

    const h1 = doc.createElement('h1');
    h1.textContent = title || 'Event Photo Album';
    card.appendChild(h1);

    if (subtitle) {
        const sub = doc.createElement('p');
        sub.className = 'sub';
        sub.textContent = subtitle;
        card.appendChild(sub);
    }

    const qrWrap = doc.createElement('div');
    qrWrap.className = 'qr-wrap';
    const qrImg = doc.createElement('img');
    qrImg.src = svgDataUri;
    qrImg.alt = 'QR Code';
    qrWrap.appendChild(qrImg);
    card.appendChild(qrWrap);

    if (ctaLabel) {
        const cta = doc.createElement('p');
        cta.className = 'cta';
        cta.textContent = ctaLabel;
        card.appendChild(cta);
    }

    if (url) {
        const urlEl = doc.createElement('div');
        urlEl.className = 'url';
        urlEl.textContent = url;
        card.appendChild(urlEl);
    }

    if (passcodeHint) {
        const hint = doc.createElement('p');
        hint.className = 'hint';
        hint.textContent = passcodeHint;
        card.appendChild(hint);
    }

    doc.body.appendChild(card);
    return { qrImg, logoImg };
}

function waitForElementImage(img, timeoutMs) {
    if (!img || (img.complete && img.naturalWidth > 0)) {
        return Promise.resolve();
    }
    return new Promise((resolve) => {
        let settled = false;
        const done = () => {
            if (settled) return;
            settled = true;
            clearTimeout(timer);
            resolve();
        };
        const timer = setTimeout(done, timeoutMs);
        img.addEventListener('load', done, { once: true });
        img.addEventListener('error', done, { once: true });
    });
}

async function printEventCardViaIframe(options) {
    const iframe = document.createElement('iframe');
    iframe.setAttribute('aria-hidden', 'true');
    iframe.setAttribute('data-spokes-print-frame', 'true');
    iframe.style.position = 'fixed';
    iframe.style.right = '0';
    iframe.style.bottom = '0';
    iframe.style.width = '0';
    iframe.style.height = '0';
    iframe.style.border = '0';
    iframe.style.opacity = '0';
    iframe.style.pointerEvents = 'none';

    let cleaned = false;
    let cleanupTimer = null;
    const cleanup = () => {
        if (cleaned) return;
        cleaned = true;
        if (cleanupTimer) {
            clearTimeout(cleanupTimer);
            cleanupTimer = null;
        }
        try {
            if (iframe.parentNode) {
                iframe.parentNode.removeChild(iframe);
            }
        } catch { }
    };

    document.body.appendChild(iframe);

    const win = iframe.contentWindow;
    const doc = iframe.contentDocument || win?.document;
    if (!win || !doc) {
        cleanup();
        return false;
    }

    const { qrImg, logoImg } = buildPrintableCardDom(doc, options);

    await Promise.all([
        waitForElementImage(qrImg, 2500),
        logoImg ? waitForElementImage(logoImg, 1500) : Promise.resolve()
    ]);

    try {
        win.addEventListener?.('afterprint', cleanup, { once: true });
    } catch { }
    cleanupTimer = setTimeout(cleanup, 60000);

    try {
        win.focus?.();
        win.print();
        return true;
    } catch {
        cleanup();
        return false;
    }
}

async function shareOrSavePngBlob(blob, fileName, shareTitle, shareText) {
    if (!blob) return { ok: false, mode: 'download' };
    const safeName = fileName || 'spokes-qr-card.png';

    // 1. Native mobile (Capacitor iOS / Android): window.downloadFile writes to CACHE and opens Share.share sheet
    if (isNativeMobile()) {
        const saved = await saveBlob(blob, safeName);
        return { ok: saved, mode: 'share' };
    }

    // 2. Mobile web browsers (iOS Safari / Android Chrome): Web Share API with PNG file
    if (isMobileWebBrowser() && typeof navigator !== 'undefined' && typeof navigator.share === 'function' && typeof File === 'function') {
        try {
            const file = new File([blob], safeName, { type: 'image/png' });
            const shareData = {
                files: [file],
                title: shareTitle || 'Spokes Invite',
                text: shareText || ''
            };
            if (typeof navigator.canShare !== 'function' || navigator.canShare({ files: [file] })) {
                await navigator.share(shareData);
                return { ok: true, mode: 'share' };
            }
        } catch (err) {
            if (err && err.name === 'AbortError') {
                return { ok: true, mode: 'cancelled' };
            }
            // Fall through to direct download when Web Share fails or isn't permitted
        }
    }

    // 3. Desktop web / Electron / fallback: save PNG file directly
    const saved = await saveBlob(blob, safeName);
    return { ok: saved, mode: 'download' };
}

async function renderDarkShareCardPngBlob(options) {
    const {
        svgDataUri,
        title,
        subtitle,
        url,
        displayUrl,
        serverName,
        logoUrl,
        joinCode,
        ctaLabel
    } = options || {};

    const qrImg = await loadImage(svgDataUri, 4000);
    if (!qrImg) return null;

    const logoImg = logoUrl ? await loadImage(logoUrl, 2000) : null;

    const width = 1080;
    const height = 1350;
    const canvas = document.createElement('canvas');
    canvas.width = width;
    canvas.height = height;
    const ctx = canvas.getContext('2d');
    if (!ctx) return null;

    const fontSans = '-apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif';
    const fontMono = 'ui-monospace, SFMono-Regular, Menlo, Consolas, monospace';
    const centerX = width / 2;

    // Deep Spokes slate background + soft top indigo radial glow
    ctx.fillStyle = '#13131f';
    ctx.fillRect(0, 0, width, height);
    const glow = ctx.createRadialGradient(centerX, 0, 40, centerX, 0, 760);
    glow.addColorStop(0, 'rgba(126, 111, 255, 0.28)');
    glow.addColorStop(1, 'rgba(126, 111, 255, 0)');
    ctx.fillStyle = glow;
    ctx.fillRect(0, 0, width, height);

    // Outer rounded dark card
    const cardMargin = 60;
    const cardX = cardMargin;
    const cardY = cardMargin;
    const cardW = width - cardMargin * 2;
    const cardH = height - cardMargin * 2;
    drawRoundedRect(ctx, cardX, cardY, cardW, cardH, 42);
    ctx.fillStyle = '#1e1e2d';
    ctx.fill();
    ctx.lineWidth = 3;
    ctx.strokeStyle = 'rgba(255, 255, 255, 0.10)';
    ctx.stroke();

    const maxTextW = cardW - 128;
    const resolvedServerName = (serverName || title || 'Spokes').trim();
    const resolvedSubtitle = subtitle ? String(subtitle).trim() : '';
    const showDistinctTitle = title && title.trim() && title.trim().toLowerCase() !== resolvedServerName.toLowerCase();

    let y = cardY + 72;
    ctx.textAlign = 'center';
    ctx.textBaseline = 'top';

    // Server logo / icon (or purple rounded initial fallback)
    if (logoImg && logoImg.naturalWidth > 0 && logoImg.naturalHeight > 0) {
        const aspect = logoImg.naturalWidth / logoImg.naturalHeight;
        let drawW, drawH;
        if (aspect > 1.35) {
            const scale = Math.min(96 / logoImg.naturalHeight, 340 / logoImg.naturalWidth, 1);
            drawW = Math.round(logoImg.naturalWidth * scale);
            drawH = Math.round(logoImg.naturalHeight * scale);
            try {
                ctx.drawImage(logoImg, centerX - drawW / 2, y, drawW, drawH);
            } catch { }
            y += drawH + 28;
        } else {
            const box = 112;
            const bx = centerX - box / 2;
            ctx.save();
            drawRoundedRect(ctx, bx, y, box, box, 26);
            ctx.clip();
            try {
                ctx.drawImage(logoImg, bx, y, box, box);
            } catch { }
            ctx.restore();
            y += box + 26;
        }
    } else {
        const box = 104;
        const bx = centerX - box / 2;
        drawRoundedRect(ctx, bx, y, box, box, 26);
        ctx.fillStyle = '#7e6fff';
        ctx.fill();
        ctx.fillStyle = '#ffffff';
        ctx.font = `700 52px ${fontSans}`;
        ctx.textBaseline = 'middle';
        ctx.fillText(resolvedServerName.charAt(0).toUpperCase() || 'S', centerX, y + box / 2 + 2);
        ctx.textBaseline = 'top';
        y += box + 26;
    }

    // Server name heading
    ctx.font = `800 50px ${fontSans}`;
    ctx.fillStyle = '#f8fafc';
    const nameLines = wrapTextLines(ctx, resolvedServerName, maxTextW, 2);
    for (const line of nameLines) {
        ctx.fillText(line, centerX, y);
        y += 60;
    }

    // Subtitle (silo / invite label — suppress redundant "Invited to <ServerName>")
    const rawSubText = resolvedSubtitle || (showDistinctTitle ? title.trim() : '');
    const subText = rawSubText.toLowerCase() === `invited to ${resolvedServerName.toLowerCase()}`
        ? ''
        : rawSubText;
    if (subText) {
        y += 6;
        ctx.font = `600 28px ${fontSans}`;
        ctx.fillStyle = '#c4b5fd';
        const subLines = wrapTextLines(ctx, subText, maxTextW, 2);
        for (const line of subLines) {
            ctx.fillText(line, centerX, y);
            y += 38;
        }
    }

    y += 34;

    // Centered crisp pure-white QR frame
    const qrBoxSize = 530;
    const qrPad = 34;
    const qrBoxX = centerX - qrBoxSize / 2;
    const qrBoxY = y;
    drawRoundedRect(ctx, qrBoxX, qrBoxY, qrBoxSize, qrBoxSize, 34);
    ctx.fillStyle = '#ffffff';
    ctx.fill();
    ctx.lineWidth = 4;
    ctx.strokeStyle = 'rgba(126, 111, 255, 0.35)';
    ctx.stroke();

    ctx.imageSmoothingEnabled = false;
    ctx.drawImage(qrImg, qrBoxX + qrPad, qrBoxY + qrPad, qrBoxSize - qrPad * 2, qrBoxSize - qrPad * 2);
    ctx.imageSmoothingEnabled = true;

    y = qrBoxY + qrBoxSize + 40;

    // CTA caption
    const cta = (ctaLabel && String(ctaLabel).trim()) || 'Scan to join on Spokes';
    ctx.font = `600 28px ${fontSans}`;
    ctx.fillStyle = 'rgba(241, 245, 249, 0.84)';
    const ctaLines = wrapTextLines(ctx, cta, maxTextW, 2);
    for (const line of ctaLines) {
        ctx.fillText(line, centerX, y);
        y += 38;
    }

    y += 18;

    // Display URL pill (shows clean server host for invites, or full URL for event albums)
    const pillUrl = (displayUrl && String(displayUrl).trim()) || url;
    if (pillUrl) {
        ctx.font = `600 25px ${fontMono}`;
        const urlLines = wrapTextLines(ctx, pillUrl, maxTextW - 64, 2);
        const longestW = urlLines.reduce((max, l) => Math.max(max, ctx.measureText(l).width), 0);
        const pillW = Math.min(maxTextW, Math.max(320, longestW + 64));
        const pillH = urlLines.length * 34 + 32;
        drawRoundedRect(ctx, centerX - pillW / 2, y, pillW, pillH, 18);
        ctx.fillStyle = 'rgba(126, 111, 255, 0.16)';
        ctx.fill();
        ctx.lineWidth = 2;
        ctx.strokeStyle = 'rgba(126, 111, 255, 0.42)';
        ctx.stroke();

        ctx.fillStyle = '#ddd6fe';
        let lineY = y + 18;
        for (const line of urlLines) {
            ctx.fillText(line, centerX, lineY);
            lineY += 34;
        }
        y += pillH + 24;
    }

    // Optional App Join Code footer
    if (joinCode && String(joinCode).trim()) {
        const cleanCode = String(joinCode).trim();
        ctx.font = `700 26px ${fontMono}`;
        ctx.fillStyle = '#f8fafc';
        ctx.fillText(`App Join Code: ${cleanCode}`, centerX, y);
    }

    return await canvasToPngBlob(canvas);
}

export async function downloadShareQrCardPng(options) {
    const opts = options || {};
    if (!opts.svgDataUri) return { ok: false, mode: 'download' };

    const blob = await renderDarkShareCardPngBlob(opts);
    if (!blob) return { ok: false, mode: 'download' };

    const stem = sanitizeFileStem(opts.fileName || opts.serverName || opts.title, 'spokes-invite');
    const shareTitle = opts.serverName ? `Join ${opts.serverName} on Spokes` : (opts.title || 'Spokes Invite');
    const shareText = opts.url || '';
    return await shareOrSavePngBlob(blob, `${stem}-card.png`, shareTitle, shareText);
}

export async function downloadQrPng(svgDataUri, fileName) {
    if (!svgDataUri) return false;
    const img = await loadImage(svgDataUri, 4000);
    if (!img) return false;

    const size = 1024;
    const canvas = document.createElement('canvas');
    canvas.width = size;
    canvas.height = size;
    const ctx = canvas.getContext('2d');
    if (!ctx) return false;

    ctx.fillStyle = '#ffffff';
    ctx.fillRect(0, 0, size, size);
    ctx.imageSmoothingEnabled = false;
    ctx.drawImage(img, 0, 0, size, size);

    const blob = await canvasToPngBlob(canvas);
    if (!blob) return false;

    const stem = sanitizeFileStem(fileName, 'spokes-qr');
    return await saveBlob(blob, `${stem}.png`);
}

export async function printEventCard(options) {
    const opts = options || {};
    if (!opts.svgDataUri) {
        return { ok: false, mode: isNativeMobile() ? 'share' : 'print' };
    }

    if (isNativeMobile()) {
        const blob = await renderEventCardPngBlob(opts);
        if (!blob) {
            return { ok: false, mode: 'share' };
        }
        const stem = sanitizeFileStem(opts.fileName || opts.title, 'spokes-event-sign');
        const saved = await saveBlob(blob, `${stem}-sign.png`);
        return { ok: saved, mode: 'share' };
    }

    const printed = await printEventCardViaIframe(opts);
    return { ok: printed, mode: 'print' };
}

/* Klever: page-local video overlay. No host bridge, credentials, or media URLs. */
(() => {
    'use strict';
    if (!document.pictureInPictureEnabled ||
        typeof HTMLVideoElement.prototype.requestPictureInPicture !== 'function') return;

    let host, button, notice, target, last, observer, pending = false, busy = false, errorTimer;
    let enabled = false, revision = -1, wake = false, ownedVideo = null;
    let idleTimer, fadeTimer, buttonHover = false, buttonFocus = false, shown = false;
    const idleMs = 3000, fadeMs = 240;
    const label = 'Видео поверх окон';
    function style(element, properties) {
        for (const [key, value] of Object.entries(properties))
            element.style.setProperty(key, value, 'important');
    }
    function clearTimers() {
        clearTimeout(idleTimer);
        clearTimeout(fadeTimer);
    }
    function hide() {
        clearTimers();
        target = null;
        shown = buttonHover = buttonFocus = false;
        observer?.disconnect();
        if (host) {
            style(host, { display: 'none', opacity: '0' });
            style(button, { 'pointer-events': 'none' });
            button.tabIndex = -1;
        }
    }
    function fade() {
        if (!shown || buttonHover || buttonFocus) return;
        shown = false;
        style(host, { opacity: '0' });
        // An invisible control must not intercept clicks on the actual player.
        style(button, { 'pointer-events': 'none' });
        button.tabIndex = -1;
        fadeTimer = setTimeout(() => {
            if (!shown) style(host, { display: 'none' });
        }, fadeMs);
    }
    function resetIdle() {
        clearTimeout(idleTimer);
        if (shown && !buttonHover && !buttonFocus)
            idleTimer = setTimeout(fade, idleMs);
    }
    function reveal() {
        clearTimeout(fadeTimer);
        shown = true;
        style(host, { display: 'block', opacity: '1' });
        style(button, { 'pointer-events': 'auto' });
        button.tabIndex = 0;
        resetIdle();
    }
    async function closeOwnedVideo() {
        const video = ownedVideo;
        ownedVideo = null;
        if (video && document.pictureInPictureElement === video) {
            try { await document.exitPictureInPicture(); } catch { }
        }
    }
    // The host sends preference updates; this event is page-local
    // and cannot trigger privileged host actions. Start off until configured.
    window.addEventListener('klever:pip-preference', event => {
        const value = event.detail;
        if (!value || typeof value.enabled !== 'boolean' || !Number.isSafeInteger(value.revision) ||
            value.revision < revision) return;
        revision = value.revision;
        if (value.enabled === enabled) return;
        enabled = value.enabled;
        if (!enabled) {
            last = null;
            hide();
            void closeOwnedVideo();
        }
    });
    function updateLabel() {
        if (!button) return;
        const title = document.pictureInPictureElement === target && target ?
            'Вернуть видео во вкладку' : label;
        button.title = title;
        button.setAttribute('aria-label', title);
    }
    function makeOverlay() {
        host = document.createElement('div');
        host.setAttribute('data-klever-pip', '');
        style(host, {
            all: 'initial', position: 'fixed', display: 'none', 'z-index': '2147483647',
            width: '38px', height: '32px', 'pointer-events': 'none', margin: '0',
            padding: '0', border: '0', 'box-sizing': 'border-box', opacity: '0',
            transition: 'opacity 240ms ease'
        });
        // Isolate from site CSS; do not use innerHTML (some sites enforce Trusted Types).
        const root = host.attachShadow({ mode: 'closed' });
        button = document.createElement('button');
        button.type = 'button';
        style(button, {
            all: 'initial', display: 'grid', 'place-items': 'center', width: '38px', height: '32px',
            'box-sizing': 'border-box', 'border-radius': '10px', cursor: 'pointer',
            color: '#f5f8fe', background: 'rgba(17,25,36,.94)',
            border: '1px solid rgba(255,255,255,.35)', 'box-shadow': '0 4px 16px #0007',
            'pointer-events': 'none', transition: 'background .16s, border-color .16s'
        });
        const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
        svg.setAttribute('viewBox', '0 0 24 24');
        svg.setAttribute('aria-hidden', 'true');
        style(svg, { width: '20px', height: '20px', display: 'block' });
        const path = document.createElementNS(svg.namespaceURI, 'path');
        path.setAttribute('d', 'M20 11V5a1 1 0 0 0-1-1H5a1 1 0 0 0-1 1v12a1 1 0 0 0 1 1h6 M13 13h8v7h-8z');
        path.setAttribute('fill', 'none');
        path.setAttribute('stroke', 'currentColor');
        path.setAttribute('stroke-width', '1.8');
        path.setAttribute('stroke-linecap', 'round');
        path.setAttribute('stroke-linejoin', 'round');
        svg.append(path);
        button.append(svg);
        notice = document.createElement('span');
        style(notice, {
            display: 'none', position: 'absolute', top: '38px', right: '0',
            background: '#182331', color: '#fff',
            border: '1px solid #ffffff36', 'border-radius': '8px',
            padding: '6px 9px', 'white-space': 'nowrap', font: '12px system-ui',
            'pointer-events': 'none'
        });
        root.append(button, notice);
        const focusStyle = active => style(button, {
            background: active ? '#243f38' : 'rgba(17,25,36,.94)',
            'border-color': active ? '#91ffab' : 'rgba(255,255,255,.35)'
        });
        button.addEventListener('pointerenter', () => { buttonHover = true; focusStyle(true); resetIdle(); });
        button.addEventListener('pointerleave', () => { buttonHover = false; focusStyle(buttonFocus); resetIdle(); });
        button.addEventListener('focus', () => { buttonFocus = button.matches(':focus-visible'); focusStyle(true); resetIdle(); });
        button.addEventListener('blur', () => { buttonFocus = false; focusStyle(buttonHover); resetIdle(); });
        button.tabIndex = -1;
        for (const type of ['pointerdown', 'pointerup', 'mousedown', 'mouseup', 'dblclick'])
            button.addEventListener(type, event => event.stopPropagation());
        button.addEventListener('click', async event => {
            event.preventDefault();
            event.stopPropagation();
            const video = target;
            if (!enabled || !shown || !event.isTrusted || busy || !eligible(video)) return;
            busy = true;
            try {
                if (document.pictureInPictureElement === video) {
                    await document.exitPictureInPicture();
                    ownedVideo = null;
                } else {
                    await video.requestPictureInPicture();
                    ownedVideo = video;
                    if (!enabled) await closeOwnedVideo();
                }
            } catch {
                notice.textContent = 'Видео не поддерживает вынос';
                style(notice, { display: 'block' });
                clearTimeout(errorTimer);
                errorTimer = setTimeout(() => style(notice, { display: 'none' }), 2000);
            } finally { busy = false; updateLabel(); }
        });
        updateLabel();
    }
    function eligible(video) {
        return video instanceof HTMLVideoElement && video.isConnected &&
            video.readyState >= 1 && video.videoWidth > 0 && !video.disablePictureInPicture &&
            document.pictureInPictureEnabled;
    }
    function visibleRect(video) {
        const r = video.getBoundingClientRect();
        const rect = { left: Math.max(0, r.left), top: Math.max(0, r.top),
            right: Math.min(innerWidth, r.right), bottom: Math.min(innerHeight, r.bottom) };
        if (rect.right - rect.left < 160 || rect.bottom - rect.top < 90) return null;
        const s = getComputedStyle(video);
        return s.visibility === 'visible' && s.display !== 'none' && Number(s.opacity) > 0 ? rect : null;
    }
    function refresh() {
        pending = false;
        const moved = wake;
        wake = false;
        if (!enabled || !last || document.hidden || document.fullscreenElement ||
            !document.pictureInPictureEnabled || !document.documentElement) { hide(); return; }
        const { x, y } = last;
        const stack = document.elementsFromPoint(x, y);
        // Open shadow-root video players work too. Closed roots are intentionally
        // not pierced; the site retains control of its player.
        for (const element of [...stack]) {
            if (element === host || !element.shadowRoot) continue;
            const inside = element.shadowRoot.elementsFromPoint?.(x, y) || [];
            stack.unshift(...inside.filter(node => node !== element));
        }
        let video = null, rect = null;
        if (host && stack.includes(host) && eligible(target)) {
            const r = visibleRect(target);
            if (r && x >= r.left && x <= r.right && y >= r.top && y <= r.bottom) {
                video = target; rect = r;
            }
        }
        const candidates = [...stack.filter(e => e instanceof HTMLVideoElement),
            ...document.querySelectorAll('video')];
        for (const candidate of new Set(candidates)) {
            if (video) break;
            if (!eligible(candidate)) continue;
            const r = visibleRect(candidate);
            if (!r || x < r.left || x > r.right || y < r.top || y > r.bottom) continue;
            // Accept the video itself or an overlay within its player, but not
            // an unrelated dialog sitting on top of it.
            const hit = stack.find(e => e !== host);
            if (!stack.includes(candidate) && !(hit && hit !== document.body &&
                hit !== document.documentElement &&
                [...stack].some(e => e !== document.body && e !== document.documentElement &&
                    e.contains(hit) && e.contains(candidate)))) continue;
            video = candidate; rect = r; break;
        }
        if (!video) { hide(); return; }
        if (!host) makeOverlay();
        if (!host.isConnected) document.documentElement.append(host);
        if (!target) {
            observer ??= new MutationObserver(() => {
                if (target && !target.isConnected) hide();
            });
            observer.observe(document, { childList: true, subtree: true });
        }
        const changed = target !== video;
        target = video;
        style(host, {
            left: Math.round(rect.right - 38 - 8) + 'px',
            top: Math.round(rect.top + 8) + 'px' });
        if (moved || changed) reveal();
        updateLabel();
    }
    function schedule(moved = false) {
        if (!enabled) return;
        wake ||= moved === true;
        if (!pending) { pending = true; requestAnimationFrame(refresh); }
    }
    document.addEventListener('pointermove', event => {
        if (!enabled || event.pointerType === 'touch') return;
        const moved = !last || event.clientX !== last.x || event.clientY !== last.y;
        last = { x: event.clientX, y: event.clientY };
        schedule(moved);
    }, { capture: true, passive: true });
    document.addEventListener('pointerout', event => {
        if (!event.relatedTarget) { last = null; hide(); }
    }, { capture: true, passive: true });
    document.addEventListener('scroll', schedule, { capture: true, passive: true });
    window.addEventListener('resize', schedule, { passive: true });
    document.addEventListener('loadedmetadata', schedule, true);
    document.addEventListener('fullscreenchange', schedule);
    document.addEventListener('visibilitychange', () => {
        if (document.hidden) { last = null; hide(); } else schedule();
    });
    document.addEventListener('enterpictureinpicture', updateLabel, true);
    document.addEventListener('leavepictureinpicture', event => {
        if (ownedVideo === event.target) ownedVideo = null;
        updateLabel();
    }, true);
})();

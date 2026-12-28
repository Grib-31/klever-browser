/* Klever: page-local video overlay. No host bridge, credentials, or media URLs. */
(() => {
    'use strict';
    if (!document.pictureInPictureEnabled ||
        typeof HTMLVideoElement.prototype.requestPictureInPicture !== 'function') return;

    let host, button, notice, target, last, observer, pending = false, busy = false, errorTimer;
    const label = 'Видео поверх окон';
    function style(element, properties) {
        for (const [key, value] of Object.entries(properties))
            element.style.setProperty(key, value, 'important');
    }
    function hide() {
        target = null;
        observer?.disconnect();
        if (host) style(host, { display: 'none' });
    }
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
            padding: '0', border: '0', 'box-sizing': 'border-box'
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
            'pointer-events': 'auto', transition: 'background .16s, border-color .16s'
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
            display: 'none', position: 'absolute', top: '38px', left: '50%',
            transform: 'translateX(-50%)', background: '#182331', color: '#fff',
            border: '1px solid #ffffff36', 'border-radius': '8px',
            padding: '6px 9px', 'white-space': 'nowrap', font: '12px system-ui',
            'pointer-events': 'none'
        });
        root.append(button, notice);
        const focusStyle = active => style(button, {
            background: active ? '#243f38' : 'rgba(17,25,36,.94)',
            'border-color': active ? '#91ffab' : 'rgba(255,255,255,.35)'
        });
        button.addEventListener('pointerenter', () => focusStyle(true));
        button.addEventListener('pointerleave', () => focusStyle(false));
        button.addEventListener('focus', () => focusStyle(true));
        button.addEventListener('blur', () => focusStyle(false));
        for (const type of ['pointerdown', 'pointerup', 'mousedown', 'mouseup', 'dblclick'])
            button.addEventListener(type, event => event.stopPropagation());
        button.addEventListener('click', async event => {
            event.preventDefault();
            event.stopPropagation();
            const video = target;
            if (!event.isTrusted || busy || !eligible(video)) return;
            busy = true;
            try {
                if (document.pictureInPictureElement === video)
                    await document.exitPictureInPicture();
                else
                    await video.requestPictureInPicture();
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
        if (!last || document.hidden || document.fullscreenElement ||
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
        if (host && stack.includes(host) && eligible(target)) return;
        let video = null, rect = null;
        const candidates = [...stack.filter(e => e instanceof HTMLVideoElement),
            ...document.querySelectorAll('video')];
        for (const candidate of new Set(candidates)) {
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
        target = video;
        style(host, { display: 'block',
            left: Math.round((rect.left + rect.right - 38) / 2) + 'px',
            top: Math.round(rect.top + 8) + 'px' });
        updateLabel();
    }
    function schedule() {
        if (!pending) { pending = true; requestAnimationFrame(refresh); }
    }
    document.addEventListener('pointermove', event => {
        if (event.pointerType === 'touch') return;
        last = { x: event.clientX, y: event.clientY };
        schedule();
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
    document.addEventListener('leavepictureinpicture', updateLabel, true);
})();

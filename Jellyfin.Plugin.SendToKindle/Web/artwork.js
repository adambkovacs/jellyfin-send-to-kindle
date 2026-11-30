(() => {
    'use strict';

    // Injected before the Web bundles. v12.4's lazy loader assigns a detached Image.src
    // before it attaches its load handler, then paints the original URL as a CSS background.
    const source = Object.getOwnPropertyDescriptor(HTMLImageElement.prototype, 'src');
    const setAttribute = HTMLImageElement.prototype.setAttribute;
    const assignments = new WeakMap();
    const pendingRetries = new Set();
    let token;
    let endpoint;
    let validUntil = 0;
    let pending;
    let lastFailure = 0;
    let lastRecovery = 0;
    let revision = 0;

    function state() {
        const api = window.ApiClient;
        if (!api?.getUrl) return {};
        let url;
        try { url = new URL(api.getUrl('BooksArtwork/Session'), location.href); }
        catch { return {}; }
        if (url.origin !== location.origin || url.protocol !== 'https:' || url.username || url.password) return {};
        return { endpoint: url.href, token: api.accessToken?.(), user: api.getCurrentUserId?.() };
    }

    function artwork(value) {
        if (!value) return null;
        try {
            const url = new URL(value, location.href);
            if (url.origin === location.origin && /\/(?:Items|Persons)\/[^/]+\/Images\/[^/]+/i.test(url.pathname)) return url;
        } catch { /* Let the native setter handle malformed URLs. */ }
        return null;
    }

    function scoped(url, user) {
        // This public account identifier prevents a stale cookie from painting another user's
        // image after an account switch. It provides no authorization. Never forward URL tokens.
        for (const key of [...url.searchParams.keys()]) {
            if (/^(?:api_?key|access_token|token|x-emby-token|x-mediabrowser-token)$/i.test(key)) url.searchParams.delete(key);
        }
        url.searchParams.set('booksArtworkUser', user || 'anonymous');
        return url.href;
    }

    function retry() {
        const waiting = [...pendingRetries];
        pendingRetries.clear();
        for (const image of waiting) {
            const current = assignments.get(image);
            if (current) load(image, current, false);
        }
        // Parser-created images and inline CSS can start loading while the session exchange is in flight.
        const identity = state().user || 'anonymous';
        for (const image of document.querySelectorAll('img[src]')) {
            const value = image.getAttribute('src');
            const url = artwork(value);
            if (url && (url.searchParams.get('booksArtworkUser') !== identity || image.complete && !image.naturalWidth)) {
                void load(image, value, false);
            }
        }
        for (const element of document.querySelectorAll('[style*="url("]')) {
            const match = /^url\(["']?(.*?)["']?\)$/.exec(element.style.backgroundImage);
            const url = match && artwork(match[1]);
            if (url) {
                // Force the browser to retry even when a previously failed URL already carries this user ID.
                url.searchParams.set('booksArtworkRefresh', String(revision));
                element.style.backgroundImage = 'url("' + scoped(url, identity) + '")';
            }
        }
    }

    async function synchronize() {
        if (pending) { await pending; return synchronize(); }
        const active = state();
        if (!active.endpoint) return;
        if (active.token === token && active.endpoint === endpoint && Date.now() < validUntil) return;
        if (!active.token && !token || Date.now() - lastFailure < 3000) return;
        const signedIn = Boolean(active.token);
        pending = (async () => {
            const response = await fetch(active.endpoint, {
                method: signedIn ? 'POST' : 'DELETE', mode: 'same-origin', credentials: 'same-origin',
                // Jellyfin's no-referrer document policy makes WebKit send Origin: null
                // for this non-CORS request. Send only the origin, never the page path.
                referrerPolicy: 'strict-origin',
                cache: 'no-store', redirect: 'error', signal: AbortSignal.timeout(8000),
                headers: signedIn ? { Authorization: 'MediaBrowser Token="' + encodeURIComponent(active.token) + '"' } : {}
            });
            if (!response.ok) throw new Error('Artwork session unavailable');
            token = active.token;
            endpoint = active.endpoint;
            validUntil = Date.now() + 50 * 60 * 1000;
            revision++;
            queueMicrotask(retry);
        })().catch(() => { lastFailure = Date.now(); }).finally(() => { pending = undefined; });
        await pending;
    }

    async function load(image, value, canRetry) {
        const url = artwork(value);
        assignments.set(image, value);
        if (!url) { source.set.call(image, value); return; }
        await synchronize();
        if (assignments.get(image) !== value) return;
        const active = state();
        if (canRetry) {
            // Include detached lazy preloaders, whose errors never bubble to document.
            image.addEventListener('error', () => {
                if (assignments.get(image) !== value || pendingRetries.size >= 256) return;
                pendingRetries.add(image);
                if (state().token && Date.now() - lastRecovery > 30000) {
                    lastRecovery = Date.now();
                    validUntil = 0;
                    void synchronize();
                }
            }, { once: true });
        }
        source.set.call(image, scoped(url, active.user));
    }

    Object.defineProperty(HTMLImageElement.prototype, 'src', {
        ...source,
        set(value) { void load(this, value, true); }
    });
    HTMLImageElement.prototype.setAttribute = function (name, value) {
        if (String(name).toLowerCase() === 'src') { void load(this, value, true); return; }
        setAttribute.call(this, name, value);
    };

    const wrapped = new WeakSet();
    function refresh() {
        const api = window.ApiClient;
        if (api?.getUrl && !wrapped.has(api)) {
            // Scope all SDK-produced URLs, including background-image strings that never touch an img setter.
            for (const method of ['getImageUrl', 'getScaledImageUrl']) {
                if (typeof api[method] !== 'function') continue;
                const original = api[method];
                api[method] = function (...args) {
                    const result = original.apply(this, args);
                    const url = artwork(result);
                    return url ? scoped(url, this.getCurrentUserId?.()) : result;
                };
            }
            wrapped.add(api);
        }
        void synchronize();
    }

    window.addEventListener('pageshow', refresh);
    window.addEventListener('hashchange', refresh);
    window.addEventListener('storage', refresh);
    window.setInterval(refresh, 1000);
    refresh();
})();

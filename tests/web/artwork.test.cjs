const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const { test } = require('node:test');

const asset = fs.readFileSync(path.join(__dirname, '../../Jellyfin.Plugin.SendToKindle/Web/artwork.js'), 'utf8');
const tick = () => new Promise(resolve => setImmediate(resolve));

function page(session = 'session-fixture', origin = 'https://stage.example') {
    const calls = [];
    const dispatched = [];
    const listeners = {};
    let complete;
    class Image {
        constructor() { this.listeners = {}; }
        get src() { return this.value; }
        set src(value) { this.value = value; dispatched.push(value); }
        setAttribute(name, value) { this[name] = value; }
        addEventListener(name, callback) { this.listeners[name] = callback; }
    }
    const api = {
        token: session, user: 'a'.repeat(32),
        accessToken() { return this.token; },
        getCurrentUserId() { return this.user; },
        getUrl: route => origin + '/jellyfin/' + route,
        getScaledImageUrl: () => 'https://stage.example/jellyfin/Items/id/Images/Primary?tag=fixture&api_key=legacy'
    };
    const window = {
        ApiClient: api,
        addEventListener(name, callback) { listeners[name] = callback; },
        setInterval(callback) { listeners.timer = callback; }
    };
    vm.runInNewContext(asset, {
        window, document: { querySelectorAll: () => [] }, location: new URL('https://stage.example/jellyfin/web/'),
        fetch: (url, options) => {
            calls.push({ url, ...options });
            return new Promise(resolve => { complete = () => resolve({ ok: true }); });
        },
        HTMLImageElement: Image, URL, queueMicrotask, AbortSignal
    });
    return { api, calls, dispatched, Image, listeners, complete: () => complete() };
}

test('detached lazy preloaders wait for one authenticated exchange, use its account and strip URL credentials', async () => {
    const p = page();
    const first = new p.Image(), second = new p.Image();
    first.src = p.api.getScaledImageUrl();
    second.setAttribute('src', p.api.getScaledImageUrl());
    assert.equal(p.calls.length, 1);
    assert.equal(p.calls[0].url, 'https://stage.example/jellyfin/BooksArtwork/Session');
    assert.equal(p.calls[0].method, 'POST');
    assert.equal(p.calls[0].headers.Authorization, 'MediaBrowser Token="session-fixture"');
    assert.equal(p.calls[0].credentials, 'same-origin');
    assert.equal(p.calls[0].mode, 'same-origin');
    assert.equal(p.calls[0].referrerPolicy, 'strict-origin');
    assert.equal(p.calls[0].redirect, 'error');
    assert.deepEqual(p.dispatched, []);
    p.complete();
    await tick();
    assert.equal(p.dispatched.length, 2);
    for (const src of p.dispatched) {
        const url = new URL(src);
        assert.equal(url.searchParams.get('booksArtworkUser'), p.api.user);
        assert.equal(url.searchParams.get('tag'), 'fixture');
        assert.equal(url.searchParams.has('api_key'), false);
        assert.equal(url.href.includes('session-fixture'), false);
    }
});

test('early anonymous preloader retries after sign-in and account changes serialize with the next image', async () => {
    const p = page('');
    p.api.user = '';
    const image = new p.Image();
    image.src = p.api.getScaledImageUrl();
    await tick();
    assert.equal(new URL(image.src).searchParams.get('booksArtworkUser'), 'anonymous');
    image.listeners.error();
    p.api.token = 'first';
    p.api.user = 'a'.repeat(32);
    p.listeners.timer();
    p.complete();
    await tick();
    assert.equal(new URL(image.src).searchParams.get('booksArtworkUser'), p.api.user);
    p.api.token = 'second';
    p.api.user = 'b'.repeat(32);
    const changed = new p.Image();
    changed.src = p.api.getScaledImageUrl();
    assert.equal(changed.src, undefined);
    p.complete();
    await tick();
    assert.equal(new URL(changed.src).searchParams.get('booksArtworkUser'), p.api.user);
    p.api.token = '';
    p.api.user = '';
    p.listeners.timer();
    assert.equal(p.calls.at(-1).method, 'DELETE');
    assert.equal(p.calls.at(-1).referrerPolicy, 'strict-origin');
    assert.deepEqual(Object.keys(p.calls.at(-1).headers), []);
    p.complete();
    await tick();
});

test('foreign Jellyfin API origins receive no session exchange', async () => {
    const p = page('session-fixture', 'https://foreign.example');
    const image = new p.Image();
    image.src = 'https://foreign.example/Items/id/Images/Primary';
    await tick();
    assert.deepEqual(p.calls, []);
    assert.deepEqual(p.dispatched, ['https://foreign.example/Items/id/Images/Primary']);
});

test('changing a pending preloader to a different resource cancels the old assignment', async () => {
    const p = page();
    const image = new p.Image();
    image.src = p.api.getScaledImageUrl();
    image.src = 'https://stage.example/branding/logo.png';
    p.complete();
    await tick();
    assert.deepEqual(p.dispatched, ['https://stage.example/branding/logo.png']);
});

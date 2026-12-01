const { test } = require('node:test');
const assert = require('node:assert/strict');
const { randomUUID } = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');
const script = fs.readFileSync(path.join(__dirname, '../../Jellyfin.Plugin.SendToKindle/Web/library.js'), 'utf8');
const bookId = 'a'.repeat(32);
const rootId = 'd'.repeat(32);
const booksRoute = '#/books?topParentId=' + rootId + '&collectionType=books';
const detailRoute = '#/details?id=' + bookId;
const listRoute = '#/list?parentId=' + rootId;
const booksPage = '<main id="booksPage" class="page libraryPage"><div id="bookCards"></div></main>';
const detailPage = '<main class="page libraryPage itemDetailPage"><div class="mainDetailButtons"><button id="existingSend">Send to Kindle</button></div></main>';
const listPage = '<main class="page libraryPage"><div class="padded-left"><div class="itemsViewSettingsContainer"></div></div></main>';
const receiptId = '1fcd2ab5-a644-46ec-9b59-f9320ca06ca7';
const receipt = { receiptId, bookId, title: 'Synthetic Book', author: 'Fixture Author', operation: 'trash', status: 'trashed', indexing: 'complete', updatedAt: '2026-11-27T00:00:00Z' };
async function until(check) {
    const end = Date.now() + 3000;
    while (!check()) { if (Date.now() > end) throw new Error('UI condition timed out'); await new Promise(r => setTimeout(r, 15)); }
}
function fixture(t, options = {}) {
    const optionsFixture = options;
    const dom = new JSDOM('<html><head></head><body><header class="headerRight"></header><div id="views">' + (options.page ?? detailPage) + '</div></body></html>', {
        url: 'https://fixture.invalid/web/' + (options.route ?? detailRoute), runScripts: 'outside-only', pretendToBeVisual: true
    });
    const w = dom.window; const calls = []; const itemCalls = [];
    let user = 'b'.repeat(32);
    w.HTMLDialogElement.prototype.showModal = function () { this.open = true; };
    w.HTMLDialogElement.prototype.close = function () { this.open = false; this.dispatchEvent(new w.Event('close')); };
    const api = {
        getCurrentUserId: () => user,
        getUrl: p => 'https://fixture.invalid/' + p,
        getItem: async (itemUser, id) => {
            itemCalls.push({ user: itemUser, id });
            return options.getItem?.(id) ?? { Type: options.type || 'Book' };
        },
        ajax: async args => {
            const p = args.url.split('/BooksManagement/')[1];
            const body = args.data ? JSON.parse(args.data) : undefined;
            calls.push({ path: p, method: args.type, body });
            if (options.handle) {
                const handled = await options.handle(p, body);
                if (handled !== undefined) return handled;
            }
            if (p === 'Capabilities') return { capabilities: options.denied ? [] : ['books.manage'] };
            if (p.endsWith('/TrashPreview')) return { bookId, title: options.title || receipt.title, author: receipt.author, confirmationToken: 'fixture-token', expiresAt: '2099-01-01T00:00:00Z' };
            if (p === 'Trash') return { items: options.items || [], nextCursor: null };
            throw { status: 404, responseJSON: { error: 'unavailable' } };
        }
    };
    api.accessToken = () => 'fixture-session';
    w.fetch = async (url, options) => {
        url = String(url);
        if (!url.includes('/BooksUpload')) throw new Error('Unexpected fetch');
        return options.method === 'GET' && url.endsWith('/Capabilities')
            ? { ok: !!options.headers.Authorization && !!optionsFixture.allowUploads }
            : optionsFixture.upload?.(url, options);
    };
    w.ApiClient = api;
    for (const [k,v] of Object.entries(options.storage || {})) w.localStorage.setItem(k,v);
    if (options.noStorage) Object.defineProperty(w, 'localStorage', { value: { length: 0, setItem() { throw new Error('blocked'); }, getItem() { return null; } } });
    w.eval(script); t.after(() => w.close());
    return { w, calls, itemCalls, storage: () => Object.fromEntries(Object.keys(w.localStorage).map(k => [k,w.localStorage.getItem(k)])), switchUser: next => { user = next; w.dispatchEvent(new w.HashChangeEvent('hashchange')); }, navigate: (route, html) => {
        w.location.hash = route;
        if (html !== undefined) w.document.querySelector('#views').innerHTML = html;
    } };
}
const buttons = w => [...w.document.querySelectorAll('dialog button')];
function click(w, text) { const b = buttons(w).find(b => b.textContent === text); assert.ok(b, text); b.click(); }

test('capability gate hides management; ordinary media preserves Send and navigation', async t => {
    const no = fixture(t, { denied: true, route: booksRoute, page: booksPage });
    await until(() => no.calls.some(call => call.path === 'Capabilities'));
    assert.equal(no.w.document.querySelector('#booksTrashButton'), null);
    const movie = fixture(t, { type: 'Movie' });
    await until(() => movie.itemCalls.length);
    assert.equal(movie.w.document.querySelector('#booksTrashButton'), null);
    assert.equal(movie.w.document.querySelector('#moveBookToTrashButton'), null);
    assert.ok(movie.w.document.querySelector('#existingSend'));
});

test('preview uses exact body, escapes title and Cancel sends no mutation', async t => {
    const f = fixture(t, { title: '<img src=x onerror=alert(1)>' });
    await until(() => f.w.document.querySelector('#moveBookToTrashButton'));
    f.w.document.querySelector('#moveBookToTrashButton').click();
    await until(() => buttons(f.w).some(b => b.textContent === 'Cancel'));
    assert.deepEqual(f.calls.find(c => c.path.endsWith('/TrashPreview')).body, {});
    assert.equal(f.w.document.querySelector('dialog img'), null);
    assert.equal(f.w.document.activeElement.textContent, 'Cancel');
    click(f.w, 'Cancel');
    assert.equal(f.calls.filter(c => c.path.endsWith('/Trash')).length, 0);
});

test('lost move response recovers by GET after reload without Book or repeated POST, then restores', async t => {
    let sentKey;
    const f = fixture(t, { handle: (p, body) => {
        if (p.endsWith('/Trash')) { sentKey = body.idempotencyKey; assert.equal(body.confirmationToken, 'fixture-token'); throw { status: 503 }; }
    } });
    await until(() => f.w.document.querySelector('#moveBookToTrashButton'));
    f.w.document.querySelector('#moveBookToTrashButton').click();
    await until(() => buttons(f.w).some(b => b.textContent === 'Move to Trash'));
    click(f.w, 'Move to Trash'); click(f.w, 'Move to Trash');
    await until(() => buttons(f.w).some(b => b.textContent === 'Open Trash and recent operations'));
    assert.equal(f.calls.filter(c => c.path.endsWith('/Trash')).length, 1);
    const state = f.storage(); assert.equal(Object.keys(state).length, 1);
    const next = fixture(t, { route: booksRoute, page: booksPage, storage: state, handle: (p, body) => {
        if (p === 'Operations?key=' + sentKey) return receipt;
        if (p.endsWith('/Restore')) return { ...receipt, operation: 'restore', status: 'restored', indexing: 'pending' };
    } });
    await until(() => next.w.document.querySelector('#booksTrashButton'));
    assert.equal(next.itemCalls.length, 0);
    next.w.document.querySelector('#booksTrashButton').click();
    await until(() => buttons(next.w).some(b => b.textContent === 'Restore'));
    assert.equal(next.calls.filter(c => c.method === 'POST').length, 0);
    click(next.w, 'Restore');
    await until(() => next.w.document.querySelector('dialog').textContent.includes('Restored. Library refresh pending.'));
    assert.equal(next.calls.filter(c => c.path.endsWith('/Restore')).length, 1);
    assert.equal(Object.keys(next.storage()).length, 0);
});

test('unknown restore stays pending and cannot be issued a second time from list', async t => {
    const f = fixture(t, { items: [receipt], handle: p => { if (p.endsWith('/Restore')) throw { status: 503 }; } });
    await until(() => f.w.document.querySelector('#booksTrashButton'));
    f.w.document.querySelector('#booksTrashButton').click();
    await until(() => buttons(f.w).some(b => b.textContent === 'Restore'));
    click(f.w, 'Restore');
    await until(() => f.w.document.querySelector('dialog').textContent.includes('No confirmed receipt yet'));
    assert.equal(buttons(f.w).some(b => b.textContent === 'Restore'), false);
    click(f.w, 'Refresh');
    await until(() => f.calls.some(c => c.path.startsWith('Operations?key=')));
    assert.equal(f.calls.filter(c => c.path.endsWith('/Restore')).length, 1);
});

test('restore conflict explains no overwrite; failed scan never repeats a move', async t => {
    const f = fixture(t, { items: [{ ...receipt, indexing: 'failed' }], handle: p => {
        if (p.endsWith('/Restore')) throw { status: 409, responseJSON: { error: 'restore_conflict' } };
    } });
    await until(() => f.w.document.querySelector('#booksTrashButton'));
    f.w.document.querySelector('#booksTrashButton').click();
    await until(() => buttons(f.w).some(b => b.textContent === 'Restore'));
    assert.match(f.w.document.querySelector('dialog').textContent, /Library refresh failed/);
    click(f.w, 'Restore');
    await until(() => f.w.document.querySelector('dialog').textContent.includes('Nothing was overwritten'));
    assert.equal(Object.keys(f.storage()).length, 0);
    assert.equal(f.calls.filter(c => c.method === 'POST').length, 1);
});

test('blocked persistent storage prevents mutation', async t => {
    const f = fixture(t, { noStorage: true });
    await until(() => f.w.document.querySelector('#moveBookToTrashButton'));
    f.w.document.querySelector('#moveBookToTrashButton').click();
    await until(() => buttons(f.w).some(b => b.textContent === 'Move to Trash'));
    click(f.w, 'Move to Trash');
    await until(() => f.w.document.querySelector('dialog').textContent.includes('The book was not moved'));
    assert.equal(f.calls.filter(c => c.path.endsWith('/Trash')).length, 0);
});

test('account switch closes previous user dialog and does not reconcile their keys', async t => {
    const f = fixture(t, { items: [receipt] });
    await until(() => f.w.document.querySelector('#booksTrashButton'));
    f.w.document.querySelector('#booksTrashButton').click();
    await until(() => buttons(f.w).some(b => b.textContent === 'Restore'));
    f.switchUser('c'.repeat(32));
    await until(() => !f.w.document.querySelector('dialog'));
    assert.equal(f.calls.filter(c => c.path.startsWith('Operations?key=' )).length, 0);
});

test('Trash pagination appends current shared receipts and encodes opaque cursor', async t => {
    const f = fixture(t, { handle: p => {
        if (p === 'Trash') return { items: [receipt], nextCursor: 'opaque+/=' };
        if (p === 'Trash?cursor=opaque%2B%2F%3D') return { items: [{ ...receipt, receiptId: 'dfcd2ab5-a644-46ec-9b59-f9320ca06ca7', title: 'Other household book' }], nextCursor: null };
    } });
    await until(() => f.w.document.querySelector('#booksTrashButton'));
    f.w.document.querySelector('#booksTrashButton').click();
    await until(() => !buttons(f.w).find(b => b.textContent === 'Load more').hidden);
    click(f.w, 'Load more');
    await until(() => f.w.document.querySelector('dialog').textContent.includes('Other household book'));
    assert.equal(f.w.document.querySelectorAll('.bm-row').length, 2);
});

test('pre-acceptance loss can retry the exact persisted request after authoritative 404', async t => {
    let posts = 0; let first;
    const f = fixture(t, { items: [receipt], handle: (p,body) => {
        if (p.endsWith('/Restore')) {
            posts++;
            if (posts === 1) { first = body; throw new TypeError('network offline'); }
            assert.deepEqual(body, first);
            return { ...receipt, receiptId: 'afcd2ab5-a644-46ec-9b59-f9320ca06ca7', operation: 'restore', status: 'restored' };
        }
    } });
    await until(() => f.w.document.querySelector('#booksTrashButton'));
    f.w.document.querySelector('#booksTrashButton').click();
    await until(() => buttons(f.w).some(b => b.textContent === 'Restore'));
    click(f.w, 'Restore');
    await until(() => f.w.document.querySelector('dialog').textContent.includes('No confirmed receipt yet'));
    click(f.w, 'Refresh');
    await until(() => buttons(f.w).some(b => b.textContent === 'Retry same request'));
    click(f.w, 'Retry same request');
    await until(() => f.w.document.querySelector('dialog').textContent.includes('Restored.'));
    assert.equal(posts, 2);
    assert.equal(buttons(f.w).some(b => b.textContent === 'Restore'), false);
    assert.equal(Object.keys(f.storage()).length, 0);
});

test('real Fetch Response conflict body is decoded without stranding the request', async t => {
    const f = fixture(t, { items: [receipt], handle: p => {
        if (p.endsWith('/Restore')) throw new Response(JSON.stringify({ error: 'restore_conflict' }), { status: 409 });
    } });
    await until(() => f.w.document.querySelector('#booksTrashButton'));
    f.w.document.querySelector('#booksTrashButton').click();
    await until(() => buttons(f.w).some(b => b.textContent === 'Restore'));
    click(f.w, 'Restore');
    await until(() => f.w.document.querySelector('dialog').textContent.includes('Nothing was overwritten'));
    assert.equal(Object.keys(f.storage()).length, 0);
});

test('accepted request resolved after account change retains original reconciliation key', async t => {
    let complete;
    const f = fixture(t, { items: [receipt], handle: p => {
        if (p.endsWith('/Restore')) return new Promise(resolve => { complete = resolve; });
    } });
    await until(() => f.w.document.querySelector('#booksTrashButton'));
    f.w.document.querySelector('#booksTrashButton').click();
    await until(() => buttons(f.w).some(b => b.textContent === 'Restore'));
    click(f.w, 'Restore'); await until(() => complete);
    f.switchUser('c'.repeat(32));
    complete({ ...receipt, status: 'restoring' });
    await until(() => !f.w.document.querySelector('dialog'));
    assert.equal(Object.keys(f.storage()).length, 1);
});


test('Books actions stay inside the page across routing, tab updates, and React remounts', async t => {
    const f = fixture(t, { route: booksRoute, page: booksPage });
    const doc = f.w.document;
    await until(() => doc.querySelector('#booksPage > .bm-library-actions > #booksTrashButton'));
    const first = doc.querySelector('#booksTrashButton');
    f.navigate(booksRoute + '&tab=1');
    doc.querySelector('#bookCards').replaceChildren(doc.createElement('article'));
    first.remove();
    await until(() => first.isConnected);
    assert.equal(doc.querySelectorAll('#booksTrashButton').length, 1);
    f.navigate(booksRoute + '&tab=2', booksPage);
    await until(() => doc.querySelector('#booksPage #booksTrashButton'));
    assert.notEqual(doc.querySelector('#booksTrashButton'), first);
    assert.equal(doc.querySelector('.headerRight').children.length, 0);

    f.navigate('#/movies', '<main id="moviesPage"></main>');
    await until(() => !doc.querySelector('#booksTrashButton'));
    f.navigate(detailRoute, detailPage);
    await until(() => doc.querySelector('.mainDetailButtons #booksTrashButton'));
    assert.ok(doc.querySelector('.mainDetailButtons #moveBookToTrashButton'));
    f.navigate('#/tv');
    await until(() => !doc.querySelector('#booksTrashButton'));
    assert.equal(doc.querySelector('#moveBookToTrashButton'), null);
});

test('legacy collection list requires a Books root before adding the action', async t => {
    const f = fixture(t, { route: listRoute, page: listPage, getItem: id => ({ Type: 'CollectionFolder', CollectionType: id === rootId ? 'books' : 'movies' }) });
    const doc = f.w.document;
    await until(() => doc.querySelector('.itemsViewSettingsContainer #booksTrashButton'));
    assert.equal(doc.querySelector('#moveBookToTrashButton'), null);
    f.navigate('#/list?parentId=' + bookId);
    await until(() => f.itemCalls.length === 2);
    assert.equal(doc.querySelector('#booksTrashButton'), null);
});

test('accepted move opens Trash when Jellyfin removes the Book detail during the request', async t => {
    let acceptMove;
    const f = fixture(t, { items: [receipt], handle: path => {
        if (path.endsWith('/Trash')) return new Promise(resolve => { acceptMove = resolve; });
    } });
    const doc = f.w.document;
    await until(() => doc.querySelector('#moveBookToTrashButton'));
    doc.querySelector('#moveBookToTrashButton').click();
    await until(() => buttons(f.w).some(b => b.textContent === 'Move to Trash'));
    click(f.w, 'Move to Trash');
    await until(() => acceptMove);
    f.navigate(booksRoute, booksPage);
    await until(() => doc.querySelector('#booksPage #booksTrashButton'));
    acceptMove(receipt);
    await until(() => buttons(f.w).some(b => b.textContent === 'Restore'));
    assert.match(doc.querySelector('dialog[open] h2').textContent, /Books Trash and recent operations/);
    click(f.w, 'Close');
    assert.equal(doc.activeElement, doc.querySelector('#booksPage #booksTrashButton'));
});


test('newer shared list wins when another manager restores during reconciliation', async t => {
    const key = '4a75de90-2fa8-4cd7-9a90-197545c08035';
    const name = 'booksManagement:' + encodeURIComponent('https://fixture.invalid/BooksManagement') + ':' + 'b'.repeat(32) + ':' + key;
    const f = fixture(t, { storage: { [name]: JSON.stringify({ key, operation: 'trash', target: bookId }) }, handle: p => {
        if (p === 'Operations?key=' + key) return receipt;
        if (p === 'Trash') return { items: [{ ...receipt, status: 'restored' }], nextCursor: null };
    } });
    await until(() => f.w.document.querySelector('#booksTrashButton'));
    f.w.document.querySelector('#booksTrashButton').click();
    await until(() => f.w.document.querySelector('dialog').textContent.includes('Restored.'));
    assert.equal(buttons(f.w).some(b => b.textContent === 'Restore'), false);
    assert.equal(Object.keys(f.storage()).length, 0);
});

test('upload-only user gets Books action without Trash and no action on other media', async t => {
    const f = fixture(t, { route: booksRoute, page: booksPage, denied: true, allowUploads: true });
    await until(() => f.w.document.querySelector('#uploadBooksButton'));
    assert.equal(f.w.document.querySelector('#booksTrashButton'), null);
    f.w.document.querySelector('#uploadBooksButton').click();
    assert.ok(f.w.document.querySelector('dialog input[type=file]').multiple);
    f.navigate('#/home', '<main>Home</main>');
    await until(() => !f.w.document.querySelector('#uploadBooksButton'));
});

test('upload selection replays a lost stage and commit without replacing either key', async t => {
    const uploadId = 'e2f50782-f5f7-46e4-95d9-39ffbbed4b4c';
    const attempts = { stage: [], commit: [] };
    const review = { uploadId, status: 'needs_review', publication: { title: 'Fixture', authors: [], kind: 'book' } };
    const f = fixture(t, {
        route: booksRoute, page: booksPage, allowUploads: true,
        upload: async (url, options) => {
            assert.equal(options.referrerPolicy, 'strict-origin');
            assert.equal(options.redirect, 'error');
            assert.equal(options.headers.Authorization, 'MediaBrowser Token="fixture-session"');
            if (url.endsWith('/cover')) return { ok: false, status: 404, json: async () => ({}) };
            if (url.endsWith('/commit')) {
                assert.equal(options.headers['Content-Type'], 'application/json');
                attempts.commit.push(JSON.parse(options.body));
                if (attempts.commit.length === 1) throw new Error('lost response');
                return { ok: true, json: async () => ({ ...review, status: 'imported', indexing: 'pending' }) };
            }
            if (options.method === 'GET')
                return { ok: true, json: async () => ({ ...review, status: 'imported', indexing: 'complete', existingItemId: bookId }) };
            attempts.stage.push(options.body.get('idempotencyKey'));
            if (attempts.stage.length === 1) throw new Error('lost response');
            return { ok: true, json: async () => review };
        }
    });
    const { w } = f;
    Object.defineProperty(w.crypto, 'subtle', { value: { digest: async () => new Uint8Array(32).buffer } });
    await until(() => w.document.querySelector('#uploadBooksButton'));
    w.document.querySelector('#uploadBooksButton').click();
    const input = w.document.querySelector('dialog input[type=file]');
    const file = new w.File(['fixture'], 'example.epub');
    file.arrayBuffer = async () => new Uint8Array([1]).buffer;
    Object.defineProperty(input, 'files', { value: [file] });
    input.dispatchEvent(new w.Event('change'));
    await until(() => !input.disabled && attempts.stage.length === 1);
    input.dispatchEvent(new w.Event('change'));
    await until(() => buttons(w).some(b => b.textContent === 'Add to Books'));
    assert.equal(attempts.stage[0], attempts.stage[1]);
    w.document.querySelectorAll('dialog label input')[1].value = 'Fixture Author';
    click(w, 'Add to Books');
    await until(() => buttons(w).some(b => b.textContent === 'Retry saved request'));
    click(w, 'Retry saved request');
    await until(() => w.document.querySelector('dialog').textContent.includes('Waiting for Jellyfin indexing'));
    assert.deepEqual(attempts.commit[0], attempts.commit[1]);
    assert.equal(w.document.querySelector('dialog a'), null);
    click(w, 'Check status');
    await until(() => w.document.querySelector('dialog a'));
    assert.equal(w.document.querySelector('dialog a').getAttribute('href'), '#/details?id=' + bookId);
});

test('a newly discovered duplicate requires a fresh receipt and explicit Keep both', async t => {
    const uploadId = 'e2f50782-f5f7-46e4-95d9-39ffbbed4b4c';
    const saved = { digest: 'a'.repeat(64), key: 'a8c9aee9-351a-40af-bd0d-b398f1388b17', name: 'fixture.epub',
        receipt: { uploadId, status: 'needs_review', publication: { title: 'Fixture', authors: [], kind: 'book' } } };
    const storageKey = 'booksUpload:booksManagement:' + encodeURIComponent('https://fixture.invalid/BooksManagement')
        + ':' + 'b'.repeat(32) + ':' + saved.digest;
    const commits = [];
    const f = fixture(t, {
        route: booksRoute, page: booksPage, allowUploads: true, storage: { [storageKey]: JSON.stringify(saved) },
        upload: async (url, options) => {
            if (url.endsWith('/cover')) return { ok: false, status: 404, json: async () => ({}) };
            if (options.method === 'GET') return { ok: true, json: async () => ({
                ...saved.receipt, probableMatches: [{ itemId: bookId, title: 'Existing Book', author: 'Fixture Author' }]
            }) };
            commits.push(JSON.parse(options.body));
            return commits.length === 1
                ? { ok: false, status: 409, json: async () => ({ error: 'probable_duplicate' }) }
                : { ok: true, json: async () => ({ ...saved.receipt, status: 'imported', indexing: 'pending' }) };
        }
    });
    const { w } = f;
    await until(() => w.document.querySelector('#uploadBooksButton'));
    w.document.querySelector('#uploadBooksButton').click();
    w.document.querySelectorAll('dialog label input')[1].value = 'Reviewed Author';
    click(w, 'Add to Books');
    await until(() => buttons(w).some(b => b.textContent === 'Add to Books' && b.disabled));
    assert.equal(commits.length, 1);
    assert.equal(commits[0].keepBoth, false);
    click(w, 'Check status');
    await until(() => buttons(w).some(b => b.textContent === 'Keep both'));
    assert.match(w.document.querySelector('dialog').textContent, /Existing Book/);
    assert.equal(w.document.querySelectorAll('dialog label input')[1].value, 'Reviewed Author');
    click(w, 'Keep both');
    await until(() => commits.length === 2);
    assert.equal(commits[1].keepBoth, true);
    assert.notEqual(commits[0].idempotencyKey, commits[1].idempotencyKey);
    assert.deepEqual(commits[1].manual, commits[0].manual);
});

test('an expired stage lets the same file start with a fresh key', async t => {
    const uploadId = 'e2f50782-f5f7-46e4-95d9-39ffbbed4b4c';
    const keys = [];
    const f = fixture(t, {
        route: booksRoute, page: booksPage, allowUploads: true,
        upload: async (url, options) => {
            if (url.endsWith('/cover')) return { ok: false, status: 404, json: async () => ({}) };
            if (options.method === 'GET' || url.endsWith('/commit'))
                return { ok: false, status: 410, json: async () => ({ error: 'expired' }) };
            keys.push(options.body.get('idempotencyKey'));
            return { ok: true, json: async () => ({ uploadId, status: 'needs_review', publication: { title: 'Fixture', authors: [], kind: 'book' } }) };
        }
    });
    const { w } = f;
    Object.defineProperty(w.crypto, 'subtle', { value: { digest: async () => new Uint8Array(32).buffer } });
    await until(() => w.document.querySelector('#uploadBooksButton'));
    w.document.querySelector('#uploadBooksButton').click();
    const input = w.document.querySelector('dialog input[type=file]');
    const file = new w.File(['fixture'], 'example.epub');
    file.arrayBuffer = async () => new Uint8Array([1]).buffer;
    Object.defineProperty(input, 'files', { value: [file] });
    input.dispatchEvent(new w.Event('change'));
    await until(() => buttons(w).some(b => b.textContent === 'Check status'));
    const storageKey = Object.keys(f.storage()).find(key => key.includes('0'.repeat(64)));
    const previous = JSON.parse(f.storage()[storageKey]);
    const replacement = { ...previous, key: 'a8c9aee9-351a-40af-bd0d-b398f1388b17', startedAt: previous.startedAt + 1 };
    const replacementKey = storageKey.slice(0, -previous.key.length) + replacement.key;
    w.localStorage.setItem(replacementKey, JSON.stringify(replacement));
    click(w, 'Add to Books');
    await until(() => w.document.querySelector('dialog').textContent.includes('Choose the file again'));
    assert.deepEqual(JSON.parse(f.storage()[replacementKey]), replacement);
    w.localStorage.removeItem(replacementKey);
    input.dispatchEvent(new w.Event('change'));
    await until(() => keys.length === 2);
    assert.notEqual(keys[0], keys[1]);
});

test('a delayed expiry leaves the replacement upload card active', async t => {
    const previous = {
        digest: '0'.repeat(64),
        key: randomUUID(),
        name: 'fixture.epub',
        startedAt: 1,
        receipt: {
            uploadId: randomUUID(),
            status: 'needs_review',
            publication: { title: 'Expired upload', authors: [], kind: 'book' }
        }
    };
    const replacement = {
        ...previous,
        key: randomUUID(),
        startedAt: 2,
        receipt: {
            ...previous.receipt,
            uploadId: randomUUID(),
            publication: { ...previous.receipt.publication, title: 'Replacement upload' }
        }
    };
    const prefix = 'booksUpload:booksManagement:' + encodeURIComponent('https://fixture.invalid/BooksManagement')
        + ':' + 'b'.repeat(32) + ':';
    const previousKey = prefix + previous.digest + ':' + previous.key;
    const replacementKey = prefix + replacement.digest + ':' + replacement.key;
    let oldStatusRequested = false;
    let resolveExpiry;
    const expiry = new Promise(resolve => { resolveExpiry = resolve; });
    const { w, storage } = fixture(t, {
        route: booksRoute, page: booksPage, allowUploads: true,
        storage: { [previousKey]: JSON.stringify(previous) },
        upload: async (url, options) => {
            if (url.endsWith('/cover')) return { ok: false, status: 404, json: async () => ({}) };
            assert.equal(options.method, 'GET');
            if (url.endsWith('/' + previous.receipt.uploadId)) {
                oldStatusRequested = true;
                return expiry;
            }
            assert.ok(url.endsWith('/' + replacement.receipt.uploadId));
            return { ok: true, json: async () => ({
                ...replacement.receipt, status: 'imported', indexing: 'complete', existingItemId: bookId
            }) };
        }
    });
    Object.defineProperty(w.crypto, 'subtle', { value: { digest: async () => new Uint8Array(32).buffer } });
    await until(() => w.document.querySelector('#uploadBooksButton'));
    w.document.querySelector('#uploadBooksButton').click();
    click(w, 'Check status');
    await until(() => oldStatusRequested);

    // Simulate the shared storage update from another tab, then reselect the same file.
    w.localStorage.removeItem(previousKey);
    w.localStorage.setItem(replacementKey, JSON.stringify(replacement));
    const input = w.document.querySelector('dialog input[type=file]');
    const file = new w.File(['fixture'], previous.name);
    file.arrayBuffer = async () => new Uint8Array([1]).buffer;
    Object.defineProperty(input, 'files', { value: [file] });
    input.dispatchEvent(new w.Event('change'));
    await until(() => w.document.querySelector('dialog h3')?.textContent === 'Replacement upload');

    resolveExpiry({ ok: false, status: 410, json: async () => ({ error: 'expired' }) });
    await until(() => storage()[prefix + 'expired:' + previous.key]);
    assert.equal(w.document.querySelector('dialog h3')?.textContent, 'Replacement upload');
    assert.equal(w.document.querySelector('dialog section').hasAttribute('inert'), false);
    assert.doesNotMatch(w.document.querySelector('dialog').textContent, /Choose the file again/);
    assert.deepEqual(JSON.parse(storage()[replacementKey]), replacement);
    click(w, 'Check status');
    await until(() => w.document.querySelector('dialog a')?.getAttribute('href') === '#/details?id=' + bookId);
});

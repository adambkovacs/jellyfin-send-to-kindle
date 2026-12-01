(() => {
    'use strict';
    // This client only requests operations. The authenticated gateway owns permissions and storage.
    const prefix = 'booksManagement:';
    let session;
    let page;
    let modal;
    let scheduled;
    const labels = {
        moving: 'Moving to Trash', trashed: 'In Trash', restoring: 'Restoring',
        restored: 'Restored', failed: 'Operation failed', unknown: 'Outcome not yet confirmed'
    };
    const errors = {
        forbidden: 'Your account cannot manage this Books library.',
        unauthorized: 'Sign in again to manage Books.', sign_in_required: 'Sign in again to manage Books.',
        unavailable: 'This item or the library service is unavailable.',
        busy: 'A delivery still needs this book. Wait for it to finish, then try again.',
        stale_confirmation: 'The book changed. Close this dialog and review a new confirmation.',
        confirmation_used: 'This confirmation was already used. Check Trash and recent operations.',
        key_conflict: 'This request conflicts with an earlier operation. Check recent operations.',
        reconciliation_required: 'The outcome needs checking. Refresh recent operations before trying again.',
        restore_conflict: 'A book already occupies the original location. Nothing was overwritten. Ask the administrator to resolve the conflict.',
        expired: 'The confirmation expired. Close this dialog and start again.',
        unsupported_layout: 'This book cannot be moved safely because its folder contains other files or books.',
        invalid_request: 'The request was not accepted. Close this dialog and start again.'
    };

    function el(tag, text, className) {
        const node = document.createElement(tag);
        if (text !== undefined) node.textContent = text;
        if (className) node.className = className;
        return node;
    }

    function button(text, action) {
        const node = el('button', text, 'bm-button');
        node.type = 'button'; node.onclick = action;
        return node;
    }

    function contextButton(id, label, action) {
        const node = button(label, event => action(event.currentTarget));
        node.id = id;
        node.className = 'button-flat emby-button bm-context-button';
        return node;
    }

    function current(s) {
        return session === s && window.ApiClient === s.api
            && s.api.getCurrentUserId?.() === s.user;
    }

    async function request(s, path, body) {
        if (!current(s)) throw { code: 'sign_in_required', status: 401 };
        try {
            const result = await s.api.ajax({
                type: body === undefined ? 'GET' : 'POST',
                url: s.api.getUrl('BooksManagement/' + path), dataType: 'json',
                ...(body === undefined ? {} : { contentType: 'application/json', data: JSON.stringify(body) })
            });
            if (!current(s)) throw { code: 'sign_in_required', sessionChanged: true };
            return result;
        } catch (e) {
            let response = e?.responseJSON;
            if (!response && typeof e?.json === 'function') {
                try { response = await e.json(); } catch { /* Use safe generic text. */ }
            }
            if (!response && typeof e?.responseText === 'string') {
                try { response = JSON.parse(e.responseText); } catch { /* Use safe generic text. */ }
            }
            throw { status: e?.status ?? e?.statusCode, code: response?.error ?? e?.code, sessionChanged: e?.sessionChanged };
        }
    }

    function errorText(e) { return errors[e?.code] || 'Could not reach the library service. Refresh to check the outcome.'; }
    function scope(s) { return prefix + encodeURIComponent(s.base) + ':' + s.user + ':'; }
    function pending(s) {
        const entries = [];
        for (let i = 0; i < localStorage.length; i++) {
            const key = localStorage.key(i);
            if (!key?.startsWith(scope(s))) continue;
            try {
                const value = JSON.parse(localStorage.getItem(key));
                if (value && /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/.test(value.key)
                    && ['trash', 'restore'].includes(value.operation)) entries.push(value);
            } catch { /* Ignore unrelated or obsolete local records. */ }
        }
        return entries;
    }

    function remember(s, operation, target, path, body) {
        const value = { key: crypto.randomUUID(), operation, target, path, body };
        value.body.idempotencyKey = value.key;
        const name = scope(s) + value.key;
        const encoded = JSON.stringify(value);
        localStorage.setItem(name, encoded);
        if (localStorage.getItem(name) !== encoded) throw new Error('storage unavailable');
        return value;
    }
    function forget(s, key) { try { localStorage.removeItem(scope(s) + key); } catch { /* Rechecking is safe. */ } }
    function validRetry(item) {
        if (item.body?.idempotencyKey !== item.key || typeof item.path !== 'string') return false;
        if (item.operation === 'trash') return /^[0-9a-f]{32}$/.test(item.target)
            && item.path === 'Books/' + item.target + '/Trash'
            && Object.keys(item.body).length === 2 && typeof item.body.confirmationToken === 'string';
        return /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/.test(item.target)
            && item.path === 'Trash/' + item.target + '/Restore' && Object.keys(item.body).length === 1;
    }
    function resolved(receipt) { return ['trashed', 'restored', 'failed'].includes(receipt.status); }
    function definitelyRejected(e) {
        if (e?.sessionChanged) return false;
        return [400, 401, 403, 404, 410, 422].includes(e?.status)
            || e?.status === 409 && ['stale_confirmation', 'confirmation_used', 'key_conflict', 'busy', 'restore_conflict'].includes(e.code);
    }

    function openDialog(s, title, trigger) {
        modal?.close();
        const box = el('dialog', undefined, 'bm-dialog');
        const heading = el('h2', title); heading.id = 'bm-dialog-heading';
        box.setAttribute('aria-labelledby', heading.id);
        const close = button('Close', () => box.close());
        const top = el('div', undefined, 'bm-top'); top.append(heading, close);
        const content = el('div'); box.append(top, content);
        box.onclose = () => {
            clearInterval(box.poll);
            box.remove();
            if (modal !== box) return;
            modal = null;
            if (current(s)) {
                const target = trigger?.isConnected ? trigger : (page?.entry || page?.upload);
                if (target?.isConnected) target.focus();
            }
        };
        document.body.append(box); modal = box; box.showModal();
        return { box, content };
    }

    function statusText(receipt) {
        const storage = labels[receipt.status] || 'Unknown status';
        const catalog = receipt.indexing === 'failed' ? 'Library refresh failed. The storage operation will not be repeated.'
            : receipt.indexing === 'pending' ? 'Library refresh pending.' : 'Library refreshed.';
        return storage + '. ' + catalog;
    }

    async function showTrash(s, trigger, initialReceipt) {
        if (!current(s)) return;
        const { box, content } = openDialog(s, 'Books Trash and recent operations', trigger);
        content.append(el('p', 'Books in Trash are removed from the shared library for everyone. Either household manager can restore them.'));
        const notice = el('p'); notice.setAttribute('role', 'status');
        if (initialReceipt) notice.textContent = statusText(initialReceipt);
        const list = el('div', undefined, 'bm-list');
        const refresh = button('Refresh', () => load(false));
        const more = button('Load more', () => load(true)); more.hidden = true;
        content.append(refresh, notice, list, more);
        const receipts = new Map();
        let cursor = null;
        let busy = false;

        function record(result, operation) {
            if (operation.operation === 'restore' && result.status === 'restored') {
                const original = receipts.get(operation.target);
                if (original) receipts.set(original.receiptId, { ...original, status: 'restored', indexing: result.indexing });
            }
            receipts.set(result.receiptId, result);
        }

        function draw(unconfirmed) {
            list.replaceChildren();
            for (const item of unconfirmed) {
                const row = el('section', undefined, 'bm-row');
                row.append(el('h3', 'Checking an earlier ' + (item.operation === 'trash' ? 'move to Trash' : 'restore')),
                    el('p', item.canRetry ? 'The service has no receipt for this request. You can retry the same request safely.' : 'No confirmed receipt yet. Refresh this view to reconcile it. Do not repeat the action while its outcome is unknown.'));
                if (item.canRetry && validRetry(item)) row.append(button('Retry same request', async event => {
                    if (busy || !current(s)) return;
                    busy = true; event.currentTarget.disabled = true; refresh.disabled = true; more.disabled = true;
                    try {
                        const result = await request(s, item.path, item.body);
                        if (resolved(result)) forget(s, item.key);
                        if (!box.open || !current(s)) return;
                        record(result, item);
                        notice.textContent = statusText(result);
                    } catch (error) {
                        if (definitelyRejected(error)) forget(s, item.key);
                        if (box.open && current(s)) notice.textContent = errorText(error);
                    } finally {
                        busy = false; refresh.disabled = false; more.disabled = false;
                        if (box.open && current(s)) draw(pending(s));
                    }
                }));
                list.append(row);
            }
            for (const receipt of [...receipts.values()].sort((a, b) => b.updatedAt.localeCompare(a.updatedAt) || b.receiptId.localeCompare(a.receiptId))) {
                const row = el('section', undefined, 'bm-row');
                row.append(el('h3', receipt.title), el('p', receipt.author), el('p', statusText(receipt)));
                if (receipt.status === 'trashed' && !pending(s).some(p => p.operation === 'restore' && p.target === receipt.receiptId)) {
                    row.append(button('Restore', async event => {
                        const restore = event.currentTarget;
                        if (busy || !current(s)) return;
                        busy = true; restore.disabled = true; refresh.disabled = true; more.disabled = true;
                        let operation;
                        try {
                            operation = remember(s, 'restore', receipt.receiptId, 'Trash/' + encodeURIComponent(receipt.receiptId) + '/Restore', {});
                            const result = await request(s, operation.path, operation.body);
                            if (!box.open) return;
                            record(result, operation);
                            if (resolved(result)) forget(s, operation.key);
                            notice.textContent = statusText(result);
                        } catch (error) {
                            if (!operation) notice.textContent = 'Browser storage is unavailable. Restore was not requested.';
                            else {
                                if (definitelyRejected(error)) forget(s, operation.key);
                                notice.textContent = errorText(error);
                            }
                        } finally {
                            busy = false; restore.disabled = false; refresh.disabled = false; more.disabled = false;
                            if (box.open && current(s)) draw(pending(s));
                        }
                    }));
                }
                list.append(row);
            }
            if (!list.children.length) list.append(el('p', 'No recent operations or books in Trash.'));
        }

        async function load(append) {
            if (busy || !box.open || !current(s)) return;
            busy = true; refresh.disabled = true; more.disabled = true;
            try {
                const waiting = pending(s);
                const unconfirmed = [];
                const recovered = [];
                // Separate persistent keys avoid lost updates between tabs. Reconcile with GET, never repeat a move.
                for (const item of waiting) {
                    try {
                        const receipt = await request(s, 'Operations?key=' + encodeURIComponent(item.key));
                        recovered.push(receipt);
                        if (resolved(receipt)) forget(s, item.key);
                    } catch (error) {
                        if ([401, 403].includes(error.status)) throw error;
                        unconfirmed.push({ ...item, canRetry: error.status === 404 });
                    }
                }
                const result = await request(s, 'Trash' + (append && cursor ? '?cursor=' + encodeURIComponent(cursor) : ''));
                if (!box.open || !current(s)) return;
                if (!append) receipts.clear();
                for (const receipt of [...recovered, ...result.items]) receipts.set(receipt.receiptId, receipt);
                cursor = result.nextCursor;
                more.hidden = !cursor;
                notice.textContent = '';
                draw(unconfirmed);
            } catch (error) {
                if (box.open && current(s)) {
                    notice.textContent = errorText(error);
                    if ([401, 403].includes(error.status)) list.replaceChildren();
                }
            } finally {
                busy = false; refresh.disabled = false; more.disabled = false;
            }
        }
        await load(false);
        if (box.open) box.poll = setInterval(() => {
            if ([...receipts.values()].some(r => ['moving', 'restoring', 'unknown'].includes(r.status) || r.indexing === 'pending')
                || pending(s).length) load(false);
        }, 5000);
    }

    async function previewTrash(s, id, trigger) {
        try {
            if (pending(s).some(p => p.operation === 'trash' && p.target === id)) return showTrash(s, trigger);
        } catch { return showTrash(s, trigger); }
        trigger.disabled = true;
        const { box, content } = openDialog(s, 'Review move to Trash', trigger);
        const message = el('p', 'Loading confirmation…'); message.setAttribute('role', 'status');
        content.append(message);
        try {
            const preview = await request(s, 'Books/' + id + '/TrashPreview', {});
            if (!box.open || !current(s)) return;
            box.querySelector('h2').textContent = 'Move “' + preview.title + '” to Trash?';
            message.textContent = 'This removes the book from the shared library for everyone. You can restore it from Trash.';
            const cancel = button('Cancel', () => box.close());
            const confirm = button('Move to Trash', async () => {
                if (confirm.disabled || !current(s)) return;
                confirm.disabled = true; cancel.disabled = true;
                let operation;
                try {
                    operation = remember(s, 'trash', id, 'Books/' + id + '/Trash', { confirmationToken: preview.confirmationToken });
                    const receipt = await request(s, operation.path, operation.body);
                    if (resolved(receipt)) forget(s, operation.key);
                    if (box.open && current(s)) {
                        if (['moving', 'trashed'].includes(receipt.status)) {
                            void showTrash(s, page?.entry, receipt);
                        } else message.textContent = statusText(receipt);
                    }
                } catch (error) {
                    if (!operation) message.textContent = 'Browser storage is unavailable. The book was not moved.';
                    else {
                        if (definitelyRejected(error)) forget(s, operation.key);
                        if (box.open && current(s)) message.textContent = errorText(error);
                    }
                } finally {
                    cancel.disabled = false;
                    if (box.open && current(s)) {
                        confirm.remove(); cancel.textContent = 'Close';
                        content.append(button('Open Trash and recent operations', () => showTrash(s, page?.entry)));
                    }
                }
            });
            content.append(cancel, confirm);
            // Opening a confirmation must never make the destructive choice the focused default.
            cancel.focus();
        } catch (error) {
            if (box.open && current(s)) message.textContent = errorText(error);
        } finally { trigger.disabled = false; }
    }

    const uploadIdPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/;

    async function uploadRequest(s, path, body, signal) {
        const token = current(s) && s.api.accessToken?.();
        if (!token) throw { status: 401 };
        const url = new URL(s.api.getUrl('BooksUpload' + path), location.href);
        if (url.origin !== location.origin || url.protocol !== 'https:' || url.username || url.password || url.search || url.hash)
            throw { status: 403 };
        const headers = { Authorization: 'MediaBrowser Token="' + encodeURIComponent(token) + '"' };
        if (typeof body === 'string') headers['Content-Type'] = 'application/json';
        const response = await fetch(url, {
            method: body === undefined ? 'GET' : 'POST', headers, body, signal,
            mode: 'same-origin', credentials: 'same-origin', redirect: 'error',
            cache: 'no-store', referrerPolicy: 'strict-origin'
        });
        if (!current(s)) throw { status: 401 };
        if (!response.ok) {
            const data = await response.json().catch(() => ({}));
            throw { status: response.status, code: data.error };
        }
        return response;
    }

    function uploadMessage(error) {
        return ({
            400: 'Check the file and metadata before retrying.',
            401: 'Sign in again to continue.',
            403: 'Upload is unavailable for this account or network.',
            404: 'This upload is unavailable.',
            410: 'This upload expired.',
            413: 'Choose a file smaller than 100 MiB.'
        })[error.status] || ({
            key_conflict: 'This retry conflicts with the original request. Select the original file.',
            review_required: 'Review the title, author and publication type.',
            probable_duplicate: 'Review the matching book before choosing Keep both.',
            indexing_pending: 'Jellyfin is still indexing a matching book. Check again shortly.'
        })[error.code] || 'The service did not confirm the result. Check the receipt before retrying.';
    }

    function showUpload(s, trigger) {
        const { box, content } = openDialog(s, 'Upload books', trigger);
        const cancellation = new AbortController();
        const signal = cancellation.signal;
        box.addEventListener('close', () => cancellation.abort(), { once: true });
        const storagePrefix = 'booksUpload:' + scope(s);
        const input = el('input');
        input.type = 'file';
        input.multiple = true;
        input.accept = '.pdf,.epub,.mobi,.azw,.azw3,.docx,.txt,.rtf,.html,.htm';
        input.setAttribute('aria-label', 'Choose book files');
        const feedback = el('p');
        feedback.setAttribute('role', 'status');
        const rows = el('div');
        content.append(input, feedback, rows);
        const cards = new Map();
        const live = () => box.open && current(s) && !signal.aborted;

        function save(record) {
            const key = storagePrefix + record.digest + ':' + record.key;
            const value = JSON.stringify(record);
            localStorage.setItem(key, value);
            if (localStorage.getItem(key) !== value) throw new Error('storage unavailable');
        }

        function render(record) {
            const previous = cards.get(record.digest);
            const card = previous?.dataset.uploadKey === record.key ? previous : el('section', undefined, 'bm-row');
            card.dataset.uploadKey = record.key;
            if (previous && previous !== card) previous.replaceWith(card);
            const receipt = record.receipt;
            const info = receipt?.publication || {};
            const authors = Array.isArray(info.authors) ? info.authors : [];
            const draft = record.draft || {};
            const result = el('p');
            result.setAttribute('role', 'status');
            card.replaceChildren(el('h3', info.title || record.name), result);
            cards.set(record.digest, card);
            if (!card.parentElement) rows.append(card);
            if (authors.length) card.append(el('p', authors.join(', ')));
            if (!receipt) {
                result.textContent = 'Select the same file to resume this upload.';
                return;
            }
            result.textContent = {
                needs_review: 'Review this book before adding it.',
                submitted: 'Upload received. Check status to see when the Book is available.',
                imported: 'Added to Books.',
                already_in_library: 'This exact copy is already in Books.',
                failed: 'The upload failed.'
            }[receipt.status] || 'Check the upload status.';
            if (receipt.status !== 'needs_review') {
                if (receipt.indexing === 'pending' && receipt.status !== 'submitted') result.textContent += ' Waiting for Jellyfin indexing.';
                if (receipt.indexing === 'failed') result.textContent += ' Jellyfin indexing failed.';
                if (receipt.indexing === 'complete' && /^[0-9a-f]{32}$/.test(receipt.existingItemId || '')) {
                    const link = el('a', 'Open book', 'bm-button');
                    link.href = '#/details?id=' + receipt.existingItemId;
                    link.onclick = () => box.close();
                    card.append(link);
                }
            } else {
                const picture = el('img', undefined, 'bm-upload-cover');
                picture.alt = 'Book cover preview';
                picture.hidden = true;
                card.append(picture);
                uploadRequest(s, '/' + receipt.uploadId + '/cover', undefined, signal)
                    .then(response => response.blob()).then(blob => {
                        if (!live() || !picture.isConnected || blob.type !== 'image/jpeg') return;
                        const url = URL.createObjectURL(blob);
                        picture.onload = picture.onerror = () => URL.revokeObjectURL(url);
                        signal.addEventListener('abort', () => URL.revokeObjectURL(url), { once: true });
                        picture.src = url;
                        picture.hidden = false;
                    }).catch(() => {});
                const fields = el('div', undefined, 'bm-upload-fields');
                const controls = {};
                for (const [name, label, value] of [
                    ['title', 'Title', draft.title ?? info.title ?? ''], ['author', 'Author', draft.author ?? authors.join(', ')],
                    ['kind', 'Publication type', draft.kind ?? info.kind]
                ]) {
                    const field = el('label', label);
                    const control = el(name === 'kind' ? 'select' : 'input');
                    if (name === 'kind') {
                        for (const [id, title] of [['unknown', 'Unknown'], ['book', 'Book'],
                            ['companion_journal', 'Companion journal'], ['workbook', 'Workbook']]) {
                            const option = el('option', title); option.value = id; control.append(option);
                        }
                        control.value = value || 'unknown';
                    } else { control.maxLength = 180; control.value = value; }
                    field.append(control); fields.append(field); controls[name] = control;
                }
                card.append(fields);
                const matches = receipt.probableMatches;
                if (Array.isArray(matches) && matches.length) {
                    const list = el('ul');
                    for (const match of matches) list.append(el('li', [match.title, match.author].filter(Boolean).join(' · ')));
                    card.append(el('p', 'Possible duplicate in Books'), list);
                }
                const submit = button(record.commit ? 'Retry saved request' : matches?.length ? 'Keep both' : 'Add to Books', async () => {
                    const pending = record.commit || {
                        idempotencyKey: crypto.randomUUID(),
                        manual: Object.fromEntries(Object.entries(controls).map(([name, control]) => [name, control.value.trim()])),
                        keepBoth: !!matches?.length
                    };
                    const commit = { ...record, commit: pending };
                    try { save(commit); } catch { result.textContent = 'Browser storage is unavailable. The request was not sent.'; return; }
                    await run(commit, '/' + receipt.uploadId + '/commit', JSON.stringify(pending), result, card);
                });
                if (record.commit) {
                    result.textContent = 'A previous request is unconfirmed. Check the receipt or retry the saved request.';
                    for (const control of Object.values(controls)) control.disabled = true;
                }
                submit.disabled = !!record.needsDuplicateCheck;
                card.append(submit);
            }
            card.append(button('Check status', () => run(record, '/' + receipt.uploadId, undefined, result, card)));
        }

        async function run(record, path, body, message, card) {
            if (!live()) return;
            card?.setAttribute('inert', '');
            try {
                const response = await uploadRequest(s, path, body, signal);
                const receipt = await response.json();
                if (!live()) return;
                if (!uploadIdPattern.test(receipt?.uploadId) || (record.receipt && record.receipt.uploadId !== receipt.uploadId))
                    throw { status: 502 };
                const commit = receipt.status === 'needs_review' && body === undefined ? record.commit : undefined;
                const updated = { ...record, receipt, commit, needsDuplicateCheck: false };
                save(updated);
                if (cards.get(record.digest) === card) render(updated);
            } catch (error) {
                if (!live()) return;
                if (error.status === 410) {
                    try {
                        localStorage.setItem(storagePrefix + 'expired:' + record.key, '1');
                        localStorage.removeItem(storagePrefix + record.digest + ':' + record.key);
                    }
                    catch {
                        if (cards.get(record.digest) === card) feedback.textContent = 'Could not clear the expired upload.';
                        return;
                    }
                    if (cards.get(record.digest) !== card) return;
                    cards.delete(record.digest);
                    card?.remove();
                    feedback.textContent = 'This upload expired. Choose the file again to start a new upload.';
                    return;
                }
                if (record.commit) {
                    if (error.code === 'probable_duplicate') {
                        record = { ...record, draft: record.commit.manual, commit: undefined, needsDuplicateCheck: true };
                    } else if ([400, 404, 422].includes(error.status) || error.code === 'review_required') {
                        record = { ...record, draft: record.commit.manual, commit: undefined };
                    }
                    try { save(record); }
                    catch { message.textContent = 'Could not retain the upload retry information.'; return; }
                    if (cards.get(record.digest) === card) render(record);
                }
                if (cards.get(record.digest) === card)
                    (card?.querySelector('[role=status]') || message).textContent = uploadMessage(error);
            } finally {
                card?.removeAttribute('inert');
            }
        }

        function read(key) {
            try {
                const record = JSON.parse(localStorage.getItem(key));
                const legacy = storagePrefix + record?.digest;
                if ((key === legacy || key === legacy + ':' + record?.key) && /^[a-f0-9]{64}$/.test(record?.digest)
                    && uploadIdPattern.test(record.key) && !localStorage.getItem(storagePrefix + 'expired:' + record.key)
                    && (!record.receipt || uploadIdPattern.test(record.receipt.uploadId)))
                    return record;
            } catch { /* Ignore invalid local records. */ }
            return null;
        }

        function latestUploads() {
            const latest = new Map();
            for (const key of Object.keys(localStorage).filter(key => key.startsWith(storagePrefix))) {
                const record = read(key);
                if (!record) continue;
                const previous = latest.get(record.digest);
                if (!previous || (record.startedAt || 0) > (previous.startedAt || 0)
                    || (record.key === previous.key && key.endsWith(':' + record.key))) {
                    latest.set(record.digest, record);
                }
            }
            return latest;
        }

        try {
            for (const record of latestUploads().values()) render(record);
        } catch { feedback.textContent = 'Browser storage is unavailable.'; }
        input.onchange = async () => {
            const files = [...input.files];
            input.disabled = true;
            try {
                for (const file of files) {
                    if (!live()) return;
                    if (!file.size || file.size > 100 * 1024 * 1024) {
                        feedback.textContent = file.name + ' is empty or exceeds 100 MiB.';
                        continue;
                    }
                    const digest = new Uint8Array(await crypto.subtle.digest('SHA-256', await file.arrayBuffer()))
                        .reduce((text, byte) => text + byte.toString(16).padStart(2, '0'), '');
                    if (!live()) return;
                    const record = latestUploads().get(digest)
                        || { digest, key: crypto.randomUUID(), name: file.name, startedAt: Date.now() };
                    if (record.receipt) { render(record); continue; }
                    save(record);
                    render(record);
                    const data = new FormData();
                    data.append('book', file, record.name);
                    data.append('idempotencyKey', record.key);
                    await run(record, '', data, feedback, cards.get(record.digest));
                }
            } catch { if (live()) feedback.textContent = 'Could not retain the upload retry information.'; }
            finally { input.value = ''; input.disabled = false; }
        };
    }

    function clearPage() {
        page?.row?.remove();
        page?.entry?.remove();
        page?.move?.remove();
        page?.upload?.remove();
        page = null;
    }

    function mountControls(view) {
        const { container, row, entry, move, upload } = view;
        if (!entry && !upload) return;
        if (row && row.parentElement !== container) container.prepend(row);
        const actions = row || container;
        if (entry && entry.parentElement !== actions) actions.append(entry);
        if (upload && upload.parentElement !== actions) actions.append(upload);
        if (move && move.parentElement !== actions) actions.append(move);
    }

    async function refresh() {
        const api = window.ApiClient;
        const user = api?.getCurrentUserId?.();
        if (!api || !user) {
            clearPage(); session = null; modal?.close(); return;
        }
        if (!session || session.api !== api || session.user !== user) {
            clearPage(); modal?.close();
            session = { api, user, base: api.getUrl('BooksManagement'), checked: 0, allowed: false, canUpload: false };
        }
        const s = session;
        if (!s.loading && Date.now() - s.checked > 30000) {
            s.loading = true; s.checked = Date.now();
            const [management, uploads] = await Promise.allSettled([
                request(s, 'Capabilities'), uploadRequest(s, '/Capabilities')
            ]);
            s.loading = false;
            if (!current(s)) return;
            const allowed = management.status === 'fulfilled' && management.value.capabilities?.includes('books.manage');
            const canUpload = uploads.status === 'fulfilled';
            if (s.allowed !== allowed || s.canUpload !== canUpload) { clearPage(); modal?.close(); }
            s.allowed = allowed;
            s.canUpload = canUpload;
        }
        if (!s.allowed && !s.canUpload) { clearPage(); return; }

        const hash = location.hash;
        const [route, query] = hash.split('?');
        const params = new URLSearchParams(query);
        const modernBooks = route === '#/books';
        const bookDetail = route === '#/details';
        let container;
        let id;
        if (modernBooks) {
            container = document.querySelector('#booksPage:not(.hide)');
        } else if (bookDetail) {
            container = document.querySelector('.itemDetailPage:not(.hide)')?.querySelector('.mainDetailButtons, .detailButtons');
            id = params.get('id');
        } else if (route === '#/list') {
            // Jellyfin's legacy layout opens collection roots through its generic list page.
            container = document.querySelector('.libraryPage.page:not(.hide) > .padded-left > .itemsViewSettingsContainer');
            id = params.get('parentId');
        }
        id = id?.replace(/-/g, '').toLowerCase();
        if (page && page.route === route && page.id === id && page.container === container) {
            mountControls(page);
            return;
        }
        clearPage();
        if (!container || (!modernBooks && !/^[0-9a-f]{32}$/.test(id || ''))) return;

        const view = { route, id, container }; page = view;
        try {
            if (!modernBooks) {
                const item = await api.getItem(user, id);
                if (page !== view || !current(s) || !container.isConnected || location.hash !== hash) {
                    if (page === view) { clearPage(); schedule(); }
                    return;
                }
                const isBooksContext = bookDetail ? item?.Type === 'Book'
                    : item?.Type === 'CollectionFolder' && item.CollectionType === 'books';
                if (!isBooksContext) return;
            }
            if (s.allowed) {
                view.entry = contextButton('booksTrashButton', 'Books Trash', trigger => showTrash(s, trigger));
                view.entry.setAttribute('aria-label', 'Books Trash and recent operations');
            }
            if (s.canUpload && !bookDetail)
                view.upload = contextButton('uploadBooksButton', 'Upload books', trigger => showUpload(s, trigger));
            if (modernBooks) view.row = el('div', undefined, 'bm-library-actions padded-left padded-right');
            if (s.allowed && bookDetail) {
                view.move = contextButton('moveBookToTrashButton', 'Move to Trash', trigger => previewTrash(s, id, trigger));
            }
            mountControls(view);
        } catch { if (page === view) page = null; }
    }

    const style = el('style');
    style.textContent = '.bm-dialog{background:#202124;color:#f5f5f5;border:1px solid #73777f;border-radius:12px;box-sizing:border-box;padding:24px;width:min(670px,calc(100vw - 32px));max-height:80vh;overflow:auto}.bm-dialog::backdrop{background:#0009}.bm-top{display:flex;align-items:start;justify-content:space-between;gap:24px}.bm-top h2{margin:0 0 16px;font-size:1.35rem;min-width:0;overflow-wrap:anywhere}.bm-button{font:inherit;min-height:44px;padding:8px 14px;margin:4px;border:1px solid #858b95;border-radius:6px;background:#30343b;color:#fff;cursor:pointer}.bm-button:focus-visible{outline:3px solid #00a4dc;outline-offset:2px}.bm-button:disabled{opacity:.55;cursor:default}.bm-button[hidden]{display:none}.bm-row{border-top:1px solid #666;padding:14px 0}.bm-row h3{margin:0 0 8px}.bm-row p{overflow-wrap:anywhere}.bm-dialog p{line-height:1.5}.bm-dialog button{max-width:100%}';
    style.textContent += `
        .bm-library-actions { display: flex; flex-wrap: wrap; justify-content: flex-end; }
        .bm-upload-cover { display: block; max-width: min(100%, 10rem); max-height: 14rem; object-fit: contain; }
        .bm-upload-cover[hidden] { display: none; }
        .bm-upload-fields { display: grid; gap: .75rem; margin: 1rem 0; }
        .bm-upload-fields input, .bm-upload-fields select { display: block; width: 100%; box-sizing: border-box; min-height: 44px; }
        .bm-dialog input[type=file] { max-width: 100%; min-height: 44px; }
        .bm-context-button { min-height: 44px; }
        .bm-context-button:focus-visible { box-shadow: 0 0 0 2px currentColor; }
        .mainDetailButtons:has(> #moveBookToTrashButton),
        .detailButtons:has(> #moveBookToTrashButton) { flex-wrap: wrap; }
    `;
    document.head.append(style);
    function schedule() { clearTimeout(scheduled); scheduled = setTimeout(refresh, 100); }
    window.addEventListener('hashchange', schedule);
    document.addEventListener('pageshow', schedule, true);
    new MutationObserver(schedule).observe(document.body, { childList: true, subtree: true });
    setInterval(schedule, 15000);
    schedule();
})();

(() => {
    'use strict';

    // The DTO filter uses display-only keys for work credits and the Books Authors index.
    // Jellyfin Web 12.4 builds links even for these keys and the old empty-ID sentinel.
    const displayPrefix = 'ea78a472-a90f-4b00';
    const emptyId = '00000000-0000-0000-0000-000000000000';
    const formats = id => [id, id.replaceAll('-', '')];
    const cards = [
        ...formats(displayPrefix).flatMap(id => [
            `[data-type="Person"][data-id^="${id}" i]`,
            `.personCard[data-id^="${id}" i]`
        ]),
        ...formats(emptyId).map(id => `.personCard[data-id="${id}"]`)
    ].join(',');
    const links = [...formats(displayPrefix), ...formats(emptyId)]
        .map(id => `.itemDetailsGroup a[href*="?id=${id}" i]`).join(',');
    const initialsAttribute = 'data-books-author-initials';

    const style = document.createElement('style');
    style.textContent = `
        [${initialsAttribute}] > .cardImageIcon, [${initialsAttribute}] > .cardDefaultText {
            visibility: hidden;
        }
        [${initialsAttribute}]::after {
            content: attr(${initialsAttribute});
            position: absolute;
            inset: 0;
            display: grid;
            place-items: center;
            color: white;
            background: #38424e;
            font-size: clamp(1em, 3vw, 2em);
            font-weight: 600;
            pointer-events: none;
        }
        .cardImageContainer[${initialsAttribute}] > .innerCardFooter {
            z-index: 1;
        }
        .listItemImage[${initialsAttribute}] {
            position: relative;
        }
        [data-books-author-link], [data-books-author-card] {
            cursor: default;
        }
        [data-books-author-card] .cardOverlayContainer,
        [data-books-author-card] .listItemImageButton,
        [data-books-author-card] .btnCardOptions {
            display: none;
        }
    `;
    document.head.appendChild(style);

    function makeStatic(element) {
        element.removeAttribute('href');
        element.removeAttribute('data-action');
        if (element.getAttribute('role') === 'link') element.removeAttribute('role');
        if (element.matches('button, [tabindex]') && element.getAttribute('tabindex') !== '-1')
            element.setAttribute('tabindex', '-1');
    }

    function initials(name) {
        const words = name.trim().split(/\s+/u).filter(Boolean);
        return [words[0], ...(words.length > 1 ? [words.at(-1)] : [])]
            .map(word => word?.match(/\p{L}\p{M}*/u)?.[0] || '').join('').toLocaleUpperCase();
    }

    function renderCard(card) {
        card.setAttribute('data-books-author-card', '');
        const image = card.querySelector('.cardImageContainer, .listItemImage');
        const title = card.querySelector('.cardText-first, .listItemBodyText')
            || card.querySelector('.cardText');
        const name = card.getAttribute('aria-label') || image?.getAttribute('aria-label') || title?.textContent || '';
        if (image && name) image.setAttribute(initialsAttribute, initials(name));
        makeStatic(card);
        card.querySelectorAll('a, button, [data-action], [tabindex]').forEach(makeStatic);
    }

    function apply(root) {
        const containingCard = root.closest?.(cards);
        if (containingCard) renderCard(containingCard);
        root.querySelectorAll(cards).forEach(renderCard);
        const anchors = [...root.querySelectorAll(links)];
        if (root.matches?.(links)) anchors.push(root);
        for (const link of anchors) {
            link.setAttribute('data-books-author-link', '');
            makeStatic(link);
        }
    }

    // Cover both the asynchronous legacy cast cards and the modern Books Author grid/list.
    new MutationObserver(records => {
        for (const record of records) {
            if (record.type === 'attributes') apply(record.target);
            else for (const node of record.addedNodes) {
                if (node.nodeType === Node.ELEMENT_NODE) apply(node);
            }
        }
    }).observe(document.documentElement, { childList: true, subtree: true, attributes: true, attributeFilter: ['href', 'data-id', 'data-action', 'tabindex'] });

    // Capture delegated Jellyfin actions if a card is activated before the observer runs.
    for (const type of ['click', 'auxclick', 'contextmenu', 'keydown']) {
        document.addEventListener(type, event => {
            if (event.type === 'keydown' && event.key !== 'Enter' && event.key !== ' ') return;
            if (!event.target.closest?.(`${cards},${links},[data-books-author-link]`)) return;
            event.preventDefault();
            event.stopImmediatePropagation();
        }, true);
    }

    apply(document);
})();

/*
 * Adafin web, manhwa: the library, a series and the reader, at addresses of their own so Back, reloads and links
 * work. Routes live in the hash, so the page is one static document that works below any base URL:
 *
 *   #/                                   the library
 *   #/series/{seriesId}                  a series
 *   #/series/{seriesId}/chapter/{id}     the reader, at the saved page (?page=N for another, 0-based)
 *
 * Each history entry of the page carries its depth, so "back" inside the page is the browser's Back, and leaving
 * returns to where Jellyfin web was when the hook brought the browser here.
 */

import * as api from './api.js';
import { library, series } from './views.js';
import { reader } from './reader.js';
import { icon } from './ui.js';
import { Fullscreen, appFullscreen, browserFullscreen, jellyfinApp } from './fullscreen.js';

const FROM_JELLYFIN_KEY = 'adafin-web-from';
const container = document.getElementById('app');
let view = null;
// The address the page shows: a history step that only ends full screen keeps it.
let shown = location.hash;
const fullscreen = new Fullscreen({
    app: appFullscreen(window),
    browser: browserFullscreen(document),
    platform: jellyfinApp(window),
    storage: (() => { try { return window.localStorage; } catch (error) { return null; } })(),
    hint: notice,
});

/** A short message at the bottom of the screen, gone after a while or on a tap. */
function notice(text) {
    const old = document.querySelector('.notice');
    if (old) old.remove();
    const element = document.createElement('div');
    element.className = 'notice';
    element.setAttribute('role', 'status');
    element.textContent = text;
    const close = () => element.remove();
    element.addEventListener('click', close);
    setTimeout(close, 8000);
    document.body.appendChild(element);
}

const entry = () => history.state || {};

function parse(hash) {
    const [path, query] = (hash || '').replace(/^#/, '').split('?');
    const parts = path.split('/').filter(Boolean).map(decodeURIComponent);
    const search = new URLSearchParams(query || '');
    const page = search.has('page') ? Math.max(0, parseInt(search.get('page'), 10) || 0) : null;
    if (parts[0] === 'series' && parts[1]) {
        if (parts[2] === 'chapter' && parts[3]) return { view: reader, seriesId: parts[1], chapterId: parts[3], page };
        return { view: series, seriesId: parts[1] };
    }
    return { view: library };
}

function render() {
    if (view) view.dispose();
    view = null;
    const params = parse(location.hash);
    window.scrollTo(0, 0);
    view = params.view(container, nav, params);
    shown = location.hash;
    document.title = view.title === 'Reader' ? document.title : `${view.title} · Adafin`;
    showFullscreen();
}

/** Every full screen button: shown where full screen is possible, and saying what a press does. */
function showFullscreen() {
    const on = fullscreen.active;
    for (const button of container.querySelectorAll('[data-action="fullscreen"]')) {
        button.hidden = !fullscreen.available;
        const label = on ? 'Exit full screen' : 'Full screen';
        button.title = label;
        button.setAttribute('aria-label', label);
        button.setAttribute('aria-pressed', String(on));
        button.innerHTML = icon(on ? 'fullscreenExit' : 'fullscreen');
    }
}
fullscreen.subscribe(showFullscreen);

/** Remembers the scroll position in the entry being left, for when Back returns to it. */
function keepScroll() {
    history.replaceState(Object.assign({}, entry(), { scroll: window.scrollY }), '');
}

const nav = {
    go(hash) {
        keepScroll();
        history.pushState({ depth: (entry().depth || 0) + 1, fromJellyfin: entry().fromJellyfin }, '', hash);
        render();
    },
    /** To <hash>, the view above this one: Back when the browser came from there, else in place. */
    up(hash) {
        // Full screen's own entry is passed over: it stands for no view of its own.
        const over = fullscreen.over();
        if ((entry().depth || 0) - over > 0) {
            fullscreen.passing();
            history.go(-(1 + over));
        } else {
            history.replaceState(Object.assign({}, entry(), { scroll: 0 }), '', hash);
            render();
        }
    },
    /** The address changes, the view stays (the reader's next chapter). */
    replace(hash) {
        history.replaceState(entry(), '', hash);
        shown = location.hash;
    },
    reload: () => render(),
    restoreScroll() {
        const scroll = entry().scroll;
        if (scroll) window.scrollTo(0, scroll);
    },
    /** Back to Jellyfin web: where it was, when it sent the browser here; else its home. */
    leave() {
        const depth = entry().depth || 0;
        if (api.embedded) {
            window.parent.postMessage({ type: 'adafin-web', action: 'close', depth }, location.origin);
        } else if (entry().fromJellyfin) {
            history.go(-(depth + 1));
        } else {
            location.assign(api.webRoot.href);
        }
    },
};

document.addEventListener('click', (event) => {
    if (event.target.closest('[data-action="sign-in"]')) {
        api.signIn();
        return;
    }
    if (event.target.closest('[data-action="fullscreen"]')) {
        fullscreen.toggle();
        return;
    }
    const link = event.target.closest('a[href^="#/"]');
    if (!link || event.defaultPrevented || event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    nav.go(link.getAttribute('href'));
});
window.addEventListener('popstate', () => {
    if (!fullscreen.onPopState(shown)) render();
});
// Escape ends full screen before it closes anything. (Browsers mostly keep Escape for their own full screen; one
// that passes it on still only leaves full screen.)
window.addEventListener('keydown', (event) => {
    if (event.key === 'Escape' && fullscreen.active) {
        event.preventDefault();
        event.stopImmediatePropagation();
        fullscreen.exit();
    }
}, true);
window.addEventListener('pagehide', () => fullscreen.dispose());

// The first entry: did the hook bring the browser here from Jellyfin web? (A reload keeps the entry's state.)
if (!history.state) {
    let fromJellyfin = false;
    try {
        fromJellyfin = sessionStorage.getItem(FROM_JELLYFIN_KEY) === '1';
        sessionStorage.removeItem(FROM_JELLYFIN_KEY);
    } catch (error) {
        // Then leaving goes to Jellyfin web's home.
    }
    history.replaceState({ depth: 0, fromJellyfin }, '');
}
render();

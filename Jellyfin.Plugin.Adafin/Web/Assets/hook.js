/*
 * Adafin web's hook in Jellyfin web: the only Adafin code Jellyfin web runs, loaded by a script tag the plugin adds
 * to its page while the hook setting is on. It sends manhwa to the plugin's manhwa page and leaves everything else
 * alone:
 *
 *  - a hook library, or a folder in one (home tile, drawer entry, library page): the page's library;
 *  - a series folder: the page's series; a chapter's detail page (Continue Reading, search): the page's reader;
 *  - Read, Resume or Play on a chapter (detail page, cards, menus): the page's reader;
 *  - a Manhwa button in Jellyfin web's header, for users who can see a hook library: the page's library.
 *
 * The plugin decides which items are manhwa (adafin/v1/web/locate/{id}); anything it does not know, and any
 * failure, stays Jellyfin web's. In a browser tab the page replaces Jellyfin web; in Jellyfin's apps and an
 * installed Jellyfin web, whose views are bound to Jellyfin web's address, it opens in a panel above it.
 */
(() => {
    'use strict';

    if (window.AdafinWebHook) return;

    const CHUNK_ID = 'adafin-web-hook';
    const RETURN_KEY = 'adafin-web-return';
    const NATIVE_KEY = 'adafin-web-native';
    const FROM_KEY = 'adafin-web-from';
    const LOCATED_KEY = 'adafin-web-located';
    const PANEL_KEY = 'adafin-web-panel';

    const script = document.currentScript;
    const pageRoot = new URL('manhwa/', script ? script.src : new URL('../adafin/web/', location.href));

    const log = (...args) => console.info('[Adafin web]', ...args);
    const warn = (...args) => console.warn('[Adafin web]', ...args);

    const session = (key, value) => {
        try {
            if (value === undefined) return sessionStorage.getItem(key);
            if (value === null) sessionStorage.removeItem(key);
            else sessionStorage.setItem(key, value);
        } catch (error) {
            // Private mode: no memory across pages.
        }
        return null;
    };

    // --- Jellyfin ---------------------------------------------------------------------------------------------

    const apiClient = () => window.ApiClient;
    const signedIn = () => {
        const api = apiClient();
        try {
            return !!(api && api.accessToken() && api.getCurrentUserId());
        } catch (error) {
            return false;
        }
    };

    function authHeaders() {
        const headers = {};
        const api = apiClient();
        if (typeof api.setRequestHeaders === 'function') api.setRequestHeaders(headers);
        else headers['X-Emby-Token'] = api.accessToken();
        return headers;
    }

    /** Items the page sent back to Jellyfin web (it could not show them): left alone for this browser session. */
    function leftToJellyfin(id) {
        try {
            return JSON.parse(session(NATIVE_KEY) || '[]').includes(id);
        } catch (error) {
            return false;
        }
    }

    // Where the page shows each item, asked once per item and browser session (only manhwa is remembered).
    const located = new Map();
    try {
        Object.entries(JSON.parse(session(LOCATED_KEY) || '{}')).forEach(([id, value]) => located.set(id, value));
    } catch (error) {
        // Asked again.
    }

    /** Where the page shows <id>: { view, seriesId, chapterId }, or null when it is Jellyfin web's. */
    async function locate(id) {
        if (leftToJellyfin(id)) return null;
        const key = `${apiClient().getCurrentUserId()}:${id}`;
        if (located.has(key)) return located.get(key);
        const response = await fetch(apiClient().getUrl(`adafin/v1/web/locate/${encodeURIComponent(id)}`),
            { headers: authHeaders(), cache: 'no-cache' });
        if (response.status === 404) {
            located.set(key, null);
            return null;
        }
        if (!response.ok) throw new Error(`HTTP ${response.status} for locate`);
        const value = await response.json();
        located.set(key, value);
        const remembered = {};
        located.forEach((entry, entryKey) => { if (entry) remembered[entryKey] = entry; });
        session(LOCATED_KEY, JSON.stringify(remembered));
        return value;
    }

    /** The page's address for a location. <fromStart> opens a chapter at its first page. */
    function pageHash(location, fromStart) {
        const series = location.seriesId ? `#/series/${encodeURIComponent(location.seriesId)}` : '#/';
        if (location.view === 'chapter') return `${series}/chapter/${encodeURIComponent(location.chapterId)}${fromStart ? '?page=0' : ''}`;
        if (location.view === 'series') return series;
        return '#/';
    }

    // --- opening the page --------------------------------------------------------------------------------------

    /** In Jellyfin's apps or an installed Jellyfin web the page opens in a panel; in a browser tab, in place. */
    function usePanel() {
        const forced = (() => {
            try {
                return localStorage.getItem(PANEL_KEY);
            } catch (error) {
                return null;
            }
        })();
        if (forced === '1' || forced === '0') return forced === '1';
        const standalone = navigator.standalone === true
            || (window.matchMedia && window.matchMedia('(display-mode: standalone)').matches);
        return !!(window.NativeShell || window.ReactNativeWebView || window.ExpoAppInfo || standalone);
    }

    /** Opens the page at <hash>. <replace>: instead of Jellyfin web's current entry (a view it was sent to). */
    function openPage(hash, replace) {
        const url = new URL(pageRoot);
        url.hash = hash;
        if (usePanel()) {
            openPanel(url.href, replace);
            return;
        }
        session(FROM_KEY, '1');
        if (replace) location.replace(url.href);
        else location.assign(url.href);
    }

    let panel = null;
    // The Jellyfin web view a closing panel replaced: on the way back it is passed, not sent to the page again.
    let ignoredHref = null;

    function openPanel(url, replaced) {
        if (panel) removePanel();
        const host = document.createElement('div');
        host.id = 'adafinWebPanel';
        host.style.cssText = 'position:fixed;inset:0;z-index:2147483000;background:#101010;'
            + 'padding:env(safe-area-inset-top) env(safe-area-inset-right) env(safe-area-inset-bottom) env(safe-area-inset-left)';
        const frame = document.createElement('iframe');
        frame.title = 'Manhwa';
        frame.src = url;
        frame.setAttribute('allow', 'fullscreen');
        frame.style.cssText = 'display:block;width:100%;height:100%;border:0;background:#101010';
        host.appendChild(frame);
        const token = `${Date.now()}-${Math.random()}`;
        panel = { host, frame, token, replacedHref: replaced ? location.href : null, overflow: document.body.style.overflow };
        document.body.style.overflow = 'hidden';
        document.body.appendChild(host);
        // Jellyfin web's address stays; Back (and Android's back button) closes the panel once the page's own
        // entries are used up.
        history.pushState(Object.assign({}, history.state, { adafinWeb: token }), '');
        takeAppBack();
        frame.focus();
    }

    /**
     * The Android app's back button runs NavigationHelper.goBack, which asks Jellyfin web's router: on Jellyfin's home
     * the router says there is no way back and the app quits, and a step back inside the panel is one the router never
     * sees, so it waits for it and every later press is lost. While the panel is open, back is a plain step back in
     * history: through the page's views, then out of the panel.
     */
    function takeAppBack() {
        const helper = window.NavigationHelper;
        if (!helper || typeof helper.goBack !== 'function' || helper.goBack.adafinWeb) return;
        const goBack = helper.goBack;
        const panelBack = function () {
            if (panel) {
                history.back();
                return undefined;
            }
            return goBack.apply(this, arguments);
        };
        panelBack.adafinWeb = true;
        helper.goBack = panelBack;
    }

    /**
     * Closes the panel. Left through history: if that lands on the Jellyfin web view the panel stood in for (a
     * manhwa library), one more step back, so leaving the page leaves the view that sent the browser there.
     */
    function removePanel(throughHistory) {
        if (!panel) return;
        const { host, overflow, replacedHref } = panel;
        panel = null;
        setAppFullscreen(false);
        host.remove();
        document.body.style.overflow = overflow;
        if (throughHistory && replacedHref && location.href === replacedHref) {
            ignoredHref = replacedHref;
            history.back();
        }
    }

    /** The page asked to close: back past its own entries and the panel's. */
    function closePanel(depth) {
        if (!panel) return;
        const current = panel;
        history.go(-((depth || 0) + 1));
        // A browser may ignore Back for entries made without a gesture: close anyway after a moment.
        setTimeout(() => { if (panel === current) removePanel(false); }, 400);
    }

    window.addEventListener('message', (event) => {
        if (!panel || event.origin !== location.origin || event.source !== panel.frame.contentWindow) return;
        const data = event.data || {};
        if (data.type === 'adafin-web' && data.action === 'close') closePanel(Number(data.depth) || 0);
        if (data.type === 'adafin-web' && data.action === 'fullscreen') setAppFullscreen(data.on === true);
    });

    // The app's full screen, for the page in the panel: Jellyfin's apps hide their bars for it (the iPhone app its
    // tab bar and status bar, the Android app the system bars). The app tells nothing back, so the state is kept
    // here, and it ends with the panel and with Jellyfin web, so the app is never left without its bars.
    let appFullscreen = false;
    function setAppFullscreen(on) {
        if (on === appFullscreen) return;
        const method = on ? 'enableFullscreen' : 'disableFullscreen';
        try {
            const shell = window.NativeShell;
            const bridge = window.ReactNativeWebView;
            if (shell && typeof shell[method] === 'function') shell[method]();
            // What the iPhone app's NativeShell posts, should Jellyfin web run there without it.
            else if (bridge && typeof bridge.postMessage === 'function') bridge.postMessage(JSON.stringify({ event: method }));
            else return;
            appFullscreen = on;
        } catch (error) {
            warn(`could not ${on ? 'enter' : 'leave'} the app's full screen:`, error);
        }
    }
    window.addEventListener('pagehide', () => setAppFullscreen(false));
    const leftPanel = () => {
        if (panel && !(history.state && history.state.adafinWeb === panel.token)) removePanel(true);
    };
    window.addEventListener('popstate', leftPanel);
    window.addEventListener('hashchange', leftPanel);

    // --- Jellyfin web's views ------------------------------------------------------------------------------------

    /** The item a Jellyfin web address shows: a library (books), a folder (list) or an item (details). */
    function viewedItem(hash) {
        const match = /^#!?\/?(books|list|details)(?:\.html)?\?(.*)$/.exec(hash || '');
        if (!match) return null;
        const params = new URLSearchParams(match[2]);
        const id = match[1] === 'books' ? params.get('topParentId') : match[1] === 'list' ? params.get('parentId') : params.get('id');
        const serverId = params.get('serverId');
        return id ? { id, serverId } : null;
    }

    let routing = 0;

    /** Sends a manhwa view of Jellyfin web to the page, in its place. */
    async function route() {
        if (!signedIn() || panel) return;
        if (location.href === ignoredHref) return;
        ignoredHref = null;
        const item = viewedItem(location.hash);
        if (!item || (item.serverId && item.serverId !== apiClient().serverId())) return;
        const turn = ++routing;
        try {
            const target = await locate(item.id);
            // Still there? The user may have moved on while the server was asked.
            if (!target || turn !== routing || viewedItem(location.hash)?.id !== item.id) return;
            log(`opening ${target.view} on the manhwa page`);
            openPage(pageHash(target, false), true);
        } catch (error) {
            warn('staying in Jellyfin web:', error);
        }
    }

    /** Back on Jellyfin web after the page sent the browser to sign in: back to where it was. */
    function returnAfterSignIn() {
        const target = session(RETURN_KEY);
        if (!target || !signedIn() || /^#!?\/?(login|selectserver|startup|wizard)/.test(location.hash)) return false;
        session(RETURN_KEY, null);
        if (!target.startsWith(pageRoot.href)) return false;
        location.replace(target);
        return true;
    }

    // --- Read, Resume and Play ------------------------------------------------------------------------------------

    const isPlaybackManager = (value) => !!value && typeof value === 'object'
        && typeof value.play === 'function' && typeof value.getCurrentPlayer === 'function'
        && typeof value.canPlay === 'function' && typeof value.getPlayers === 'function';

    // Jellyfin web's playbackManager, from webpack's module table. Nothing of Jellyfin web's is run early or out of
    // order: its module is caught as Jellyfin web loads it, or read from webpack's cache once Jellyfin web shows it
    // has loaded it (its header's cast button is the playbackManager's). Nothing found is not kept: the table is read
    // again on a later look, but only when it has grown (a chunk loaded since), and at most MAX_SCANS times.
    const MAX_SCANS = 5;
    let webpackRequire = null;
    let pushed = false;
    let scans = 0;
    let scannedCount = -1;
    const candidates = [];
    const wrapped = new Set();
    let caught = null;

    function webpackModules() {
        if (!pushed) {
            const name = Object.keys(window).find((key) => key.startsWith('webpackChunk') && Array.isArray(window[key]));
            if (!name) return null; // not yet: asked again
            pushed = true;
            try {
                // Run by webpack now, or as it starts if this came first.
                window[name].push([[CHUNK_ID], {}, (require) => { webpackRequire = require; }]);
            } catch (error) {
                pushed = false;
                return null;
            }
        }
        const require = webpackRequire;
        if (!require || !require.m) return null;
        const ids = Object.keys(require.m);
        if (ids.length !== scannedCount && scans < MAX_SCANS) {
            scans++;
            scannedCount = ids.length;
            for (const id of ids) {
                if (wrapped.has(id)) continue;
                let source;
                try {
                    source = Function.prototype.toString.call(require.m[id]);
                } catch (error) {
                    continue;
                }
                if (!source.includes('reportPlaybackStart') || !source.includes('getCurrentPlayer')) continue;
                wrapped.add(id);
                candidates.push(id);
                // Should Jellyfin web load it later, its exports are caught as it does.
                const factory = require.m[id];
                require.m[id] = function (module) {
                    const result = factory.apply(this, arguments);
                    if (!caught) caught = playbackManagerIn(module && module.exports);
                    return result;
                };
            }
        }
        return { require, candidates };
    }

    function playbackManagerIn(exports) {
        if (isPlaybackManager(exports)) return exports;
        for (const key of Object.keys(exports || {})) {
            try {
                if (isPlaybackManager(exports[key])) return exports[key];
            } catch (error) {
                // A getter that throws is not it.
            }
        }
        return null;
    }

    /** Jellyfin web's playbackManager, or null while it is not (or cannot be) known. */
    function findPlaybackManager() {
        if (caught) return caught;
        const modules = webpackModules();
        if (!modules || modules.candidates.length === 0) return null;
        // Required only once loaded, when webpack hands back its cached exports without running anything.
        if (!document.querySelector('.headerCastButton')) return null;
        for (const id of modules.candidates) {
            let exports;
            try {
                exports = modules.require(id);
            } catch (error) {
                continue;
            }
            const found = playbackManagerIn(exports);
            if (found) return found;
        }
        return null;
    }

    /** A card or list row on the page that names the item's type, when play was asked with ids only. */
    function typeOnPage(id) {
        try {
            const element = document.querySelector(`[data-id="${CSS.escape(id)}"][data-type]`);
            return element ? element.getAttribute('data-type') : null;
        } catch (error) {
            return null;
        }
    }

    /** What a play call would open on the page, or null to leave it to Jellyfin web. */
    function playTarget(playbackManager, options) {
        if (!options || options.mediaSourceId || options.audioStreamIndex != null || !signedIn()) return null;
        const api = apiClient();
        const player = playbackManager.getCurrentPlayer();
        if (player && player.isLocalPlayer === false) return null;
        const index = options.startIndex || 0;
        const item = options.items && (options.items[index] || options.items[0]);
        const id = item ? item.Id : options.ids && (options.ids[index] || options.ids[0]);
        if (!id) return null;
        const serverId = (item && item.ServerId) || options.serverId;
        if (serverId && serverId !== api.serverId()) return null;
        // Only books and folders can be chapters or series; an unknown type is asked of the server.
        const type = item ? item.Type : typeOnPage(id);
        if (type && type !== 'Book' && type !== 'Folder') return null;
        // Jellyfin web asks for 0 only to start over ("Play" beside "Resume"); otherwise the saved page.
        return { id, fromStart: options.startPositionTicks === 0 };
    }

    function hookPlay() {
        const playbackManager = findPlaybackManager();
        if (!playbackManager) return false;
        if (playbackManager.play.adafinWeb) return true;
        const play = playbackManager.play;
        const wrapped = function (options) {
            const target = playTarget(playbackManager, options);
            if (!target) return play.apply(this, arguments);
            const self = this;
            const args = arguments;
            return locate(target.id).then((location) => {
                if (!location) return play.apply(self, args);
                openPage(pageHash(location, target.fromStart), false);
                return undefined;
            }, (error) => {
                warn('playing in Jellyfin web:', error);
                return play.apply(self, args);
            });
        };
        wrapped.adafinWeb = true;
        playbackManager.play = wrapped;
        return true;
    }

    // --- start --------------------------------------------------------------------------------------------------------

    window.AdafinWebHook = { version: 1, page: pageRoot.href };

    // Back from the page lands on the Jellyfin web view the browser left: it is not sent to the page again.
    const navigation = performance.getEntriesByType && performance.getEntriesByType('navigation')[0];
    const cameBack = !!navigation && navigation.type === 'back_forward';

    // Jellyfin web sets up its client and playbackManager while it starts. Play is hooked as soon as the
    // playbackManager is known: looked for a few times while Jellyfin web starts, and on each view after.
    let hooked = false;
    let looks = 0;
    const MAX_LOOKS = 60;
    function tryHook() {
        if (hooked !== false || looks >= MAX_LOOKS) return;
        looks++;
        try {
            hooked = hookPlay();
        } catch (error) {
            warn("could not hook Jellyfin web's player:", error);
            hooked = null;
        }
        if (hooked) log('ready');
        else if (hooked === false && looks === MAX_LOOKS) {
            warn("Jellyfin web's playbackManager was not found; books play in Jellyfin web's own reader");
        }
    }

    // --- The header button -----------------------------------------------------------------------------------

    // Whether the signed-in user can see a hook library: asked once per user, through their Books views. A failed
    // check (Jellyfin restarting, say) is asked again a few times, 5 s apart and doubling: about 2.5 minutes.
    const HEADER_ID = 'adafinWebHeaderButton';
    const HEADER_CHECKS = 6;
    const HEADER_RETRY_MS = 5000;
    let headerUser = null;
    let headerState = 'none'; // none | due | checking | failed | shown | hidden
    let headerChecks = 0;
    let headerRetryAt = 0;

    async function seesHookLibrary() {
        const api = apiClient();
        const url = api.getUrl('UserViews', { userId: api.getCurrentUserId() });
        const response = await fetch(url, { headers: authHeaders(), cache: 'no-cache' });
        if (!response.ok) throw new Error(`HTTP ${response.status} for views`);
        const views = ((await response.json()).Items || []).filter((view) => view.CollectionType === 'books');
        for (const view of views) {
            const location = await locate(view.Id);
            if (location && location.view === 'library') return true;
        }
        return false;
    }

    /**
     * Where the button goes: before Search in the header Jellyfin web shows. Its newer layout has an app bar (MUI)
     * and keeps the classic header hidden; the classic layout shows only the classic one.
     */
    function headerSlot() {
        const shown = (element) => element && element.getClientRects().length > 0 && element.getBoundingClientRect().width > 0;
        const search = document.querySelector('header a[href="#/search"]');
        if (shown(search)) return { parent: search.parentElement, before: search, look: search };
        const right = document.querySelector('.skinHeader .headerRight');
        if (shown(right)) return { parent: right, before: right.querySelector('.headerSearchButton'), look: null };
        return null;
    }

    /**
     * Keeps the button in the header, beside Jellyfin's own and as one of them: the app bar's button classes, or
     * the classic header's, with the same icon font. Checked with the address, a few times a second, so a header
     * drawn again gets it back.
     */
    function headerButton() {
        const user = signedIn() ? apiClient().getCurrentUserId() : null;
        if (user !== headerUser) {
            headerUser = user;
            headerState = user ? 'due' : 'none';
            headerChecks = 0;
        }
        if (headerState === 'due' || (headerState === 'failed' && Date.now() >= headerRetryAt)) {
            headerState = 'checking';
            headerChecks++;
            seesHookLibrary().then((sees) => {
                if (headerUser !== user) return;
                headerState = sees ? 'shown' : 'hidden';
                headerButton();
            }, (error) => {
                if (headerUser !== user) return;
                warn('could not check for manhwa libraries:', error);
                if (headerChecks >= HEADER_CHECKS) {
                    headerState = 'hidden';
                    return;
                }
                headerState = 'failed';
                headerRetryAt = Date.now() + HEADER_RETRY_MS * 2 ** (headerChecks - 1);
            });
        }
        const shown = headerState === 'shown';
        const existing = document.getElementById(HEADER_ID);
        const slot = shown ? headerSlot() : null;
        if (!slot) {
            if (existing && !shown) existing.remove();
            return;
        }
        const kind = slot.look ? 'app' : 'classic';
        if (existing && existing.parentElement === slot.parent && existing.dataset.header === kind) return;
        if (existing) existing.remove();
        const button = document.createElement('button');
        button.type = 'button';
        button.id = HEADER_ID;
        button.dataset.header = kind;
        if (slot.look) {
            button.className = slot.look.className;
        } else {
            button.setAttribute('is', 'paper-icon-button-light');
            button.className = 'headerButton headerButtonRight paper-icon-button-light';
        }
        button.title = 'Manhwa';
        button.setAttribute('aria-label', 'Manhwa');
        button.innerHTML = '<span class="material-icons menu_book" aria-hidden="true"></span>';
        button.addEventListener('click', () => openPage('#/', false));
        slot.parent.insertBefore(button, slot.before && slot.before.parentElement === slot.parent ? slot.before : null);
    }

    // Jellyfin web moves between views with history.pushState, which no event reports: the address is checked on
    // every history event and a few times a second, rather than patching Jellyfin web's history.
    let address = location.href;
    const onAddress = () => {
        headerButton();
        if (location.href === address) return;
        address = location.href;
        tryHook();
        if (!returnAfterSignIn()) route();
    };
    window.addEventListener('hashchange', onAddress);
    window.addEventListener('popstate', onAddress);
    setInterval(onAddress, 250);

    // Until signed in, and for the first seconds: later views and sign-ins arrive as address changes.
    let started = false;
    let tries = 0;
    const attempt = () => {
        tries++;
        tryHook();
        if (!started && signedIn()) {
            started = true;
            if (!returnAfterSignIn() && !cameBack) route();
        }
        if ((!started || hooked === false) && tries < 40) setTimeout(attempt, 500);
    };
    attempt();
})();

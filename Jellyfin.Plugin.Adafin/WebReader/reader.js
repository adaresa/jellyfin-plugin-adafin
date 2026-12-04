/*
 * Adafin web reader. Served by the Adafin plugin and loaded by Jellyfin web's page. Chapters of the libraries the
 * admin names open in a vertical-scroll reader instead of Jellyfin web's own book reader; every other item plays
 * as before. Whatever goes wrong while opening, Jellyfin web's own reader opens instead.
 *
 * Hook: Jellyfin web's playbackManager.play, found through webpack's chunk loader. Every Read, Resume and Play
 * (detail page, cards, context menus) goes through it. Data: the plugin's manhwa routes, with Jellyfin's auth.
 * Progress: Jellyfin's user data on the chapter (PlaybackPositionTicks = page × 10000), as the app keeps it.
 */
(() => {
    'use strict';

    if (window.AdafinReader) return;

    const TICKS_PER_PAGE = 10000;
    const SAVE_DELAY_MS = 1500;
    // Tiles load from about two screens away, a few at a time.
    const PREFETCH_MARGIN = '200% 0px';
    const MAX_LOADS = 4;
    // The page being read is the one under this fraction of the screen's height.
    const READING_LINE = 0.3;
    const CHUNK_ID = 'adafin-reader';

    const log = (...args) => console.info('[Adafin reader]', ...args);
    const warn = (...args) => console.warn('[Adafin reader]', ...args);

    // --- Jellyfin -------------------------------------------------------------------------------------------

    const apiClient = () => window.ApiClient;

    function authHeaders(extra) {
        const headers = Object.assign({}, extra);
        const api = apiClient();
        if (typeof api.setRequestHeaders === 'function') api.setRequestHeaders(headers);
        else headers['X-Emby-Token'] = api.accessToken();
        return headers;
    }

    class HttpError extends Error {
        constructor(status, path) {
            super(`HTTP ${status} for ${path}`);
            this.status = status;
        }
    }

    async function request(path, init) {
        const options = Object.assign({}, init);
        options.headers = authHeaders(options.headers);
        const response = await fetch(apiClient().getUrl(path), options);
        if (!response.ok) throw new HttpError(response.status, path);
        return response;
    }

    const getJson = async (path, signal) => (await request(path, { signal, cache: 'no-cache' })).json();

    /** Jellyfin's user data on a chapter; keepalive lets it finish while the page goes away. */
    function saveUserData(chapterId, data, keepalive) {
        return request(`UserItems/${chapterId}/UserData`, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(Object.assign({ LastPlayedDate: new Date().toISOString() }, data)),
            keepalive: !!keepalive,
        });
    }

    function loading(show) {
        const indicator = window.Loading;
        try {
            if (indicator && typeof indicator.show === 'function') show ? indicator.show() : indicator.hide();
        } catch (error) {
            // Only a spinner.
        }
    }

    // --- the hook ---------------------------------------------------------------------------------------------

    const isPlaybackManager = (value) => !!value && typeof value === 'object'
        && typeof value.play === 'function' && typeof value.getCurrentPlayer === 'function'
        && typeof value.canPlay === 'function' && typeof value.getPlayers === 'function';

    /** Jellyfin web's playbackManager, from webpack's module table; null when this build hides it. */
    function findPlaybackManager() {
        const name = Object.keys(window).find((key) => key.startsWith('webpackChunk') && Array.isArray(window[key]));
        if (!name) return null;
        let require = null;
        try {
            window[name].push([[CHUNK_ID], {}, (webpackRequire) => { require = webpackRequire; }]);
        } catch (error) {
            return null;
        }
        if (!require || !require.m) return null;
        for (const id of Object.keys(require.m)) {
            let source;
            try {
                source = Function.prototype.toString.call(require.m[id]);
            } catch (error) {
                continue;
            }
            if (!source.includes('reportPlaybackStart') || !source.includes('getCurrentPlayer')) continue;
            let exports;
            try {
                exports = require(id);
            } catch (error) {
                continue;
            }
            if (isPlaybackManager(exports)) return exports;
            for (const key of Object.keys(exports || {})) {
                if (isPlaybackManager(exports[key])) return exports[key];
            }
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

    /** What a play call would open in the reader, or null to leave it to Jellyfin web. */
    function readerTarget(playbackManager, options) {
        if (!options || options.mediaSourceId || options.audioStreamIndex != null) return null;
        const api = apiClient();
        if (!api || !api.accessToken()) return null;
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
        // Jellyfin web asks for 0 only to start over ("Play" beside "Resume"); otherwise the saved page, which is
        // fresher than the position a card was drawn with.
        return { id, serverId: serverId || api.serverId(), fromStart: options.startPositionTicks === 0 };
    }

    function install() {
        const playbackManager = findPlaybackManager();
        if (!playbackManager) return false;
        if (playbackManager.play.adafinReader) return true;
        const play = playbackManager.play;
        const wrapped = function (options) {
            const target = readerTarget(playbackManager, options);
            if (!target) return play.apply(this, arguments);
            const self = this;
            const args = arguments;
            const builtIn = () => play.apply(self, args);
            return openReader(target, builtIn).then((opened) => (opened ? undefined : builtIn()), (error) => {
                warn('opening Jellyfin web\'s own reader instead:', error);
                return builtIn();
            });
        };
        wrapped.adafinReader = true;
        playbackManager.play = wrapped;
        window.AdafinReader.fallback = (id, serverId) => play.call(playbackManager, { ids: [id], serverId });
        log('ready');
        return true;
    }

    // --- opening ----------------------------------------------------------------------------------------------

    let reader = null;
    let opening = false;

    /**
     * Opens the item in the reader: true when it did, false when the item is not one of the reader's (Jellyfin
     * web's reader takes it). Throws when it is but could not be opened.
     */
    async function openReader(target, builtIn) {
        if (opening) return true;
        opening = true;
        loading(true);
        try {
            let found;
            try {
                found = await getJson(`adafin/v1/manhwa/reader/${target.id}`);
            } catch (error) {
                if (error instanceof HttpError && error.status === 404) return false;
                throw error;
            }
            const index = found.series.chapters.findIndex((chapter) => chapter.id === found.chapterId);
            if (index < 0) throw new Error('the chapter is not in its series');
            const next = new Reader(found.series, builtIn);
            await next.open(index, target.fromStart);
            return true;
        } finally {
            loading(false);
            opening = false;
        }
    }

    // --- the reader ---------------------------------------------------------------------------------------------

    const ICONS = {
        close: 'M19 6.41 17.59 5 12 10.59 6.41 5 5 6.41 10.59 12 5 17.59 6.41 19 12 13.41 17.59 19 19 17.59 13.41 12z',
        previous: 'M6 6h2v12H6zm3.5 6 8.5 6V6z',
        next: 'M6 18l8.5-6L6 6v12zM16 6v12h2V6h-2z',
    };

    const icon = (name) => `<svg viewBox="0 0 24 24" aria-hidden="true"><path d="${ICONS[name]}"/></svg>`;

    const STYLE = `
        :host { all: initial; }
        .root { position: fixed; inset: 0; z-index: 2147483000; background: #0b0b0c; color: #f1f1f1;
            font: 15px/1.4 system-ui, -apple-system, "Segoe UI", Roboto, sans-serif; -webkit-tap-highlight-color: transparent; }
        .scroller { position: absolute; inset: 0; overflow-x: hidden; overflow-y: auto; -webkit-overflow-scrolling: touch;
            overscroll-behavior: contain; outline: none; }
        .strip { width: 100%; max-width: 800px; margin: 0 auto; }
        .tile { position: relative; width: 100%; background: #18181b; }
        .tile img { position: absolute; inset: 0; width: 100%; height: 100%; display: block; opacity: 0; transition: opacity .15s; }
        .tile.loaded img { opacity: 1; }
        .tile .retry { display: none; position: absolute; left: 50%; top: 50%; transform: translate(-50%, -50%); }
        .tile.failed .retry { display: block; }
        .bar { position: absolute; left: 0; right: 0; top: 0; display: flex; align-items: center; gap: 2px;
            padding: calc(env(safe-area-inset-top) + 4px) calc(env(safe-area-inset-right) + 6px) 4px calc(env(safe-area-inset-left) + 6px);
            background: rgba(12, 12, 14, .86); -webkit-backdrop-filter: blur(10px); backdrop-filter: blur(10px);
            transition: transform .2s ease; }
        .bar.hidden { transform: translateY(-110%); }
        .titles { flex: 1; min-width: 0; padding: 0 6px; }
        .title, .sub { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
        .title { font-weight: 600; }
        .sub { font-size: 13px; opacity: .7; font-variant-numeric: tabular-nums; }
        button { font: inherit; color: inherit; cursor: pointer; }
        .icon { width: 44px; height: 44px; flex: none; border: 0; border-radius: 50%; background: transparent;
            display: grid; place-items: center; padding: 0; }
        .icon svg { width: 24px; height: 24px; fill: currentColor; }
        .icon:hover { background: rgba(255, 255, 255, .1); }
        .icon:disabled { opacity: .3; cursor: default; background: transparent; }
        .end { padding: 56px 24px calc(env(safe-area-inset-bottom) + 72px); text-align: center; }
        .end h2 { margin: 0 0 6px; font-size: 20px; font-weight: 600; }
        .end p { margin: 0 0 24px; opacity: .7; }
        .end .actions { display: flex; flex-direction: column; gap: 12px; align-items: center; }
        .pill { min-width: 220px; min-height: 48px; padding: 0 24px; border-radius: 24px; border: 1px solid rgba(255, 255, 255, .25);
            background: transparent; }
        .pill.primary { background: #00a4dc; border-color: #00a4dc; color: #fff; font-weight: 600; }
        .pill[hidden] { display: none; }
    `;

    const chapterLabel = (chapter) => (chapter.number != null ? `Chapter ${chapter.number}` : chapter.title);

    class Reader {
        constructor(series, builtIn) {
            this.series = series;
            this.builtIn = builtIn;
            this.token = `${Date.now()}-${Math.random()}`;
            this.index = -1;
            this.tiles = [];
            this.page = 0;
            this.dirty = false;
            this.finished = false;
            this.saveTimer = 0;
            this.queue = [];
            this.loads = 0;
            this.lastTop = 0;
            this.ticking = false;
            this.controller = null;
            this.urls = [];
        }

        async open(index, fromStart) {
            // The first chapter loads before anything shows, so a failure leaves Jellyfin web as it was.
            const chapter = this.series.chapters[index];
            const pages = await getJson(`adafin/v1/manhwa/chapters/${chapter.id}/pages`);
            if (!pages.tiles || pages.tiles.length === 0) throw new Error('the chapter has no pages');
            if (reader) reader.close(false);
            this.mount();
            reader = this;
            this.pushHistory();
            this.show(index, pages, fromStart ? 0 : null);
        }

        mount() {
            this.host = document.createElement('div');
            this.host.id = 'adafinReader';
            const shadow = this.host.attachShadow({ mode: 'open' });
            shadow.innerHTML = `<style>${STYLE}</style>
                <div class="root" role="dialog" aria-modal="true" aria-label="Reader">
                    <div class="scroller" tabindex="-1"><div class="strip"></div><div class="end">
                        <h2></h2><p></p>
                        <div class="actions">
                            <button class="pill primary next-chapter" type="button"></button>
                            <button class="pill close-reader" type="button">Close</button>
                        </div>
                    </div></div>
                    <div class="bar">
                        <button class="icon close" type="button" title="Close" aria-label="Close">${icon('close')}</button>
                        <div class="titles"><div class="title"></div><div class="sub" aria-live="polite"></div></div>
                        <button class="icon previous" type="button" title="Previous chapter" aria-label="Previous chapter">${icon('previous')}</button>
                        <button class="icon next" type="button" title="Next chapter" aria-label="Next chapter">${icon('next')}</button>
                    </div>
                </div>`;
            const $ = (selector) => shadow.querySelector(selector);
            this.scroller = $('.scroller');
            this.strip = $('.strip');
            this.end = $('.end');
            this.bar = $('.bar');
            this.titleText = $('.title');
            this.subText = $('.sub');
            this.previousButton = $('.previous');
            this.nextButton = $('.next');
            this.nextChapterButton = $('.next-chapter');

            $('.close').addEventListener('click', () => this.requestClose());
            $('.close-reader').addEventListener('click', () => this.requestClose());
            this.previousButton.addEventListener('click', () => this.goTo(this.index - 1));
            this.nextButton.addEventListener('click', () => this.goTo(this.index + 1));
            this.nextChapterButton.addEventListener('click', () => this.goTo(this.index + 1));
            this.scroller.addEventListener('scroll', () => this.onScroll(), { passive: true });
            this.scroller.addEventListener('click', (event) => {
                if (!event.target.closest('button')) this.setBar(this.bar.classList.contains('hidden'));
            });
            // While the reader is open, keys are its own: Escape closes it, and Jellyfin web sees none of them.
            // Scrolling keys still scroll, as the browser's default action.
            this.onKey = (event) => {
                if (event.key === 'Escape' || event.key === 'Esc') {
                    event.preventDefault();
                    this.requestClose();
                } else if (!event.composedPath().includes(this.host)) {
                    this.scroller.focus({ preventScroll: true });
                }
                event.stopImmediatePropagation();
            };
            window.addEventListener('keydown', this.onKey, true);
            this.onResize = () => this.keepPlace();
            window.addEventListener('resize', this.onResize);

            this.loadObserver = new IntersectionObserver((entries) => this.onNear(entries),
                { root: this.scroller, rootMargin: PREFETCH_MARGIN });
            this.endObserver = new IntersectionObserver((entries) => {
                if (entries.some((entry) => entry.isIntersecting)) this.finish();
            }, { root: this.scroller });

            this.bodyOverflow = document.body.style.overflow;
            document.body.style.overflow = 'hidden';
            this.focusBefore = document.activeElement;
            document.body.appendChild(this.host);
            this.scroller.focus({ preventScroll: true });
        }

        /** Shows chapter <index> with its pages document, at <page>, or at its saved page when that is null. */
        show(index, pages, page) {
            this.teardownChapter();
            const chapter = this.series.chapters[index];
            this.index = index;
            this.chapter = chapter;
            this.pages = pages;
            this.finished = false;
            this.controller = new AbortController();
            const saved = page != null ? page : chapter.read ? 0 : chapter.page || 0;
            const start = Math.min(Math.max(saved, 0), pages.pages - 1);

            const fragment = document.createDocumentFragment();
            this.tiles = pages.tiles.map((tile, n) => {
                const element = document.createElement('div');
                element.className = 'tile';
                element.style.paddingTop = `${(tile.height / tile.width) * 100}%`;
                element.dataset.n = String(n);
                element.innerHTML = '<img alt="" decoding="async"><button class="pill retry" type="button">Retry</button>';
                element.querySelector('.retry').addEventListener('click', () => {
                    element.classList.remove('failed');
                    element.loadState = null;
                    this.enqueue(element);
                });
                fragment.appendChild(element);
                return element;
            });
            this.strip.appendChild(fragment);

            const next = this.series.chapters[index + 1];
            this.end.querySelector('h2').textContent = `End of ${chapterLabel(chapter)}`;
            this.end.querySelector('p').textContent = next ? `Up next: ${chapterLabel(next)}` : 'You are all caught up.';
            this.nextChapterButton.hidden = !next;
            this.nextChapterButton.textContent = next ? `Read ${chapterLabel(next)}` : '';
            this.previousButton.disabled = index === 0;
            this.nextButton.disabled = !next;
            this.titleText.textContent = this.series.title;

            const first = pages.tiles.findIndex((tile) => tile.page >= start);
            this.scroller.scrollTop = first > 0 ? this.tiles[first].offsetTop : 0;
            this.lastTop = this.scroller.scrollTop;
            this.page = start;
            this.renderPage();
            this.setBar(true);
            this.scroller.focus({ preventScroll: true });
            this.tiles.forEach((element) => this.loadObserver.observe(element));
            this.endObserver.observe(this.end);
            // Opening counts as reading: the chapter is started at this page.
            this.dirty = true;
            this.save(false);
        }

        teardownChapter() {
            if (this.controller) this.controller.abort();
            this.controller = null;
            if (this.loadObserver) this.loadObserver.disconnect();
            if (this.endObserver) this.endObserver.disconnect();
            this.queue = [];
            this.loads = 0;
            this.urls.forEach((url) => URL.revokeObjectURL(url));
            this.urls = [];
            this.strip.textContent = '';
            this.tiles = [];
        }

        renderPage() {
            this.subText.textContent = `${chapterLabel(this.chapter)} · Page ${this.page + 1} / ${this.pages.pages}`;
        }

        setBar(visible) {
            this.bar.classList.toggle('hidden', !visible);
        }

        // --- tiles

        onNear(entries) {
            for (const entry of entries) {
                if (entry.isIntersecting && !entry.target.loadState) this.enqueue(entry.target);
            }
        }

        enqueue(element) {
            element.loadState = 'queued';
            this.queue.push(element);
            this.pump();
        }

        pump() {
            while (this.loads < MAX_LOADS && this.queue.length > 0) {
                // The tile nearest the one being read goes first.
                const here = this.tileAt(this.scroller.scrollTop + this.scroller.clientHeight * READING_LINE);
                let best = 0;
                for (let i = 1; i < this.queue.length; i++) {
                    if (Math.abs(this.queue[i].dataset.n - here) < Math.abs(this.queue[best].dataset.n - here)) best = i;
                }
                this.load(this.queue.splice(best, 1)[0]);
            }
        }

        async load(element) {
            const controller = this.controller;
            const n = element.dataset.n;
            element.loadState = 'loading';
            this.loads++;
            try {
                const response = await request(
                    `adafin/v1/manhwa/chapters/${this.chapter.id}/tiles/${n}?v=${encodeURIComponent(this.pages.version)}`,
                    { signal: controller.signal });
                const blob = await response.blob();
                if (controller.signal.aborted) return;
                const url = URL.createObjectURL(blob);
                this.urls.push(url);
                const image = element.querySelector('img');
                image.onload = () => element.classList.add('loaded');
                image.src = url;
                element.loadState = 'loaded';
            } catch (error) {
                if (controller.signal.aborted) return;
                warn(`tile ${n} failed:`, error);
                element.loadState = 'failed';
                element.classList.add('failed');
            } finally {
                if (!controller.signal.aborted) {
                    this.loads--;
                    this.pump();
                }
            }
        }

        // --- position

        /** The tile at content offset <y>. */
        tileAt(y) {
            let low = 0;
            let high = this.tiles.length - 1;
            while (low < high) {
                const middle = (low + high + 1) >> 1;
                if (this.tiles[middle].offsetTop <= y) low = middle;
                else high = middle - 1;
            }
            return low;
        }

        onScroll() {
            if (this.ticking) return;
            this.ticking = true;
            requestAnimationFrame(() => {
                this.ticking = false;
                if (reader !== this || this.tiles.length === 0) return;
                const top = this.scroller.scrollTop;
                const moved = top - this.lastTop;
                if (Math.abs(moved) > 6) {
                    this.setBar(moved < 0 || top < 60);
                    this.lastTop = top;
                }
                const page = this.pages.tiles[this.tileAt(top + this.scroller.clientHeight * READING_LINE)].page;
                if (page !== this.page) {
                    this.page = page;
                    this.renderPage();
                    this.scheduleSave();
                }
            });
        }

        /** After a resize the same place stays in view. */
        keepPlace() {
            if (this.tiles.length === 0) return;
            const n = this.tileAt(this.scroller.scrollTop);
            const tile = this.tiles[n];
            const into = (this.scroller.scrollTop - tile.offsetTop) / Math.max(tile.offsetHeight, 1);
            requestAnimationFrame(() => {
                this.scroller.scrollTop = tile.offsetTop + into * tile.offsetHeight;
            });
        }

        // --- progress

        scheduleSave() {
            if (this.finished) return;
            this.dirty = true;
            clearTimeout(this.saveTimer);
            this.saveTimer = setTimeout(() => this.save(false), SAVE_DELAY_MS);
        }

        /** Writes the page being read, if it changed; while the chapter is finished nothing is written. */
        save(keepalive) {
            clearTimeout(this.saveTimer);
            if (!this.dirty || this.finished) return Promise.resolve();
            this.dirty = false;
            const chapter = this.chapter;
            const page = this.page;
            return saveUserData(chapter.id, { PlaybackPositionTicks: page * TICKS_PER_PAGE }, keepalive).then(() => {
                if (!chapter.read) chapter.page = page;
            }, (error) => {
                warn('could not save the page:', error);
                if (this.chapter === chapter && !this.finished) this.dirty = true;
            });
        }

        /** The end of the chapter is in view: it is read, and the next one is offered. */
        finish() {
            if (this.finished) return;
            this.finished = true;
            this.dirty = false;
            clearTimeout(this.saveTimer);
            const chapter = this.chapter;
            chapter.read = true;
            chapter.page = 0;
            this.setBar(true);
            saveUserData(chapter.id, { Played: true, PlaybackPositionTicks: 0 }, false)
                .catch((error) => warn('could not mark the chapter read:', error));
        }

        async goTo(index) {
            const chapter = this.series.chapters[index];
            if (!chapter || this.switching) return;
            this.switching = true;
            await this.save(false);
            loading(true);
            try {
                const pages = await getJson(`adafin/v1/manhwa/chapters/${chapter.id}/pages`);
                if (!pages.tiles || pages.tiles.length === 0) throw new Error('the chapter has no pages');
                if (reader === this) this.show(index, pages, null);
            } catch (error) {
                warn(`could not open ${chapterLabel(chapter)}; opening Jellyfin web's own reader:`, error);
                // Only once the reader's history entry is gone, so its Back cannot close Jellyfin web's reader.
                const serverId = apiClient().serverId();
                this.requestClose(() => window.AdafinReader.fallback(chapter.id, serverId));
            } finally {
                loading(false);
                this.switching = false;
            }
        }

        // --- closing and history

        pushHistory() {
            // The same address with a mark, so Back closes the reader and leaves Jellyfin web where it was.
            history.pushState(Object.assign({}, history.state, { adafinReader: this.token }), '');
        }

        /**
         * Closes the reader through Back when its history entry is current; <then> runs once it is closed. A browser
         * may ignore Back for an entry made without a user gesture, so after a moment it closes anyway.
         */
        requestClose(then) {
            this.afterClose = then || null;
            if (history.state && history.state.adafinReader === this.token) {
                history.back();
                setTimeout(() => this.close(true), 400);
            } else {
                this.close(true);
            }
        }

        close(restoreFocus) {
            if (reader !== this) return;
            reader = null;
            this.save(true);
            this.teardownChapter();
            window.removeEventListener('resize', this.onResize);
            window.removeEventListener('keydown', this.onKey, true);
            this.host.remove();
            document.body.style.overflow = this.bodyOverflow;
            if (this.afterClose) setTimeout(this.afterClose, 0);
            if (restoreFocus && this.focusBefore && typeof this.focusBefore.focus === 'function') {
                try {
                    this.focusBefore.focus({ preventScroll: true });
                } catch (error) {
                    // The element left the page.
                }
            }
        }
    }

    window.addEventListener('popstate', () => {
        if (reader && !(history.state && history.state.adafinReader === reader.token)) reader.close(true);
    });
    document.addEventListener('visibilitychange', () => {
        if (reader && document.visibilityState === 'hidden') reader.save(true);
    });
    window.addEventListener('pagehide', () => {
        if (reader) reader.save(true);
    });

    window.AdafinReader = { version: 1, isOpen: () => !!reader, fallback: null };

    // Jellyfin web sets up its playbackManager while it starts; wait for it, then hook it once.
    let tries = 0;
    const attempt = () => {
        tries++;
        let done = false;
        if (apiClient()) {
            try {
                done = install();
            } catch (error) {
                warn('could not hook Jellyfin web:', error);
                return;
            }
        }
        if (!done && tries < 240) setTimeout(attempt, 250);
        else if (!done) warn('Jellyfin web\'s playbackManager was not found; books open in Jellyfin web\'s own reader');
    };
    attempt();
})();

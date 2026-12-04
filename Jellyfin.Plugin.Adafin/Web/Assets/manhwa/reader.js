/*
 * The vertical reader: a chapter's tiles stacked at full width (capped on wide screens), loaded as they come near,
 * with the app's chrome. Progress is Jellyfin's user data on the chapter, by the rules in progress.js.
 */

import * as api from './api.js';
import { esc, icon, plural, chapterName, chapterStatus, newChapters, unitRow, chapterHref, stateView, errorState, fullscreenButton } from './ui.js';
import { forgetSeries } from './views.js';
import { Progress, ScrollOrigin, swipedOn } from './progress.js';

const SAVE_DELAY_MS = 1500;
// Tiles load from about two screens away, a few at a time.
const PREFETCH_MARGIN = '200% 0px';
const MAX_LOADS = 4;
// The page being read is the one under this fraction of the screen's height.
const READING_LINE = 0.3;

const warn = (...args) => console.warn('[Adafin reader]', ...args);

class Reader {
    constructor(container, nav, params) {
        this.nav = nav;
        this.seriesId = params.seriesId;
        this.requested = params.chapterId;
        this.requestedPage = params.page;
        this.series = null;
        this.index = -1;
        this.chapter = null;
        this.pages = null;
        this.tiles = [];
        this.page = 0;
        this.progress = new Progress({
            savePage: api.savePage, markRead: api.markRead, delay: SAVE_DELAY_MS,
            onFinish: () => this.setBare(false), onError: warn,
        });
        this.origin = new ScrollOrigin();
        this.queue = [];
        this.loads = 0;
        this.lastTop = 0;
        this.previousTop = 0;
        this.touchY = null;
        this.ticking = false;
        this.controller = null;
        this.urls = [];
        this.disposed = false;
        this.mount(container);
    }

    mount(container) {
        container.innerHTML = `<div class="reader" role="main" aria-label="Reader">
            <div class="scroller" tabindex="-1"><div class="strip"></div><div class="chapter-end" hidden></div><div class="reader-state"></div></div>
            <div class="rail"><i></i></div>
            <div class="chrome top">
                <button class="icon-button" type="button" data-action="close" title="Back" aria-label="Back">${icon('back')}</button>
                <div class="titles"><div class="chapter-title"></div><div class="series-title"></div></div>
                ${fullscreenButton()}
                <button class="icon-button" type="button" data-action="chapters" title="Chapters" aria-label="Chapters">${icon('list')}</button>
            </div>
            <div class="chrome bottom"><div class="inner">
                <div class="slider num"><span class="at">–</span><input type="range" min="1" max="1" value="1" aria-label="Page"><span class="total">–</span></div>
                <div class="chapter-nav"><button type="button" data-action="previous" disabled></button><button type="button" data-action="next" disabled></button></div>
            </div></div>
        </div>`;
        const $ = (selector) => container.querySelector(selector);
        this.root = $('.reader');
        this.scroller = $('.scroller');
        this.strip = $('.strip');
        this.end = $('.chapter-end');
        this.state = $('.reader-state');
        this.railThumb = $('.rail i');
        this.chapterTitle = $('.chapter-title');
        this.seriesTitle = $('.series-title');
        this.slider = $('.slider input');
        this.at = $('.slider .at');
        this.total = $('.slider .total');
        this.previousButton = $('[data-action="previous"]');
        this.nextButton = $('[data-action="next"]');

        this.root.addEventListener('click', (event) => this.onClick(event));
        this.scroller.addEventListener('scroll', () => this.onScroll(), { passive: true });
        // A chapter that fits the screen never scrolls: a wheel down on it is reading on too.
        this.scroller.addEventListener('wheel', (event) => { if (event.deltaY > 0) this.progress.interact(); }, { passive: true });
        // And on a touchscreen, a swipe up (a tap only shows or hides the chrome).
        this.scroller.addEventListener('touchstart', (event) => {
            this.touchY = event.touches.length === 1 ? event.touches[0].clientY : null;
        }, { passive: true });
        this.scroller.addEventListener('touchend', (event) => {
            const touch = event.changedTouches[0];
            if (touch && swipedOn(this.touchY, touch.clientY)) this.progress.interact();
            this.touchY = null;
        }, { passive: true });
        this.slider.addEventListener('input', () => { this.at.textContent = this.slider.value; });
        this.slider.addEventListener('change', () => this.jumpTo(Number(this.slider.value) - 1));
        this.onKey = (event) => {
            if (event.key === 'Escape' || event.key === 'Esc') {
                event.preventDefault();
                if (this.sheet) this.closeSheet();
                else this.close();
            } else if (!this.sheet && ['PageDown', 'ArrowDown', 'End', ' '].includes(event.key)) {
                this.progress.interact();
            }
        };
        this.onResize = () => this.keepPlace();
        this.onHide = () => {
            if (document.visibilityState === 'hidden') this.progress.flush(true);
        };
        this.onPageHide = () => this.progress.flush(true);
        window.addEventListener('keydown', this.onKey);
        window.addEventListener('resize', this.onResize);
        document.addEventListener('visibilitychange', this.onHide);
        window.addEventListener('pagehide', this.onPageHide);
        document.body.classList.add('locked');

        this.loadObserver = new IntersectionObserver((entries) => this.onNear(entries), { root: this.scroller, rootMargin: PREFETCH_MARGIN });
        this.endObserver = new IntersectionObserver((entries) => {
            this.progress.seeEnd(entries[entries.length - 1].isIntersecting);
        }, { root: this.scroller });
        this.scroller.focus({ preventScroll: true });
    }

    async start() {
        this.showState('<div class="spinner"></div>');
        try {
            // Fresh, so it opens at the page saved last, wherever that was.
            this.series = await api.series(this.seriesId);
        } catch (error) {
            if (this.disposed) return;
            this.showState(errorState(error, ['This title is no longer on your server', 'It may have been moved or removed.']));
            return;
        }
        if (this.disposed) return;
        this.seriesTitle.textContent = this.series.title;
        const index = this.series.chapters.findIndex((chapter) => chapter.id === this.requested);
        if (index < 0) {
            this.showState(stateView('This chapter is no longer on your server', 'It may have been replaced or removed.',
                [{ id: 'close', label: `Back to ${this.series.title}` }]));
            return;
        }
        await this.openChapter(index, this.requestedPage);
    }

    showState(html) {
        this.teardownChapter();
        this.end.hidden = true;
        this.state.innerHTML = html;
        this.setBare(false);
    }

    /** Loads chapter <index> and shows it at <page>, or at its saved page when that is null. */
    async openChapter(index, page) {
        const chapter = this.series.chapters[index];
        // The chapter being left keeps its own page; nothing read from here on is written to it.
        this.progress.leave(false);
        this.index = index;
        this.chapter = chapter;
        this.renderTitles();
        this.showState('<div class="spinner"></div>');
        let pages;
        try {
            pages = await api.pages(chapter.id);
            if (!pages.tiles || pages.tiles.length === 0) throw new Error('the chapter has no pages');
        } catch (error) {
            if (this.disposed) return;
            warn(`could not open ${chapterName(chapter)}:`, error);
            if (error instanceof api.SignInNeeded) {
                this.showState(errorState(error));
                return;
            }
            const unreadable = error instanceof api.HttpError && error.status === 422;
            this.showState(stateView(unreadable ? 'This chapter can\'t be shown here' : 'Couldn\'t open this chapter',
                unreadable ? 'Its pages are too large or not a readable CBZ. Jellyfin\'s own reader may still open it.'
                    : 'Check your connection and try again, or open it in Jellyfin\'s own reader.',
                [{ id: 'retry-chapter', label: 'Retry', primary: !unreadable }, { id: 'native', label: 'Open in Jellyfin', primary: unreadable },
                    { id: 'close', label: `Back to ${this.series.title}` }]));
            return;
        }
        if (this.disposed || this.chapter !== chapter) return;
        this.show(pages, page);
    }

    renderTitles() {
        const previous = this.series.chapters[this.index - 1];
        const next = this.series.chapters[this.index + 1];
        this.chapterTitle.textContent = chapterName(this.chapter);
        this.previousButton.disabled = !previous;
        this.nextButton.disabled = !next;
        this.previousButton.textContent = previous ? `‹ ${previous.number != null ? `Ch. ${previous.number}` : 'Previous'}` : '';
        this.nextButton.textContent = next ? `${next.number != null ? `Ch. ${next.number}` : 'Next'} ›` : '';
        document.title = `${chapterName(this.chapter)} · ${this.series.title}`;
    }

    show(pages, page) {
        this.teardownChapter();
        this.state.innerHTML = '';
        const chapter = this.chapter;
        this.pages = pages;
        this.controller = new AbortController();
        const saved = page != null ? page : chapter.read ? 0 : chapter.page || 0;
        const start = Math.min(Math.max(saved, 0), pages.pages - 1);

        const fragment = document.createDocumentFragment();
        this.tiles = pages.tiles.map((tile, n) => {
            const element = document.createElement('div');
            element.className = 'tile';
            element.style.paddingTop = `${(tile.height / tile.width) * 100}%`;
            element.dataset.n = String(n);
            element.innerHTML = `<img alt="" decoding="async"><button class="retry" type="button" data-action="retry-tile">
                <b>Page ${tile.page + 1} couldn't be loaded.</b><span>Tap to retry</span></button>`;
            fragment.appendChild(element);
            return element;
        });
        this.strip.appendChild(fragment);
        this.renderEnd();
        this.end.hidden = false;

        this.slider.max = String(pages.pages);
        this.total.textContent = String(pages.pages);
        const first = pages.tiles.findIndex((tile) => tile.page >= start);
        this.scroller.scrollTop = first > 0 ? this.tiles[first].offsetTop : 0;
        this.origin.expect(this.scroller.scrollTop);
        this.lastTop = this.scroller.scrollTop;
        this.previousTop = this.lastTop;
        this.page = start;
        this.renderPage();
        // A page asked for in the address was for opening only: a reload resumes where reading got to.
        this.nav.replace(chapterHref(this.series.id, chapter.id));
        this.setBare(false);
        this.scroller.focus({ preventScroll: true });
        this.tiles.forEach((element) => this.loadObserver.observe(element));
        this.progress.open(chapter, start);
        this.endObserver.observe(this.end);
    }

    renderEnd() {
        const next = this.series.chapters[this.index + 1];
        const back = `<button class="button small back-to" type="button" data-action="close">${esc(`Back to ${this.series.title}`)}</button>`;
        const label = esc(chapterName(this.chapter)).toUpperCase();
        this.end.innerHTML = next
            ? `<div class="eyebrow">End of ${label}</div>
                <div class="next-card"><div class="eyebrow">Next chapter</div><h3>${esc(chapterName(next))}</h3>
                <p class="num">${next.pages ? esc(plural(next.pages, 'page', 'pages')) : '&nbsp;'}</p>
                <button class="button primary block" type="button" data-action="next">${icon('read')}<span>${esc(`Read ${chapterName(next)}`)}</span></button></div>${back}`
            : `<div class="eyebrow">End of ${label}</div>
                <div class="caught-up"><h3>You're caught up</h3><p>This is the newest chapter. New ones appear in your library as your server gets them.</p></div>
                <button class="button block" type="button" data-action="close">${esc(`Back to ${this.series.title}`)}</button>`;
    }

    teardownChapter() {
        if (this.controller) this.controller.abort();
        this.controller = null;
        this.loadObserver.disconnect();
        this.endObserver.disconnect();
        this.queue = [];
        this.loads = 0;
        this.urls.forEach((url) => URL.revokeObjectURL(url));
        this.urls = [];
        this.strip.textContent = '';
        this.tiles = [];
        this.pages = null;
    }

    renderPage() {
        this.at.textContent = String(this.page + 1);
        if (document.activeElement !== this.slider) this.slider.value = String(this.page + 1);
    }

    setBare(bare) {
        this.root.classList.toggle('bare', bare);
    }

    onClick(event) {
        const action = event.target.closest('[data-action]');
        if (!action) {
            // A tap on the pages shows or hides the chrome.
            if (event.target.closest('.scroller') && !event.target.closest('.chapter-end, .reader-state')) {
                this.setBare(!this.root.classList.contains('bare'));
            }
            const row = event.target.closest('.sheet [data-chapter]');
            if (row) {
                event.preventDefault();
                const index = this.series.chapters.findIndex((chapter) => chapter.id === row.dataset.chapter);
                this.closeSheet();
                if (index >= 0) this.goTo(index, 0);
            }
            return;
        }
        switch (action.dataset.action) {
        case 'close':
            this.close();
            break;
        case 'previous':
            this.goTo(this.index - 1, null);
            break;
        case 'next':
            // "Read Chapter N" at the end of this one: this one is read, even if it never scrolled.
            if (action.closest('.chapter-end')) this.progress.interact();
            this.goTo(this.index + 1, null);
            break;
        case 'chapters':
            this.openSheet();
            break;
        case 'close-sheet':
            this.closeSheet();
            break;
        case 'retry-tile': {
            const element = action.closest('.tile');
            element.classList.remove('failed');
            element.loadState = null;
            this.enqueue(element);
            break;
        }
        case 'retry-chapter':
            this.openChapter(this.index, null);
            break;
        case 'retry':
            this.start();
            break;
        case 'library':
            this.nav.up('#/');
            break;
        case 'native':
            api.openInJellyfin([this.chapter.id, this.series.id], this.chapter.id);
            break;
        default:
        }
    }

    // --- chapters sheet

    openSheet() {
        if (this.sheet || !this.series) return;
        const fresh = new Set(newChapters(this.series).map((chapter) => chapter.id));
        const rows = this.series.chapters.map((chapter, index) => unitRow(this.series, chapter, chapterStatus(chapter, fresh), {
            href: chapterHref(this.series.id, chapter.id),
            current: index === this.index && this.pages ? { page: this.page, pages: this.pages.pages } : null,
        })).join('');
        const backdrop = document.createElement('div');
        backdrop.className = 'sheet-backdrop';
        backdrop.dataset.action = 'close-sheet';
        const sheet = document.createElement('section');
        sheet.className = 'sheet';
        sheet.setAttribute('role', 'dialog');
        sheet.setAttribute('aria-label', 'Chapters');
        sheet.innerHTML = `<header><div class="text"><div class="eyebrow">${esc(this.series.title)}</div><h2>Chapters</h2></div>
            <button class="icon-button" type="button" data-action="close-sheet" aria-label="Close">${icon('close')}</button></header>
            <ul class="units">${rows}</ul>`;
        this.root.append(backdrop, sheet);
        this.sheet = { backdrop, sheet };
        const current = sheet.querySelector('.unit.current');
        if (current) current.scrollIntoView({ block: 'center' });
        sheet.querySelector('[data-action="close-sheet"]').focus();
    }

    closeSheet() {
        if (!this.sheet) return;
        this.sheet.backdrop.remove();
        this.sheet.sheet.remove();
        this.sheet = null;
        this.scroller.focus({ preventScroll: true });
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
            const blob = await api.tile(this.chapter.id, n, this.pages.version, controller.signal);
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
            if (this.disposed || this.tiles.length === 0) return;
            const top = this.scroller.scrollTop;
            const range = this.scroller.scrollHeight - this.scroller.clientHeight;
            const rail = this.railThumb.parentElement.clientHeight - this.railThumb.offsetHeight;
            this.railThumb.style.transform = `translateY(${range > 0 ? (top / range) * rail : 0}px)`;
            // The reader's own scrolls (opening at a page, a resize) are not reading: a short first page would
            // otherwise give way to the next one at once.
            if (this.origin.byReader(top)) {
                this.lastTop = top;
                this.previousTop = top;
                return;
            }
            const forward = top > this.previousTop;
            this.previousTop = top;
            const moved = top - this.lastTop;
            if (Math.abs(moved) > 6) {
                // Reading on hides the chrome; it comes back at the top, or with a tap.
                if (moved > 0 && top > 60) this.setBare(true);
                else if (top <= 60) this.setBare(false);
                this.lastTop = top;
            }
            const page = this.pages.tiles[this.tileAt(top + this.scroller.clientHeight * READING_LINE)].page;
            if (page !== this.page) {
                this.page = page;
                this.renderPage();
            }
            this.progress.read(page, forward);
        });
    }

    /** To the first tile of source page <page>. */
    jumpTo(page) {
        if (!this.pages) return;
        const n = this.pages.tiles.findIndex((tile) => tile.page >= page);
        if (n >= 0) this.scroller.scrollTop = this.tiles[n].offsetTop;
    }

    /** After a resize the same place stays in view. */
    keepPlace() {
        if (this.tiles.length === 0) return;
        const n = this.tileAt(this.scroller.scrollTop);
        const tile = this.tiles[n];
        const into = (this.scroller.scrollTop - tile.offsetTop) / Math.max(tile.offsetHeight, 1);
        requestAnimationFrame(() => {
            this.scroller.scrollTop = tile.offsetTop + into * tile.offsetHeight;
            this.origin.expect(this.scroller.scrollTop);
        });
    }

    async goTo(index, page) {
        if (!this.series.chapters[index] || this.switching) return;
        this.switching = true;
        try {
            // The address follows the chapter, so a reload or a shared link opens it; Back still leaves the reader.
            this.nav.replace(chapterHref(this.series.id, this.series.chapters[index].id));
            await this.openChapter(index, page);
        } finally {
            this.switching = false;
        }
    }

    close() {
        this.nav.up(`#/series/${encodeURIComponent(this.seriesId)}`);
    }

    dispose() {
        if (this.disposed) return;
        this.progress.leave(true);
        this.disposed = true;
        // The series page shows what was read here, not what it had before.
        forgetSeries(this.seriesId);
        this.teardownChapter();
        window.removeEventListener('keydown', this.onKey);
        window.removeEventListener('resize', this.onResize);
        document.removeEventListener('visibilitychange', this.onHide);
        window.removeEventListener('pagehide', this.onPageHide);
        document.body.classList.remove('locked');
    }
}

export function reader(container, nav, params) {
    const view = new Reader(container, nav, params);
    view.start();
    return { dispose: () => view.dispose(), title: 'Reader' };
}

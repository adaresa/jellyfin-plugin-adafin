/*
 * The library (Continue reading and every series) and a series (its cover, where to resume, and its chapters), laid
 * out as the app's Read screens are. Each shows what it last loaded at once, then what the server says now.
 */

import * as api from './api.js';
import {
    esc, icon, plural, chapterName, chapterList, lastReadAt, newChapters, chapterStatus, unitRow, seriesHref,
    chapterHref, errorState, fullscreenButton,
} from './ui.js';

const SORT_KEY = 'adafin-web-sort';
const ORDER_KEY = 'adafin-web-order';

const remembered = (key, fallback) => {
    try {
        return localStorage.getItem(key) || fallback;
    } catch (error) {
        return fallback;
    }
};
const remember = (key, value) => {
    try {
        localStorage.setItem(key, value);
    } catch (error) {
        // Only a preference.
    }
};

function jellyfinLink() {
    return `<button class="jellyfin-link" type="button" data-action="leave" title="Back to Jellyfin">${icon('back')}<span>Jellyfin</span></button>`;
}

function art(cover, width, title, extra) {
    const url = api.coverUrl(cover, width);
    const image = url ? `<img src="${esc(url)}" alt="" loading="lazy" onerror="this.remove()">` : '';
    return `<div class="art"><div class="placeholder">${esc(title)}</div>${image}${extra || ''}</div>`;
}

const progressBar = (fraction) => (fraction > 0 && fraction < 1
    ? `<div class="progress"><i style="width:${(fraction * 100).toFixed(1)}%"></i></div>` : '');

// --- library ----------------------------------------------------------------------------------------------------

let libraryCache = null;

/** The poster card's line under the title, as the app writes it. */
function seriesSub(entry) {
    if (entry.new && entry.new.length) return chapterList(entry.new);
    if (entry.resume && entry.lastReadAt) {
        const name = entry.resume.number != null ? `Chapter ${entry.resume.number}` : 'Reading';
        return entry.resume.pages ? `${name} · ${plural(entry.resume.pages - entry.resume.page, 'page left', 'pages left')}` : name;
    }
    if (entry.chapters > 0 && entry.read >= entry.chapters) return 'Read';
    return plural(entry.chapters, 'chapter', 'chapters');
}

function posterCard(entry, href, sub, fraction) {
    const badge = entry.new && entry.new.length ? `<span class="badge">${entry.new.length} new</span>` : '';
    return `<a class="card" href="${esc(href)}">${art(entry.cover, 160, entry.title, badge + progressBar(fraction))}
        <div class="title">${esc(entry.title)}</div><div class="sub num">${esc(sub)}</div></a>`;
}

const resumeFraction = (entry) => (entry.resume && entry.resume.pages ? entry.resume.page / entry.resume.pages : 0);

function sorted(series, sort) {
    const list = series.slice();
    if (sort === 'title') return list;
    // Last read first; the rest by title, as the server sorts them.
    return list.sort((a, b) => (b.lastReadAt || '').localeCompare(a.lastReadAt || ''));
}

export function library(container, nav) {
    const controller = new AbortController();
    let sort = remembered(SORT_KEY, 'last');
    let query = '';

    const skeletonCards = Array.from({ length: 6 }, () =>
        '<div class="card"><div class="art skeleton"></div><div class="skeleton" style="height:10px;width:70%;margin-top:10px"></div><div class="skeleton" style="height:10px;width:45%;margin-top:6px"></div></div>').join('');

    container.innerHTML = `<div class="view library-view">
        <header class="topbar">${jellyfinLink()}<h1>Manhwa</h1>${fullscreenButton()}</header>
        <main class="content">
            <div class="section-head first"><div class="skeleton" style="width:120px;height:18px"></div></div>
            <div class="row">${skeletonCards}</div>
            <div class="section-head"><div class="skeleton" style="width:120px;height:18px"></div></div>
            <div class="grid">${skeletonCards}</div>
        </main></div>`;
    const main = container.querySelector('main');

    function renderGrid(doc) {
        const terms = query.trim().toLowerCase();
        const shown = sorted(doc.series, sort).filter((entry) => !terms || entry.title.toLowerCase().includes(terms));
        const grid = main.querySelector('.grid');
        grid.innerHTML = shown.map((entry) => posterCard(entry, seriesHref(entry.id), seriesSub(entry), 0)).join('');
        main.querySelector('.grid-empty').hidden = shown.length > 0;
        main.querySelector('.grid-empty').textContent = doc.series.length ? 'No titles match your search.' : 'Your library is empty.';
    }

    function render(doc) {
        const reading = doc.series.filter((entry) => entry.resume && entry.lastReadAt)
            .sort((a, b) => b.lastReadAt.localeCompare(a.lastReadAt));
        const continueRow = reading.length ? `<div class="section-head first"><h2>Continue reading</h2></div>
            <div class="row">${reading.map((entry) => posterCard(entry, chapterHref(entry.id, entry.resume.chapterId),
                seriesSub(Object.assign({}, entry, { new: [] })), resumeFraction(entry))).join('')}</div>` : '';
        const hadSearch = document.activeElement && document.activeElement.classList.contains('search');
        main.innerHTML = `${continueRow}
            <div class="section-head${reading.length ? '' : ' first'}"><h2>All series<span class="count num">  ${doc.series.length}</span></h2>
                <button class="action" type="button" data-action="sort">${sort === 'title' ? 'Title' : 'Last read'}${icon('down')}</button></div>
            <input class="search" type="search" placeholder="Search titles" aria-label="Search titles" value="${esc(query)}">
            <div class="grid"></div><p class="empty grid-empty" hidden></p>`;
        renderGrid(doc);
        if (hadSearch) main.querySelector('.search').focus();
    }

    main.addEventListener('input', (event) => {
        if (!event.target.classList.contains('search')) return;
        query = event.target.value;
        if (libraryCache) renderGrid(libraryCache);
    });
    // On the view's own element, which goes with it: #app outlives every view.
    container.querySelector('.view').addEventListener('click', (event) => {
        const action = event.target.closest('[data-action]');
        if (!action) return;
        if (action.dataset.action === 'sort') {
            sort = sort === 'title' ? 'last' : 'title';
            remember(SORT_KEY, sort);
            if (libraryCache) render(libraryCache);
        } else if (action.dataset.action === 'retry') {
            nav.reload();
        } else if (action.dataset.action === 'leave') {
            nav.leave();
        }
    });

    if (libraryCache) render(libraryCache);
    api.library(controller.signal).then((doc) => {
        libraryCache = doc;
        render(doc);
        nav.restoreScroll();
    }, (error) => {
        if (controller.signal.aborted) return;
        if (libraryCache) return; // Keep what was shown.
        main.innerHTML = errorState(error, ['Manhwa isn\'t available', 'Manhwa isn\'t switched on on this server.']);
    });
    return { dispose: () => controller.abort(), title: 'Manhwa' };
}

// --- series -----------------------------------------------------------------------------------------------------

const seriesCache = new Map();

/** Where the primary button goes and what it says, as the app decides it. */
function primaryAction(doc) {
    const resume = doc.resume;
    const started = lastReadAt(doc);
    if (resume && started) {
        const chapter = doc.chapters.find((candidate) => candidate.id === resume.chapterId);
        const side = resume.page > 0 && resume.pages ? `page ${resume.page + 1} of ${resume.pages}` : '';
        return { label: `Resume · ${chapterName(chapter || { number: resume.number })}`, chapterId: resume.chapterId, side };
    }
    const first = resume ? resume.chapterId : doc.chapters[0] && doc.chapters[0].id;
    return first ? { label: 'Start reading', chapterId: first, side: '' } : null;
}

export function series(container, nav, params) {
    const controller = new AbortController();
    const id = params.seriesId;
    let order = remembered(ORDER_KEY, 'newest');
    let query = '';
    let current = seriesCache.get(id) || null;

    container.innerHTML = `<div class="view series-view">
        <header class="topbar clear"><button class="icon-button" type="button" data-action="up" title="Library" aria-label="Library">${icon('back')}</button>
            <div class="bar-title"></div>${fullscreenButton()}
            <button class="icon-button" type="button" data-action="leave" title="Back to Jellyfin" aria-label="Back to Jellyfin">${icon('home')}</button></header>
        <main class="content"><div class="spinner" style="margin-top:calc(var(--safe-top) + 120px)"></div></main></div>`;
    const main = container.querySelector('main');
    const topbar = container.querySelector('.topbar');

    function renderChapters(doc) {
        const fresh = new Set(newChapters(doc).map((chapter) => chapter.id));
        const terms = query.trim().toLowerCase();
        let chapters = doc.chapters.filter((chapter) => !terms
            || (chapter.number != null && String(chapter.number).toLowerCase().startsWith(terms))
            || (chapter.title || '').toLowerCase().includes(terms));
        if (order === 'newest') chapters = chapters.slice().reverse();
        const list = main.querySelector('.units');
        // The chapter Resume opens is next up once the series is started, even before its first page is saved.
        const next = doc.resume && lastReadAt(doc) ? doc.resume.chapterId : null;
        list.innerHTML = chapters.map((chapter) => unitRow(doc, chapter, chapterStatus(chapter, fresh, next),
            { href: chapterHref(doc.id, chapter.id) })).join('');
        const empty = main.querySelector('.units-empty');
        empty.hidden = chapters.length > 0;
        empty.textContent = doc.chapters.length ? 'No chapter matches that number.' : 'This title has no chapters yet.';
    }

    function render(doc) {
        current = doc;
        const count = doc.chapters.length;
        const read = doc.chapters.filter((chapter) => chapter.read).length;
        const primary = primaryAction(doc);
        const fresh = newChapters(doc);
        const meta = [doc.author, doc.genres && doc.genres[0], plural(count, 'chapter', 'chapters')].filter(Boolean).join(' · ');
        const release = fresh.length ? `<div class="release">${icon('sparkle')}<span>${esc(fresh.length === 1
            ? `New · ${chapterName(fresh[0])}` : `${fresh.length} new · ${chapterList(fresh.map((chapter) => chapter.number != null ? chapter.number : chapter.title))}`)}</span></div>` : '';
        const cover = api.coverUrl(doc.cover, 400);
        topbar.querySelector('.bar-title').textContent = doc.title;
        document.title = `${doc.title} · Adafin`;
        main.innerHTML = `<div class="hero">${cover ? `<img src="${esc(cover)}" alt="">` : ''}</div>
            <div class="series-body">
            <div class="identity">${art(doc.cover, 168, doc.title)}
                <div class="text"><div class="eyebrow">Manhwa</div><h1>${esc(doc.title)}</h1><div class="meta">${esc(meta)}</div></div></div>
            <div class="primary-block">
                ${primary ? `<a class="button primary block" href="${esc(chapterHref(doc.id, primary.chapterId))}">${icon('read')}<span>${esc(primary.label)}</span></a>` : ''}
                <div class="progress-line num"><span>${esc(`${read} of ${count} ${count === 1 ? 'chapter' : 'chapters'} read`)}</span><span>${esc(primary ? primary.side : '')}</span></div>
                ${count ? `<div class="progress"><i style="width:${((read / count) * 100).toFixed(1)}%"></i></div>` : ''}
                ${release}
            </div>
            ${doc.description ? `<p class="overview clamped">${esc(doc.description)}</p><button class="more" type="button" data-action="more" hidden>more</button>` : ''}
            <div class="section-head"><h2>Chapters</h2>
                <button class="action" type="button" data-action="order">${order === 'newest' ? 'Newest first' : 'From Ch. 1'}${icon('down')}</button></div>
            <input class="find" type="search" placeholder="Find a chapter" aria-label="Find a chapter" value="${esc(query)}">
            <ul class="units"></ul><p class="empty units-empty" hidden></p>
            </div>`;
        renderChapters(doc);
        const overview = main.querySelector('.overview');
        if (overview) main.querySelector('.more').hidden = overview.scrollHeight <= overview.clientHeight + 1;
    }

    // On the view's own element, which goes with it: #app outlives every view.
    container.querySelector('.view').addEventListener('click', (event) => {
        const action = event.target.closest('[data-action]');
        if (!action) return;
        switch (action.dataset.action) {
        case 'up':
        case 'library':
            nav.up('#/');
            break;
        case 'leave':
            nav.leave();
            break;
        case 'retry':
            nav.reload();
            break;
        case 'more': {
            const overview = main.querySelector('.overview');
            const open = overview.classList.toggle('clamped');
            action.textContent = open ? 'more' : 'less';
            break;
        }
        case 'order':
            order = order === 'newest' ? 'oldest' : 'newest';
            remember(ORDER_KEY, order);
            action.firstChild.textContent = order === 'newest' ? 'Newest first' : 'From Ch. 1';
            if (current) renderChapters(current);
            break;
        default:
        }
    });
    main.addEventListener('input', (event) => {
        if (!event.target.classList.contains('find')) return;
        query = event.target.value;
        if (current) renderChapters(current);
    });
    const onScroll = () => topbar.classList.toggle('scrolled', window.scrollY > 180);
    window.addEventListener('scroll', onScroll, { passive: true });

    if (current) render(current);
    api.series(id, controller.signal).then((doc) => {
        seriesCache.set(id, doc);
        render(doc);
        nav.restoreScroll();
        onScroll();
    }, (error) => {
        if (controller.signal.aborted) return;
        if (current && !(error instanceof api.HttpError && error.status === 404)) return;
        seriesCache.delete(id);
        main.innerHTML = `<div style="padding-top:calc(var(--safe-top) + 56px)">${errorState(error,
            ['This title is no longer on your server', 'It may have been moved or removed.'])}</div>`;
    });
    return {
        dispose() {
            controller.abort();
            window.removeEventListener('scroll', onScroll);
        },
        title: current ? current.title : 'Manhwa',
    };
}

/** What the series view last loaded, for the reader to start from while it asks again. */
export const cachedSeries = (id) => seriesCache.get(id) || null;
export const forgetSeries = (id) => seriesCache.delete(id);

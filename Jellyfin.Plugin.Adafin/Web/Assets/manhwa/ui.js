/* Pieces the page's views share: escaping, icons, the app's labels for chapters and series, and states. */

import * as api from './api.js';

export const esc = (value) => String(value == null ? '' : value)
    .replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

const PATHS = {
    back: 'M15.41 7.41 14 6l-6 6 6 6 1.41-1.41L10.83 12z',
    close: 'M19 6.41 17.59 5 12 10.59 6.41 5 5 6.41 10.59 12 5 17.59 6.41 19 12 13.41 17.59 19 19 17.59 13.41 12z',
    list: 'M3 13h2v-2H3v2zm0 4h2v-2H3v2zm0-8h2V7H3v2zm4 4h14v-2H7v2zm0 4h14v-2H7v2zM7 7v2h14V7H7z',
    read: 'M21 5c-1.11-.35-2.33-.5-3.5-.5-1.95 0-4.05.4-5.5 1.5-1.45-1.1-3.55-1.5-5.5-1.5S2.45 4.9 1 6v14.65c0 .25.25.5.5.5.1 0 .15-.05.25-.05C3.1 20.45 5.05 20 6.5 20c1.95 0 4.05.4 5.5 1.5 1.35-.85 3.8-1.5 5.5-1.5 1.65 0 3.35.3 4.75 1.05.1.05.15.05.25.05.25 0 .5-.25.5-.5V6c-.6-.45-1.25-.75-2-1zm0 13.5c-1.1-.35-2.3-.5-3.5-.5-1.7 0-4.15.65-5.5 1.5V8c1.35-.85 3.8-1.5 5.5-1.5 1.2 0 2.4.15 3.5.5v11.5z',
    sparkle: 'M19 9l1.25-2.75L23 5l-2.75-1.25L19 1l-1.25 2.75L15 5l2.75 1.25L19 9zm-7.5.5L9 4 6.5 9.5 1 12l5.5 2.5L9 20l2.5-5.5L17 12l-5.5-2.5zM19 15l-1.25 2.75L15 19l2.75 1.25L19 23l1.25-2.75L23 19l-2.75-1.25L19 15z',
    home: 'M10 20v-6h4v6h5v-8h3L12 3 2 12h3v8z',
    error: 'M11 15h2v2h-2zm0-8h2v6h-2zm.99-5C6.47 2 2 6.48 2 12s4.47 10 9.99 10C17.52 22 22 17.52 22 12S17.52 2 11.99 2zM12 20c-4.42 0-8-3.58-8-8s3.58-8 8-8 8 3.58 8 8-3.58 8-8 8z',
    down: 'M7.41 8.59 12 13.17l4.59-4.58L18 10l-6 6-6-6 1.41-1.41z',
    fullscreen: 'M7 14H5v5h5v-2H7v-3zm-2-4h2V7h3V5H5v5zm12 7h-3v2h5v-5h-2v3zM14 5v2h3v3h2V5h-5z',
    fullscreenExit: 'M5 16h3v3h2v-5H5v2zm3-8H5v2h5V5H8v3zm6 11h2v-3h3v-2h-5v5zm2-11V5h-2v5h5V8h-3z',
};

export const icon = (name) => `<svg viewBox="0 0 24 24" aria-hidden="true"><path d="${PATHS[name]}"/></svg>`;

/** The full screen button; the page shows it, and keeps its state, where full screen is possible. */
export const fullscreenButton = () => '<button class="icon-button" type="button" data-action="fullscreen" hidden></button>';

export const plural = (n, one, many) => `${n} ${n === 1 ? one : many}`;

/** "Chapter 53", as the app names chapters; the title only for a chapter with no number. */
export const chapterName = (chapter) => (chapter && chapter.number != null ? `Chapter ${chapter.number}` : (chapter && chapter.title) || 'Chapter');

/** "Chapter 31", "Chapters 53, 54" or "Chapters 88–90" for a list of chapter numbers. */
export function chapterList(numbers) {
    if (numbers.length === 1) return `Chapter ${numbers[0]}`;
    if (numbers.length <= 3) return `Chapters ${numbers.join(', ')}`;
    return `Chapters ${numbers[0]}–${numbers[numbers.length - 1]}`;
}

/** When the user last read the series: the latest of its chapters. */
export function lastReadAt(series) {
    let latest = null;
    for (const chapter of series.chapters || []) {
        if (chapter.lastReadAt && (!latest || chapter.lastReadAt > latest)) latest = chapter.lastReadAt;
    }
    return latest;
}

/** Unread chapters added since the series was last read, as the library's <new> counts them. */
export function newChapters(series) {
    const since = lastReadAt(series);
    return since ? series.chapters.filter((chapter) => !chapter.read && chapter.addedAt > since) : [];
}

/** read, new, progress or unread: the app's order of precedence. */
export function chapterStatus(chapter, fresh, nextId) {
    if (chapter.read) return 'read';
    if (fresh && fresh.has(chapter.id)) return 'new';
    if (chapter.page > 0 || chapter.lastReadAt || chapter.id === nextId) return 'progress';
    return 'unread';
}

function pagesLeft(chapter) {
    if (!chapter.pages) return null;
    const left = chapter.pages - chapter.page;
    return left <= 0 ? 'Read' : plural(left, 'page left', 'pages left');
}

/** The row's second line: "63 pages · New", "63 pages · 12 pages left", "63 pages · Read". */
export function chapterSub(chapter, status, current) {
    const parts = [];
    if (chapter.pages) parts.push(esc(plural(chapter.pages, 'page', 'pages')));
    if (current) parts.push(`<span class="reading">Reading · page ${current.page + 1} of ${current.pages}</span>`);
    else if (status === 'read') parts.push('Read');
    else if (status === 'new') parts.push('<span class="new">New</span>');
    else if (status === 'progress') parts.push(chapter.page > 0 ? esc(pagesLeft(chapter) || `Page ${chapter.page + 1}`) : 'Next up');
    return parts.join(' · ');
}

/** A chapter row: the series cover on a blurred bed, the chapter's name and state, and a bar while in progress. */
export function unitRow(series, chapter, status, options) {
    const cover = api.coverUrl(series.cover, 80);
    const images = cover ? `<img class="blur" src="${esc(cover)}" alt="" loading="lazy"><img class="inset" src="${esc(cover)}" alt="" loading="lazy">` : '';
    const fraction = status === 'progress' && chapter.pages ? chapter.page / chapter.pages : 0;
    const bar = fraction > 0 && fraction < 1 ? `<div class="progress"><i style="width:${(fraction * 100).toFixed(1)}%"></i></div>` : '';
    const current = options && options.current;
    return `<li><a class="unit${current ? ' current' : ''}" href="${esc(options.href)}" data-chapter="${esc(chapter.id)}">
        <div class="thumb">${images}${bar}</div>
        <div class="unit-text"><div class="unit-title">${esc(chapterName(chapter))}</div>
        <div class="unit-sub num">${chapterSub(chapter, status, current)}</div></div></a></li>`;
}

export const seriesHref = (seriesId) => `#/series/${encodeURIComponent(seriesId)}`;
export const chapterHref = (seriesId, chapterId, page) =>
    `${seriesHref(seriesId)}/chapter/${encodeURIComponent(chapterId)}${page != null ? `?page=${page}` : ''}`;

/** A full-page state: an icon, a title, a message and buttons, each with a data-action for the caller. */
export function stateView(title, message, actions) {
    const buttons = (actions || []).map((action) =>
        `<button class="button small${action.primary ? ' primary' : ''}" type="button" data-action="${esc(action.id)}">${esc(action.label)}</button>`).join('');
    return `<div class="state" role="alert">${icon('error')}<h2>${esc(title)}</h2><p>${esc(message)}</p>
        <div class="actions">${buttons}</div></div>`;
}

/** The state for a failed load; a missing session goes to Jellyfin web's sign-in instead. */
export function errorState(error, notFound) {
    if (error instanceof api.SignInNeeded) {
        if (api.mayGoToSignIn()) {
            api.signIn();
            return stateView('Signing in', 'Taking you to Jellyfin to sign in.', []);
        }
        return stateView('Sign in to Jellyfin', "This page reads with your Jellyfin sign-in, and it couldn't find one. Sign in on Jellyfin, then come back.",
            [{ id: 'sign-in', label: 'Sign in', primary: true }]);
    }
    // 400 is a malformed id in a typed or truncated link: missing, as far as the reader can tell.
    if (error instanceof api.HttpError && (error.status === 404 || error.status === 400)) {
        return stateView(notFound[0], notFound[1], [{ id: 'library', label: 'Back to Library' }]);
    }
    if (error instanceof api.HttpError) {
        return stateView('Couldn\'t load this right now', `The server answered ${error.status}.`, [{ id: 'retry', label: 'Retry', primary: true }]);
    }
    return stateView('Your server isn\'t answering', 'Check your connection and try again in a moment.',
        [{ id: 'retry', label: 'Retry', primary: true }]);
}

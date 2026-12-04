/*
 * The page's link to its Jellyfin server: the signed-in session it borrows from Jellyfin web, the plugin's manhwa
 * api 2 (docs/api.md), Jellyfin's user data for progress, and Jellyfin's images for covers.
 */

/** The server's root: the page is served at <root>adafin/web/manhwa/, below any base URL Jellyfin has. */
export const serverRoot = new URL('../../../', location.href);
export const webRoot = new URL('web/', serverRoot);

/** Inside the hook's panel in Jellyfin's apps, rather than a tab of its own. */
export const embedded = window.parent !== window;

const TICKS_PER_PAGE = 10000;
const CREDENTIALS = 'jellyfin_credentials';
const RETURN_KEY = 'adafin-web-return';
const NATIVE_KEY = 'adafin-web-native';
// Set while an automatic trip to Jellyfin web's sign-in is under way; cleared by the first call that works.
const SIGN_IN_KEY = 'adafin-web-sign-in';

export class HttpError extends Error {
    constructor(status, path) {
        super(`HTTP ${status} for ${path}`);
        this.status = status;
    }
}

/** No usable Jellyfin session in this browser: the user signs in on Jellyfin web first. */
export class SignInNeeded extends Error {
    constructor() {
        super('Not signed in to Jellyfin');
    }
}

let session;
let signInPending = true;

/**
 * Jellyfin web's session for this server, from the credentials it keeps in this origin's local storage: the server
 * whose id this server reports. Only when the server cannot be asked is the only stored server taken instead; a
 * stored server with another id is never sent this one's requests. Null when none is signed in.
 */
async function findSession() {
    let stored;
    try {
        stored = JSON.parse(localStorage.getItem(CREDENTIALS) || '{}');
    } catch (error) {
        stored = {};
    }
    const servers = (Array.isArray(stored.Servers) ? stored.Servers : [])
        .filter((server) => server && server.AccessToken && server.UserId);
    if (servers.length === 0) return null;
    let id = null;
    try {
        const response = await fetch(new URL('System/Info/Public', serverRoot), { cache: 'no-cache' });
        if (response.ok) id = (await response.json()).Id;
    } catch (error) {
        // Unknown: fall back to the only server, if there is one.
    }
    const server = id ? servers.find((candidate) => candidate.Id === id) : servers.length === 1 ? servers[0] : null;
    return server ? { token: server.AccessToken, userId: server.UserId, serverId: server.Id || id } : null;
}

export async function signedIn() {
    if (session === undefined) session = await findSession();
    return session;
}

/**
 * Whether the page may go to Jellyfin web's sign-in by itself: once per browser session until a call works, so a
 * session Jellyfin web has but the page cannot use (or a hook that cannot bring the browser back) stops at a message
 * instead of going round.
 */
export function mayGoToSignIn() {
    try {
        return sessionStorage.getItem(SIGN_IN_KEY) !== '1';
    } catch (error) {
        return false;
    }
}

/**
 * Off to Jellyfin web to sign in. The hook brings the browser back here afterwards; without it, Jellyfin web's
 * home is where it stays.
 */
export function signIn() {
    try {
        sessionStorage.setItem(RETURN_KEY, location.href);
        sessionStorage.setItem(SIGN_IN_KEY, '1');
    } catch (error) {
        // Private mode: no way back, but signing in still works.
    }
    (embedded ? window.top : window).location.assign(webRoot.href);
}

export async function request(path, init) {
    const current = await signedIn();
    if (!current) throw new SignInNeeded();
    const options = Object.assign({}, init);
    // The token alone: Jellyfin then takes the client and device from the session it belongs to, Jellyfin web's.
    options.headers = Object.assign({ Authorization: `MediaBrowser Token="${current.token}"` }, options.headers);
    const response = await fetch(new URL(path, serverRoot), options);
    if (response.status === 401) {
        session = null;
        throw new SignInNeeded();
    }
    if (!response.ok) throw new HttpError(response.status, path);
    if (signInPending) {
        signInPending = false;
        try {
            sessionStorage.removeItem(SIGN_IN_KEY);
        } catch (error) {
            // Nothing to clear.
        }
    }
    return response;
}

export const getJson = async (path, signal) => (await request(path, { signal, cache: 'no-cache' })).json();

export const library = (signal) => getJson('adafin/v1/manhwa/library', signal);
export const series = (id, signal) => getJson(`adafin/v1/manhwa/series/${encodeURIComponent(id)}`, signal);
export const pages = (chapterId, signal) => getJson(`adafin/v1/manhwa/chapters/${encodeURIComponent(chapterId)}/pages`, signal);

export async function tile(chapterId, n, version, signal) {
    const path = `adafin/v1/manhwa/chapters/${encodeURIComponent(chapterId)}/tiles/${n}?v=${encodeURIComponent(version)}`;
    return (await request(path, { signal })).blob();
}

/**
 * Progress, as Jellyfin keeps it for its own reader: the 0-based page as ticks, and when it was read. keepalive lets
 * the write finish while the page goes away.
 */
export function saveProgress(chapterId, data, keepalive) {
    return request(`UserItems/${encodeURIComponent(chapterId)}/UserData`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(Object.assign({ LastPlayedDate: new Date().toISOString() }, data)),
        keepalive: !!keepalive,
    });
}

export const savePage = (chapterId, page, keepalive) =>
    saveProgress(chapterId, { PlaybackPositionTicks: page * TICKS_PER_PAGE }, keepalive);

/** Finished: played, and back to its first page, so reading it again starts there. */
export const markRead = (chapterId) => saveProgress(chapterId, { Played: true, PlaybackPositionTicks: 0 }, false);

/** A cover from Jellyfin's image route (anonymous, like Jellyfin web's own), sized for <width> CSS pixels. */
export function coverUrl(cover, width) {
    if (!cover || !cover.itemId) return null;
    const scale = Math.min(window.devicePixelRatio || 1, 2);
    const url = new URL(`Items/${encodeURIComponent(cover.itemId)}/Images/Primary`, serverRoot);
    if (cover.tag) url.searchParams.set('tag', cover.tag);
    url.searchParams.set('fillWidth', String(Math.round(width * scale)));
    url.searchParams.set('quality', '90');
    return url.href;
}

/**
 * Jellyfin web's own view of an item, for when the page cannot show it. The hook leaves the item to Jellyfin web
 * for the rest of this browser session, so it does not send it straight back.
 */
export function openInJellyfin(itemIds, chapterId) {
    try {
        const known = JSON.parse(sessionStorage.getItem(NATIVE_KEY) || '[]');
        const ids = known.concat(itemIds.filter((id) => id && !known.includes(id))).slice(-50);
        sessionStorage.setItem(NATIVE_KEY, JSON.stringify(ids));
    } catch (error) {
        // Without storage the hook may send it back; Jellyfin web's hook setting is the way out then.
    }
    const target = new URL(webRoot);
    target.hash = `#/details?id=${encodeURIComponent(chapterId)}${session && session.serverId ? `&serverId=${encodeURIComponent(session.serverId)}` : ''}`;
    (embedded ? window.top : window).location.assign(target.href);
}

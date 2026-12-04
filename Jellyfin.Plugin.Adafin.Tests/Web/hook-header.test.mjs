// The hook's Manhwa button in Jellyfin web's header: who gets it, where it goes, and how a failed check is retried.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(new URL('../../Jellyfin.Plugin.Adafin/Web/Assets/hook.js', import.meta.url), 'utf8');
const settle = () => new Promise((resolve) => setImmediate(resolve));

/** A fake element: enough DOM for the hook's header button. */
function element(tag, props = {}) {
    const el = {
        tagName: tag.toUpperCase(), children: [], dataset: {}, attributes: {}, parentElement: null, className: '', ...props,
        setAttribute(name, value) { this.attributes[name] = value; },
        getAttribute(name) { return this.attributes[name] ?? null; },
        addEventListener(type, listener) { this.listener = listener; },
        getClientRects() { return this.parentElement || this.root ? [{}] : []; },
        getBoundingClientRect() { return { width: this.parentElement || this.root ? 48 : 0 }; },
        insertBefore(child, before) {
            const at = before ? this.children.indexOf(before) : -1;
            this.children.splice(at < 0 ? this.children.length : at, 0, child);
            child.parentElement = this;
        },
        remove() {
            if (!this.parentElement) return;
            this.parentElement.children.splice(this.parentElement.children.indexOf(this), 1);
            this.parentElement = null;
        },
        querySelector() { return null; },
    };
    return el;
}

/**
 * Jellyfin web's app bar, signed in as u1, with the hook loaded. <views> answers the hook's UserViews calls in turn
 * (an Error fails one). Returns the bar, a clock to move and a tick that runs the hook's address check.
 */
function jellyfinWeb(views) {
    const bar = element('div', { root: true });
    const search = element('a', { className: 'MuiIconButton-root css-search' });
    bar.insertBefore(search, null);
    let now = 0;
    const listeners = {};
    const calls = [];
    const window = {
        addEventListener(type, listener) { (listeners[type] ||= []).push(listener); },
        ApiClient: {
            accessToken: () => 'token',
            getCurrentUserId: () => 'u1',
            getUrl: (path) => `https://jellyfin.example/${path}`,
            setRequestHeaders(headers) { headers['X-Emby-Token'] = 'token'; },
        },
    };
    const document = {
        currentScript: { src: 'https://jellyfin.example/adafin/web/hook.js' },
        getElementById: (id) => bar.children.find((child) => child.id === id) ?? null,
        querySelector: (selector) => (selector === 'header a[href="#/search"]' ? search : null),
        querySelectorAll: () => [],
        createElement: (tag) => element(tag),
        addEventListener() {},
        head: element('head'),
    };
    const answer = (body) => ({ ok: true, status: 200, json: async () => body });
    const fetch = async (url) => {
        calls.push(url);
        if (url.includes('/web/locate/')) return answer({ view: 'library' });
        const next = views.length > 1 ? views.shift() : views[0];
        if (next instanceof Error) throw next;
        return answer({ Items: next });
    };
    class FakeDate extends Date {
        static now() { return now; }
    }
    const context = {
        window, document, fetch, URL, Date: FakeDate, console: { info() {}, warn() {}, error() {} },
        location: { href: 'https://jellyfin.example/web/#/home', hash: '#/home', origin: 'https://jellyfin.example' },
        history: { state: null, length: 1 }, sessionStorage: new Map(), localStorage: new Map(),
        performance: { getEntriesByType: () => [] },
        setInterval() {}, setTimeout() {}, clearTimeout() {},
    };
    context.sessionStorage.getItem = (key) => context.sessionStorage.get(key) ?? null;
    context.sessionStorage.setItem = (key, value) => context.sessionStorage.set(key, value);
    context.sessionStorage.removeItem = (key) => context.sessionStorage.delete(key);
    Object.assign(window, context, { window });
    vm.runInNewContext(source, window);
    const tick = async () => {
        for (const listener of listeners.hashchange) listener();
        await settle();
        await settle();
    };
    const button = () => bar.children.find((child) => child.id === 'adafinWebHeaderButton');
    const viewCalls = () => calls.filter((url) => url.includes('UserViews')).length;
    return { bar, button, tick, viewCalls, advance: (ms) => { now += ms; } };
}

const books = [{ Id: 'manhwa', CollectionType: 'books' }];

test('a user with a hook library gets the button before Search, styled as the app bar', async () => {
    const web = jellyfinWeb([books]);
    await web.tick();
    await web.tick();
    const button = web.button();
    assert.ok(button);
    assert.equal(button.className, 'MuiIconButton-root css-search');
    assert.equal(button.getAttribute('aria-label'), 'Manhwa');
    assert.deepEqual(web.bar.children.map((child) => child.id || 'search'), ['adafinWebHeaderButton', 'search']);
    assert.equal(web.viewCalls(), 1, 'asked once per user');
    await web.tick();
    assert.equal(web.viewCalls(), 1);
});

test('a failed check is tried again, spaced out, until it works', async () => {
    const web = jellyfinWeb([new Error('restarting'), new Error('restarting'), books]);
    await web.tick();
    assert.equal(web.viewCalls(), 1);
    assert.equal(web.button(), undefined);
    await web.tick();
    assert.equal(web.viewCalls(), 1, 'not before the wait');
    web.advance(5000);
    await web.tick();
    assert.equal(web.viewCalls(), 2);
    web.advance(5000);
    await web.tick();
    assert.equal(web.viewCalls(), 2, 'the second wait is longer');
    web.advance(5000);
    await web.tick();
    await web.tick();
    assert.equal(web.viewCalls(), 3);
    assert.ok(web.button());
});

test('retries stop after six checks; no hook library means no button', async () => {
    const web = jellyfinWeb([new Error('down')]);
    for (let i = 0; i < 20; i++) {
        web.advance(60_000);
        await web.tick();
    }
    assert.equal(web.viewCalls(), 6);
    assert.equal(web.button(), undefined);

    const none = jellyfinWeb([[{ Id: 'movies', CollectionType: 'movies' }]]);
    await none.tick();
    await none.tick();
    assert.equal(none.button(), undefined);
});

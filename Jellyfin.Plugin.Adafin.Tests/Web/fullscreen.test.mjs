// The manhwa page's full screen: which kind it uses where, and how Back, the button and leaving end it.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { Fullscreen, ROTATION_HINT, appFullscreen, browserFullscreen, jellyfinApp } from '../../Jellyfin.Plugin.Adafin/Web/Assets/manhwa/fullscreen.js';

const settle = () => new Promise((resolve) => setImmediate(resolve));

/**
 * The iPhone app (jellyfin-expo 1.8): its NativeShell's full screen methods and postExpoEvent, as it injects them,
 * and its onMessage's reading of what arrives. Returns the window and the events the app saw.
 */
function iphoneApp() {
    const events = [];
    const win = {
        ReactNativeWebView: {
            postMessage(data) {
                const { event } = JSON.parse(data); // NativeShellWebView.onMessage
                events.push(event);
            },
        },
    };
    function postExpoEvent(event, data) {
        win.ReactNativeWebView.postMessage(JSON.stringify({ event: event, data: data }));
    }
    win.NativeShell = {
        enableFullscreen: function () {
            postExpoEvent('enableFullscreen');
        },
        disableFullscreen: function () {
            postExpoEvent('disableFullscreen');
        },
    };
    win.parent = win;
    win.location = { href: 'https://jellyfin.example/web/', origin: 'https://jellyfin.example' };
    return { win, events };
}

/** The page in the hook's panel, a same-origin frame of <top>; returns it and what it posts to the hook. */
function panelFrame(top) {
    const posted = [];
    top.postMessage = (data, origin) => posted.push({ data, origin });
    const frame = { parent: top, location: { href: 'https://jellyfin.example/adafin/web/manhwa/', origin: 'https://jellyfin.example' } };
    return { frame, posted };
}

/** A browser's session history for one document: popstate comes a moment after back() and go(), as in browsers. */
function browserHistory(hash) {
    const entries = [{ state: null, hash }];
    let index = 0;
    let onPop = () => {};
    const location = { get hash() { return entries[index].hash; } };
    const history = {
        get state() { return entries[index].state; },
        get length() { return entries.length; },
        pushState(state, title, url) {
            entries.splice(index + 1, entries.length, { state: structuredClone(state), hash: url ?? entries[index].hash });
            index++;
        },
        replaceState(state, title, url) {
            entries[index] = { state: structuredClone(state), hash: url ?? entries[index].hash };
        },
        go(delta) {
            const target = Math.max(0, Math.min(entries.length - 1, index + delta));
            if (target === index) return;
            setImmediate(() => {
                index = target;
                onPop();
            });
        },
        back() {
            this.go(-1);
        },
    };
    return { history, location, entries, listen: (listener) => { onPop = listener; }, at: () => index };
}

/**
 * The page's own use of history, as app.js has it: entries carry a depth, a view renders on popstate unless full
 * screen took the step, and "up" passes over full screen's entry.
 */
function page(hash, app) {
    const h = browserHistory(hash);
    h.history.replaceState({ depth: 0 }, '');
    const fullscreen = new Fullscreen({ app, history: h.history, location: h.location });
    const renders = [];
    let shown = hash;
    const render = () => {
        shown = h.location.hash;
        renders.push(shown);
    };
    h.listen(() => {
        if (!fullscreen.onPopState(shown)) render();
    });
    const nav = {
        go(next) {
            h.history.pushState({ depth: (h.history.state.depth || 0) + 1 }, '', next);
            render();
        },
        up() {
            const over = fullscreen.over();
            if ((h.history.state.depth || 0) - over > 0) {
                fullscreen.passing();
                h.history.go(-(1 + over));
            }
        },
        replace(next) {
            h.history.replaceState(h.history.state, '', next);
            shown = next;
        },
    };
    return { ...h, fullscreen, renders, nav, shown: () => shown };
}

function appCalls() {
    const calls = [];
    const app = (on) => calls.push(on);
    return { app, calls };
}

test('in the iPhone app the page posts the events the app reads, as its NativeShell does', () => {
    const { win, events } = iphoneApp();
    const set = appFullscreen(win);
    set(true);
    set(false);
    assert.deepEqual(events, ['enableFullscreen', 'disableFullscreen']);

    // Jellyfin web without NativeShell but with the app's bridge: the same message, written out.
    const sent = [];
    const bare = { ReactNativeWebView: { postMessage: (data) => sent.push(data) }, location: {} };
    bare.parent = bare;
    appFullscreen(bare)(true);
    assert.deepEqual(sent, ['{"event":"enableFullscreen"}']);
    assert.deepEqual(sent.map((data) => JSON.parse(data)), [JSON.parse(JSON.stringify({ event: 'enableFullscreen', data: undefined }))]);
});

test("in the hook's panel the page asks the hook, which owns the app's full screen", () => {
    const { win, events } = iphoneApp();
    const { frame, posted } = panelFrame(win);
    const set = appFullscreen(frame);
    set(true);
    assert.deepEqual(events, [], 'not the app directly: the hook ends it with the panel');
    assert.deepEqual(posted, [{ data: { type: 'adafin-web', action: 'fullscreen', on: true }, origin: 'https://jellyfin.example' }]);
});

test("no app full screen in a browser, nor through a parent of another origin", () => {
    const tab = { location: {} };
    tab.parent = tab;
    assert.equal(appFullscreen(tab), null);
    const foreign = { get location() { throw new Error('cross-origin'); }, NativeShell: iphoneApp().win.NativeShell };
    assert.equal(appFullscreen({ parent: foreign, location: {} }), null);
});

test('the Fullscreen API where it is allowed, WebKit-prefixed or not; none where it is not', () => {
    const calls = [];
    const root = { webkitRequestFullscreen() { calls.push('request'); } };
    const doc = {
        documentElement: root,
        webkitFullscreenEnabled: true,
        webkitFullscreenElement: null,
        webkitExitFullscreen() { calls.push('exit'); },
        addEventListener() {},
    };
    const api = browserFullscreen(doc);
    api.enter();
    api.exit();
    assert.deepEqual(calls, ['request', 'exit']);
    // A frame without allow="fullscreen", or Safari on iPhone: not enabled, so no button.
    assert.equal(browserFullscreen({ documentElement: { requestFullscreen() {} }, fullscreenEnabled: false, exitFullscreen() {} }), null);
    assert.equal(new Fullscreen({ history: browserHistory('#/').history }).available, false);
});

test("Back ends the app's full screen first, in place; the next Back leaves the view", async () => {
    const { app, calls } = appCalls();
    const p = page('#/series/s/chapter/c4', app);
    p.fullscreen.enter();
    assert.equal(p.fullscreen.active, true);
    assert.deepEqual(calls, [true]);
    assert.equal(p.history.state.fullscreen, true);
    assert.equal(p.history.state.depth, 1, 'leaving the page counts its entry');

    p.nav.replace('#/series/s/chapter/c5'); // the next chapter, read in full screen
    p.history.back();
    await settle();
    assert.equal(p.fullscreen.active, false);
    assert.deepEqual(calls, [true, false]);
    assert.deepEqual(p.renders, [], 'the reader stays as it is');
    assert.equal(p.location.hash, '#/series/s/chapter/c5', 'and keeps the chapter read in full screen');
});

test('the button ends full screen the same way: off its entry, the view kept', async () => {
    const { app, calls } = appCalls();
    const p = page('#/', app);
    p.fullscreen.enter();
    p.fullscreen.exit();
    assert.deepEqual(calls, [true, false]);
    await settle();
    assert.equal(p.at(), 0);
    assert.equal(p.history.state.fullscreen, undefined);
    assert.deepEqual(p.renders, []);
    // Full screen again works as before.
    p.fullscreen.enter();
    assert.equal(p.at(), 1);
    assert.deepEqual(calls, [true, false, true]);
});

test('full screen stays across views, and ends when Back passes the view it started on', async () => {
    const { app, calls } = appCalls();
    const p = page('#/', app);
    p.fullscreen.enter();
    p.nav.go('#/series/s');
    p.nav.go('#/series/s/chapter/c1');
    p.history.back();
    await settle();
    p.history.back();
    await settle();
    assert.equal(p.fullscreen.active, true, 'still in full screen on the library it started on');
    assert.deepEqual(p.renders, ['#/series/s', '#/series/s/chapter/c1', '#/series/s', '#/']);
    p.history.back();
    await settle();
    assert.equal(p.fullscreen.active, false);
    assert.deepEqual(calls, [true, false]);
    assert.equal(p.renders.length, 4, 'that last Back only ended full screen');
});

test("the reader's Back to the series passes full screen's entry: one press, full screen ends, the series shows", async () => {
    const { app, calls } = appCalls();
    const p = page('#/series/s', app);
    p.nav.go('#/series/s/chapter/c1');
    p.fullscreen.enter();
    p.nav.up();
    await settle();
    assert.equal(p.location.hash, '#/series/s');
    assert.deepEqual(p.renders, ['#/series/s/chapter/c1', '#/series/s']);
    assert.equal(p.fullscreen.active, false);
    assert.deepEqual(calls, [true, false]);
});

test("the page going ends the app's full screen; the browser's own is left to the browser", () => {
    const { app, calls } = appCalls();
    const p = page('#/', app);
    p.fullscreen.enter();
    p.fullscreen.dispose();
    assert.deepEqual(calls, [true, false]);
    p.fullscreen.dispose();
    assert.deepEqual(calls, [true, false], 'once');

    let element = null;
    const changes = [];
    const browser = {
        active: () => element !== null,
        enter: () => { element = 'html'; },
        exit: () => { element = null; },
        watch: (listener) => changes.push(listener),
    };
    const h = browserHistory('#/');
    const fullscreen = new Fullscreen({ browser, history: h.history, location: h.location });
    assert.equal(fullscreen.mode, 'browser');
    return fullscreen.enter().then(() => {
        assert.equal(fullscreen.active, true);
        assert.equal(h.entries.length, 1, 'no entry: the browser ends its full screen on Back or Escape');
        fullscreen.dispose();
        assert.equal(fullscreen.active, true);
    });
});

test("in the apps the app's full screen is used even where the Fullscreen API exists", () => {
    const browser = { active: () => false, enter() {}, exit() {}, watch() {} };
    const fullscreen = new Fullscreen({ app: () => {}, browser, history: browserHistory('#/').history });
    assert.equal(fullscreen.mode, 'app');
});

/** The Android app (jellyfin-android 2.7): its NativeShell over the NativeInterface bridge. */
function androidApp() {
    const calls = [];
    const win = {
        NativeInterface: { enableFullscreen: () => calls.push('enable'), disableFullscreen: () => calls.push('disable') },
        location: { href: 'https://jellyfin.example/web/', origin: 'https://jellyfin.example' },
    };
    win.NativeShell = { enableFullscreen: () => win.NativeInterface.enableFullscreen(), disableFullscreen: () => win.NativeInterface.disableFullscreen() };
    win.parent = win;
    return { win, calls };
}

test("which app the page runs in, directly or in the hook's panel", () => {
    assert.equal(jellyfinApp(iphoneApp().win), 'iphone');
    assert.equal(jellyfinApp(androidApp().win), 'android');
    assert.equal(jellyfinApp(panelFrame(androidApp().win).frame), 'android');
    assert.equal(jellyfinApp(panelFrame(iphoneApp().win).frame), 'iphone');
    const tab = { location: {} };
    tab.parent = tab;
    assert.equal(jellyfinApp(tab), null);
    assert.equal(jellyfinApp({ parent: { get location() { throw new Error('cross-origin'); } }, location: {} }), null);
});

test('no full screen button in the Android app, which would only turn the strip sideways', () => {
    const { win, calls } = androidApp();
    const browser = { active: () => false, enter() {}, exit() {}, watch() {} };
    const fullscreen = new Fullscreen({ app: appFullscreen(win), browser, platform: 'android', history: browserHistory('#/').history });
    assert.equal(fullscreen.available, false);
    fullscreen.enter();
    assert.deepEqual(calls, []);
});

test('the first full screen in the iPhone app says how to keep portrait, once', () => {
    const stored = new Map();
    const storage = { getItem: (key) => stored.get(key) ?? null, setItem: (key, value) => stored.set(key, value) };
    const hints = [];
    const open = () => {
        const { app } = appCalls();
        return new Fullscreen({ app, platform: 'iphone', storage, hint: (text) => hints.push(text), history: browserHistory('#/').history });
    };
    const first = open();
    first.enter();
    first.exit();
    first.enter();
    open().enter(); // another page load
    assert.deepEqual(hints, [ROTATION_HINT]);
    assert.match(ROTATION_HINT, /Rotation Lock/);

    // Not in browsers, nor where full screen keeps its orientation.
    const elsewhere = [];
    const browser = { active: () => false, enter() {}, exit() {}, watch() {} };
    new Fullscreen({ browser, storage: null, hint: (text) => elsewhere.push(text), history: browserHistory('#/').history }).enter();
    assert.deepEqual(elsewhere, []);
});

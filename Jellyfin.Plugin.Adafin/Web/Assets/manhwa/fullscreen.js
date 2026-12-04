/*
 * Full screen, the best way the place the page runs in offers:
 *
 * - In Jellyfin's apps, the app's own full screen (NativeShell.enableFullscreen, which Jellyfin web uses for video):
 *   the iPhone app hides its tab bar and status bar, the Android app the system bars. Both apps may turn the screen
 *   sideways for it (Android always; iPhone while its Rotation Lock setting is on). In the hook's panel the call goes
 *   through the hook, which also ends it when the panel closes, so an app is never left without its bars. The app
 *   says nothing back, so the page keeps the state, and an entry in history: Back ends full screen first.
 * - Elsewhere, the Fullscreen API (with WebKit's prefixed one); the browser ends it on Escape or Back.
 * - Neither (Safari on iPhone, which allows only video full screen): no button.
 */

/** The app's full screen, or null: a function that turns it on or off. */
export function appFullscreen(win = window) {
    const embedded = win.parent !== win;
    let host = win;
    if (embedded) {
        try {
            host = win.parent;
            void host.location.href; // same origin, or this throws
        } catch (error) {
            return null;
        }
    }
    let shell;
    let bridge;
    try {
        shell = host.NativeShell;
        bridge = host.ReactNativeWebView;
    } catch (error) {
        return null;
    }
    const has = shell && typeof shell.enableFullscreen === 'function' && typeof shell.disableFullscreen === 'function';
    // The iPhone app's NativeShell posts exactly this; it is used as is should a page come without NativeShell.
    const posts = !has && bridge && typeof bridge.postMessage === 'function';
    if (!has && !posts) return null;
    if (embedded) {
        // The hook calls the app, and ends full screen with the panel.
        return (on) => win.parent.postMessage({ type: 'adafin-web', action: 'fullscreen', on }, win.location.origin);
    }
    return (on) => {
        const method = on ? 'enableFullscreen' : 'disableFullscreen';
        if (has) shell[method]();
        else bridge.postMessage(JSON.stringify({ event: method }));
    };
}

/** The Fullscreen API on <doc>, or null where it is missing or not allowed (a frame without allow="fullscreen"). */
export function browserFullscreen(doc = document) {
    const root = doc.documentElement;
    const enabled = doc.fullscreenEnabled || doc.webkitFullscreenEnabled;
    const request = root && (root.requestFullscreen || root.webkitRequestFullscreen);
    const exit = doc.exitFullscreen || doc.webkitExitFullscreen;
    if (!enabled || typeof request !== 'function' || typeof exit !== 'function') return null;
    return {
        active: () => !!(doc.fullscreenElement || doc.webkitFullscreenElement),
        enter: () => request.call(root, { navigationUI: 'hide' }),
        exit: () => exit.call(doc),
        watch(listener) {
            doc.addEventListener('fullscreenchange', listener);
            doc.addEventListener('webkitfullscreenchange', listener);
        },
    };
}

export class Fullscreen {
    /**
     * <app>: from appFullscreen; <browser>: from browserFullscreen; <history> and <location> are the page's. The app's
     * full screen wins where there is one: in the apps the Fullscreen API, if present at all, does not hide the app.
     */
    constructor({ app = null, browser = null, history = globalThis.history, location = globalThis.location } = {}) {
        this.app = app;
        this.browser = app ? null : browser;
        this.history = history;
        this.location = location;
        this.mode = app ? 'app' : browser ? 'browser' : null;
        this.on = false;
        // The depth of the entry full screen added: Back to an entry below it ends full screen.
        this.depth = 0;
        this.unwinding = false;
        this.leaving = false;
        this.listeners = new Set();
        if (this.browser) this.browser.watch(() => this.changed());
    }

    get available() {
        return this.mode !== null;
    }

    get active() {
        return this.mode === 'browser' ? this.browser.active() : this.on;
    }

    /** <listener>() after full screen starts or ends. */
    subscribe(listener) {
        this.listeners.add(listener);
        return () => this.listeners.delete(listener);
    }

    changed() {
        for (const listener of this.listeners) listener();
    }

    toggle() {
        return this.active ? this.exit() : this.enter();
    }

    enter() {
        if (this.active || !this.mode) return Promise.resolve();
        if (this.mode === 'browser') {
            return Promise.resolve().then(() => this.browser.enter()).catch(() => {});
        }
        this.app(true);
        this.on = true;
        const state = this.history.state || {};
        this.depth = (state.depth || 0) + 1;
        this.history.pushState(Object.assign({}, state, { depth: this.depth, fullscreen: true }), '');
        this.changed();
        return Promise.resolve();
    }

    /** Ends full screen; the page stays where it is. */
    exit() {
        if (!this.active) return Promise.resolve();
        if (this.mode === 'browser') {
            return Promise.resolve().then(() => this.browser.exit()).catch(() => {});
        }
        this.end();
        // Off the entry full screen added, when it is the one shown; the view is not rendered again.
        if (this.history.state && this.history.state.fullscreen) {
            this.unwinding = true;
            this.history.back();
        }
        return Promise.resolve();
    }

    end() {
        if (!this.on) return;
        this.on = false;
        this.app(false);
        this.changed();
    }

    /** How many entries full screen added at the top of history: 1 on its own entry, else 0. */
    over() {
        return this.history.state && this.history.state.fullscreen ? 1 : 0;
    }

    /** The page is about to go back past full screen's entry to the view below: full screen ends, the view renders. */
    passing() {
        if (this.on) this.leaving = true;
    }

    /**
     * Before the page renders a history step. <shown> is the address the page shows. True when the step only ended
     * full screen (Back, or exit() leaving its entry): the view stays, at its place; the entry it lands on takes
     * <shown>, so a chapter changed in full screen is kept.
     */
    onPopState(shown) {
        const inPlace = () => {
            if (this.location.hash !== shown) this.history.replaceState(this.history.state, '', shown);
            return true;
        };
        if (this.unwinding) {
            this.unwinding = false;
            return inPlace();
        }
        const depth = (this.history.state && this.history.state.depth) || 0;
        if (!this.on || depth >= this.depth) return false;
        // Below the entry full screen added: Back ended it.
        this.end();
        if (this.leaving) {
            this.leaving = false;
            return false;
        }
        return inPlace();
    }

    /** The page goes: the app's full screen ends with it. */
    dispose() {
        if (this.mode === 'app') this.end();
    }
}

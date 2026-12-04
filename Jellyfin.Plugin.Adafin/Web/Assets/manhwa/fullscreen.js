/*
 * Full screen, the best way the place the page runs in offers:
 *
 * - In Jellyfin's iPhone app, the app's own full screen (NativeShell.enableFullscreen, which Jellyfin web uses for
 *   video): it hides the tab bar and status bar. While the app's Rotation Lock setting is on (its default) it also
 *   turns the screen sideways, and no message of the app can keep portrait: the first full screen says how to keep
 *   it (once per browser). In the hook's panel the call goes through the hook, which also ends it when the panel
 *   closes, so the app is never left without its bars. The app says nothing back, so the page keeps the state, and
 *   an entry in history: Back ends full screen first.
 * - In Jellyfin's Android app, none: its full screen always forces landscape (a native setting the page can't
 *   override), only to hide the system bars, which a vertical strip is worse off for.
 * - Elsewhere, the Fullscreen API (with WebKit's prefixed one); the browser ends it on Escape or Back.
 * - Neither (Safari on iPhone, which allows only video full screen): no button.
 */

/** The window Jellyfin's app runs: <win>, or its parent for the hook's panel (same origin); null if foreign. */
function appHost(win) {
    if (win.parent === win) return win;
    try {
        void win.parent.location.href; // same origin, or this throws
        return win.parent;
    } catch (error) {
        return null;
    }
}

/** Which of Jellyfin's apps the page runs in: 'android' (NativeInterface), 'iphone' (its React Native bridge), or null. */
export function jellyfinApp(win = window) {
    const host = appHost(win);
    if (!host) return null;
    try {
        if (host.NativeInterface) return 'android';
        if (host.ReactNativeWebView || host.ExpoAppInfo) return 'iphone';
    } catch (error) {
        // A host that can't be read: no app.
    }
    return null;
}

/** The app's full screen, or null: a function that turns it on or off. */
export function appFullscreen(win = window) {
    const embedded = win.parent !== win;
    const host = appHost(win);
    if (!host) return null;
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

/** Said once, at the first full screen in the iPhone app. */
export const ROTATION_HINT = "For portrait reading, turn off Rotation Lock in the Jellyfin app's settings.";
const ROTATION_HINT_KEY = 'adafin-web-rotation-hint';

export class Fullscreen {
    /**
     * <app>: from appFullscreen; <browser>: from browserFullscreen; <platform>: from jellyfinApp; <history> and
     * <location> are the page's; <storage> remembers the hint was given; <hint>(text) shows it. The app's full screen
     * wins where there is one: in the apps the Fullscreen API, if present at all, does not hide the app. The Android
     * app gets none (see above).
     */
    constructor({
        app = null, browser = null, platform = null, history = globalThis.history, location = globalThis.location,
        storage = null, hint = null,
    } = {}) {
        if (platform === 'android') app = browser = null;
        this.app = app;
        this.browser = app ? null : browser;
        this.platform = platform;
        this.storage = storage;
        this.hint = hint;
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
        if (this.platform === 'iphone') this.hintOnce();
        return Promise.resolve();
    }

    /** The Rotation Lock hint, the first time only; where nothing can be remembered, every time is better than never. */
    hintOnce() {
        if (!this.hint) return;
        try {
            if (this.storage && this.storage.getItem(ROTATION_HINT_KEY)) return;
            if (this.storage) this.storage.setItem(ROTATION_HINT_KEY, '1');
        } catch (error) {
            // Private mode.
        }
        this.hint(ROTATION_HINT);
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

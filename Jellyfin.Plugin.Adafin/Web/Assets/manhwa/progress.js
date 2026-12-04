/*
 * The reader's progress rules, apart from the page so they can be tested on their own.
 *
 * - Opening a chapter saves the page it opens at; reading saves the page a moment after it changes, and at once when
 *   the page is hidden or the chapter is left.
 * - A chapter is read when its end is in view once the user has read on (scrolled down, a wheel or key down, or
 *   "Read Chapter N"): an end already in view on opening (a short chapter, a tall window) waits for that.
 * - Every write joins one chain, so writes reach the server in the order they were made: an older page never lands
 *   after a newer one, nor after the chapter's "read".
 * - A save carries the chapter and page it was made for, so a page is never written to another chapter.
 */

export class Progress {
    /**
     * <savePage>(chapterId, page, keepalive) and <markRead>(chapterId) return promises; <onFinish>(chapter) is told
     * when a chapter is read, <onError>(message, error) of failed writes. <timers> is for tests.
     */
    constructor({ savePage, markRead, delay = 1500, onFinish = () => {}, onError = () => {}, timers = globalThis }) {
        this.send = { savePage, markRead };
        this.onFinish = onFinish;
        this.delay = delay;
        this.onError = onError;
        this.timers = timers;
        this.tail = null;
        this.chapter = null;
        this.page = 0;
        this.pending = null;
        this.latest = null;
        this.timer = 0;
        this.finished = false;
        this.engaged = false;
        this.endInView = false;
    }

    /** Reading starts on <chapter> at <page>: opening counts as reading, so that page is saved. */
    open(chapter, page) {
        this.leave(false);
        this.chapter = chapter;
        this.page = page;
        this.pending = { chapter, page };
        return this.flush(false);
    }

    /** The open chapter is left (for another, or to close): its waiting page is written, and nothing after that. */
    leave(keepalive) {
        const written = this.flush(keepalive);
        this.chapter = null;
        this.finished = false;
        this.engaged = false;
        this.endInView = false;
        return written;
    }

    /** The user scrolled to <page> of the open chapter; <forward> when towards its end. */
    read(page, forward) {
        if (forward) this.engaged = true;
        if (this.chapter && !this.finished && page !== this.page) {
            this.page = page;
            this.pending = { chapter: this.chapter, page };
            this.timers.clearTimeout(this.timer);
            this.timer = this.timers.setTimeout(() => this.flush(false), this.delay);
        }
        this.check();
    }

    /** The user moved on without scrolling: a wheel, key or swipe down on a chapter that fits, or "next" at its end. */
    interact() {
        this.engaged = true;
        this.check();
    }

    /** Whether the end of the chapter is in view. */
    seeEnd(visible) {
        this.endInView = visible;
        this.check();
    }

    check() {
        if (this.engaged && this.endInView) this.finish();
    }

    /** Writes the page waiting to be saved, if any. The promise settles once it is written or has failed. */
    flush(keepalive) {
        this.timers.clearTimeout(this.timer);
        const pending = this.pending;
        this.pending = null;
        if (!pending) return this.written();
        this.latest = pending;
        return this.enqueue(() => this.send.savePage(pending.chapter.id, pending.page, keepalive)).then(() => {
            if (!pending.chapter.read) pending.chapter.page = pending.page;
            pending.chapter.lastReadAt = new Date().toISOString();
        }, (error) => {
            this.onError('could not save the page:', error);
            // Tried again with the next save, unless the reader has moved on since: a newer page saved or waiting, another
            // chapter, or the chapter read. An older page never goes back over a newer one.
            if (this.latest === pending && this.chapter === pending.chapter && !this.finished && !this.pending) {
                this.pending = pending;
            }
        });
    }

    /** The chapter is read: the page waiting is dropped (read resets it), and "read" goes after any write under way. */
    finish() {
        const chapter = this.chapter;
        if (!chapter || this.finished) return this.written();
        this.finished = true;
        this.pending = null;
        this.timers.clearTimeout(this.timer);
        chapter.read = true;
        chapter.page = 0;
        this.onFinish(chapter);
        return this.enqueue(() => this.send.markRead(chapter.id))
            .catch((error) => this.onError('could not mark the chapter read:', error));
    }

    /** All written so far: settles once every write made before it has been answered. */
    written() {
        return this.tail || Promise.resolve();
    }

    enqueue(write) {
        // With nothing under way a write starts at once, in the same task, so a save from pagehide starts before the
        // page goes. Otherwise it waits for the writes before it (on pagehide it may then be lost, but the write under
        // way holds a page read moments before).
        const run = () => {
            try {
                return Promise.resolve(write());
            } catch (error) {
                return Promise.reject(error);
            }
        };
        const result = this.tail ? this.tail.then(run) : run();
        const tail = result.catch(() => {}).then(() => {
            if (this.tail === tail) this.tail = null;
        });
        this.tail = tail;
        return result;
    }
}

/**
 * Whether a touch from <startY> to <endY> (client pixels) was a swipe towards the end of the chapter: a finger moved up
 * on purpose. A chapter that fits the screen does not scroll, so this is how a touch reads on to its end. A tap is not.
 */
export const SWIPE_PX = 24;
export function swipedOn(startY, endY) {
    return startY != null && endY != null && startY - endY >= SWIPE_PX;
}

/**
 * Tells the reader's own scrolls (opening at a page, keeping the place on resize) from the user's: only the user's
 * move the saved page or count towards finishing a chapter.
 */
export class ScrollOrigin {
    constructor() {
        this.expected = null;
    }

    /** The reader has just set the scroll position to <top> (as read back, after any clamping). */
    expect(top) {
        this.expected = top;
    }

    /** A scroll came to rest at <top>: true when the reader put it there. */
    byReader(top) {
        if (this.expected != null && Math.abs(top - this.expected) < 2) return true;
        this.expected = null;
        return false;
    }
}

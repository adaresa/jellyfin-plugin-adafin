// The manhwa page's progress rules (Web/Assets/manhwa/progress.js). Run: node --test Jellyfin.Plugin.Adafin.Tests/Web/*.test.mjs
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { Progress, ScrollOrigin, swipedOn } from '../../Jellyfin.Plugin.Adafin/Web/Assets/manhwa/progress.js';

/** A server whose writes are answered by hand, in a log of what was sent and when it started. */
function server() {
    const log = [];
    const open = [];
    const write = (entry) => {
        log.push(entry);
        return new Promise((resolve, reject) => open.push({ entry, resolve, reject }));
    };
    return {
        log,
        open,
        savePage: (chapterId, page, keepalive) => write({ save: chapterId, page, keepalive: !!keepalive }),
        markRead: (chapterId) => write({ read: chapterId }),
        /** Answers the oldest write still open. */
        async answer(ok = true) {
            await settle();
            const next = open.shift();
            if (ok) next.resolve();
            else next.reject(new Error('offline'));
            await settle();
        },
    };
}

function timers() {
    let id = 0;
    const waiting = new Map();
    return {
        setTimeout: (fn) => { waiting.set(++id, fn); return id; },
        clearTimeout: (handle) => waiting.delete(handle),
        fire() { const due = [...waiting.values()]; waiting.clear(); due.forEach((fn) => fn()); },
    };
}

const settle = () => new Promise((resolve) => setImmediate(resolve));

function reader() {
    const s = server();
    const t = timers();
    const errors = [];
    const progress = new Progress({ savePage: s.savePage, markRead: s.markRead, timers: t, onError: (...a) => errors.push(a) });
    return { s, t, progress, errors };
}

const chapter = (id) => ({ id, page: 0, read: false });

test('opening saves the start page and does not mark the chapter read, even with its end in view', async () => {
    const { s, progress } = reader();
    const a = chapter('a');
    progress.open(a, 3);
    progress.seeEnd(true); // a short chapter, a tall window, or a resume onto the last page
    await settle();
    assert.deepEqual(s.log, [{ save: 'a', page: 3, keepalive: false }]);
    await s.answer();
    assert.equal(a.read, false);
    assert.equal(a.page, 3);
});

test('the end counts once the user scrolls on, and read goes after the save under way', async () => {
    const { s, progress } = reader();
    const a = chapter('a');
    progress.open(a, 3);
    progress.seeEnd(true);
    progress.read(3, false); // scrolling back up is not reading on
    await settle();
    assert.equal(s.log.length, 1);
    progress.read(3, true);
    await settle();
    // The opening save is still under way: read waits for it.
    assert.equal(s.log.length, 1);
    assert.equal(a.read, true);
    await s.answer();
    assert.deepEqual(s.log[1], { read: 'a' });
    await s.answer();
    // Nothing after read: a played chapter keeps position 0.
    progress.read(4, true);
    progress.flush(true);
    await settle();
    assert.equal(s.log.length, 2);
});

test('"Read Chapter N" or a wheel on a chapter that fits counts as reading on', async () => {
    const { s, progress } = reader();
    progress.open(chapter('a'), 0);
    progress.seeEnd(true);
    progress.interact();
    await s.answer();
    assert.deepEqual(s.log.map((entry) => entry.read || entry.save), ['a', 'a']);
    assert.deepEqual(s.log[1], { read: 'a' });
});

test('saves reach the server in order: an older page never lands last', async () => {
    const { s, t, progress } = reader();
    progress.open(chapter('a'), 0);
    progress.read(2, true);
    t.fire();
    progress.read(5, true);
    t.fire();
    await settle();
    assert.deepEqual(s.log.map((entry) => entry.page), [0]); // the others wait their turn
    await s.answer();
    assert.deepEqual(s.log.map((entry) => entry.page), [0, 2]);
    await s.answer();
    assert.deepEqual(s.log.map((entry) => entry.page), [0, 2, 5]);
});

test('a save while the page is hidden starts in the same task when nothing is under way, else waits its turn', async () => {
    const { s, progress } = reader();
    progress.open(chapter('a'), 0);
    // Started synchronously: pagehide gives no later chance.
    assert.deepEqual(s.log, [{ save: 'a', page: 0, keepalive: false }]);
    progress.read(4, true);
    progress.flush(true);
    await settle();
    assert.equal(s.log.length, 1); // the opening save is under way: page 4 must not overtake it
    await s.answer();
    assert.deepEqual(s.log[1], { save: 'a', page: 4, keepalive: true });
    await s.answer();
    progress.read(6, true);
    progress.flush(true);
    assert.deepEqual(s.log[2], { save: 'a', page: 6, keepalive: true });
});

test('a chapter\'s page is never written to another chapter', async () => {
    const { s, t, progress } = reader();
    const a = chapter('a');
    progress.open(a, 0);
    await s.answer();
    progress.read(7, true);
    // The user goes on to chapter b before the save timer fires: a's page is written for a.
    progress.leave(false);
    // b is loading; the page is hidden meanwhile: nothing is written.
    progress.flush(true);
    t.fire();
    await settle();
    assert.deepEqual(s.log.map((entry) => [entry.save, entry.page]), [['a', 0], ['a', 7]]);
    // a's save fails after b has opened: it is not retried onto b.
    const b = chapter('b');
    progress.open(b, 0);
    await s.answer(false);
    await s.answer();
    progress.flush(true);
    await settle();
    assert.deepEqual(s.log.map((entry) => [entry.save, entry.page]), [['a', 0], ['a', 7], ['b', 0]]);
    assert.equal(b.page, 0);
});

test('a failed save is tried again with the next one', async () => {
    const { s, progress, errors } = reader();
    progress.open(chapter('a'), 2);
    await s.answer(false);
    assert.equal(errors.length, 1);
    progress.flush(true);
    await settle();
    assert.deepEqual(s.log.map((entry) => entry.page), [2, 2]);
});

test('the reader\'s own scroll to the start page is not reading, so a short page keeps its place', () => {
    const origin = new ScrollOrigin();
    origin.expect(1200); // opened at page 3, a page shorter than the reading line
    assert.equal(origin.byReader(1200), true);
    assert.equal(origin.byReader(1201), true); // rounding
    assert.equal(origin.byReader(1260), false); // the user scrolls
    assert.equal(origin.byReader(1200), false); // and back: the user's too
});

test('the start page is saved once, however the reader scrolls to it', async () => {
    const { s, progress } = reader();
    const origin = new ScrollOrigin();
    progress.open(chapter('a'), 3);
    origin.expect(1200);
    // The scroll event of opening: the reader skips it rather than reading page 4 under the reading line.
    if (!origin.byReader(1200)) progress.read(4, true);
    await s.answer();
    assert.deepEqual(s.log.map((entry) => entry.page), [3]);
});

test('a failed older save is not tried again over a newer page', async () => {
    const { s, t, progress } = reader();
    const a = chapter('a');
    progress.open(a, 0);
    await s.answer();
    progress.read(3, true);
    t.fire(); // save of page 3: hangs
    progress.read(5, true);
    t.fire(); // save of page 5: waits behind it
    await s.answer(false); // page 3 fails
    await s.answer(); // page 5 is written
    progress.leave(false); // closing writes nothing more
    await settle();
    assert.deepEqual(s.log.map((entry) => entry.page), [0, 3, 5]);
    assert.equal(a.page, 5);
});

test('a swipe up on a chapter that fits reads it on to its end; a tap or a swipe down does not', async () => {
    assert.equal(swipedOn(600, 600), false); // a tap
    assert.equal(swipedOn(600, 590), false); // a wobble
    assert.equal(swipedOn(400, 600), false); // a swipe down, back up the chapter
    assert.equal(swipedOn(600, 540), true);
    assert.equal(swipedOn(null, 500), false); // two fingers, or no start seen
    const { s, progress } = reader();
    const a = chapter('a'); // the newest chapter: no "Read Chapter N" at its end
    progress.open(a, 0);
    progress.seeEnd(true); // it fits the screen
    if (swipedOn(600, 600)) progress.interact();
    await s.answer();
    assert.equal(a.read, false);
    if (swipedOn(600, 540)) progress.interact();
    await settle();
    assert.equal(a.read, true);
    assert.deepEqual(s.log[1], { read: 'a' });
});

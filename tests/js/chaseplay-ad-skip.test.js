// Copyright (C) 2024  Roland Breitschaft
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// Exercises chaseplay-osd.js ad-break fetching, auto-skip, manual skip button, timeline bands,
// live-edge guards and stale-response protection inside a minimal DOM/video sandbox.

'use strict';

const test = require('node:test');
const assert = require('node:assert');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const SCRIPT_PATH = path.join(
    __dirname, '..', '..', 'Jellyfin.Xtream.Library', 'Configuration', 'Web', 'chaseplay-osd.js');
const SCRIPT = fs.readFileSync(SCRIPT_PATH, 'utf8');

class StubHTMLMediaElement {
    constructor() {
        this._currentTime = 0;
    }

    get currentTime() {
        return this._currentTime;
    }

    set currentTime(value) {
        this._currentTime = Number(value);
    }
}

function makeElement(tag = 'div') {
    const el = new StubHTMLMediaElement();
    Object.assign(el, {
        tagName: String(tag).toUpperCase(),
        className: '',
        id: '',
        type: '',
        textContent: '',
        parentNode: null,
        children: [],
        style: {},
        offsetParent: null,
        paused: false,
        ended: false,
        duration: 0,
        seekable: { length: 0, end: () => 0 },
        listeners: {},
        attributes: {},
        _focusCalls: 0,
    });
    Object.defineProperty(el, 'firstChild', {
        get() {
            return this.children[0] || null;
        },
    });
    el.classList = {
        contains(c) {
            return el.className.split(/\s+/).indexOf(c) !== -1;
        },
        add(c) {
            if (!el.classList.contains(c)) {
                el.className = (el.className ? el.className + ' ' : '') + c;
            }
        },
        remove(c) {
            el.className = el.className.split(/\s+/).filter((x) => x && x !== c).join(' ');
        },
        toggle(c) {
            if (el.classList.contains(c)) el.classList.remove(c);
            else el.classList.add(c);
        },
    };
    el.appendChild = (child) => {
        if (child.parentNode) {
            child.parentNode.removeChild(child);
        }
        el.children.push(child);
        child.parentNode = el;
        return child;
    };
    el.removeChild = (child) => {
        const idx = el.children.indexOf(child);
        if (idx !== -1) el.children.splice(idx, 1);
        child.parentNode = null;
        return child;
    };
    el.insertBefore = (node, ref) => {
        if (node.parentNode) node.parentNode.removeChild(node);
        const idx = ref ? el.children.indexOf(ref) : -1;
        if (idx === -1) el.children.push(node);
        else el.children.splice(idx, 0, node);
        node.parentNode = el;
        return node;
    };
    el.setAttribute = (k, v) => { el.attributes[k] = String(v); };
    el.getAttribute = (k) => (Object.prototype.hasOwnProperty.call(el.attributes, k) ? el.attributes[k] : null);
    el.addEventListener = (type, fn) => {
        (el.listeners[type] = el.listeners[type] || []).push(fn);
    };
    el.removeEventListener = (type, fn) => {
        el.listeners[type] = (el.listeners[type] || []).filter((f) => f !== fn);
    };
    el.dispatch = (type) => {
        (el.listeners[type] || []).forEach((fn) => fn({ target: el, type }));
    };
    el.focus = () => { el._focusCalls += 1; };
    el.play = () => Promise.resolve();
    el.querySelector = (sel) => queryAll(el, sel)[0] || null;
    el.querySelectorAll = (sel) => queryAll(el, sel);
    return el;
}

function matchesPart(el, token) {
    if (token.startsWith('.')) {
        return el.classList.contains(token.slice(1));
    }
    return el.tagName.toLowerCase() === token.toLowerCase();
}

function matchesChain(el, tokens) {
    if (!matchesPart(el, tokens[tokens.length - 1])) {
        return false;
    }
    let idx = tokens.length - 2;
    let node = el.parentNode;
    while (node && idx >= 0) {
        if (matchesPart(node, tokens[idx])) {
            idx -= 1;
        }
        node = node.parentNode;
    }
    return idx < 0;
}

function queryAll(root, selector) {
    const tokens = String(selector).trim().split(/\s+/).filter(Boolean);
    const out = [];
    function walk(node) {
        for (const child of node.children) {
            if (matchesChain(child, tokens)) {
                out.push(child);
            }
            walk(child);
        }
    }
    walk(root);
    return out;
}

function createHarness({ lang = 'sk' } = {}) {
    let now = 1_700_000_000_000;
    let timerSeq = 1;
    const timers = new Map();
    const intervals = [];
    const fetchCalls = [];
    const routes = [];
    const pendingFetches = [];

    const documentElement = makeElement('html');
    documentElement.setAttribute('lang', lang);
    const head = makeElement('head');
    const body = makeElement('body');
    documentElement.appendChild(head);
    documentElement.appendChild(body);

    const osdBottom = makeElement('div');
    osdBottom.className = 'videoOsdBottom';
    const sliderContainer = makeElement('div');
    sliderContainer.className = 'sliderContainer';
    const slider = makeElement('div');
    slider.className = 'osdPositionSlider';
    sliderContainer.appendChild(slider);
    osdBottom.appendChild(sliderContainer);
    body.appendChild(osdBottom);

    const video = makeElement('video');
    video.duration = 7200;
    video.seekable = { length: 1, end: () => video.duration };
    body.appendChild(video);

    const document = {
        documentElement,
        head,
        body,
        readyState: 'complete',
        createElement: (tag) => makeElement(tag),
        createElementNS: (ns, tag) => makeElement(tag),
        createTextNode: (text) => {
            const n = makeElement('#text');
            n.textContent = String(text);
            return n;
        },
        getElementById: (id) => queryAll(documentElement, '#never').length ? null : findById(documentElement, id),
        querySelector: (sel) => queryAll(documentElement, sel)[0] || null,
        querySelectorAll: (sel) => queryAll(documentElement, sel),
        addEventListener: () => {},
        removeEventListener: () => {},
    };

    function findById(root, id) {
        for (const c of root.children) {
            if (c.id === id) return c;
            const found = findById(c, id);
            if (found) return found;
        }
        return null;
    }

    function rawFetch(url) {
        fetchCalls.push(String(url));
        for (const r of routes) {
            if (String(url).includes(r.match)) {
                if (r.deferred) {
                    return new Promise((resolve) => {
                        pendingFetches.push({ url: String(url), resolve: (val) => resolve(toResp(val)) });
                    });
                }
                return Promise.resolve(toResp(typeof r.reply === 'function' ? r.reply(url) : r.reply));
            }
        }
        return Promise.resolve(toResp({ ok: false, status: 404 }));
    }

    function toResp(val) {
        if (val && val.ok !== undefined && typeof val.json === 'function') return val;
        const ok = val && val.ok !== undefined ? val.ok : true;
        const payload = val && Object.prototype.hasOwnProperty.call(val, 'body') ? val.body : val;
        return {
            ok,
            status: ok ? 200 : (val && val.status) || 500,
            headers: { get: () => null },
            json: () => Promise.resolve(payload),
            clone() { return this; },
        };
    }

    function fakeSetTimeout(fn, ms) {
        const id = timerSeq++;
        timers.set(id, { fn, due: now + (Number(ms) || 0) });
        return id;
    }

    function fakeClearTimeout(id) {
        timers.delete(id);
    }

    const window = {
        document,
        navigator: { language: lang },
        location: { hash: '#/home', search: '', pathname: '/web/index.html' },
        localStorage: null,
        fetch: rawFetch,
        addEventListener: () => {},
        removeEventListener: () => {},
        setInterval: (fn) => { intervals.push(fn); return intervals.length; },
        clearInterval: () => {},
        setTimeout: fakeSetTimeout,
        clearTimeout: fakeClearTimeout,
        getComputedStyle: () => ({ position: 'relative' }),
    };

    const sandbox = {
        window,
        document,
        navigator: window.navigator,
        HTMLMediaElement: StubHTMLMediaElement,
        setTimeout: fakeSetTimeout,
        clearTimeout: fakeClearTimeout,
        setInterval: window.setInterval,
        clearInterval: window.clearInterval,
        Promise,
        Date,
        Math,
        JSON,
        Number,
        String,
        Boolean,
        Object,
        Array,
        RegExp,
        Error,
        isFinite,
        parseInt,
        parseFloat,
        encodeURIComponent,
        decodeURIComponent,
    };
    sandbox.Date = { now: () => now };

    vm.runInNewContext(SCRIPT, vm.createContext(sandbox), { filename: SCRIPT_PATH });

    async function flush() {
        for (let i = 0; i < 8; i++) {
            await new Promise((resolve) => setImmediate(resolve));
        }
    }

    function advance(ms) {
        const target = now + ms;
        for (;;) {
            let nextId = null;
            let nextDue = Infinity;
            for (const [id, t] of timers) {
                if (t.due <= target && t.due < nextDue) {
                    nextDue = t.due;
                    nextId = id;
                }
            }
            if (nextId === null) break;
            const t = timers.get(nextId);
            timers.delete(nextId);
            now = t.due;
            t.fn();
        }
        now = target;
    }

    function tick() {
        intervals.forEach((fn) => fn());
    }

    async function step(ms = 1000) {
        advance(ms);
        tick();
        await flush();
    }

    return {
        window,
        document,
        video,
        sliderContainer,
        fetchCalls,
        routes,
        pendingFetches,
        step,
        advance,
        tick,
        flush,
        setLang: (code) => documentElement.setAttribute('lang', code),
    };
}

function addJsonRoute(h, match, reply) {
    h.routes.push({ match, reply });
}

function bands(h) {
    return h.sliderContainer.querySelectorAll('.xtream-chaseplay-ad-band');
}

function skipButton(h) {
    return h.document.querySelector('.xtream-chaseplay-btn-skip-ad');
}

function toast(h) {
    return h.document.querySelector('.xtream-chaseplay-ad-toast');
}

test('auto-skip jumps to the end of the ad block, renders amber bands and shows a localized toast', async () => {
    const h = createHarness({ lang: 'sk' });
    h.video.currentSrc = 'http://jellyfin.local/XtreamLibrary/ChasePlay/chase-a/master.m3u8';
    h.video.currentTime = 10;
    addJsonRoute(h, '/XtreamLibrary/ChasePlay/chase-a/adbreaks', {
        enabled: true,
        autoSkip: true,
        adBreaks: [{ start: 25, end: 119 }, { start: 300, end: 400 }],
    });
    addJsonRoute(h, '/XtreamLibrary/ChasePlay/chase-a/info', { runtimeSeconds: 3600 });

    await h.step();
    assert.deepStrictEqual(bands(h).length, 2, 'two amber ad bands on the slider');
    assert.strictEqual(h.video.currentTime, 10, 'no seek outside an ad break');

    h.video.currentTime = 26;
    await h.step();
    assert.ok(Math.abs(h.video.currentTime - 119.2) < 0.001, `jumped to ad end + 0.2s, got ${h.video.currentTime}`);
    assert.ok(toast(h), 'toast shown after auto skip');
    assert.strictEqual(toast(h).textContent, 'Reklama preskočená');
    assert.strictEqual(skipButton(h), null, 'no manual button in auto mode');

    // Cooldown prevents an immediate re-seek if the player is scrubbed back inside within 3s.
    h.video.currentTime = 350;
    h.advance(1000);
    h.tick();
    assert.strictEqual(h.video.currentTime, 350, 'cooldown blocks another seek within 3s');
    await h.step(2500);
    assert.ok(Math.abs(h.video.currentTime - 400.2) < 0.001, 'seek resumes once cooldown expires');

    // Toast disappears after ~3s from the last skip.
    await h.step(4000);
    assert.strictEqual(toast(h), null, 'toast hidden after its timeout');
});

test('live-edge guard refuses to jump past reachable seekable range', async () => {
    const h = createHarness();
    h.video.currentSrc = 'http://jellyfin.local/XtreamLibrary/ChasePlay/chase-live/master.m3u8';
    h.video.duration = Infinity;
    h.video.seekable = { length: 1, end: () => 104 };
    h.video.currentTime = 100.5;
    addJsonRoute(h, '/XtreamLibrary/ChasePlay/chase-live/adbreaks', {
        enabled: true,
        autoSkip: true,
        adBreaks: [{ start: 100, end: 200 }],
    });
    addJsonRoute(h, '/XtreamLibrary/ChasePlay/chase-live/info', { runtimeSeconds: 7200 });

    await h.step();
    assert.strictEqual(h.video.currentTime, 100.5, 'did not jump to unreachable live edge');
});

test('manual mode shows an unfocused Skip ad button that skips on click, and translates labels', async () => {
    const h = createHarness({ lang: 'sk' });
    h.video.currentSrc = 'http://jellyfin.local/XtreamLibrary/ChasePlay/chase-m/master.m3u8';
    h.video.currentTime = 30;
    addJsonRoute(h, '/XtreamLibrary/ChasePlay/chase-m/adbreaks', {
        enabled: true,
        autoSkip: false,
        adBreaks: [{ start: 25, end: 119 }],
    });
    addJsonRoute(h, '/XtreamLibrary/ChasePlay/chase-m/info', { runtimeSeconds: 3600 });

    await h.step();
    assert.strictEqual(h.video.currentTime, 30, 'manual mode must not auto-seek');
    const btn = skipButton(h);
    assert.ok(btn, 'manual skip button rendered');
    assert.strictEqual(btn.textContent, 'Presko\u010di\u0165 reklamu');
    assert.strictEqual(btn._focusCalls, 0, 'button never steals TV remote focus');

    btn.dispatch('click');
    assert.ok(Math.abs(h.video.currentTime - 119.2) < 0.001, 'click skips to end of ad');
    assert.strictEqual(skipButton(h), null, 'button removed after skipping');

    for (const code of ['en', 'cs', 'de', 'pl', 'hu']) {
        h.setLang(code);
        h.advance(5000);
        h.video.currentTime = 40;
        h.tick();
        assert.ok(skipButton(h), `button shown for ${code}`);
        assert.ok(skipButton(h).textContent.length > 3, `label non-empty for ${code}`);
        skipButton(h).dispatch('click');
        h.advance(4000);
    }

    for (const key of ['skipAdLabel:', 'adSkippedLabel:']) {
        const count = SCRIPT.split(key).length - 1;
        assert.strictEqual(count, 6, `${key} present in all 6 locales`);
    }
});

test('VOD timeshift (activeVod) fetches adbreaks by its route id, skips ads and draws bands', async () => {
    const h = createHarness();
    h.video.currentSrc = 'http://jellyfin.local/XtreamLibrary/ChasePlay/vod-b/vod.m3u8';
    h.video.currentTime = 60;
    h.video.duration = 3600;
    h.video.seekable = { length: 1, end: () => 3600 };
    addJsonRoute(h, '/XtreamLibrary/ChasePlay/vod-b/adbreaks', {
        enabled: true,
        autoSkip: true,
        adBreaks: [{ start: 50, end: 90 }],
    });
    addJsonRoute(h, '/XtreamLibrary/ChasePlay/vod-b/info', { runtimeSeconds: 3600 });

    await h.step();
    assert.ok(h.fetchCalls.some((u) => u.includes('/XtreamLibrary/ChasePlay/vod-b/adbreaks')), 'fetched VOD adbreaks');
    assert.ok(Math.abs(h.video.currentTime - 90.2) < 0.001, `VOD auto-skip works (got ${h.video.currentTime})`);
    assert.strictEqual(bands(h).length, 1, 'VOD slider shows ad band');
});

test('enabled:false disables skipping, bands and button; stale responses for old streams are ignored', async () => {
    const h = createHarness();
    h.video.currentSrc = 'http://jellyfin.local/XtreamLibrary/ChasePlay/one/master.m3u8';
    h.video.currentTime = 30;
    h.routes.push({ match: '/XtreamLibrary/ChasePlay/one/adbreaks', deferred: true });
    addJsonRoute(h, '/XtreamLibrary/ChasePlay/one/info', { runtimeSeconds: 3600 });
    h.tick();
    assert.strictEqual(h.pendingFetches.length, 1, 'first adbreaks fetch in flight');

    // Switch stream while the first adbreaks request is still pending.
    h.video.currentSrc = 'http://jellyfin.local/XtreamLibrary/ChasePlay/two/master.m3u8';
    addJsonRoute(h, '/XtreamLibrary/ChasePlay/two/adbreaks', {
        enabled: false,
        autoSkip: true,
        adBreaks: [{ start: 25, end: 119 }],
    });
    addJsonRoute(h, '/XtreamLibrary/ChasePlay/two/info', { runtimeSeconds: 3600 });
    await h.step();
    assert.strictEqual(h.video.currentTime, 30, 'second stream has enabled:false so it must not skip');

    // Late response for the first stream arrives now; it must be ignored.
    const pending = h.pendingFetches.shift();
    pending.resolve({ enabled: true, autoSkip: true, adBreaks: [{ start: 20, end: 120 }] });
    await h.flush();
    h.tick();
    assert.strictEqual(h.video.currentTime, 30, 'late response from previous stream did not cause a seek');
    assert.strictEqual(bands(h).length, 0, 'no bands while disabled');
    assert.strictEqual(skipButton(h), null, 'no manual button while disabled');
});

test('a failed refresh keeps previous intervals and throttles retries', async () => {
    const h = createHarness();
    h.video.currentSrc = 'http://jellyfin.local/XtreamLibrary/ChasePlay/chase-r/master.m3u8';
    h.video.currentTime = 10;
    let failRefresh = false;
    addJsonRoute(h, '/XtreamLibrary/ChasePlay/chase-r/adbreaks', () => failRefresh
        ? { ok: false, status: 502, body: {} }
        : { enabled: true, autoSkip: true, adBreaks: [{ start: 25, end: 119 }] });
    addJsonRoute(h, '/XtreamLibrary/ChasePlay/chase-r/info', { runtimeSeconds: 3600 });

    await h.step();
    failRefresh = true;
    await h.step(61000);
    const adFetchCount = () => h.fetchCalls.filter((u) => u.includes('/adbreaks')).length;
    const afterFirstFailure = adFetchCount();
    assert.ok(afterFirstFailure >= 2, 'refreshed after TTL expired');

    await h.step(1000);
    assert.strictEqual(adFetchCount(), afterFirstFailure, 'retry is throttled, not every second');

    h.video.currentTime = 30;
    await h.step(15000);
    assert.ok(Math.abs(h.video.currentTime - 119.2) < 0.001, 'previous intervals still apply while upstream fails');
});

test('switching away from catch-up/VOD cleans up ad bands and manual button', async () => {
    const h = createHarness();
    h.video.currentSrc = 'http://jellyfin.local/XtreamLibrary/ChasePlay/chase-c/master.m3u8';
    h.video.currentTime = 30;
    addJsonRoute(h, '/XtreamLibrary/ChasePlay/chase-c/adbreaks', {
        enabled: true,
        autoSkip: false,
        adBreaks: [{ start: 25, end: 119 }],
    });
    addJsonRoute(h, '/XtreamLibrary/ChasePlay/chase-c/info', { runtimeSeconds: 3600 });

    await h.step();
    assert.strictEqual(bands(h).length, 1);
    assert.ok(skipButton(h));

    h.video.currentSrc = 'http://jellyfin.local/videos/12345678123412341234123412341234/master.m3u8';
    addJsonRoute(h, 'livetv', { ok: false });
    await h.step();
    assert.strictEqual(bands(h).length, 0, 'bands removed when leaving chase/VOD stream');
    assert.strictEqual(skipButton(h), null, 'manual button removed when leaving chase/VOD stream');
});

test('uncertain ad breaks never auto-skip, render dashed band, and allow manual skip', async () => {
    const h = createHarness();
    h.video.currentSrc = 'http://jellyfin.local/XtreamLibrary/ChasePlay/chase-u/master.m3u8';
    h.video.currentTime = 1600;
    addJsonRoute(h, '/XtreamLibrary/ChasePlay/chase-u/adbreaks', {
        enabled: true,
        autoSkip: true,
        adBreaks: [
            { start: 100, end: 165 },
            { start: 1549, end: 1741, uncertain: true },
        ],
    });
    addJsonRoute(h, '/XtreamLibrary/ChasePlay/chase-u/info', { runtimeSeconds: 9300 });

    await h.step();
    assert.strictEqual(h.video.currentTime, 1600, 'uncertain break must not auto-skip even when autoSkip is true');
    const allBands = bands(h);
    assert.strictEqual(allBands.length, 2, 'renders both confirmed and uncertain bands');
    assert.ok(!allBands[0].className.includes('is-uncertain'), 'confirmed band has normal class');
    assert.ok(allBands[1].className.includes('is-uncertain'), 'uncertain band has is-uncertain class');

    const btn = skipButton(h);
    assert.ok(btn, 'manual skip button is shown for uncertain break');
    btn.dispatch('click');
    await h.flush();
    assert.ok(Math.abs(h.video.currentTime - 1741.2) < 0.001, 'manual click skips to end of uncertain break');
});

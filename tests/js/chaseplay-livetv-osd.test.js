'use strict';

const test = require('node:test');
const assert = require('node:assert');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const SCRIPT_PATH = path.join(
    __dirname, '..', '..', 'Jellyfin.Xtream.Library', 'Configuration', 'Web', 'chaseplay-osd.js');
const SCRIPT = fs.readFileSync(SCRIPT_PATH, 'utf8');

function makeElement(tag = 'div', className = '') {
    const el = {
        tagName: String(tag).toUpperCase(),
        className,
        id: '',
        type: '',
        title: '',
        textContent: '',
        parentNode: null,
        children: [],
        style: {},
        offsetParent: null,
        duration: 0,
        seekable: { length: 0, end: () => 0 },
        listeners: {},
        attributes: {},
    };
    Object.defineProperty(el, 'nextSibling', {
        get() {
            if (!el.parentNode) return null;
            const idx = el.parentNode.children.indexOf(el);
            return idx >= 0 && idx + 1 < el.parentNode.children.length
                ? el.parentNode.children[idx + 1]
                : null;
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
    };
    el.appendChild = (child) => {
        if (child.parentNode) child.parentNode.removeChild(child);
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
    el.querySelector = (sel) => queryAll(el, sel)[0] || null;
    el.querySelectorAll = (sel) => queryAll(el, sel);
    return el;
}

function matchesPart(el, token) {
    if (token.startsWith('.')) return el.classList.contains(token.slice(1));
    return el.tagName.toLowerCase() === token.toLowerCase();
}

function matchesChain(el, tokens) {
    if (!matchesPart(el, tokens[tokens.length - 1])) return false;
    let idx = tokens.length - 2;
    let node = el.parentNode;
    while (node && idx >= 0) {
        if (matchesPart(node, tokens[idx])) idx -= 1;
        node = node.parentNode;
    }
    return idx < 0;
}

function queryAll(root, selector) {
    const tokens = String(selector).trim().split(/\s+/).filter(Boolean);
    if (tokens.includes('>')) return [];
    const out = [];
    function walk(node) {
        for (const child of node.children) {
            if (matchesChain(child, tokens)) out.push(child);
            walk(child);
        }
    }
    walk(root);
    return out;
}

function makeOsdPage(hidden) {
    const page = makeElement('div', hidden ? 'page hide' : 'page');
    const osd = makeElement('div', 'videoOsdBottom');
    const buttons = makeElement('div', 'buttons');
    const pause = makeElement('button', 'btnPause');
    buttons.appendChild(pause);
    osd.appendChild(buttons);
    page.appendChild(osd);
    return { page, osd, buttons };
}

function createHarness() {
    let now = 1_700_000_000_000;
    const intervals = [];
    const fetchCalls = [];
    const routes = [];

    const documentElement = makeElement('html');
    documentElement.setAttribute('lang', 'sk');
    const head = makeElement('head');
    const body = makeElement('body');
    documentElement.appendChild(head);
    documentElement.appendChild(body);

    const hiddenOsd = makeOsdPage(true);
    const visibleOsd = makeOsdPage(false);
    // Simulate a stale Live TV button left inside the hidden cached OSD view.
    const staleBtn = makeElement('button', 'xtream-livetv-btn-start');
    hiddenOsd.buttons.appendChild(staleBtn);
    body.appendChild(hiddenOsd.page);
    body.appendChild(visibleOsd.page);

    const video = makeElement('video');
    video.duration = 0;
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
        getElementById: () => null,
        querySelector: (sel) => queryAll(documentElement, sel)[0] || null,
        querySelectorAll: (sel) => queryAll(documentElement, sel),
        addEventListener: () => {},
        removeEventListener: () => {},
    };

    function rawFetch(url) {
        fetchCalls.push(String(url));
        for (const r of routes) {
            if (String(url).includes(r.match)) {
                const status = r.status || 200;
                return Promise.resolve({
                    ok: status >= 200 && status < 300,
                    status,
                    headers: { get: () => null },
                    json: () => Promise.resolve(r.body),
                    clone() { return this; },
                });
            }
        }
        return Promise.resolve({
            ok: false,
            status: 404,
            headers: { get: () => null },
            json: () => Promise.resolve({}),
            clone() { return this; },
        });
    }

    const window = {
        document,
        navigator: { language: 'sk' },
        location: { hash: '#/video', search: '', pathname: '/' },
        fetch: rawFetch,
        addEventListener: () => {},
        setInterval: (fn) => { intervals.push(fn); return intervals.length; },
        clearInterval: () => {},
        setTimeout: () => 1,
        clearTimeout: () => {},
        URL,
    };

    const sandbox = {
        window,
        document,
        navigator: window.navigator,
        location: window.location,
        console: { log: () => {}, warn: () => {}, error: () => {} },
        Date: class extends Date { static now() { return now; } },
        setTimeout: window.setTimeout,
        clearTimeout: window.clearTimeout,
        setInterval: window.setInterval,
        clearInterval: window.clearInterval,
        URL,
        Promise,
        Math,
        JSON,
        encodeURIComponent,
        parseFloat,
        parseInt,
        isNaN,
        isFinite,
    };

    vm.runInNewContext(SCRIPT, sandbox, { filename: 'chaseplay-osd.js' });

    async function flush() {
        for (let i = 0; i < 6; i += 1) {
            await Promise.resolve();
        }
    }

    return {
        window,
        document,
        hiddenOsd,
        visibleOsd,
        video,
        fetchCalls,
        routes,
        async tick() {
            for (const fn of intervals) fn();
            await flush();
        },
        flush,
    };
}

test('attaches Live TV buttons to visible videoOsdBottom and removes stale hidden buttons', async () => {
    const h = createHarness();
    const channelId = '3968cc97ced80664ab27e6f938822ed6';
    h.routes.push({
        match: `/XtreamLibrary/ChasePlay/channel/${channelId}/current`,
        body: {
            channelItemId: channelId,
            channelName: 'JOJ HD',
            current: { itemId: 'bf59ce7ec7d9e864cb9462bb80c16144', name: '29.12. 12:05 Veľký dar', elapsedSeconds: 1200, runtimeSeconds: 7500 },
        },
    });
    h.video.currentSrc = `http://jellyfin.local/videos/${channelId}/live.m3u8`;

    await h.tick();
    await h.tick();

    assert.strictEqual(h.hiddenOsd.osd.querySelectorAll('.xtream-livetv-btn-start').length, 0,
        'stale button must be removed from hidden cached OSD');
    assert.strictEqual(h.hiddenOsd.osd.querySelectorAll('.xtream-livetv-btn-timeshift').length, 0,
        'rewind button must not be placed in hidden cached OSD');
    assert.strictEqual(h.visibleOsd.osd.querySelectorAll('.xtream-livetv-btn-start').length, 1,
        'start-over button must be attached to visible OSD');
    assert.strictEqual(h.visibleOsd.osd.querySelectorAll('.xtream-livetv-btn-timeshift').length, 1,
        'rewind button must be attached to visible OSD');
});

test('normalizes hyphenated and hyphenless Live TV channel IDs to avoid duplicate fetches', async () => {
    const h = createHarness();
    const hyphenless = '3968cc97ced80664ab27e6f938822ed6';
    const hyphenated = '3968CC97-CED8-0664-AB27-E6F938822ED6';
    h.routes.push({
        match: `/Items/${hyphenated}/PlaybackInfo`,
        body: { MediaSources: [{ IsInfiniteStream: true }] },
    });
    h.routes.push({
        match: `/XtreamLibrary/ChasePlay/channel/${hyphenless}/current`,
        body: {
            channelItemId: hyphenless,
            channelName: 'JOJ HD',
            current: { itemId: 'bf59ce7ec7d9e864cb9462bb80c16144', name: 'Veľký dar', elapsedSeconds: 1200, runtimeSeconds: 7500 },
        },
    });

    await h.window.fetch(`http://jellyfin.local/Items/${hyphenated}/PlaybackInfo`);
    await h.flush();

    h.video.currentSrc = `http://jellyfin.local/videos/${hyphenless}/live.m3u8`;
    await h.tick();

    const currentCalls = h.fetchCalls.filter((u) => u.includes('/XtreamLibrary/ChasePlay/channel/'));
    assert.strictEqual(currentCalls.length, 1, `expected 1 normalized fetch, got ${currentCalls.length}: ${currentCalls.join(', ')}`);
    assert.ok(currentCalls[0].includes(`/channel/${hyphenless}/current`));
    assert.strictEqual(h.visibleOsd.osd.querySelectorAll('.xtream-livetv-btn-start').length, 1);
});

test('treats native Xtream Live TV HLS master.m3u8 as Live TV instead of chase-play', async () => {
    const h = createHarness();
    const channelId = '27c29726169e06de6f86f9d68588935e';
    const liveUrl = 'http://jellyfin.local/XtreamLibrary/ChasePlay/xtream_live_xtream_4044/master.m3u8';
    h.routes.push({
        match: `/Items/${channelId}/PlaybackInfo`,
        body: {
            MediaSources: [{
                Id: 'xtream_live_xtream_4044',
                IsInfiniteStream: true,
                TranscodingUrl: '/XtreamLibrary/ChasePlay/xtream_live_xtream_4044/master.m3u8',
            }],
        },
    });
    h.routes.push({
        match: `/XtreamLibrary/ChasePlay/channel/${channelId}/current`,
        body: {
            channelItemId: channelId,
            channelName: 'Markíza',
            current: { itemId: 'f6c5a3f2519cab5feb98bfdf500a70a9', name: 'Fantastické zvery', elapsedSeconds: 7814, runtimeSeconds: 9000 },
        },
    });

    h.routes.push({
        match: '/XtreamLibrary/ChasePlay/xtream_live_xtream_4044/master.m3u8',
        body: '#EXTM3U\n',
    });

    await h.window.fetch(`http://jellyfin.local/Items/${channelId}/PlaybackInfo`);
    await h.flush();

    // Simulate hls.js fetching the live master playlist (must not call activateChase/clearLiveTv).
    await h.window.fetch(liveUrl);
    await h.flush();

    h.video.currentSrc = liveUrl;
    await h.tick();

    const currentCalls = h.fetchCalls.filter((u) => u.includes(`/XtreamLibrary/ChasePlay/channel/${channelId}/current`));
    const chaseInfoCalls = h.fetchCalls.filter((u) => u.includes('/xtream_live_xtream_4044/info'));
    assert.strictEqual(currentCalls.length, 1, `expected 1 current-programme fetch, got ${currentCalls.length}`);
    assert.strictEqual(chaseInfoCalls.length, 0, `must not fetch chase-play info for Live TV: ${chaseInfoCalls.join(', ')}`);
    assert.strictEqual(h.visibleOsd.osd.querySelectorAll('.xtream-livetv-btn-start').length, 1);
    assert.strictEqual(h.visibleOsd.osd.querySelectorAll('.xtream-livetv-btn-timeshift').length, 1);
});

test('adds Watch from archive button on ended EPG Program detail page via /LiveTv/Catchup/Lookup', async () => {
    const h = createHarness();
    const progId = '11111111222233334444555566667777';
    const chId = 'aaaaaaaabbbbbbbbccccccccdddddddd';
    const archiveId = '99999999888877776666555544443333';
    const startIso = '2020-01-01T18:00:00Z';
    const endIso = '2020-01-01T19:00:00Z';

    const detailPage = makeElement('div', 'page');
    const detailBtns = makeElement('div', 'mainDetailButtons');
    detailBtns.offsetParent = {};
    const playBtn = makeElement('button', 'btnPlay');
    detailBtns.appendChild(playBtn);
    detailPage.appendChild(detailBtns);
    h.document.body.appendChild(detailPage);
    h.window.location.hash = `#/details?id=${progId}`;
    h.window.ApiClient = {
        getCurrentUserId: () => 'user1',
        accessToken: () => 'tok1',
    };

    h.routes.push({ match: `/XtreamLibrary/ChasePlay/${progId}/info`, status: 404, body: {} });
    h.routes.push({
        match: `/Users/user1/Items/${progId}`,
        body: { Type: 'Program', ChannelId: chId, StartDate: startIso, EndDate: endIso },
    });
    h.routes.push({
        match: '/LiveTv/Catchup/Lookup',
        body: { itemId: archiveId },
    });

    await h.tick();
    await h.flush();
    await h.tick();
    await h.flush();
    await h.tick();

    const lookupCalls = h.fetchCalls.filter((u) => u.includes('/LiveTv/Catchup/Lookup'));
    assert.strictEqual(lookupCalls.length, 1, `expected 1 Lookup call, got ${lookupCalls.length}`);
    assert.ok(lookupCalls[0].includes(`channelId=${encodeURIComponent(chId)}`));
    const archiveBtns = detailBtns.querySelectorAll('.xtream-detail-btn-archive');
    assert.strictEqual(archiveBtns.length, 1, 'expected Watch from archive button');
    assert.strictEqual(archiveBtns[0].getAttribute('data-archive-id'), archiveId);
    const label = archiveBtns[0].children.map((c) => c.textContent || '').join('');
    assert.ok(label.includes('Prehrať z archívu'), `unexpected label: ${label}`);
});

test('does not call /LiveTv/Catchup/Lookup for future EPG Program detail page', async () => {
    const h = createHarness();
    const progId = '22222222333344445555666677778888';
    const chId = 'aaaaaaaabbbbbbbbccccccccdddddddd';

    const detailPage = makeElement('div', 'page');
    const detailBtns = makeElement('div', 'mainDetailButtons');
    detailBtns.offsetParent = {};
    detailPage.appendChild(detailBtns);
    h.document.body.appendChild(detailPage);
    h.window.location.hash = `#/details?id=${progId}`;
    h.window.ApiClient = {
        getCurrentUserId: () => 'user1',
        accessToken: () => 'tok1',
    };

    h.routes.push({ match: `/XtreamLibrary/ChasePlay/${progId}/info`, status: 404, body: {} });
    h.routes.push({
        match: `/Users/user1/Items/${progId}`,
        body: {
            Type: 'Program',
            ChannelId: chId,
            StartDate: '2099-01-01T18:00:00Z',
            EndDate: '2099-01-01T19:00:00Z',
        },
    });

    await h.tick();
    await h.flush();
    await h.tick();
    await h.flush();
    await h.tick();

    assert.strictEqual(h.fetchCalls.filter((u) => u.includes('/LiveTv/Catchup/Lookup')).length, 0);
    assert.strictEqual(detailBtns.querySelectorAll('.xtream-detail-btn-archive').length, 0);
});

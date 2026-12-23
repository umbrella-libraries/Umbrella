import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { setTimeout as delay } from 'node:timers/promises';
import { JSDOM } from 'jsdom';

const bundle = readFileSync(new URL('../wwwroot/dist/insights.js', import.meta.url), 'utf8');

async function start(t, send = () => new Response(), { setup, api = () => new Response() } = {}) {
    const dom = new JSDOM('<title>Test</title>', { url: 'https://portal.test/reset?code=synthetic', runScripts: 'dangerously' });
    const { window } = dom;
    t.after(() => window.close());
    const calls = [];
    const { document } = window;
    document.cookie = 'ai_authUser=old-user%7Cold-account; path=/';
    window.Headers = Headers;
    window.Request = Request;
    window.Response = Response;
    window.fetch = async (url, options) => {
        if (url !== 'https://portal.test/telemetry/v2/track') return api(url, options);
        const batch = JSON.parse(options.body);
        calls.push({ url, batch, headers: new Headers(options.headers), time: Date.now() });
        return send(batch, calls.length);
    };
    await setup?.(window);
    const script = document.createElement('script');
    script.textContent = bundle;
    document.head.appendChild(script);
    const sdk = window.umbrellaInsights;
    assert.ok(sdk);
    sdk.flush();
    await delay(100);
    return { window, sdk, calls };
}

test('packaged SDK ignores pre-existing authenticated cookies and captures rapid routes once', async t => {
    const { window, calls, sdk } = await start(t);
    window.history.replaceState({ counter: 1 }, '', window.location.href);
    window.history.pushState({}, '', '/one');
    await delay(10);
    window.history.pushState({}, '', '/two');
    window.history.replaceState({ counter: 2 }, '', '/two');
    await delay(700);
    sdk.flush();
    await delay(50);
    const all = calls.flatMap(c => c.batch);
    const views = all.filter(e => e.data.baseType === 'PageviewData');
    assert.deepEqual(views.map(e => e.data.baseData.url), ['/reset', '/one', '/two'].map(p => 'https://portal.test' + p));
    assert.doesNotMatch(JSON.stringify(all), /old-user|old-account|synthetic|ai.user.authUserId/);
    sdk.identify('42');
    sdk.log(2, 'test', 'known');
    sdk.identify(null);
    sdk.log(2, 'test', 'anonymous');
    sdk.flush();
    await delay(50);
    const traces = calls.flatMap(c => c.batch).filter(e => e.data.baseType === 'MessageData');
    assert.deepEqual(traces.map(e => e.tags['ai.user.authUserId']), ['42', undefined]);
});

function assertContext(view, trace, path, user) {
    assert.ok(view && trace);
    assert.equal(view.data.baseData.name, path);
    assert.equal(view.data.baseData.url, 'https://portal.test' + path);
    for (const event of [view, trace]) {
        assert.equal(event.tags['ai.user.authUserId'], user);
        assert.equal(event.tags['ai.operation.name'], path);
    }
    assert.ok(view.tags['ai.operation.id']);
    assert.equal(view.tags['ai.operation.id'], trace.tags['ai.operation.id']);
}

test('each rapid route uses the destination path and the identity and operation of its own trace', async t => {
    const { window, calls, sdk } = await start(t);
    sdk.identify('42');
    window.history.pushState({}, '', '/one');
    window.document.title = 'Page One';
    sdk.log(2, 'test', 'first');
    await delay(10);
    sdk.identify('43');
    window.history.pushState({}, '', '/two');
    window.document.title = 'Page Two';
    sdk.log(2, 'test', 'second');
    await delay(100);
    sdk.identify(null);
    await delay(550);
    sdk.flush();
    await delay(50);

    const all = calls.flatMap(c => c.batch);
    const views = all.filter(e => e.data.baseType === 'PageviewData');
    const traces = all.filter(e => e.data.baseType === 'MessageData');
    assert.equal(views.length, 3);
    assert.deepEqual(traces.map(e => e.data.baseData.message), ['first', 'second']);
    assertContext(views[1], traces[0], '/one', '42');
    assertContext(views[2], traces[1], '/two', '43');
    assert.equal(new Set(views.map(e => e.tags['ai.operation.id'])).size, 3);
});

test('state-only history changes keep the active operation until a different URL is reached', async t => {
    const { window, calls, sdk } = await start(t);
    const { history } = window;
    history.replaceState({}, '', '/one');
    await delay(600);
    sdk.log(2, 'test', 'before');
    history.replaceState({ n: 1 }, '', '/one');
    sdk.log(2, 'test', 'after replace');
    history.pushState({ n: 2 }, '', '/one');
    sdk.log(2, 'test', 'after push');
    await delay(600);
    sdk.flush();
    await delay(50);

    const all = calls.flatMap(c => c.batch);
    const views = all.filter(e => e.data.baseType === 'PageviewData');
    const traces = all.filter(e => e.data.baseType === 'MessageData');
    assert.equal(views.length, 2);
    assert.equal(traces.length, 3);
    assert.ok(traces[0].tags['ai.operation.id']);
    for (const trace of traces) assert.equal(trace.tags['ai.operation.id'], views[1].tags['ai.operation.id']);
});

test('overlapping requests keep their initiating view and user through sign-in and account changes', async t => {
    let release;
    const pending = new Promise(resolve => { release = resolve; });
    const { window, sdk, calls } = await start(t, undefined, { api: () => pending.then(() => new Response()) });
    const anonymous = window.fetch('/api/reset');
    sdk.identify('42');
    window.history.pushState({}, '', '/one');
    const signedIn = window.fetch('/api/items');
    const concurrent = window.fetch('/api/other');
    sdk.log(2, 'test', 'after starting requests');
    await delay(10);
    sdk.identify('43');
    window.history.pushState({}, '', '/two');
    release();
    await Promise.all([anonymous, signedIn, concurrent]);
    sdk.flush();
    await delay(50);

    const all = calls.flatMap(c => c.batch);
    const dependencies = all.filter(e => e.data.baseType === 'RemoteDependencyData');
    assert.equal(dependencies.length, 3);
    const views = all.filter(e => e.data.baseType === 'PageviewData');
    assertContext(views[1], dependencies.find(e => e.data.baseData.name.endsWith('/items')), '/one', '42');
    assertContext(views[1], dependencies.find(e => e.data.baseData.name.endsWith('/other')), '/one', '42');
    assertContext(views[1], all.find(e => e.data.baseType === 'MessageData'), '/one', '42');
    assertContext(views[0], dependencies.find(e => e.data.baseData.name.endsWith('/reset')), '/reset', undefined);
});

test('XHR opened before navigation uses the user and operation at send time', { timeout: 3000 }, async t => {
    const { window, sdk, calls } = await start(t);
    sdk.identify('42');
    window.history.pushState({}, '', '/one');
    const xhr = new window.XMLHttpRequest();
    xhr.open('GET', 'data:text/plain,ok');
    const finished = new Promise(resolve => xhr.addEventListener('loadend', resolve, { once: true }));

    sdk.identify('43');
    window.history.pushState({}, '', '/two');
    sdk.log(2, 'test', 'sending');
    xhr.send();
    sdk.identify(null);
    window.history.pushState({}, '', '/three');
    await finished;
    assert.equal(xhr.status, 200);
    sdk.flush();
    await delay(50);

    const events = calls.flatMap(c => c.batch);
    const view = events.find(e => e.data.baseType === 'PageviewData' && e.data.baseData.name === '/two');
    const dependency = events.find(e => e.data.baseType === 'RemoteDependencyData');
    assertContext(view, events.find(e => e.data.baseData.message === 'sending'), '/two', '43');
    assertContext(view, dependency, '/two', '43');
    assert.ok(dependency.data.baseData.id.startsWith('|' + view.tags['ai.operation.id'] + '.'));
});

test('delayed document performance belongs to the initial anonymous view', async t => {
    const now = Date.now();
    const timing = {
        navigationStart: now - 80, domainLookupStart: now - 75, connectEnd: now - 70,
        requestStart: now - 65, responseStart: now - 50, responseEnd: now - 40,
        domLoading: now - 30, loadEventEnd: 0
    };
    const { window, calls, sdk } = await start(t, undefined, {
        setup(window) { window.performance.timing = timing; }
    });
    sdk.identify('42');
    window.history.replaceState({}, '', '/welcome');
    timing.loadEventEnd = Date.now();
    await delay(350);
    sdk.flush();
    await delay(50);

    const all = calls.flatMap(c => c.batch);
    const views = all.filter(e => e.data.baseType === 'PageviewData');
    const performance = all.filter(e => e.data.baseType === 'PageviewPerformanceData');
    assert.equal(performance.length, 1);
    assertContext(views[0], performance[0], '/reset', undefined);
    assert.equal(performance[0].data.baseData.url, views[0].data.baseData.url);
    assert.doesNotMatch(JSON.stringify(all), /synthetic/);
});

for (const mode of ['popstate capture', 'Navigation API']) {
    test(`back navigation updates the operation before pre-existing listeners via ${mode}`, { timeout: 3000 }, async t => {
        let complete;
        const handled = new Promise(resolve => { complete = resolve; });
        const { window, sdk, calls } = await start(t, undefined, {
            setup(window) {
                // jsdom lacks the Navigation API. Model Chromium's committed-entry
                // notification followed by an app handler ahead of our popstate hook.
                const early = mode === 'Navigation API';
                if (early) window.navigation = new window.EventTarget();
                window.addEventListener('popstate', () => {
                    if (early) window.navigation.dispatchEvent(new window.Event('currententrychange'));
                    window.umbrellaInsights.log(2, 'test', 'back');
                    complete(window.fetch('/api' + window.location.pathname));
                }, { capture: early });
            }
        });
        window.history.pushState({}, '', '/one');
        window.history.pushState({}, '', '/two');
        window.history.back();
        await handled;
        sdk.flush();
        await delay(50);

        const all = calls.flatMap(c => c.batch);
        const views = all.filter(e => e.data.baseType === 'PageviewData');
        assert.equal(views.length, 4);
        assertContext(views[3], all.find(e => e.data.baseType === 'RemoteDependencyData'), '/one', undefined);
        assertContext(views[3], all.find(e => e.data.baseType === 'MessageData'), '/one', undefined);
    });
}

test('packaged SDK retries just the transient subset and observes Retry-After', async t => {
    const attempts = [];
    const { sdk } = await start(t, batch => {
        if (batch[0].data.baseType !== 'MessageData') return new Response();
        attempts.push({ messages: batch.map(e => e.data.baseData.message), time: Date.now() });
        if (attempts.length === 1) {
            return Response.json({ itemsReceived: 3, itemsAccepted: 1,
                errors: [{ index: 1, statusCode: 429 }, { index: 2, statusCode: 400 }] },
                { status: 206, headers: { 'Retry-After': '2' } });
        }
        if (attempts.length === 2) return new Response('', { status: 503 });
        return new Response();
    });
    for (const message of ['accepted', 'throttled', 'invalid']) sdk.log(2, 'test', message);
    sdk.flush();
    await delay(4400);
    assert.deepEqual(attempts.map(a => a.messages), [['accepted', 'throttled', 'invalid'], ['throttled'], ['throttled']]);
    assert.ok(attempts[1].time - attempts[0].time >= 1950);
});

test('packaged SDK bounds retries during sustained throttling', async t => {
    let attempts = 0;
    const { sdk } = await start(t, batch => {
        if (batch[0].data.baseType !== 'MessageData') return new Response();
        attempts++;
        return new Response('', { status: 429, headers: { 'Retry-After': '1' } });
    });
    sdk.log(2, 'test', 'throttled');
    sdk.flush();
    await delay(3400);
    assert.equal(attempts, 3);
});

test('only same-origin API calls propagate the active trace and span', async t => {
    const requests = [];
    const { window, sdk, calls } = await start(t, undefined, {
        api(url, init) {
            requests.push(new Headers(init?.headers));
            return new Response();
        }
    });
    window.history.pushState({}, '', '/one');
    for (const url of ['/api/items', 'https://other.test/api', 'http://portal.test/api', '/telemetry/v2/track']) {
        await window.fetch(url);
    }
    sdk.flush();
    await delay(60);
    const all = calls.flatMap(c => c.batch);
    const view = all.find(e => e.data.baseType === 'PageviewData' && e.data.baseData.name === '/one');
    const dep = all.find(e => e.data.baseType === 'RemoteDependencyData' && e.data.baseData.name.endsWith('/items'));
    const [, traceId, spanId] = requests[0].get('traceparent')?.split('-') ?? [];
    assert.equal(traceId, view.tags['ai.operation.id']);
    assert.equal(dep.data.baseData.id, '|' + traceId + '.' + spanId + '.');
    assert.ok(requests[0].get('request-id').includes(traceId));
    for (const headers of [...requests.slice(1), ...calls.map(c => c.headers)]) {
        assert.equal(headers.has('traceparent'), false);
        assert.equal(headers.has('request-id'), false);
    }
});

function loadEarly(window) {
    const script = window.document.createElement('script');
    script.textContent = readFileSync(new URL('../wwwroot/dist/early.js', import.meta.url), 'utf8');
    window.document.head.appendChild(script);
}

test('early errors and history are redacted, attributed and replayed once before live navigation', async t => {
    const { window, sdk, calls } = await start(t, undefined, { setup(window) {
        loadEarly(window);
        loadEarly(window);
        const error = new window.Error('first ?code=synthetic');
        window.dispatchEvent(new window.ErrorEvent('error', { error, message: error.message }));
        window.history.pushState({}, '', '/one?code=synthetic');
        window.history.replaceState({ n: 1 }, '', window.location.href);
        const rejection = new window.Event('unhandledrejection');
        rejection.reason = 'second #synthetic';
        window.dispatchEvent(rejection);
        window.history.replaceState({}, '', '/two');
    } });
    window.history.pushState({}, '', '/three');
    sdk.flush();
    await delay(100);
    const all = calls.flatMap(c => c.batch);
    const views = all.filter(e => e.data.baseType === 'PageviewData');
    const errors = all.filter(e => e.data.baseType === 'ExceptionData');
    assert.deepEqual(views.map(e => e.data.baseData.name), ['/reset', '/one', '/two', '/three']);
    assert.equal(errors.length, 2);
    assertContext(views[0], errors[0], '/reset', undefined);
    assertContext(views[1], errors[1], '/one', undefined);
    assert.match(errors[0].data.baseData.exceptions[0].message, /first/);
    assert.match(errors[1].data.baseData.exceptions[0].message, /second/);
    assert.doesNotMatch(JSON.stringify(all), /synthetic|old-user/);
    assert.equal(window.umbrellaInsightsEarly, undefined);
});

test('early capture bounds errors while retaining the initial and latest pages', async t => {
    const { calls } = await start(t, undefined, { setup(window) {
        loadEarly(window);
        for (let i = 0; i < 100; i++) window.dispatchEvent(new window.ErrorEvent('error', { message: 'failure ' + i }));
        window.history.pushState({}, '', '/last');
    } });
    const all = calls.flatMap(c => c.batch);
    assert.deepEqual(all.filter(e => e.data.baseType === 'PageviewData').map(e => e.data.baseData.name), ['/reset', '/last']);
    assert.equal(all.filter(e => e.data.baseType === 'ExceptionData').length, 10);
});

test('queued Blazor logs keep their original page operations across navigation and sign-out', async t => {
    let bridge;
    const { window, sdk, calls } = await start(t, undefined, { async setup(window) {
        window.history.replaceState({}, '', '/my-avatar?code=synthetic');
        loadEarly(window);
        globalThis.window = window;
        t.after(() => { delete globalThis.window; });
        bridge = await import('../wwwroot/bridge.js?queued');
        bridge.attach('first');
        bridge.identify('first', '1');
        bridge.log(2, 'test', 'first warning ?token=synthetic');
        bridge.log(3, 'test', 'first exception', 'System.Exception: failed ?code=synthetic');
        window.history.pushState({}, '', '/career-guide');
        bridge.identify('first', '2');
        bridge.log(2, 'test', 'next warning');
        bridge.identify('first', null);
    } });
    window.dispatchEvent(new window.Event('umbrella-insights-ready'));
    bridge.log(2, 'test', 'live warning');
    sdk.flush();
    await delay(80);
    const all = calls.flatMap(c => c.batch);
    const views = all.filter(e => e.data.baseType === 'PageviewData');
    const logs = all.filter(e => ['MessageData', 'ExceptionData'].includes(e.data.baseType));
    assert.deepEqual(views.map(e => e.data.baseData.name), ['/my-avatar', '/career-guide']);
    assert.notEqual(views[0].tags['ai.operation.id'], views[1].tags['ai.operation.id']);
    assert.deepEqual(logs.map(e => (e.data.baseData.message ?? e.data.baseData.exceptions[0].message).trim()),
        ['first warning', 'first exception', 'next warning', 'live warning']);
    for (const [i, page, user] of [[0, 0, '1'], [1, 0, '1'], [2, 1, '2'], [3, 1, undefined]]) {
        assert.equal(logs[i].tags['ai.operation.name'], views[page].data.baseData.name);
        assert.equal(logs[i].tags['ai.operation.id'], views[page].tags['ai.operation.id']);
        assert.equal(logs[i].tags['ai.user.authUserId'], user);
    }
    assert.doesNotMatch(JSON.stringify(all), /synthetic/);
});

test('bounded replay keeps initial logs and evicts old pages with their own logs', async t => {
    const { calls } = await start(t, undefined, { setup(window) {
        loadEarly(window);
        const early = window.umbrellaInsightsEarly;
        early.log(2, 'test', 'initial');
        for (let i = 1; i <= 32; i++) {
            window.history.pushState({}, '', '/page-' + i);
            early.log(2, 'test', 'page-' + i);
        }
        for (let i = 0; i < 100; i++) early.log(2, 'test', 'extra-' + i);
    } });
    const all = calls.flatMap(c => c.batch);
    const views = all.filter(e => e.data.baseType === 'PageviewData');
    const logs = all.filter(e => e.data.baseType === 'MessageData');
    assert.equal(views.length, 30);
    assert.equal(logs.length, 47); // 50 accepted, then three old page logs evicted.
    assert.equal(logs[0].data.baseData.message, 'initial');
    assert.equal(logs[1].data.baseData.message, 'page-4');
    for (const [i, view] of views.entries()) {
        assert.equal(logs[i].tags['ai.operation.id'], view.tags['ai.operation.id']);
    }
});

test('expired early capture never replays unassignable Blazor logs on a later page', async t => {
    let bridge;
    const { calls, sdk } = await start(t, undefined, { async setup(window) {
        globalThis.window = window;
        t.after(() => { delete globalThis.window; });
        let expire;
        const schedule = window.setTimeout;
        window.setTimeout = (callback, ms, ...args) => {
            if (ms === 60000) {
                expire = callback;
                return 0;
            }
            return schedule(callback, ms, ...args);
        };
        loadEarly(window);
        window.setTimeout = schedule;
        bridge = await import('../wwwroot/bridge.js?expired');
        bridge.attach('first');
        bridge.identify('first', '1');
        bridge.log(2, 'test', 'before expiry');
        expire();
        assert.equal(window.umbrellaInsightsEarly, undefined);
        bridge.log(2, 'test', 'after expiry');
        bridge.log(3, 'test', 'late failure', 'System.Exception');
        window.history.pushState({}, '', '/career-guide');
    } });
    bridge.log(2, 'test', 'live');
    sdk.flush();
    await delay(80);
    const all = calls.flatMap(c => c.batch);
    const logs = all.filter(e => ['MessageData', 'ExceptionData'].includes(e.data.baseType));
    assert.deepEqual(logs.map(e => e.data.baseData.message), ['live']);
    assert.equal(logs[0].tags['ai.user.authUserId'], '1');
    assert.equal(logs[0].tags['ai.operation.name'], '/career-guide');
});

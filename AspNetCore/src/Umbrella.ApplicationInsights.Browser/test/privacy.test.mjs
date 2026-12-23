import test from 'node:test';
import assert from 'node:assert/strict';
import { sanitize, transport } from '../src/privacy.ts';

test('scrub nested references and stack frames without mutating the navigation URL', () => {
    const url = 'https://portal.test/reset?code=private';
    const item = { url, properties: { refUri: '/one#private' }, frames: [{ stack: '/two%3Fcode%3Dprivate' }] };
    assert.ok(sanitize(item));
    assert.deepEqual(item, { url: 'https://portal.test/reset', properties: { refUri: '/one' }, frames: [{ stack: '/two' }] });
    assert.match(url, /private/);
    assert.equal(sanitize({ [url]: true }), false);
});

test('unload uses the configured endpoint and omits credentials and referrer', async t => {
    const send = t.mock.method(globalThis, 'fetch', async () => new Response(null, { status: 204 }));
    const done = t.mock.fn();
    await transport('/relay').sendPOST({ data: '[{"uri":"/a?code=private"}]' }, done, true);
    const [url, options] = send.mock.calls[0].arguments;
    assert.equal(url, '/relay');
    assert.equal(options.body, '[{"uri":"/a"}]');
    assert.equal(options.credentials, 'omit');
    assert.equal(options.referrerPolicy, 'no-referrer');
    assert.equal(options.keepalive, true);
    assert.equal(options.redirect, 'error');
    assert.deepEqual(done.mock.calls[0].arguments, [200, {}, '']);
});

test('invalid partial responses, long Retry-After, permanent failures and unload do not replay a batch', async t => {
    const send = t.mock.method(globalThis, 'fetch');
    const payload = { data: '[{"message":"test"}]' };
    for (const [status, body, headers, sync] of [
        [206, 'invalid'],
        [206, JSON.stringify({ itemsReceived: 1, itemsAccepted: 0, errors: [{ index: 3, statusCode: 429 }] })],
        [206, JSON.stringify({ itemsReceived: 1, itemsAccepted: 0, errors: [{ index: 0, statusCode: 400 }] })],
        [429, '', { 'Retry-After': '120' }],
        [503, '', { 'Retry-After': new Date(Date.now() + 180000).toUTCString() }],
        [400],
        [503, '', {}, true]
    ]) {
        send.mock.resetCalls();
        send.mock.mockImplementation(async () => new Response(body, { status, headers }));
        const done = t.mock.fn();
        await transport('/relay').sendPOST(payload, done, sync);
        assert.equal(send.mock.callCount(), 1);
        assert.equal(done.mock.callCount(), 1);
        assert.equal(done.mock.calls[0].arguments[0], status);
    }
});

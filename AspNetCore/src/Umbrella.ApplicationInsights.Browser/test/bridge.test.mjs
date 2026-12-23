import test from 'node:test';
import assert from 'node:assert/strict';

test('delayed SDK preserves identity at log time and ignores superseded circuit callbacks', async () => {
    globalThis.window = new EventTarget();
    const records = [];
    let current;
    window.umbrellaInsightsEarly = {
        identify(id) { current = id; },
        log(level, category, message) { records.push([current, message]); }
    };
    const bridge = await import('../wwwroot/bridge.js');
    bridge.attach('first');
    bridge.identify('first', '42');
    bridge.log(2, 'test', 'first');
    bridge.attach('next');
    bridge.identify('next', '43');
    bridge.identify('first', 'stale');
    bridge.log(3, 'test', 'second');
    bridge.identify('next', null);
    delete window.umbrellaInsightsEarly;
    bridge.log(2, 'test', 'no operation');
    current = 'stale';
    window.umbrellaInsights = {
        identify(id) { current = id; },
        log(level, category, message) { records.push([current, message]); }
    };
    window.dispatchEvent(new Event('umbrella-insights-ready'));
    bridge.log(2, 'test', 'anonymous');
    assert.deepEqual(records, [['42', 'first'], ['43', 'second'], [null, 'anonymous']]);
});

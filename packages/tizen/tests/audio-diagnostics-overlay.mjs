import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';

let listener, element;
const body = {
  appendChild(panel) { element = panel; },
};
const document = {
  body,
  createElement() {
    return { style: {}, remove() { element = undefined; } };
  },
};
const window = { aiostreamsHost: {} };
const aiostreamsBridge = {
  start() {
    window.aiostreamsApp = { subscribe(fn) { listener = fn; } };
    return (data) => listener(JSON.parse(data));
  },
};
runInNewContext(readFileSync(new URL('../res/start.js', import.meta.url), 'utf8'), {
  window, document, aiostreamsBridge, __APP__: {},
});
const send = (type, text) => window.aiostreamsHost.onmessage({ data: JSON.stringify({ type, text }) });
send('player-state', 'ignored');
assert.equal(element, undefined);
send('audio-diagnostic-overlay', 'italiano · AC3');
assert.match(element.textContent, /italiano · AC3/);
assert.match(element.style.cssText, /pointer-events:none/);
const first = element;
send('audio-diagnostic-overlay', 'inglese · EAC3');
assert.equal(element, first);
assert.match(element.textContent, /inglese · EAC3/);
send('audio-diagnostic-overlay', '<script>text only</script>');
assert.match(element.textContent, /<script>text only<\/script>/);
send('audio-diagnostic-overlay', null);
assert.equal(element, undefined);
console.log('audio diagnostic overlay: all assertions passed');

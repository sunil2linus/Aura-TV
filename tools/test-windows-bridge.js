// The script that windows/AuraShell.cs gives the page, against a host object that records its calls.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../windows/AuraShell.cs'), 'utf8');
const script = /BuildBootstrapScript\(\) => """([\s\S]*?)"""/.exec(source)[1];
const calls = [];
let kept = true;
const host = new Proxy({}, {get: (_, name) => (...args) => { calls.push([name, ...args]); return name === 'setDebridKey' ? kept : undefined; }});
const window = {chrome: {webview: {hostObjects: {sync: {apl: host}}}}};
window.top = window;
vm.runInNewContext(script, {window, location: {origin: 'https://auratv.local'}});
const api = window.APLAndroid;

const keys = (...a) => { calls.length = 0; const r = api.setDebridKeys(...a); return [r, calls.map(c => c.join(':'))]; };
assert.deepEqual(keys(null, 'T'), [true, ['setDebridKey:tb:T']], 'a TorBox key leaves Real-Debrid alone');
assert.deepEqual(keys('R', null), [true, ['setDebridKey:rd:R']], 'a Real-Debrid key leaves TorBox alone');
assert.deepEqual(keys('', undefined), [true, ['setDebridKey:rd:']], 'an empty key removes that service only');
assert.deepEqual(keys('R', 'T'), [true, ['setDebridKey:rd:R', 'setDebridKey:tb:T']]);
kept = false;
assert.equal(keys(null, 'T')[0], false, 'a key that was not stored is reported');
// Every name offered to the page exists in Bridge.cs (setDebridKeys is made of setDebridKey above)
const bridge = fs.readFileSync(path.join(__dirname, '../windows/Bridge.cs'), 'utf8');
for (const name of Object.keys(api)) if (name !== 'setDebridKeys') assert(new RegExp('public \\w+ ' + name + '\\(').test(bridge), name + ' is missing in Bridge.cs');
console.log('Windows page bridge passed');

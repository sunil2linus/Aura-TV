// Run with node tools/test-audio-stage.js. Verifies TV.audioStage schema, presets, and live bridge calls.
'use strict';
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const assert = require('node:assert/strict');

const prefs = {
    winAudioMode: 'objects',
    winAudioStagePreset: 'cinema',
    winAudioStageWidth: '50',
    winAudioStageAmbience: '40',
    winAudioStageGeometry: 'cube'
};
const calls = [];
let mockStatus = { objectPack: 'ready', objectActive: true, objectsConfirmed: true };

const ctx = {
    console,
    setTimeout: () => 0,
    clearTimeout: () => {},
    setInterval: () => 0,
    clearInterval: () => {},
    document: { addEventListener: () => {} },
    APLAndroid: {
        audioStatus: () => JSON.stringify(mockStatus),
        adjustAudioStage: (spec) => { calls.push(['adjust', spec]); return true; },
        property: (k, v) => { calls.push(['prop', k, v]); }
    },
    TV: {
        WINDOWS: true,
        ANDROID: true,
        pref: (k) => prefs[k],
        setPref: (k, v) => { prefs[k] = v; },
        onPref: () => {},
        log: () => {}
    }
};
ctx.window = ctx;
ctx.globalThis = ctx;

vm.runInNewContext(fs.readFileSync(path.join(__dirname, '..', 'app', 'js', 'player.js'), 'utf8'), ctx);
const st = ctx.TV.audioStage;
assert.ok(st, 'TV.audioStage exported');
assert.equal(st.canTune(), true, 'canTune enabled in Windows objects mode when pack ready');
assert.equal(st.spec(), 'cinema,50,40,cube', 'default Cinema spec');
assert.equal(st.summary(), 'Cinema · 50% width · 40% ambience', 'default Cinema summary');

// Preset expansion
assert.equal(st.spec(['direct', '50', '40', 'cube']), 'direct,0,0,cube', 'direct preset zeroes width and ambience');
assert.equal(st.summary(['direct', '0', '0', 'cube']), 'Direct (Dry)', 'direct summary label');
assert.equal(st.spec(['wide', '0', '0', 'cube']), 'wide,80,60,sphere', 'wide preset sets 80/60/sphere');
assert.equal(st.summary(['wide', '80', '60', 'sphere']), 'Wide Theater · 80% width · 60% ambience · High Ceiling', 'wide summary label');

// Custom sliders
assert.equal(st.spec(['custom', '90', '20', 'sphere']), 'custom,90,20,sphere', 'custom slider values preserved');
assert.equal(st.apply(['custom', '90', '20', 'sphere']), true, 'apply invokes native adjustAudioStage');
assert.deepEqual(calls[0], ['adjust', 'custom,90,20,sphere'], 'native bridge received exact custom spec');

prefs.winAudioMode = 'auto';
assert.equal(st.canTune(), true, 'Automatic can tune a running object renderer');
mockStatus = { objectPack:'ready', objectActive:false };
assert.equal(st.canTune(), false, 'HDMI and shared PCM do not expose inactive controls');
mockStatus = { objectPack:'ready', objectActive:true, audioObjects:0 };
assert.equal(st.canTune(), false, 'A channel track is not an object stream');
mockStatus = { objectPack:'ready', objectActive:true };
assert.equal(st.canTune(), false, 'No count from an older app is not support');
mockStatus = { objectPack:'ready', objectActive:true, audioObjects:9 };
assert.equal(st.canTune(), true, 'An older app is believed on a count');
// unknown, zero, positive, zero, positive, another track, and a seek in the middle
for (const [confirmed, count, want, when] of [
    [false, null, false, 'nothing measured'], [false, 0, false, 'zero first'], [true, 15, true, 'first objects'],
    [true, 0, true, 'quiet scene'], [true, null, true, 'after a seek'], [true, 15, true, 'objects again'], [false, null, false, 'another track']]) {
    mockStatus = { objectPack:'ready', objectActive:true, rendererReady:true, objectsConfirmed:confirmed, audioObjects:count };
    assert.equal(st.canTune(), want, when);
}
mockStatus = { objectPack:'ready', objectActive:false, objectsConfirmed:true, audioObjects:15 };
assert.equal(st.canTune(), false, 'A renderer that stopped ends it');
const withBass = ['wide', '80', '60', 'sphere', '3'];
assert.equal(st.apply(withBass), true);
assert.deepEqual(calls.slice(-2), [['prop','AURA_HEADPHONE_BASS','3'], ['adjust','wide,80,60,sphere']]);

// Dialogue Focus (Dry Center), Diffuse-Field EQ, and Studio BRIR room
mockStatus = { objectPack: 'ready', brirPack: 'ready', objectActive: true, audioObjects: 15 };
assert.equal(st.brirReady(), true, 'brirReady true when brirPack ready');
const dryCenter = ['custom', '80', '20', 'sphere', '2', 'dry', '1', 'virtual'];
assert.equal(st.spec(dryCenter), 'custom,80,20,sphere,dry,1,virtual', 'extended spec encodes Dry Center + DF-EQ');
assert.equal(st.summary(dryCenter), 'Custom · 80% width · 20% ambience · High Ceiling · Dry Center · DF-EQ', 'summary displays Dry Center and DF-EQ');
assert.equal(st.apply(dryCenter), true);
assert.deepEqual(calls.slice(-2), [['prop','AURA_HEADPHONE_BASS','2'], ['adjust','custom,80,20,sphere,dry,1,virtual']]);

const brirRoom = ['cinema', '50', '40', 'cube', '0', 'dry', '0', 'brir'];
assert.equal(st.spec(brirRoom), 'cinema,50,40,cube,dry,0,brir', 'extended spec encodes Studio BRIR room');
assert.equal(st.summary(brirRoom), 'Studio BRIR · BBC KU100 · Dry Center', 'BRIR summary displays BBC KU100 + Dry Center');

prefs.winAudioStageDialogue = 'dry';
prefs.winAudioStageDfEq = '1';
prefs.winAudioStageRoom = 'brir';
assert.equal(st.spec(), 'cinema,50,40,cube,dry,1,brir', 'saved prefs produce extended 7-part spec when BRIR ready');
mockStatus = { objectPack: 'ready', brirPack: 'available', objectActive: true, audioObjects: 15 };
assert.equal(st.brirReady(), false, 'brirReady false before BRIR download');
assert.equal(st.spec(), 'cinema,50,40,cube,dry,1,virtual', 'saved brir pref falls back cleanly to virtual until BRIR is installed');

// Disabled when not in objects mode or pack unavailable
prefs.winAudioMode = 'spatial';
assert.equal(st.canTune(), false, 'canTune false outside objects mode');
prefs.winAudioMode = 'objects';
mockStatus = { objectPack: 'available', objectActive: false };
assert.equal(st.canTune(), false, 'canTune false when pack not installed');

// Android Shield object-audio support when objectPack is ready
ctx.TV.WINDOWS = false;
ctx.TV.ANDROID = true;
ctx.TV.IOS = false;
prefs.androidAudioMode = 'auto';
mockStatus = { objectPack: 'ready', brirPack: '', objectActive: true, audioObjects: 11 };
assert.equal(st.packReady(), true, 'Android packReady true when objectPack ready');
assert.equal(st.canTune(), true, 'Android Shield can tune live when object renderer active');
assert.equal(st.brirReady(), false, 'Android Shield has no BRIR pack');
assert.equal(st.apply(['custom', '80', '20', 'sphere', '2', 'dry', '1', 'virtual']), true, 'Android Shield applies live stage + bass');
assert.deepEqual(calls.slice(-2), [['prop','AURA_HEADPHONE_BASS','2'], ['adjust','custom,80,20,sphere,dry,1,virtual']]);
mockStatus = { objectPack: 'unavailable', objectActive: false, audioObjects: 0 };
assert.equal(st.canTune(), false, 'Standard Android without object pack hides Soundstage controls');

console.log('Windows Atmos Soundstage JS checks passed');

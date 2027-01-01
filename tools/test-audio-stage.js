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
let mockStatus = { objectPack: 'ready', objectActive: true };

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
const withBass = ['wide', '80', '60', 'sphere', '3'];
assert.equal(st.apply(withBass), true);
assert.deepEqual(calls.slice(-2), [['prop','AURA_HEADPHONE_BASS','3'], ['adjust','wide,80,60,sphere']]);
// Disabled when not in objects mode or pack unavailable
prefs.winAudioMode = 'spatial';
assert.equal(st.canTune(), false, 'canTune false outside objects mode');
prefs.winAudioMode = 'objects';
mockStatus = { objectPack: 'available', objectActive: false };
assert.equal(st.canTune(), false, 'canTune false when pack not installed');

console.log('Windows Atmos Soundstage JS checks passed');

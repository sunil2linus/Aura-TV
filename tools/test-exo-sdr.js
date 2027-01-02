// Run the real player wrapper with a recording Android bridge. No network or real keys.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const source = fs.readFileSync(__dirname + "/../app/js/player.js", "utf8");
const noop = () => {};
function trial(preference, live, available, extraPrefs, windows = false, brightness = false, shield = false, features = null) {
    let current;
    const opens = [], errors = [], timers = [], pending = [];
    const av = new Proxy({
        open(url) { current = { url }; opens.push(current); },
        setDisplayMethod(method) { current.method = method; },
        setDisplayRect(...rect) { current.rect = rect; },
        setStreamingProperty(k, v) { current[k] = v; },
        setListener(listener) { current.listener = listener; },
        prepareAsync(ok, fail) { current.fail = fail; current.ready = ok; },
        pause() { current.paused = true; },
        getCurrentStreamInfo() { return [{type:"AUDIO",index:2},{type:"TEXT",index:4}]; },
        setSelectTrack(k,v) { current[k] = v; }
    }, { get: (obj, key) => obj[key] || noop });
    const prefs = Object.assign({ vodPlayer: preference }, extraPrefs || {});
    const TV = {ANDROID:true, WINDOWS:windows, pref:k => prefs[k] === undefined ? null : prefs[k], onPref:noop, load:(k,d)=>d,
        setPref:(k,v)=>{prefs[k]=v;}, save:noop, log:noop, toast:noop, t:s=>s};
    const window = {TV, webapis:{avplay:av}, APLAndroid: available == null ? {} : {supportsExoSdr:()=>available}};
    if (shield) window.APLAndroid.isShield = () => true;
    if (brightness) window.APLAndroid.supportsSdrBrightness = () => true;
    if (features !== null) window.APLAndroid.sdrFeatures = () => features;
    if (windows) window.APLAndroid.stats = () => JSON.stringify({
        winPicture:current.AURA_WIN_PICTURE, winBaseLayer:current.AURA_WIN_BASE_LAYER === "1"
    });
    vm.runInNewContext(source, {window, document:{addEventListener:noop,body:{classList:{toggle:noop}}},
        setTimeout:(fn,ms)=>{ timers.push({fn,ms}); return timers.length; }, clearTimeout:noop,
        setInterval:noop, clearInterval:noop, console});
    TV.player.play("https://example.invalid/movie.mkv", {live,start:21,onPositionPending:s=>pending.push(s),onError:e=>errors.push(e)});
    assert.deepEqual(errors, []);
    assert.equal(opens[0].AURA_LIVE, "1");
    assert.ok(opens[0].fail);
    return {opens, errors, timers, pending, prefs, TV, player: TV.player};
}
for (const args of [["media3",false,true],["mpv",false,true],[undefined,false,true],
                    ["exo_sdr",true,true],["exo_sdr",false,false],["exo_sdr",false,null]]) {
    const t = trial(...args, { sdr4kMode: "4k", sdrColorMode: "bt2020", sdrWinColorMode: "wide" });
    assert.equal(t.opens[0].AURA_EXO_SDR, undefined);
    assert.equal(t.opens[0].AURA_SDR_4K, undefined);
    assert.equal(t.opens[0].AURA_SDR_GAMUT, undefined);
    assert.equal(t.opens[0].AURA_SDR_TONE, undefined);
    assert.equal(t.opens[0].AURA_SDR_WIDE, undefined);
    assert.equal(t.opens[0].AURA_SDR_WCG_WIN, undefined);
    assert.equal(t.opens[0].AURA_SDR_UHD_MODE, undefined);
}
// Windows picture comparisons preserve the current decoder and pause state.
const original = "PLAYER_DISPLAY_MODE_AUTO_ASPECT_RATIO", fill = "PLAYER_DISPLAY_MODE_FULL_SCREEN";
for (const initial of ["mpv", "aura"]) {
    const t = trial("exo_sdr", false, true, {winPicture:initial, pictureMode:"fill"}, true);
    const video = t.opens[0];
    assert.equal(video.method, fill);
    assert.equal(video.AURA_WIN_PICTURE, initial);
    assert.equal(video.AURA_EXO_SDR, undefined);
    video.listener.oncurrentplaytime(25000);
    t.player.pause();
    assert.equal(t.player.switchWindowsPicture("winPicture", initial), true);
    assert.equal(video.method, original);
    assert.deepEqual(video.rect, [0,0,1920,1080]);
    assert.equal(t.player.pictureMode(), "auto");
    assert.equal(t.prefs.pictureMode, "fill", "A switch does not change the saved size");
    t.player.setPicture("fill");
    assert.equal(video.method, fill);
    assert.equal(t.player.switchWindowsPicture("winPicture", initial), false);
    assert.equal(video.method, fill, "A stale switch cannot undo manual sizing");
    assert.equal(video.AURA_WIN_PICTURE, initial === "mpv" ? "aura" : "mpv");
    assert.equal(t.player.switchWindowsPicture("winBaseLayer", false), true);
    assert.equal(t.player.switchWindowsPicture("winBaseLayer", true), true);
    assert.equal(video.method, fill, "Base layer comparison leaves the player unchanged");
    assert.equal(t.player.switchWindowsPicture("winPicture", video.AURA_WIN_PICTURE), true);
    assert.equal(video.method, original);
    assert.equal(video.paused, true);
    assert.equal(t.opens.length, 1);
}
const winLive = trial("media3", true, true, {winPicture:"mpv"}, true);
assert.equal(winLive.opens[0].AURA_WIN_PICTURE, undefined);
assert.equal(winLive.player.switchWindowsPicture("winPicture", "mpv"), false);
// Independent 4K, gamut (bt709 / p3 / bt2020), and Window WCG toggles must stay cleanly gated.
assert.equal(trial("exo_sdr",false,true).opens[0].AURA_SDR_TONE, "auto,75,0,22,0,0");
assert.equal(trial("exo_sdr",false,true,{sdrScene:"fixed",sdrWhite:"85",sdrShadows:"2"}).opens[0].AURA_SDR_TONE, "fixed,85,2,22,0,0");
assert.equal(trial("exo_sdr",false,true,{sdrGamma:"21",sdrMid:"1",sdrTiming:"on"}).opens[0].AURA_SDR_TONE, "auto,75,0,21,1,1");
assert.equal(trial("exo_sdr",false,true,{sdrGamma:"oops",sdrMid:"77"}).opens[0].AURA_SDR_TONE, "auto,75,0,22,0,0");
// SDR Cinema Enhancement presets (off / cinema / vivid / custom) append 4 GPU shader parameters.
const projector = {sdrEnhance:"projector", sdrQuality:"perf", sdrDeband:"100", sdrBrightness:"100"};
assert.equal(trial("media3",false,true,projector,true,true).opens[0].AURA_SDR_TONE, "auto,75,0,22,0,0,90,0,20,0,perf,60");
assert.equal(trial("exo_sdr",false,true,projector,false,true).opens[0].AURA_SDR_TONE, "auto,75,0,22,0,0,90,0,20,0,perf,60");
assert.equal(trial("exo_sdr",false,true,projector).opens[0].AURA_SDR_TONE, "auto,75,0,22,0,0");
assert.equal(trial("exo_sdr",false,true,{sdrEnhance:"off",sdrBrightness:"90"},false,true).opens[0].AURA_SDR_TONE, "auto,75,0,22,0,0");
assert.equal(trial("exo_sdr",false,true,{sdrEnhance:"custom",sdrDetail:"0",sdrContrast:"0",sdrVibrance:"0",sdrDeband:"0",sdrBrightness:"40"},false,true).opens[0].AURA_SDR_TONE, "auto,75,0,22,0,0,0,0,0,0,auto,40");
assert.equal(trial("media3",false,true,projector,false,true).opens[0].AURA_SDR_TONE, undefined);
assert.equal(trial("exo_sdr",false,true,{sdrEnhance:"off"}).opens[0].AURA_SDR_TONE, "auto,75,0,22,0,0");
assert.equal(trial("exo_sdr",false,true,{sdrEnhance:"cinema"}).opens[0].AURA_SDR_TONE, "auto,75,0,22,0,0,50,50,40,60");
assert.equal(trial("exo_sdr",false,true,{sdrEnhance:"vivid"}).opens[0].AURA_SDR_TONE, "auto,75,0,22,0,0,80,90,80,80");
assert.equal(trial("exo_sdr",false,true,{sdrEnhance:"custom",sdrDetail:"50",sdrContrast:"40",sdrVibrance:"10",sdrDeband:"70"}).opens[0].AURA_SDR_TONE, "auto,75,0,22,0,0,50,40,10,70");
assert.equal(trial("exo_sdr",false,true,{sdrEnhance:"vivid",sdrQuality:"pro"}).opens[0].AURA_SDR_TONE, "auto,75,0,22,0,0,80,90,80,80,pro");
assert.equal(trial("exo_sdr",false,true,{sdrEnhance:"cinema",sdrQuality:"perf"}).opens[0].AURA_SDR_TONE, "auto,75,0,22,0,0,50,50,40,60,perf");
assert.equal(trial("exo_sdr",false,true).opens[0].AURA_SDR_UHD_MODE, "native");
assert.equal(trial("exo_sdr",false,true,{sdr4kSdrMode:"supersample"}).opens[0].AURA_SDR_UHD_MODE, "supersample");
// SDR scene adaptation is its own choice. The HDR one in front never decides it, and a player that does not know the
// 13th value never gets it.
const toneOf = (prefs, windows, features) => trial("exo_sdr", false, true, prefs, windows, true, false, features).opens[0].AURA_SDR_TONE;
for (const windows of [false, true]) {
    const features = windows ? "scene" : "scene,uhdhdr";
    assert.equal(toneOf({sdrEnhance:"cinema"}, windows, features), "auto,75,0,22,0,0,50,50,40,60");
    assert.equal(toneOf({sdrEnhance:"cinema",sdrScene:"fixed"}, windows, features), "fixed,75,0,22,0,0,50,50,40,60", "a fixed HDR curve keeps SDR on Auto");
    assert.equal(toneOf({sdrEnhance:"cinema",sdrAdapt:"fixed"}, windows, features), "auto,75,0,22,0,0,50,50,40,60,auto,0,fixed");
    assert.equal(toneOf({sdrEnhance:"cinema",sdrAdapt:"fixed"}, windows, null), "auto,75,0,22,0,0,50,50,40,60", "older player");
    assert.equal(toneOf({sdrEnhance:"cinema",sdrAdapt:"fixed"}, windows, ""), "auto,75,0,22,0,0,50,50,40,60", "player without the feature");
    assert.equal(toneOf({sdrEnhance:"projector",sdrAdapt:"fixed"}, windows, features), "auto,75,0,22,0,0,90,0,20,0,auto,60", "nothing to hold without contrast");
    assert.equal(toneOf({sdrEnhance:"off",sdrAdapt:"fixed"}, windows, features), "auto,75,0,22,0,0");
}
// 4K on 1080p TVs: the old shared choice is taken over for HDR once, after that the two are independent.
{
    const open = (prefs, features = "scene,uhdhdr") => trial("exo_sdr", false, true, prefs, false, true, false, features);
    const modes = t => [t.opens[0].AURA_SDR_UHD_MODE, t.opens[0].AURA_SDR_UHD_HDR_MODE];
    const fresh = open({});
    assert.deepEqual(modes(fresh), ["native", "native"]);
    assert.deepEqual(modes(open(Object.assign({}, fresh.prefs, {sdr4kSdrMode:"supersample"}))), ["supersample", "native"], "a later SDR choice leaves HDR native");
    const old = open({sdr4kSdrMode:"supersample"});
    assert.deepEqual(modes(old), ["supersample", "supersample"]);
    assert.deepEqual(modes(open(Object.assign({}, old.prefs, {sdr4kSdrMode:"native"}))), ["native", "supersample"], "an explicit HDR choice is kept");
    const before = open({sdr4kSdrMode:"supersample"}, null);
    assert.deepEqual(modes(before), ["supersample", undefined], "older player");
    assert.equal(before.prefs.sdr4kHdrMode, undefined);
}
// HDR formats: one choice each, all off, and only what the app lists is ever sent.
{
    const all = "scene,uhdhdr,hlg,film,vp9,av1";
    const sent = (prefs, features = all) => trial("exo_sdr", false, true, prefs, false, true, false, features).opens[0].AURA_SDR_FORMATS;
    assert.equal(sent({}), "");
    assert.equal(sent({sdrHlg:"on"}), "hlg");
    assert.equal(sent({sdrHlg:"on", sdrVp9Hdr:"on", sdrAv1Hdr:"on", sdrFilmPeak:"on"}), "hlg,vp9,av1,film");
    assert.equal(sent({sdrVp9Hdr:"on", sdrAv1Hdr:"on"}, "scene,uhdhdr,hlg,film"), "", "no such decoder");
    assert.equal(sent({sdrHlg:"on"}, "scene,uhdhdr"), undefined, "older app");
    assert.equal(trial("media3", false, true, {sdrHlg:"on"}, false, true, false, all).opens[0].AURA_SDR_FORMATS, undefined);
    assert.equal(trial("exo_sdr", true, true, {sdrHlg:"on"}, false, true, false, all).opens[0].AURA_SDR_FORMATS, undefined, "live TV");
    // A decoder that hands over another picture than it should: the default player once, same moment and tracks
    const t = trial("exo_sdr", false, true, {sdrHlg:"on"}, false, true, false, all);
    t.opens[0].ready();
    t.player.selectTrack("AUDIO", 2);
    t.opens[0].listener.oncurrentplaytime(61000);
    t.opens[0].listener.onerror("SDR_DECODER_OUTPUT");
    assert.equal(t.opens.length, 2);
    assert.equal(t.opens[1].AURA_EXO_SDR, undefined);
    assert.equal(t.opens[1].AURA_START_MS, "61000");
    t.opens[1].ready();
    assert.equal(t.opens[1].AUDIO, 2, "the audio track is kept");
    assert.equal(t.prefs.vodPlayer, "exo_sdr", "the setting stays");
    assert.equal(t.prefs.sdrHlg, "on");
}
// The Projector preset can be undone.
{
    const t = trial("exo_sdr", false, true, {sdrEnhance:"custom",sdrDetail:"20",sdrContrast:"30",sdrVibrance:"10",sdrDeband:"0",sdrBrightness:"10",sdrQuality:"high"}, false, true, false, "scene");
    const saved = {}, tone = t.TV.tone;
    t.TV.save = (k, v) => { saved[k] = v; }; t.TV.load = (k, d) => saved[k] === undefined ? d : saved[k];
    const before = tone.sdrFields.map(tone.read);
    assert.equal(tone.beforeProjector(), null);
    tone.keepBeforeProjector(before);
    t.prefs.sdrEnhance = "projector";
    tone.keepBeforeProjector(tone.sdrFields.map(tone.read));
    assert.deepEqual(Array.from(tone.beforeProjector()), Array.from(before), "choosing it twice keeps the first picture");
    assert.deepEqual(Array.from(tone.restoreBeforeProjector()), Array.from(before));
    assert.equal(t.prefs.sdrBrightness, "10");
    assert.equal(tone.beforeProjector(), null);
}
// 4K rendering is automatic on Shield. A saved choice always wins.
for (const [shield, pref, want] of [[true, undefined, "1"], [true, "auto", "1"], [true, "layout", "0"],
        [false, undefined, "0"], [false, "auto", "0"], [false, "4k", "1"]]) {
    assert.equal(trial("exo_sdr", false, true, pref ? { sdr4kMode: pref } : {}, false, false, shield).opens[0].AURA_SDR_4K, want);
}
const only4k = trial("exo_sdr", false, true, { sdr4kMode: "4k", sdrColorMode: "bt709", sdrWinColorMode: "wide" });
assert.equal(only4k.opens[0].AURA_SDR_4K, "1");
assert.equal(only4k.opens[0].AURA_SDR_GAMUT, "bt709");
assert.equal(only4k.opens[0].AURA_SDR_WIDE, "0");
assert.equal(only4k.opens[0].AURA_SDR_WCG_WIN, "0");
const onlyP3 = trial("exo_sdr", false, true, { sdr4kMode: "4k", sdrColorMode: "p3", sdrWinColorMode: "default" });
assert.equal(onlyP3.opens[0].AURA_SDR_4K, "1");
assert.equal(onlyP3.opens[0].AURA_SDR_GAMUT, "p3");
assert.equal(onlyP3.opens[0].AURA_SDR_WIDE, "1");
assert.equal(onlyP3.opens[0].AURA_SDR_WCG_WIN, "0");
const p3Win = trial("exo_sdr", false, true, { sdr4kMode: "4k", sdrColorMode: "p3", sdrWinColorMode: "wide" });
assert.equal(p3Win.opens[0].AURA_SDR_GAMUT, "p3");
assert.equal(p3Win.opens[0].AURA_SDR_WIDE, "1");
assert.equal(p3Win.opens[0].AURA_SDR_WCG_WIN, "1");
const unknownGamut = trial("exo_sdr", false, true, { sdr4kMode: "4k", sdrColorMode: "weird", sdrWinColorMode: "wide" });
assert.equal(unknownGamut.opens[0].AURA_SDR_GAMUT, "bt709");
assert.equal(unknownGamut.opens[0].AURA_SDR_WIDE, "0");
assert.equal(unknownGamut.opens[0].AURA_SDR_WCG_WIN, "0");
const onlyWide = trial("exo_sdr", false, true, { sdr4kMode: "layout", sdrColorMode: "bt2020", sdrWinColorMode: "default" });
assert.equal(onlyWide.opens[0].AURA_SDR_4K, "0");
assert.equal(onlyWide.opens[0].AURA_SDR_GAMUT, "bt2020");
assert.equal(onlyWide.opens[0].AURA_SDR_WIDE, "1");
assert.equal(onlyWide.opens[0].AURA_SDR_WCG_WIN, "0");
const allOn = trial("exo_sdr", false, true, { sdr4kMode: "4k", sdrColorMode: "bt2020", sdrWinColorMode: "wide" });
assert.equal(allOn.opens[0].AURA_SDR_4K, "1");
assert.equal(allOn.opens[0].AURA_SDR_GAMUT, "bt2020");
assert.equal(allOn.opens[0].AURA_SDR_WIDE, "1");
assert.equal(allOn.opens[0].AURA_SDR_WCG_WIN, "1");
allOn.opens[0].listener.onerror("SDR_BLANK_OUTPUT");
assert.equal(allOn.opens.length, 2);
assert.equal(allOn.opens[1].AURA_EXO_SDR, undefined);
assert.equal(allOn.opens[1].AURA_SDR_4K, undefined);
assert.equal(allOn.opens[1].AURA_SDR_GAMUT, undefined);
assert.equal(allOn.opens[1].AURA_SDR_WIDE, undefined);
assert.equal(allOn.opens[1].AURA_SDR_WCG_WIN, undefined);
for (const failure of ["prepare","runtime","timeout","missing-yuv","blank-output"]) {
    const {opens,errors,timers} = trial("exo_sdr",false,true);
    const original = opens[0];
    assert.equal(original.AURA_EXO_SDR,"1");
    if (failure === "prepare") original.fail("ERROR_CODE_VIDEO_FRAME_PROCESSOR_INIT_FAILED");
    if (failure === "blank-output") original.listener.onerror("SDR_BLANK_OUTPUT");
    if (failure === "runtime") original.listener.onerror("SDR_NO_FRAME");
    if (failure === "missing-yuv") original.listener.onerror("SDR_NO_YUV_TARGET");
    if (failure === "timeout") timers.find(t=>t.ms===40000).fn();
    assert.equal(opens.length,2);
    assert.equal(opens[1].url,original.url);
    assert.equal(opens[1].AURA_START_MS,"21000");
    assert.equal(opens[1].AURA_EXO_SDR,undefined);
    assert.deepEqual(errors,[]);
    original.listener.onerror("SDR_NO_FRAME");
    opens[1].listener.onerror("ERROR_CODE_DECODING_FAILED");
    assert.equal(opens.length,2);
    assert.equal(errors.length,1);
}
// A late surface failure resumes at the live playback clock, not the saved bookmark.
const running = trial("exo_sdr",false,true);
running.opens[0].listener.oncurrentplaytime(42750);
running.opens[0].listener.onerror("SDR_BLANK_OUTPUT");
assert.equal(running.opens.length,2);
assert.equal(running.opens[1].AURA_START_MS,"42750");
assert.equal(running.opens[1].AURA_EXO_SDR,undefined);
assert.deepEqual(running.errors,[]);
// Sustained GPU collapse (SDR_PERF_FALLBACK) falls back seamlessly to native ExoPlayer at live position.
const perfFail = trial("exo_sdr",false,true);
perfFail.opens[0].listener.oncurrentplaytime(58200);
perfFail.opens[0].listener.onerror("SDR_PERF_FALLBACK");
assert.equal(perfFail.opens.length,2);
assert.equal(perfFail.opens[1].AURA_START_MS,"58200");
assert.equal(perfFail.opens[1].AURA_EXO_SDR,undefined);
assert.deepEqual(perfFail.errors,[]);
// An error delivered after leaving the film cannot reopen it over a new live session.
const changed = trial("exo_sdr",false,true);
changed.player.play("https://example.invalid/live.m3u8",{live:true});
changed.opens[0].listener.onerror("SDR_BLANK_OUTPUT");
assert.equal(changed.opens.length,2);
assert.equal(changed.opens[1].AURA_EXO_SDR,undefined);
assert.equal(changed.opens[1].url,"https://example.invalid/live.m3u8");
const offline = trial("exo_sdr",false,true);
offline.opens[0].listener.onerror("ERROR_CODE_IO_NETWORK_CONNECTION_FAILED");
assert.equal(offline.opens.length,1);
assert.equal(offline.errors.length,0);
// Network failures retain the ordinary reconnect path and the preferred renderer.
offline.timers.find(t=>t.ms===3000).fn();
assert.equal(offline.opens[1].AURA_EXO_SDR,"1");
// Comparison stays on the resolved stream, carries pause and tracks, and never changes preferences.
for (const pref of ["media3", "exo_sdr"]) {
    const {player,opens,pending,prefs} = trial(pref,false,true,{pictureMode:"fill"});
    assert.deepEqual(pending,[21]);
    assert.equal(player.comparisonEngine(),"");
    opens[0].listener.oncurrentplaytime(75432);
    player.pause();
    assert.equal(player.comparisonEngine(),pref);
    assert.equal(player.comparePlayer(pref,true),true);
    assert.equal(player.comparePlayer(pref,true),false);
    assert.equal(opens[1].url,opens[0].url);
    assert.equal(opens[1].method, original);
    assert.equal(player.pictureMode(), "auto");
    assert.equal(prefs.pictureMode, "fill");
    assert.equal(opens[1].AURA_START_MS,"75432");
    assert.deepEqual(pending,[21,75.432]);
    assert.equal(opens[1].AURA_EXO_SDR,pref === "media3" ? "1" : undefined);
    opens[1].method = undefined; // a new native surface during prepare
    opens[1].ready();
    assert.equal(opens[1].method, original);
    opens[1].listener.oncurrentplaytime(75433);
    assert.equal(opens[1].paused,true);
    assert.equal(opens[1].AUDIO,2);
    assert.equal(opens[1].TEXT,4);
    player.setPicture("fill");
    assert.equal(opens[1].method, fill);
    assert.equal(player.comparePlayer(player.comparisonEngine(),false),true);
    assert.equal(opens[2].method, original);
    player.setPicture("fill");
    opens[2].ready();
    assert.equal(opens[2].method, fill, "A manual change during prepare wins");
    assert.equal(opens[2].AURA_EXO_SDR,opens[0].AURA_EXO_SDR);
    player.seekTo(10);
    assert.deepEqual(pending,[21,75.432,75.433,10]);
    player.play("https://example.invalid/next.mkv",{live:false});
    assert.equal(opens[3].method, fill);
    assert.equal(opens[3].AURA_EXO_SDR,opens[0].AURA_EXO_SDR);
}
// Five switches back and forth with seeks, paused and playing: the picture keeps its own shape and the same settings.
for (const paused of [true, false]) {
    const {player, opens, prefs} = trial("exo_sdr", false, true, {pictureMode:"fill", sdrEnhance:"cinema"}, false, true, false, "scene");
    for (let n = 0; n < 5; n++) {
        const now = opens[opens.length - 1];
        now.listener.oncurrentplaytime(60000 + n * 10000);
        if (paused) player.pause();
        assert.equal(player.comparePlayer(player.comparisonEngine(), false), true);
        const next = opens[opens.length - 1];
        next.ready();
        assert.equal(opens.length, n + 2);
        assert.equal(next.method, original, "switch " + n);
        assert.deepEqual(next.rect, [0, 0, 1920, 1080]);
        assert.equal(next.AURA_START_MS, String(60000 + n * 10000));
        assert.equal(next.AURA_EXO_SDR, n % 2 ? "1" : undefined);
        assert.equal(next.AURA_SDR_TONE, n % 2 ? opens[0].AURA_SDR_TONE : undefined);
        player.seekTo(30 + n);
    }
    assert.equal(prefs.pictureMode, "fill");
}
const compareFail = trial("media3",false,true,{pictureMode:"fill"});
compareFail.opens[0].listener.oncurrentplaytime(12000);
compareFail.player.comparePlayer("media3",false);
compareFail.player.setPicture("fill");
compareFail.opens[1].listener.onerror("SDR_BLANK_OUTPUT");
assert.equal(compareFail.opens[2].method, original, "Renderer fallback restores source shape");
assert.equal(compareFail.opens[2].AURA_START_MS,"12000");
assert.deepEqual(compareFail.pending,[21,12,12]);
assert.equal(compareFail.opens[2].AURA_EXO_SDR,undefined);
for (const t of [trial("exo_sdr",true,true),trial("media3",false,false)]) {
    t.opens[0].listener.oncurrentplaytime(12000);
    assert.equal(t.player.comparisonEngine(),"");
    assert.equal(t.player.comparePlayer("media3",false),false);
}
console.log("ExoPlayer defaults, Live TV, legacy preferences, capability and one-shot fallback checks passed");
// A video whose picture this device cannot decode says so, naming the format; a playable one says nothing.
{
    const toasts = [];
    const TV = {log:noop, toast:m=>toasts.push(m), t:(m,v)=>m.replace("{format}", v ? v.format : "")};
    const window = {TV, APLAndroid:new Proxy({}, {get:()=>noop}), addEventListener:noop};
    vm.runInNewContext(fs.readFileSync(__dirname + "/../app/js/android.js", "utf8"), {window, TV, console, JSON,
        document:{addEventListener:noop}, navigator:{userAgent:""}, setTimeout:noop, clearTimeout:noop});
    window.__aplEvent("info", {tracks:"video HEVC", noAudio:"", noVideo:""});
    assert.deepEqual(toasts, []);
    window.__aplEvent("info", {tracks:"video Dolby Vision", noAudio:"", noVideo:"Dolby Vision P5"});
    assert.equal(toasts.length, 1);
    assert.match(toasts[0], /cannot show the picture of this video \(Dolby Vision P5\)/);
}
// Experimental SDR always routes through RgbToneMap (enabling live gamma/tone controls on mobile
// as well as Shield TV) and uses RESIZE_MODE_ZOOM for Fill so FinalShaderProgramWrapper fills edge-to-edge.
{
    const sdrOutput = fs.readFileSync(__dirname + "/../android/app/src/main/java/com/knikt/apltv/SdrOutput.java", "utf8");
    const playerJava = fs.readFileSync(__dirname + "/../android/app/src/main/java/com/knikt/apltv/Player.java", "utf8");
    assert.match(sdrOutput, /void selectPath\(\)[\s\S]*?rgb = true;/, "SdrOutput always uses RgbToneMap for tone controls");
    assert.match(playerJava, /void method\(String m\)[\s\S]*?AspectRatioFrameLayout\.RESIZE_MODE_ZOOM[\s\S]*?AspectRatioFrameLayout\.RESIZE_MODE_FIT/, "Player.method uses RESIZE_MODE_ZOOM for Fill");
    // Media3 1.5.1 suppresses onVideoSizeChanged when VideoSink/SdrOutput is attached, so Player must push
    // decoded/input aspect ratios directly to AspectRatioFrameLayout and re-apply on resize/config changes.
    assert.match(playerJava, /private AspectRatioFrameLayout contentFrame\(\)[\s\S]*?instanceof AspectRatioFrameLayout/, "Player locates AspectRatioFrameLayout without R.id dependency");
    assert.match(playerJava, /private void applyContentAspectRatio\(\)[\s\S]*?cf\.setAspectRatio\(lastVideoAspect\);[\s\S]*?cf\.setResizeMode\(currentResizeMode\);/, "Player forwards aspect ratio and resize mode directly to AspectRatioFrameLayout");
    assert.match(playerJava, /onOutputFormatChanged\(Format format, android\.media\.MediaFormat mediaFormat\)[\s\S]*?updateVideoAspect\(/, "Player forwards decoded crop dimensions from onOutputFormatChanged");
    assert.match(playerJava, /onVideoInputFormatChanged\([^)]*\)[\s\S]*?updateVideoAspect\(/, "Player arms video aspect ratio from onVideoInputFormatChanged");
    assert.match(playerJava, /void onConfigChanged\(\)[\s\S]*?placeView\(\);[\s\S]*?applyContentAspectRatio\(\);/, "Player re-applies aspect ratio after orientation/fullscreen changes");
}

// Exercise the real card dismissal and playback-ended callbacks with a fake episode.
{
    const osd = fs.readFileSync(__dirname + "/../app/js/osd.js", "utf8");
    const start = osd.indexOf("function dismissNext(byUser)");
    const dismiss = osd.slice(start, osd.indexOf("\n    }", start) + 6);
    const ended = osd.slice(osd.indexOf("onEnded: function () {"), osd.indexOf("onError: function (e)", osd.indexOf("onEnded: function () {")));
    for (const byUser of [true, false]) {
        let played = 0, closed = 0;
        const vod = {ep: 1, next: {ep: 2}, onEpisode: ep => { played = ep; }};
        const context = {vod, o: vod, byUser, zone: "next", nextTimer: 5, nextEl: {classList: {remove: noop}},
            TV: {pref: () => true}, clearInterval: noop, drawVod: noop, hideBar: noop, cancelSwipeSeek: noop,
            save: noop, finish: () => { closed++; }};
        vm.runInNewContext(dismiss + "\ndismissNext(byUser); ({" + ended + "}).onEnded();", context);
        assert.equal(played, byUser ? 0 : 2);
        assert.equal(closed, 1);
    }
}

// Regression tests for v1.5.0.162 OSD fixes using the real app/js/osd.js:
// 1. Buffer-aware lower-quality step-down (suppresses false network prompts when GPU stalls with full buffer).
// 2. Cast-on-Pause banner hides immediately when long-press menu, popups, or Enhance SDR picture open.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");

const osdSource = fs.readFileSync(__dirname + "/../app/js/osd.js", "utf8");

function makeEl(tag, cls) {
    const classes = new Set((cls || "").split(/\s+/).filter(Boolean));
    const el = {
        tagName: (tag || "DIV").toUpperCase(),
        id: "",
        children: [],
        style: { setProperty() {}, removeProperty() {} },
        attrs: {},
        textContent: "",
        _innerHTML: "",
        classList: {
            add(...xs) { xs.forEach(x => x && classes.add(x)); },
            remove(...xs) { xs.forEach(x => classes.delete(x)); },
            toggle(x, f) { const on = f === undefined ? !classes.has(x) : !!f; if (on) classes.add(x); else classes.delete(x); return on; },
            contains(x) { return classes.has(x); }
        },
        get className() { return Array.from(classes).join(" "); },
        set className(v) { classes.clear(); String(v || "").split(/\s+/).filter(Boolean).forEach(x => classes.add(x)); },
        get innerHTML() { return el._innerHTML; },
        set innerHTML(v) { el._innerHTML = String(v || ""); el.children = []; },
        get firstChild() {
            if (!el.children.length && el._innerHTML) {
                const fc = makeEl("div", "");
                fc.parentNode = el;
                el.children.push(fc);
            }
            return el.children[0] || null;
        },
        appendChild(c) { c.parentNode = el; el.children.push(c); return c; },
        removeChild(c) { const i = el.children.indexOf(c); if (i >= 0) el.children.splice(i, 1); },
        setAttribute(k, v) { el.attrs[k] = String(v); },
        getAttribute(k) { return el.attrs[k] || null; },
        addEventListener() {},
        removeEventListener() {},
        querySelector(sel) {
            if (sel === ".osd__cast") return el.children.find(c => c.classList.contains("osd__cast")) || null;
            if (sel === ".osd__bufpill") return el.children.find(c => c.classList.contains("osd__bufpill")) || null;
            if (sel === ".osd__poplist") {
                const box = makeEl("div", "osd__poplist");
                box.children = [makeEl("div", "osd__popitem"), makeEl("div", "osd__popitem"), makeEl("div", "osd__popitem"), makeEl("div", "osd__popitem")];
                return box;
            }
            const d = makeEl("div", "");
            d.parentNode = el;
            return d;
        },
        querySelectorAll() { return []; }
    };
    return el;
}

function createHarness() {
    const ids = {
        osd: makeEl("section", "osd"),
        menu: makeEl("div", "menu"),
        alert: makeEl("div", "alert"),
        toast: makeEl("div", "toast")
    };
    Object.keys(ids).forEach(k => { ids[k].id = k; });

    let playOpts = null;
    let playerState = "PLAYING";
    let playerStats = { buffered: 24.5 };
    let menuItems = null;
    let timers = [];
    let nextId = 1;

    const TV = {
        ANDROID: true,
        WINDOWS: false,
        IOS: false,
        KEY: { LEFT: 37, UP: 38, RIGHT: 39, DOWN: 40, ENTER: 13, ESC: 27, RETURN: 10009, BACKSPACE: 8 },
        isBack: c => c === 27 || c === 10009 || c === 8,
        $: id => ids[id] || null,
        el: (t, c, h) => { const e = makeEl(t, c); if (h != null) e.innerHTML = h; return e; },
        esc: s => String(s == null ? "" : s),
        t: s => s,
        icon: () => "<svg></svg>",
        hhmm: () => "12:00",
        dur: s => String(s || 0),
        duration: s => String(s || 0),
        mmss: s => String(s || 0),
        fmt: s => String(s || 0),
        clamp: (v, a, b) => Math.max(a, Math.min(b, v)),
        sized: u => u || "",
        clock: () => "12:00",
        onPref: () => {},
        calm: fn => fn(),
        uncalm: () => {},
        log() {},
        toast() {},
        pref: k => k === "castOnPause" ? true : null,
        setPref() {},
        load: (k, d) => d,
        save() {},
        pushNav(s) { TV._top = s; },
        popNav() { TV._top = null; },
        topNav() { return TV._top; },
        sound: { tick() {}, select() {}, back() {}, edge() {} },
        VList: function () { this.setItems = () => {}; this.focus = () => {}; this.refresh = () => {}; this.current = () => null; },
        data: {
            catOf: () => ({ name: "" }),
            resumeOf: () => null,
            setResume() {},
            saveResume() {},
            clearResume() {},
            markWatched() {},
            resumeChanged() {},
            isFav: () => false
        },
        stremio: {
            _lastLink: "https://cdn.example/4k.mkv",
            nextStepDown: () => ({ label: "Switch to 1080p", stream: { link: "https://cdn.example/1080p.mkv" } })
        },
        meta: {
            enabled: () => true,
            key: () => "demo_tmdb_key",
            known: () => null,
            lookup: () => Promise.resolve(null),
            certs: () => Promise.resolve(null),
            certBadge: () => ""
        },
        fetchJSON: () => Promise.resolve({ cast: [{ id: 1, name: "Venkatesh", character: "Chittibabu" }] }),
        tone: {
            session: () => 42,
            mode: () => "sdr",
            canSplit: () => false,
            presets: { cinema: ["50", "50", "40", "60"] },
            fields: [{ key: "sdrEnhance", label: "Preset", options: [["cinema", "Cinema"]] }],
            sdrFields: [{ key: "sdrEnhance", label: "Preset", options: [["cinema", "Cinema"]] }],
            read: () => "cinema",
            apply: () => true
        },
        menu(title, items) {
            menuItems = items;
            ids.menu.classList.add("is-open");
        },
        player: {
            FULL: [0, 0, 1920, 1080],
            native: true,
            play(url, opts) { playOpts = opts; },
            stop() { playerState = "NONE"; },
            pause() { playerState = "PAUSED"; },
            resume() { playerState = "PLAYING"; },
            toggle() { playerState = playerState === "PLAYING" ? "PAUSED" : "PLAYING"; },
            state: () => playerState,
            position: () => 42,
            duration: () => 7200,
            tracks: () => [],
            current: () => ({}),
            stats: () => playerStats,
            qualities: () => []
        }
    };

    const document = {
        body: makeEl("body", ""),
        documentElement: makeEl("html", ""),
        createElement: tag => makeEl(tag, ""),
        querySelector: () => null,
        querySelectorAll: () => [],
        addEventListener() {}
    };
    const window = { TV, document, APLAndroid: {} };
    const ctx = {
        window, document, TV, console, JSON, Math, Date, Promise,
        setTimeout(fn, ms) { const t = { id: nextId++, fn, ms, cleared: false }; timers.push(t); return t.id; },
        clearTimeout(id) { const t = timers.find(x => x.id === id); if (t) t.cleared = true; },
        setInterval() { return nextId++; },
        clearInterval() {}
    };
    vm.runInNewContext(osdSource, ctx);

    return {
        TV, ids, timers,
        getPlayOpts: () => playOpts,
        setStats: s => { playerStats = s; },
        setState: s => { playerState = s; },
        getMenuItems: () => menuItems,
        flushTimers(ms) {
            const run = timers.filter(t => !t.cleared && (ms === undefined || t.ms === ms));
            run.forEach(t => { t.cleared = true; t.fn(); });
        }
    };
}

// 1. Buffer-aware step-down: GPU stall with 24.5s buffered must NOT offer lower-quality link
(async () => {
    const h = createHarness();
    h.TV.osd.vod({
        item: { id: "ak47", kind: "movie", name: "Adarsha Kutumbam", tmdb: 12345 },
        title: "Adarsha Kutumbam",
        url: "stremio://movie/tt12345"
    });
    const opts = h.getPlayOpts();
    // Advance playedFrames past the initial 3-frame guard
    opts.onPlaying();
    opts.onTime(1000); opts.onTime(2000); opts.onTime(3000); opts.onTime(4000);

    // 1a. Healthy buffer (24.5s ahead, like Hisense GPU stall): 3 stalls + 8s timer must NOT show bufPill
    h.setStats({ buffered: 24.5 });
    opts.onBuffering(true); opts.onBuffering(false);
    opts.onBuffering(true); opts.onBuffering(false);
    opts.onBuffering(true);
    h.flushTimers(8000);
    const pill = h.ids.osd.querySelector(".osd__bufpill");
    assert.ok(pill, "bufPill element exists");
    assert.equal(pill.classList.contains("is-on"), false, "24.5s buffered must suppress lower-quality popup");

    // 1b. Low buffer (1.2s ahead, real network congestion): 3 stalls MUST show bufPill
    opts.onBuffering(false);
    h.setStats({ buffered: 1.2 });
    opts.onBuffering(true); opts.onBuffering(false);
    opts.onBuffering(true); opts.onBuffering(false);
    opts.onBuffering(true);
    assert.equal(pill.classList.contains("is-on"), true, "Low-buffer network stall still shows lower-quality prompt");

    // 1c. Platform without stats().buffered: still offers step-down after 8s stall
    opts.onBuffering(false);
    h.setStats({});
    opts.onBuffering(true);
    h.flushTimers(8000);
    assert.equal(pill.classList.contains("is-on"), true, "Unknown buffer still triggers 8s network step-down");

    // 2. Cast-on-Pause banner hides when long-press menu or Enhance SDR picture opens
    opts.onBuffering(false);
    h.TV.osd.togglePlay(); // PAUSED -> schedules Cast banner (1200ms)
    h.flushTimers(1200);
    await Promise.resolve();
    await Promise.resolve();
    const castEl = h.ids.osd.querySelector(".osd__cast");
    assert.ok(castEl && castEl.classList.contains("is-on"), "Cast banner appears while paused");

    // Long-press Select opens VOD menu -> Cast banner must hide immediately
    h.TV._top.longOk();
    assert.equal(castEl.classList.contains("is-on"), false, "Long-press menu hides Cast banner");

    // Re-show Cast while paused (after closing menu), then open Enhance SDR picture -> Cast must hide
    h.ids.menu.classList.remove("is-open");
    h.TV.osd.togglePlay(); // PLAYING
    h.TV.osd.togglePlay(); // PAUSED
    h.flushTimers(1200);
    await Promise.resolve();
    await Promise.resolve();
    assert.equal(castEl.classList.contains("is-on"), true, "Cast banner re-appears on clean pause");

    const enhanceItem = h.getMenuItems().find(x => /Enhance SDR picture/i.test(x.label));
    assert.ok(enhanceItem, "Enhance SDR picture item exists in VOD menu");
    enhanceItem.run();
    assert.equal(castEl.classList.contains("is-on"), false, "Opening Enhance SDR picture hides Cast banner");

    // While Enhance SDR picture popup is open, even if a cast timer fires, it must stay hidden
    h.flushTimers(1200);
    await Promise.resolve();
    assert.equal(castEl.classList.contains("is-on"), false, "Cast banner cannot reappear over open picture panel");

    // 3. Mobile touchShow() matches Android TV's 1500 ms auto-hide timeout (not 3000 ms)
    h.TV._top.key(27); // close tone popup
    h.TV.osd.togglePlay(); // resume -> PLAYING
    h.ids.osd.classList.remove("is-shown");
    h.timers.length = 0;
    h.TV.osd.touchShow();
    assert.equal(h.ids.osd.classList.contains("is-shown"), true, "touchShow reveals OSD");
    const hideT = h.timers.find(t => !t.cleared && t.ms === 1500);
    assert.ok(hideT, "Mobile touchShow schedules 1500 ms auto-hide timer matching Android TV");
    assert.equal(h.timers.some(t => !t.cleared && t.ms === 3000), false, "No slow 3000 ms hide timer on mobile");
    h.flushTimers(1500);
    assert.equal(h.ids.osd.classList.contains("is-shown"), false, "Mobile OSD hides after 1500 ms");

    console.log("v162/v164 OSD buffer-aware step-down, Cast banner overlap & mobile 1.5s auto-hide checks passed");
})().catch(e => { console.error(e); process.exit(1); });

// Unit tests for Continue Watching completion reconciliation across sibling IDs, episode aliases, and D.finished export.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const root = path.join(__dirname, "..");
const store = Object.create(null);
const localStorage = {
    getItem: k => (k in store ? store[k] : null),
    setItem: (k, v) => { store[k] = String(v); },
    removeItem: k => { delete store[k]; },
    key: i => Object.keys(store)[i] || null,
    get length() { return Object.keys(store).length; }
};

const win = {
    localStorage,
    document: { addEventListener() {}, body: { classList: { contains: () => false } } },
    addEventListener() {},
    setTimeout, clearTimeout, setInterval, clearInterval,
    Date, Math, JSON, Object, Array, String, Number, RegExp, Promise, console,
    TV: {
        lang: "en",
        log() {},
        t: s => s,
        save: (k, v) => { store["apltv." + k] = JSON.stringify(v); },
        load: (k, d) => (("apltv." + k) in store ? JSON.parse(store["apltv." + k]) : d),
        pref: () => "",
        uid: () => "u1",
        smart: { fold: s => String(s || "").toLowerCase().replace(/[^a-z0-9]+/g, "") },
        meta: { known: () => null },
        stremio: { account: () => ({ id: "st0" }), knownHas: () => true, wantHas() {} }
    }
};
win.window = win;
vm.runInNewContext(fs.readFileSync(path.join(root, "app/js/data.js"), "utf8"), win);

const D = win.TV.data;
assert.equal(typeof D.finished, "function", "TV.data.finished is exported");
assert.equal(D.finished(5000, 5400, true), true, "Movie >90% is finished");
assert.equal(D.finished(4850, 5400, true), true, "Movie within last 10 min (>40 min runtime) is finished");
assert.equal(D.finished(1080, 5400, true), false, "Movie at 20% is not finished");
assert.equal(D.finished(2600, 3000, false), true, "Episode >85% is finished");
assert.equal(D.finished(600, 3000, false), false, "Episode at 20% is not finished");

// Seed catalog with two sibling movie IDs (same TMDB & title+year) and one series
const m1 = { id: "xt1|100", src: "xt1", kind: "movie", name: "Inception", title: "Inception", year: 2010, tmdb: "27205" };
const m1Alt = { id: "xt2|200", src: "xt2", kind: "movie", name: "Inception", title: "Inception", year: 2010, tmdb: "27205" };
const s1 = { id: "xt1|s50", src: "xt1", kind: "series", name: "My Name", title: "My Name", year: 2021, tmdb: "110356" };
const s1Alt = { id: "st0|st110356", src: "st0", kind: "series", name: "My Name", title: "My Name", year: 2021, tmdb: "110356" };
D.addVirtual(m1);
D.addVirtual(m1Alt);
D.addVirtual(s1);
D.addVirtual(s1Alt);

// 1. Movie stopped at 20% under m1, then completed directly under sibling ID m1Alt -> disappears from CW immediately
D.setResume(m1.id, { pos: 1080, dur: 5400, item: m1.id, ep: null });
assert.deepEqual(Array.from(D.continueWatching().map(x => x.item.id)), [m1.id], "m1 at 20% enters CW");
D.setResume(m1Alt.id, { pos: 5400, dur: 5400, item: m1Alt.id, ep: null, done: true });
assert.deepEqual(Array.from(D.continueWatching()), [], "Completing sibling movie m1Alt removes m1 from CW immediately");
assert.equal(D.resumeOf(m1.id).done, true, "Original sibling movie resume record is marked done");

// 2a. Episode stopped at 20% under Trakt alias s1|s1e1 -> completed directly via s1|ep1 -> s1|s1e1 marked done & CW cleared
win.TV.save("resume", {});
D.setResume(s1.id + "|s1e1", { pos: 600, dur: 3000, item: s1.id, ep: "s1e1", s: 1, e: 1, epLabel: "S1 E1" });
assert.equal(D.continueWatching().length, 1, "Trakt s1e1 alias at 20% enters CW");
D.setResume(s1.id + "|ep1", { pos: 3000, dur: 3000, item: s1.id, ep: "ep1", s: 1, e: 1, done: true },
    s1.id, { pos: 3000, dur: 3000, item: s1.id, ep: "ep1", s: 1, e: 1, epLabel: "S1 E1", series: true, done: true });
assert.deepEqual(Array.from(D.continueWatching()), [], "Stale s1|s1e1 alias does not resurrect completed series in CW");
assert.equal(D.resumeOf(s1.id + "|s1e1").done, true, "Trakt s1e1 alias marked done alongside ep1");

// 2b. Episode stopped at 20% under s1|s1e1, resumed via s1|ep1 (deduplicates stale unfinished alias), then completed -> CW empty
win.TV.save("resume", {});
D.setResume(s1.id + "|s1e1", { pos: 600, dur: 3000, item: s1.id, ep: "s1e1", s: 1, e: 1, epLabel: "S1 E1" });
D.setResume(s1.id + "|ep1", { pos: 900, dur: 3000, item: s1.id, ep: "ep1", s: 1, e: 1, epLabel: "S1 E1" },
    s1.id, { pos: 900, dur: 3000, item: s1.id, ep: "ep1", s: 1, e: 1, epLabel: "S1 E1", series: true });
assert.equal(D.resumeOf(s1.id + "|s1e1"), null, "Duplicate unfinished s1e1 alias cleaned up on progress update");
assert.equal(D.continueWatching().length, 1, "Series stays single entry in CW");
D.setResume(s1.id + "|ep1", { pos: 3000, dur: 3000, item: s1.id, ep: "ep1", s: 1, e: 1, done: true },
    s1.id, { pos: 3000, dur: 3000, item: s1.id, ep: "ep1", s: 1, e: 1, epLabel: "S1 E1", series: true, done: true });
assert.deepEqual(Array.from(D.continueWatching()), [], "Completed series clears CW cleanly");

// 3. Episode 1 stopped at 20% on s1, completed directly under sibling series s1Alt -> s1 removed from CW
win.TV.save("resume", {});
D.setResume(s1.id + "|ep1", { pos: 600, dur: 3000, item: s1.id, ep: "ep1", s: 1, e: 1, epLabel: "S1 E1" },
    s1.id, { pos: 600, dur: 3000, item: s1.id, ep: "ep1", s: 1, e: 1, epLabel: "S1 E1", series: true });
assert.deepEqual(Array.from(D.continueWatching().map(x => x.item.id)), [s1.id]);
D.setResume(s1Alt.id + "|ep_alt1", { pos: 3000, dur: 3000, item: s1Alt.id, ep: "ep_alt1", s: 1, e: 1, done: true },
    s1Alt.id, { pos: 3000, dur: 3000, item: s1Alt.id, ep: "ep_alt1", s: 1, e: 1, epLabel: "S1 E1", series: true, done: true });
assert.deepEqual(Array.from(D.continueWatching()), [], "Completing sibling series s1Alt removes s1 from CW immediately");

console.log("ALL continue watching completion reconciliation unit checks passed");

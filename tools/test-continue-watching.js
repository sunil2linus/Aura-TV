// Unit tests for Continue Watching completion reconciliation across sibling IDs, non-Latin titles,
// conflicting TMDB IDs, episode replay ordering (S1E5 vs S1E1), D.finished export, and 1,500-entry performance.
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
        meta: { known: () => null },
        stremio: { account: () => ({ id: "st0" }), knownHas: () => true, wantHas() {} }
    }
};
win.window = win;
// Load the REAL smart.js (never a simplified stub) so non-Latin fold() behavior is exercised faithfully.
vm.runInNewContext(fs.readFileSync(path.join(root, "app/js/smart.js"), "utf8"), win);
vm.runInNewContext(fs.readFileSync(path.join(root, "app/js/data.js"), "utf8"), win);

const D = win.TV.data;
assert.equal(typeof D.finished, "function", "TV.data.finished is exported");
assert.equal(D.finished(5000, 5400, true), true, "Movie >90% is finished");
assert.equal(D.finished(4850, 5400, true), true, "Movie within last 10 min (>40 min runtime) is finished");
assert.equal(D.finished(1080, 5400, true), false, "Movie at 20% is not finished");
assert.equal(D.finished(2600, 3000, false), true, "Episode >85% is finished");
assert.equal(D.finished(600, 3000, false), false, "Episode at 20% is not finished");

// Seed virtual catalog items
const m1 = { id: "xt1|100", src: "xt1", kind: "movie", name: "Inception", title: "Inception", year: 2010, tmdb: "27205" };
const m1Alt = { id: "xt2|200", src: "xt2", kind: "movie", name: "Inception", title: "Inception", year: 2010, tmdb: "27205" };
const mSameA = { id: "xt1|301", src: "xt1", kind: "movie", name: "Home", title: "Home", year: 2024, tmdb: "111001" };
const mSameB = { id: "xt2|302", src: "xt2", kind: "movie", name: "Home", title: "Home", year: 2024, tmdb: "222002" };
const mTeA = { id: "xt1|401", src: "xt1", kind: "movie", name: "సూర్యుడు", title: "సూర్యుడు", year: 2025, tmdb: "333001" };
const mTeB = { id: "xt2|402", src: "xt2", kind: "movie", name: "వర్షం", title: "వర్షం", year: 2025, tmdb: "333002" };
const mTeNoIdA = { id: "xt1|403", src: "xt1", kind: "movie", name: "సూర్యుడు", title: "సూర్యుడు", year: 2025 };
const mTeNoIdB = { id: "xt2|404", src: "xt2", kind: "movie", name: "వర్షం", title: "వర్షం", year: 2025 };
const mJaA = { id: "xt1|501", src: "xt1", kind: "movie", name: "太陽", title: "太陽", year: 2025, tmdb: "444001" };
const mJaB = { id: "xt2|502", src: "xt2", kind: "movie", name: "月光", title: "月光", year: 2025, tmdb: "444002" };
const s1 = { id: "xt1|s50", src: "xt1", kind: "series", name: "My Name", title: "My Name", year: 2021, tmdb: "110356" };
const s1Alt = { id: "st0|st110356", src: "st0", kind: "series", name: "My Name", title: "My Name", year: 2021, tmdb: "110356" };
[m1, m1Alt, mSameA, mSameB, mTeA, mTeB, mTeNoIdA, mTeNoIdB, mJaA, mJaB, s1, s1Alt].forEach(x => D.addVirtual(x));

// 1. Same movie & TMDB ID across sources -> one card, then none after completion
D.setResume(m1.id, { pos: 1080, dur: 5400, item: m1.id, ep: null });
assert.deepEqual(Array.from(D.continueWatching().map(x => x.item.id)), [m1.id], "m1 at 20% enters CW");
D.setResume(m1Alt.id, { pos: 5400, dur: 5400, item: m1Alt.id, ep: null, done: true });
assert.deepEqual(Array.from(D.continueWatching()), [], "Completing sibling movie m1Alt removes m1 from CW immediately");
assert.equal(D.resumeOf(m1.id).done, true, "Original sibling movie resume record is marked done");

// 2. P0: Same English title and year, DIFFERENT TMDB IDs -> must remain independent
win.TV.save("resume", {});
D.setResume(mSameA.id, { pos: 1080, dur: 5400, item: mSameA.id, ep: null });
D.setResume(mSameB.id, { pos: 1080, dur: 5400, item: mSameB.id, ep: null });
assert.equal(D.continueWatching().length, 2, "Two distinct movies sharing title+year but different TMDB IDs both appear in CW");
D.setResume(mSameB.id, { pos: 5400, dur: 5400, item: mSameB.id, ep: null, done: true });
assert.deepEqual(Array.from(D.continueWatching().map(x => x.item.id)), [mSameA.id], "Completing mSameB preserves mSameA in CW");
assert.equal(D.resumeOf(mSameA.id).pos, 1080, "mSameA playhead untouched");
assert.equal(!!D.resumeOf(mSameA.id).done, false, "mSameA not marked done");

// 3. P0: Telugu titles సూర్యుడు & వర్షం, same year (with AND without TMDB IDs) -> must remain independent
win.TV.save("resume", {});
D.setResume(mTeA.id, { pos: 1080, dur: 5400, item: mTeA.id, ep: null });
D.setResume(mTeB.id, { pos: 1080, dur: 5400, item: mTeB.id, ep: null });
assert.equal(D.continueWatching().length, 2, "Distinct Telugu films (with TMDB) both appear in CW");
D.setResume(mTeB.id, { pos: 5400, dur: 5400, item: mTeB.id, ep: null, done: true });
assert.deepEqual(Array.from(D.continueWatching().map(x => x.item.id)), [mTeA.id], "Completing వర్షం preserves సూర్యుడు");
assert.equal(D.resumeOf(mTeA.id).pos, 1080);

win.TV.save("resume", {});
D.setResume(mTeNoIdA.id, { pos: 1080, dur: 5400, item: mTeNoIdA.id, ep: null });
D.setResume(mTeNoIdB.id, { pos: 1080, dur: 5400, item: mTeNoIdB.id, ep: null });
assert.equal(D.continueWatching().length, 2, "Distinct Telugu films (without TMDB) both appear in CW");
D.setResume(mTeNoIdB.id, { pos: 5400, dur: 5400, item: mTeNoIdB.id, ep: null, done: true });
assert.deepEqual(Array.from(D.continueWatching().map(x => x.item.id)), [mTeNoIdA.id], "Without TMDB IDs, Telugu films still stay distinct");

// 4. P0: Japanese titles 太陽 & 月光, same year, different IDs -> must remain independent
win.TV.save("resume", {});
D.setResume(mJaA.id, { pos: 1080, dur: 5400, item: mJaA.id, ep: null });
D.setResume(mJaB.id, { pos: 1080, dur: 5400, item: mJaB.id, ep: null });
assert.equal(D.continueWatching().length, 2, "Distinct Japanese films both appear in CW");
D.setResume(mJaB.id, { pos: 5400, dur: 5400, item: mJaB.id, ep: null, done: true });
assert.deepEqual(Array.from(D.continueWatching().map(x => x.item.id)), [mJaA.id], "Completing 月光 preserves 太陽");
assert.equal(D.resumeOf(mJaA.id).pos, 1080);

// 5. P1: Partway through S1E5 (650 s) on provider A, finish S1E1 on provider B -> S1E5 must stay visible & retain 650 s
win.TV.save("resume", {});
D.setResume(s1.id + "|ep5", { pos: 650, dur: 3000, item: s1.id, ep: "ep5", s: 1, e: 5, epLabel: "S1 E5" },
    s1.id, { pos: 650, dur: 3000, item: s1.id, ep: "ep5", s: 1, e: 5, epLabel: "S1 E5", series: true });
D.setResume(s1Alt.id + "|ep1", { pos: 3000, dur: 3000, item: s1Alt.id, ep: "ep1", s: 1, e: 1, done: true },
    s1Alt.id, { pos: 3000, dur: 3000, item: s1Alt.id, ep: "ep1", s: 1, e: 1, epLabel: "S1 E1", series: true, done: true });
assert.deepEqual(Array.from(D.continueWatching().map(x => x.item.id)), [s1.id], "Replaying S1E1 on provider B keeps S1E5 visible in CW");
assert.equal(D.resumeOf(s1.id).pos, 650, "S1E5 summary playhead preserved");
assert.equal(!!D.resumeOf(s1.id).done, false, "S1E5 summary not marked done");

// 6a. Episode stopped at 20% under Trakt alias s1|s1e1 -> completed directly via s1|ep1 -> s1|s1e1 marked done & CW cleared
win.TV.save("resume", {});
D.setResume(s1.id + "|s1e1", { pos: 600, dur: 3000, item: s1.id, ep: "s1e1", s: 1, e: 1, epLabel: "S1 E1" });
assert.equal(D.continueWatching().length, 1, "Trakt s1e1 alias at 20% enters CW");
D.setResume(s1.id + "|ep1", { pos: 3000, dur: 3000, item: s1.id, ep: "ep1", s: 1, e: 1, done: true },
    s1.id, { pos: 3000, dur: 3000, item: s1.id, ep: "ep1", s: 1, e: 1, epLabel: "S1 E1", series: true, done: true });
assert.deepEqual(Array.from(D.continueWatching()), [], "Stale s1|s1e1 alias does not resurrect completed series in CW");
assert.equal(D.resumeOf(s1.id + "|s1e1").done, true, "Trakt s1e1 alias marked done alongside ep1");

// 6b. Episode stopped at 20% under s1|s1e1, resumed via s1|ep1 (deduplicates stale unfinished alias), then completed -> CW empty
win.TV.save("resume", {});
D.setResume(s1.id + "|s1e1", { pos: 600, dur: 3000, item: s1.id, ep: "s1e1", s: 1, e: 1, epLabel: "S1 E1" });
D.setResume(s1.id + "|ep1", { pos: 900, dur: 3000, item: s1.id, ep: "ep1", s: 1, e: 1, epLabel: "S1 E1" },
    s1.id, { pos: 900, dur: 3000, item: s1.id, ep: "ep1", s: 1, e: 1, epLabel: "S1 E1", series: true });
assert.equal(D.resumeOf(s1.id + "|s1e1"), null, "Duplicate unfinished s1e1 alias cleaned up on progress update");
assert.equal(D.continueWatching().length, 1, "Series stays single entry in CW");
D.setResume(s1.id + "|ep1", { pos: 3000, dur: 3000, item: s1.id, ep: "ep1", s: 1, e: 1, done: true },
    s1.id, { pos: 3000, dur: 3000, item: s1.id, ep: "ep1", s: 1, e: 1, epLabel: "S1 E1", series: true, done: true });
assert.deepEqual(Array.from(D.continueWatching()), [], "Completed series clears CW cleanly");

// 7. Same episode completed directly under sibling series s1Alt -> s1 removed from CW
win.TV.save("resume", {});
D.setResume(s1.id + "|ep1", { pos: 600, dur: 3000, item: s1.id, ep: "ep1", s: 1, e: 1, epLabel: "S1 E1" },
    s1.id, { pos: 600, dur: 3000, item: s1.id, ep: "ep1", s: 1, e: 1, epLabel: "S1 E1", series: true });
assert.deepEqual(Array.from(D.continueWatching().map(x => x.item.id)), [s1.id]);
D.setResume(s1Alt.id + "|ep_alt1", { pos: 3000, dur: 3000, item: s1Alt.id, ep: "ep_alt1", s: 1, e: 1, done: true },
    s1Alt.id, { pos: 3000, dur: 3000, item: s1Alt.id, ep: "ep_alt1", s: 1, e: 1, epLabel: "S1 E1", series: true, done: true });
assert.deepEqual(Array.from(D.continueWatching()), [], "Completing same episode on sibling series s1Alt removes s1 from CW immediately");

// A listing with no ID must never bridge two unrelated movies with the same title and year.
win.TV.save("resume", {});
const unknown = { ...mSameA, id: "xt3|300", tmdb: "" };
const conflict = { ...mSameA, id: "xt4|300", imdb: "tt2222222" };
const first = { ...mSameA, id: "xt5|300", imdb: "tt1111111" };
[unknown, conflict, first].forEach(x => D.addVirtual(x));
for (const m of [first, mSameB]) D.setResume(m.id, {item:m.id, pos:1080, dur:5400});
for (const m of [unknown, conflict]) D.setResume(m.id, {item:m.id, pos:5400, dur:5400, done:true});
assert.equal(D.continueWatching().length, 2);
for (const m of [first, mSameB]) assert.equal(D.resumeOf(m.id).pos, 1080);

win.TV.save("resume", {});
const guessed = { ...mSameA, id:"xt6|300", _lookupTmdb:mSameA.tmdb };
D.addVirtual(guessed);
win.TV.meta.known = () => ({tmdbId:mSameA.tmdb, imdbId:"tt1111111"});
D.setResume(first.id, {item:first.id, pos:1080, dur:5400});
D.setResume(guessed.id, {item:guessed.id, pos:5400, dur:5400, done:true, taste:{tmdb:first.tmdb}});
assert.equal(D.resumeOf(first.id).pos, 1080, "a title-based lookup cannot overwrite provider progress");
assert.equal(D.continueWatching().length, 1);
win.TV.meta.known = () => null;

for (const variant of ["same provider", "missing coordinates", "cross-provider suggestion"]) {
    win.TV.save("resume", {});
    const active = {item:s1.id, ep:"ep5", s:1, e:5, pos:650, dur:3000};
    D.setResume(s1.id+"|ep5", active, s1.id, {...active, series:true}, {remoteAt:1000});
    const id = variant === "same provider" ? s1.id : s1Alt.id;
    const end = {item:id, ep:"pilot", pos:3000, dur:3000, done:true};
    if (variant !== "missing coordinates") Object.assign(end, {s:1, e:1});
    const summary = variant === "cross-provider suggestion"
        ? {item:id, series:true, ep:"ep2", s:1, e:2, pos:0, dur:0, upNext:true}
        : {...end, series:true};
    D.setResume(id+"|pilot", end, id, summary, {remoteAt:2000});
    assert.deepEqual(Array.from(D.continueWatching(), x=>[x.resume.e,x.resume.pos]), [[5,650]], variant);
    assert.equal(D.resumeOf(s1.id).ep, "ep5", "opening the show resumes the active episode");
}

// 8. P1 performance: 1,500 active entries should build Continue Watching cleanly without quadratic/double-fold blowup
win.TV.save("resume", {});
const bulk = {};
for (let i = 0; i < 1500; i++) {
    const id = "st0|mt" + (800000 + i);
    D.addVirtual({ id, src: "st0", kind: "movie", name: "Movie " + i, title: "Movie " + i, year: 2024, tmdb: String(800000 + i) });
    bulk[id] = { pos: 600, dur: 5400, item: id, ep: null, at: 1000000 + i };
}
win.TV.save("resume", bulk);
const t0 = Date.now();
const cwBulk = D.continueWatching();
const elapsed = Date.now() - t0;
assert.equal(cwBulk.length, 20, "1,500-entry CW capped at 20 items");
assert.ok(elapsed < 100, "1,500-entry CW stays fast (" + elapsed + " ms)");

console.log("ALL continue watching identity, episode replay, and performance checks passed (" + elapsed + " ms for 1,500 entries)");

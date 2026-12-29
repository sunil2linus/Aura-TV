// Exercise the real tone menu actions, including clients with an older Android bridge.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const source = fs.readFileSync(path.join(__dirname, "../app/js/osd.js"), "utf8");
function action(name) {
    const start = source.indexOf("    function " + name + "(");
    assert.ok(start >= 0);
    return source.slice(start, source.indexOf("\n    }", start) + 6);
}
for (const split of [true, false]) {
    const fields = ["custom", "100", "100", "0", "0", "auto"].map((value, key) => ({
        key, value, options: [[value, value], ["10", "10"]]
    }));
    const saves = [], frames = [];
    const ctx = {
        TV: {
            tone: {
                session: () => 7, mode: () => "sdr", canSplit: () => split,
                sdrFields: fields, read: f => f.value,
                apply: (id, values, mode, preview) => {
                    frames.push([id, values[3], mode, !!preview]);
                    return true;
                }
            },
            setPref: (key, value) => saves.push([key, value]),
            player: {state: () => "PLAYING"}, toast() {}
        },
        pop: null, popEl: {}, root: {classList: {add() {}, toggle() {}}},
        lineTimer: 0, clearInterval, esc: x => x, show() {}, updateTonePanel() {}, closePop() {}
    };
    vm.runInNewContext(["toneFieldsFor", "openTone", "toneAction", "popKey"].map(action).join("\n"), ctx);
    ctx.openTone();
    assert.equal(ctx.popEl.innerHTML.includes("Split screen"), split);
    ctx.toneAction(3, 1);
    if (split) {
        ctx.toneAction(7, 0);
        assert.deepEqual(frames.at(-1), [7, "10", "sdr", true]);
        ctx.popKey(4);
        assert.deepEqual(frames.at(-1), [7, "10", "sdr", false]);
    }
    assert.deepEqual(saves, []);
    ctx.toneAction(split ? 9 : 8, 0);
    assert.deepEqual(saves, [[3, "10"]]);
}

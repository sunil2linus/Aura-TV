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

// Preview, compare, reset and save with the optional seventh field.
{
    const values = ["projector", "0", "0", "0", "0", "perf", "0"];
    const frames = [], saves = [];
    const fields = values.map((value, key) => ({key, value, options:[[value, value]]}));
    fields[6].options = [["0","Off"],["60","60%"],["70","70%"]];
    const ctx = {
        TV:{
            tone:{
                session:()=>9, mode:()=>"sdr", canSplit:()=>true, read:f=>f.value, sdrFields:fields,
                presets:{projector:["90","0","20","0"],off:["0","0","0","0"]},
                presetBrightness:p=>p==="projector"?"60":"0", defaultSdrPreset:()=>"off",
                apply:(id, v)=>{frames.push(Array.from(v));return true;}
            },
            player:{state:()=>"PLAYING"},setPref:(k,v)=>saves.push([k,v]),toast(){}
        },
        pop:null,popEl:{},root:{classList:{add(){},toggle(){}}},lineTimer:0,
        clearInterval,esc:x=>x,show(){},updateTonePanel(){},closePop(){}
    };
    vm.runInNewContext(["toneFieldsFor","openTone","toneAction"].map(action).join("\n"),ctx);
    ctx.openTone();
    ctx.toneAction(6,1);
    assert.deepEqual(frames.at(-1),["custom","90","0","20","0","perf","70"]);
    ctx.toneAction(7,0);
    assert.deepEqual(frames.at(-1),["projector","90","0","20","0","perf","60"]);
    ctx.toneAction(7,0);
    ctx.toneAction(10,0);
    assert.ok(saves.some(([k,v])=>k===6 && v==="70"));
    ctx.openTone();
    ctx.toneAction(9,0);
    assert.deepEqual(frames.at(-1),["off","0","0","0","0","auto","0"]);
}

// A cold pass must land where it started aiming, including across short and tall shelves.
const assert = require('node:assert/strict');
const L = require('./lib');

(async () => {
    const {page, ctx} = await L.open('tv');
    try {
        await page.evaluate(() => {
            TV.SMALL = false;
            document.body.classList.remove('is-light');
            const rows = Array.from({length:16}, (_, i) => {
                const wide = i % 2 === 1;
                const items = Array.from({length:12}, (_, j) => ({
                    id:i+'-'+j, kind:'movie', title:'Title '+i+'-'+j,
                    poster:'/icon.png?p='+i+'-'+j, backdrop:'/icon.png?w='+i+'-'+j
                }));
                return {title:'Row '+i, kind:wide?'wide':'poster', items, all:items,
                    make:wide ? it => TV.card.wide(it, {}) : undefined};
            });
            const v = TV.vodView({id:'home', data:async()=>({rows}), more:async()=>false, items:async()=>[]});
            TV.views.home.hide();
            TV.views.home = v;
            v.show();
            TV.shell.refreshView();
            TV.shell.toView();
        });
        await page.waitForTimeout(850);
        await page.evaluate(() => {
            qa.page = document.querySelector('#v-home .home');
            qa.rows = Array.from(qa.page.querySelectorAll('.row'));
            qa.top = () => qa.rows.map(r => r.offsetTop);
            qa.index = () => qa.rows.findIndex(r => r.classList.contains('is-active'));
            qa.before = qa.top();
        });
        if (await page.evaluate(() => qa.index() < 0)) await L.key(page,'DOWN',1,900);
        const samples = [];
        for (let i=0; i<10; i++) {
            const step = await page.evaluate(async () => {
                const start = qa.index(), t0 = performance.now(), frames = [];
                const key = TV.KEY.DOWN;
                __aplKey('keydown', key, false);
                setTimeout(() => __aplKey('keyup', key, false), 85);
                await new Promise(done => requestAnimationFrame(function frame(t) {
                    frames.push([t-t0,new DOMMatrixReadOnly(getComputedStyle(qa.page).transform).m42]);
                    if (t-t0 < 840) requestAnimationFrame(frame); else done();
                }));
                const gaps = frames.slice(1).map(([t],j) => t-frames[j][0]);
                return {distance:qa.index()-start, stable:qa.top().every((n,j)=>n===qa.before[j]),
                    reversal:frames.some((f,j)=>j && f[1]>frames[j-1][1]+0.5),
                    prepared:qa.page.querySelectorAll('.row.is-near').length,
                    longest:Math.round(Math.max(...gaps)), slow:gaps.filter(ms=>ms>25).length};
            });
            samples.push(step);
        }
        console.log('First pass', JSON.stringify(samples));
        assert.ok(samples.every(s=>s.distance===1 && !s.reversal), 'one step per tap with no backtracking');
        assert.ok(samples.every(s=>s.stable), 'wide and poster offsets stay constant on first visit');
        assert.ok(samples.every(s=>s.prepared>0 && s.prepared<=4), 'bounded TV pre-render window');
        assert.deepEqual(await page.evaluate(()=>qa.errors), []);
    } finally { await ctx.close(); }
})().catch(e=>{ console.error('FAIL',e); process.exitCode=1; }).finally(L.close);

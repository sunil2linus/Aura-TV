// A cold pass must land where it started aiming, including across short and tall shelves.
const assert = require('node:assert/strict');
const L = require('./lib');
const experimental = process.argv.includes('--experimental');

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
            qa.rowReads = 0;
            const offset = Object.getOwnPropertyDescriptor(HTMLElement.prototype, 'offsetTop').get;
            for (const row of qa.rows) Object.defineProperty(row, 'offsetTop', {
                get() { if (qa.inKey) qa.rowReads++; return offset.call(this); }
            });
        });
        if (await page.evaluate(() => qa.index() < 0)) await L.key(page,'DOWN',1,900);
        const samples = [];
        for (let i=0; i<10; i++) {
            const step = await page.evaluate(async () => {
                const start = qa.index(), t0 = performance.now(), frames = [];
                const key = TV.KEY.DOWN;
                const send = type => {
                    qa.inKey = true;
                    try { __aplKey(type, key, false); } finally { qa.inKey = false; }
                };
                send('keydown');
                setTimeout(() => send('keyup'), 85);
                await new Promise(done => requestAnimationFrame(function frame(t) {
                    frames.push([t-t0,new DOMMatrixReadOnly(getComputedStyle(qa.page).transform).m42]);
                    if (t-t0 < 840) requestAnimationFrame(frame); else done();
                }));
                const gaps = frames.slice(1).map(([t],j) => t-frames[j][0]);
                return {distance:qa.index()-start, stable:qa.top().every((n,j)=>n===qa.before[j]),
                    reversal:frames.some((f,j)=>j && f[1]>frames[j-1][1]+0.5),
                    prepared:qa.page.querySelectorAll('.row.is-near').length, cards:qa.page.querySelectorAll('.row .card').length,
                    longest:Math.round(Math.max(...gaps)), slow:gaps.filter(ms=>ms>25).length};
            });
            samples.push(step);
        }
        console.log('First pass', JSON.stringify(samples));
        const reads = await page.evaluate(() => qa.rowReads);
        console.log('Row offset reads during key events', reads);
        if (process.argv.includes('--optimized')) {
            assert.equal(reads, 0);
            assert.ok(samples.every(s => s.cards === 201));
        }
        if (experimental) {
            assert.equal(reads, 0);
            assert.ok(samples.every(s => s.cards > 0 && s.cards <= 6*13));
        }
        assert.ok(samples.every(s=>s.distance===1 && !s.reversal), 'one step per tap with no backtracking');
        assert.ok(samples.every(s=>s.stable), 'wide and poster offsets stay constant on first visit');
        assert.ok(samples.every(s=>s.prepared>0 && s.prepared<=(experimental ? 6 : 4)), 'bounded TV pre-render window');
        await page.waitForTimeout(300);
        const primed = await page.evaluate(() => {
            const row = qa.rows[qa.index()]._strip;
            row.focus(2);
            return qa.rows.filter(r => r.classList.contains('is-near')).map(r => {
                const s = r._strip, cursor = s.cards[s.index];
                return r.querySelectorAll('.is-cursor').length === 1 &&
                    cursor.classList.contains('is-cursor') && !r.querySelector('.is-lift') &&
                    getComputedStyle(cursor).willChange === 'transform';
            });
        });
        assert.ok(primed.length && primed.every(Boolean), 'one prepared cursor per nearby shelf after horizontal focus');
        assert.deepEqual(await page.evaluate(()=>qa.errors), []);
    } finally { await ctx.close(); }
})().catch(e=>{ console.error('FAIL',e); process.exitCode=1; }).finally(L.close);

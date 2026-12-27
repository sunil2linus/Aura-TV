// Poster depth: the focused TV poster leans and settles once. Not while a row or the page is held, on phones, in Light Mode or with animations off.
const assert = require('node:assert/strict');
const L = require('./lib');

(async () => {
    const { page, ctx } = await L.open('tv');
    await L.mountHome(page, { extraRows: 12 });
    await page.evaluate(() => TV.shell.toView());
    for (let i = 0; i < 4 && !await page.evaluate(() => !!document.querySelector('.row .card.is-focused')); i++) await L.key(page, 'DOWN', 1, 500);
    await page.waitForTimeout(1200);
    const lean = () => page.evaluate(() => document.getAnimations().filter(a => a.animationName === 'cardSettle').length);
    assert.equal(await lean(), 0, 'at rest');
    await L.key(page, 'RIGHT', 1, 150);
    assert.equal(await lean(), 1, 'one poster leans as the focus comes');
    const mid = await page.evaluate(() => { const a = document.getAnimations().find(x => x.animationName === 'cardSettle'); a.pause(); a.currentTime = 235; return getComputedStyle(a.effect.target).transform; });
    assert.match(mid, /^matrix3d/);
    await page.evaluate(() => document.getAnimations().forEach(a => a.finish()));
    assert.equal(await page.evaluate(() => getComputedStyle(document.querySelector('.card.is-focused .card__art')).transform), 'none', 'flat again');
    // A two-tap burst previously leaned on the final step, even without a hold.
    await page.waitForTimeout(550);
    await L.key(page, 'RIGHT', 2, 55);
    const burst = await page.evaluate(async () => {
        const row = document.querySelector('.row.is-active');
        const first = row._strip.index;
        let lean = false;
        const start = performance.now();
        await new Promise(done => requestAnimationFrame(function sample(t) {
            if (row.getAnimations({subtree:true}).some(a => a.animationName === 'cardSettle')) lean = true;
            if (t-start < 850) requestAnimationFrame(sample); else done();
        }));
        return [lean, row._strip.index - first];
    });
    assert.deepEqual(burst, [false,1], 'queued second step stays flat through landing');
    await L.key(page, 'LEFT', 1, 220);
    assert.equal(await lean(), 1, 'single steps regain depth');
    const hold = (key, ms) => page.evaluate(async ([key, ms]) => {
        __aplKey('keydown', TV.KEY[key], false);
        const r = setInterval(() => __aplKey('keydown', TV.KEY[key], true), 72);
        await new Promise(d => setTimeout(d, ms));
        const n = document.getAnimations().filter(a => a.animationName === 'cardSettle').length;
        clearInterval(r); __aplKey('keyup', TV.KEY[key], false);
        return n;
    }, [key, ms]);
    assert.equal(await hold('DOWN', 1300), 0, 'none while rows are held');
    await page.waitForTimeout(1500);
    assert.equal(await page.evaluate(() => !!document.querySelector('.is-gliding')), false);
    assert.equal(await hold('RIGHT', 1300), 0, 'none while a row is held');
    await page.waitForTimeout(1500);
    for (const cls of ['is-light', 'is-mobile', 'reduce-motion']) {
        await page.evaluate(c => document.body.classList.add(c), cls);
        await L.key(page, 'LEFT', 1, 150);
        assert.equal(await lean(), 0, cls);
        await page.evaluate(c => document.body.classList.remove(c), cls);
        await page.waitForTimeout(900);
    }
    assert.deepEqual(await page.evaluate(() => qa.errors), []);
    await ctx.close();
    console.log('OK depth on focus only, off while held, in Light Mode, on phones and with animations off');
})().catch(e => { console.error(e); process.exitCode = 1; }).finally(L.close);

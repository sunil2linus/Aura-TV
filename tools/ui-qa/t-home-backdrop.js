// Check the backdrop while Down is still held, before release can repaint Home.
const assert = require('node:assert/strict');
const L = require('./lib');

(async () => {
    const {page, ctx} = await L.open('tv');
    try {
        for (const mode of ['classic', 'optimized', 'experimental']) {
            await page.evaluate(m => TV.setPref('homeMode', m), mode);
            await L.mountHome(page, {extraRows:22, hero:true});
            await page.evaluate(() => {
                TV.shell.toView();
                qa.rows = Array.from(document.querySelectorAll('#v-home .home .row'), r => r._strip);
                qa.rows[0]._row.keepHero = true;
                qaView.key(TV.KEY.DOWN);
                qa.bg = () => Array.from(document.querySelectorAll('#bg .bg__img')).some(
                    el => el.style.backgroundImage || el.classList.contains('is-on') || el.classList.contains('is-fading'));
            });
            await page.waitForFunction(() => qa.bg(), null, {timeout:5000});
            const down = await page.evaluate(() => {
                __aplKey('keydown', TV.KEY.DOWN, false);
                return [qa.bg(), document.querySelector('#bg').classList.contains('has-aura')];
            });
            assert.deepEqual(down, [false,false], mode + ' clears artwork and tint on keydown');
            await page.waitForTimeout(780);
            assert.equal(await page.evaluate(() => qa.bg()), false, mode + ' held');
            await page.evaluate(() => __aplKey('keyup', TV.KEY.DOWN, false));
            await page.waitForTimeout(920);
            assert.equal(await page.evaluate(() => qa.bg()), false, mode + ' release');
            if (mode === 'optimized') {
                const stats = await page.evaluate(() => ({
                    fixed:qa.rows.every(s => s.cards.length === s.items.length),
                    loaded:qa.rows.filter(s => s.cards.some(c => c._loaded)).length,
                    delay:getComputedStyle(document.querySelector('#v-home .row.is-active .row__strip')).transitionDuration
                }));
                assert.ok(stats.fixed && stats.loaded > 1 && stats.loaded <= 9, JSON.stringify(stats));
                assert.equal(stats.delay, '0.756s');
            }
            await page.evaluate(() => {
                for (let n=0; n<25 && !qa.rows[0].active; n++) qaView.key(TV.KEY.UP);
            });
            await page.waitForFunction(() => qa.bg() && qa.rows[0].active, null, {timeout:5000});
            console.log('OK', mode, 'hero clears before release and returns on Continue Watching');
        }
        assert.deepEqual(await page.evaluate(() => qa.errors), []);
    } finally { await ctx.close(); }
})().catch(e=>{ console.error(e); process.exitCode=1; }).finally(L.close);

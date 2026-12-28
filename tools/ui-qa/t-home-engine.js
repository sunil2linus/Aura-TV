// Navigate beyond both the mounted shelf window and the detached card cache.
const assert = require('node:assert/strict');
const L = require('./lib');

async function settings(page) {
    await page.evaluate(() => TV.shell.go('settings', true));
    await page.locator('#v-settings .set2__cat').filter({hasText:'Display & Content'}).evaluate(el => el._catRun());
    return page.locator('#v-settings .srow').filter({hasText:'Home mode'});
}

(async () => {
    const {page, ctx} = await L.open('tv');
    try {
        assert.equal(await page.locator('#v-home .home--experimental').count(), process.argv.includes('--experimental') ? 1 : 0);
        await page.evaluate(() => TV.setPref('experimentalHome', true));
        await L.mountHome(page, {extraRows:35});
        await page.evaluate(() => {
            TV.shell.toView();
            qa.shelves = () => Array.from(document.querySelectorAll('#v-home .home--experimental .row'), r => r._strip);
            qa.mounted = () => qa.shelves().filter(s => s.cards.length);
            qa.focused = () => document.querySelector('#v-home .row.is-active .card.is-focused')._vodItem.id;
            qa.first = qa.shelves()[0];
            qa.first.focus(6);
        });
        assert.equal(await page.evaluate(() => qa.focused()), 'a6');
        for (const small of [false, true]) {
            await page.evaluate(x => { TV.SMALL = x; }, small);
            await L.key(page, 'DOWN', 10, 115);
            await page.waitForTimeout(800);
            const state = await page.evaluate(() => ({
                mounted:qa.mounted().length, spares:qa.shelves().filter(s => s.spare).length,
                retired:!qa.first.cards.length && !qa.first.spare,
                active:qa.shelves().findIndex(s => s.active),
                loaded:qa.mounted().every(s => s.cards.some(c => c._loaded)),
                aligned:qa.mounted().every(s => s.homeTop === s.root.offsetTop + parseFloat(getComputedStyle(s.root).paddingTop))
            }));
            assert.deepEqual(state,{mounted:small?5:6, spares:small?1:2, retired:true, active:10, loaded:true, aligned:true});
            // Move a title while its shelf has no card nodes.
            await page.evaluate(() => {
                qaRows[0].items.unshift(qaRows[0].items.pop());
                qaView.tasteChanged();
            });
            await page.waitForFunction(() => qa.first.current().id === 'a6' && qa.first.items[0].id === qaRows[0].items[0].id,
                null, {timeout:10000});
            await L.key(page, 'UP', 10, 120);
            await page.waitForTimeout(800);
            assert.equal(await page.evaluate(() => qa.focused()), 'a6');
            assert.equal(await page.locator('#v-home .wfocus .is-cur .wfocus__title').textContent(), 'a 6');
        }
        await page.evaluate(() => {
            qa.first.focus(qa.first.items.length - 1);
            qaView.ok();
        });
        assert.ok(await page.evaluate(() => qaView.inGrid()));
        await L.key(page, 'BACKSPACE');
        assert.equal(await page.evaluate(() => qaView.inGrid()), false);
        await page.evaluate(() => {
            qaView.hide();
            TV.setPref('experimentalHome', false);
        });
        await page.waitForTimeout(500);
        assert.equal(await page.evaluate(() => qa.mounted().some(s => s.cards.some(c => c._loaded))), false);
        await L.mountHome(page, {extraRows:8});
        assert.equal(await page.locator('#v-home .home--experimental').count(), 0);
        assert.ok(await page.locator('#v-home .row .card').count() > 100);
        const row = await settings(page);
        assert.equal(await row.count(), 1);
        assert.deepEqual(await row.evaluate(el => {
            let choices;
            const menu = TV.menu;
            TV.menu = (_, list) => { choices = list; };
            el._srowRun();
            TV.menu = menu;
            choices[1].run();
            return [choices.map(x => x.label), JSON.parse(localStorage.getItem('apltv.prefs')).homeMode];
        }), [['Classic', 'Optimized', 'Experimental'], 'optimized']);
        assert.deepEqual(await page.evaluate(() => qa.errors), []);
        console.log('OK bounded Home, catalog refresh, focus, See All, clean teardown and settings');
    } finally { await ctx.close(); }
})().catch(e=>{ console.error(e); process.exitCode=1; }).finally(L.close);

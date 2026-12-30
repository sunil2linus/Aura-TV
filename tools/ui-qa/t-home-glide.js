// Classic Android TV Home. Seek the running animation between notifications
// to simulate a busy main thread when the user releases, reverses or hits OK.
const assert = require('node:assert/strict');
const L = require('./lib');

(async () => {
    const {page, ctx} = await L.open('tv');
    try {
        await L.mountHome(page, {extraRows:16, hero:true});
        await page.evaluate(() => {
            TV.shell.toView();
            qa.home = document.querySelector('#v-home .home');
            qa.rows = Array.from(qa.home.querySelectorAll('.row'), r => r._strip);
            qa.rows[0]._row.keepHero = true;
            qa.motion = () => qa.home.getAnimations().find(a => a.constructor === Animation);
            qa.active = () => qa.rows.findIndex(s => s.active);
            qa.key = (k, down) => __aplKey(down ? 'keydown' : 'keyup', TV.KEY[k], false);
            qa.seek = i => {
                const a = qa.motion(), frames = a.effect.getKeyframes();
                const y = f => new DOMMatrix(f.transform).m42;
                const dest = 380 - qa.rows[i].root.offsetTop - parseFloat(getComputedStyle(qa.rows[i].root).paddingTop);
                a.pause();
                a.currentTime = a.effect.getTiming().duration * (dest - y(frames[0])) / (y(frames[1]) - y(frames[0]));
            };
        });
        const hold = async k => {
            await page.evaluate(k => qa.key(k, true), k);
            await page.waitForFunction(() => !!qa.motion(), null, {timeout:3000});
        };
        const first = await page.evaluate(() => {
            qa.key('DOWN', true);
            qa.key('DOWN', false);
            return [qa.active(), TV.shelfBusyUntil > Date.now(),
                getComputedStyle(qa.home).transitionDuration];
        });
        assert.deepEqual(first, [0, true, '0.756s']);
        await page.waitForTimeout(900);
        await hold('DOWN');
        assert.deepEqual(await page.evaluate(() => {
            const count = qa.home.querySelectorAll('.is-passing').length;
            qa.seek(8);
            qa.key('DOWN', false);
            return [count > 0 && count <= 7, qa.active(), !!qa.motion(), qa.home.querySelectorAll('.is-passing').length];
        }), [true,8,false,0]);
        await page.waitForTimeout(430);
        assert.equal(await page.evaluate(() => Math.round(qa.rows[8].root.getBoundingClientRect().top +
            parseFloat(getComputedStyle(qa.rows[8].root).paddingTop))), 380);
        await hold('UP');
        await page.evaluate(() => { qa.seek(4); qa.key('DOWN', true); qa.key('UP', false); });
        await page.waitForFunction(() => !!qa.motion(), null, {timeout:3000});
        assert.deepEqual(await page.evaluate(() => {
            qa.seek(11);
            TV.detail.open = item => { qa.selected = item.id; };
            qa.key('ENTER', true);
            qa.key('ENTER', false);
            qa.key('DOWN', false);
            return [qa.active(),!!qa.motion()];
        }), [11,false]);
        await page.waitForFunction(() => qa.selected === qa.rows[11].current().id, null, {timeout:1500});
        await hold('UP');
        await page.evaluate(() => qa.motion().finish());
        await page.waitForFunction(() => !qa.motion() && !qa.home.classList.contains('is-gliding'));
        await page.evaluate(() => qa.key('UP', false));
        assert.equal(await page.evaluate(() => qa.active()), -1);
        await page.waitForTimeout(500);
        await page.evaluate(() => { qa.home.animate = undefined; qa.key('DOWN', true); });
        await page.waitForTimeout(1100);
        assert.equal(await page.evaluate(() => {
            qa.key('DOWN', false);
            return qa.active() > 0 && !qa.home.classList.contains('is-gliding');
        }), true, 'fallback still scrolls from the hero');
        assert.deepEqual(await page.evaluate(() => qa.errors), []);
        console.log('OK Classic Home taps, delayed release, reversal, OK, end stop and fallback');
    } finally { await ctx.close(); }
})().catch(e => { console.error(e); process.exitCode = 1; }).finally(L.close);

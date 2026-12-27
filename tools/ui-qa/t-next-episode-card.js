// Regression test for Next Episode card:
// 1. Dismissing Next Episode card via Back hides the OSD bar immediately so the next Back exits the player.
// 2. Tapping the picture outside the Next Episode card dismisses it instead of launching the next episode.
// 3. Starting the next episode after the previous one ended near duration must NOT prematurely pop up
//    the following episode's Next Episode card before real playback ticks pass the end threshold.
const assert = require('node:assert/strict');
const L = require('./lib');

async function run(dev) {
    const { page, ctx } = await L.open(dev);
    try {
        await page.evaluate(() => {
            TV.meta.lookup = async () => null;
            TV.fetchJSON = async () => ({});
            qa.durMs = 3000000;
            qa.posMs = 0;
            qa.nextLaunched = 0;
            APLAndroid.openSession = (url, session) => { qa.stream = url; qa.session = session; };
            APLAndroid.prepare = () => {};
            APLAndroid.play = () => {};
            APLAndroid.stop = () => {};
            APLAndroid.duration = () => qa.durMs;
            APLAndroid.position = () => qa.posMs;
            APLAndroid.seek = (ms, id) => {
                qa.posMs = ms;
                setTimeout(() => __aplEvent('seeked', id), 1);
            };
            qa.openEp = (num, nextNum) => {
                TV.osd.vod({
                    title: 'Series S1E' + num,
                    url: 'https://test.invalid/ep' + num + '.mp4',
                    id: 'ep' + num,
                    resumeKey: 'ep' + num,
                    item: { id: 'series1', kind: 'series', sid: 'tt1234567' },
                    ep: { id: 'ep' + num, season: 1, episode: num },
                    onEpisode: () => { qa.nextLaunched++; },
                    next: {
                        label: 'S1 · E' + nextNum + ' Episode ' + nextNum,
                        ep: { id: 'ep' + nextNum, season: 1, episode: nextNum }
                    }
                });
            };
            qa.nextOn = () => !!document.querySelector('.osd__nextcard.is-on');
            qa.osdShown = () => document.getElementById('osd').classList.contains('is-shown');
        });

        const tick = ms => page.evaluate(ms => {
            qa.posMs = ms;
            __aplEvent('time', ms);
        }, ms);
        const ready = () => page.evaluate(() => __aplEvent('prepared'));

        // --- Case 1: Skip Credits -> Next Episode card -> Back dismisses cleanly, next Back exits ---
        await page.evaluate(() => qa.openEp(5, 6));
        await ready();
        await tick(2975000);
        await page.waitForFunction(() => qa.nextOn(), null, { timeout: 4000 });

        await L.key(page, 'RETURN');
        await page.waitForTimeout(150);
        assert.equal(await page.evaluate(() => qa.nextOn()), false, 'first Back dismisses Next Episode card');
        assert.equal(await page.evaluate(() => qa.osdShown()), false, 'first Back does not re-open OSD bar');
        assert.equal(await page.evaluate(() => TV.osd.isOpen()), true, 'player stays open after dismissing card');

        await L.key(page, 'RETURN');
        await page.waitForTimeout(150);
        assert.equal(await page.evaluate(() => TV.osd.isOpen()), false, 'second Back immediately exits player');
        assert.equal(await page.evaluate(() => qa.nextLaunched), 0, 'Back must not launch next episode');

        // --- Case 2: Tapping picture outside Next Episode card dismisses it without launching next ---
        if (dev === 'port') {
            await page.evaluate(() => qa.openEp(5, 6));
            await ready();
            await tick(2975000);
            await page.waitForFunction(() => qa.nextOn(), null, { timeout: 4000 });

            const { width, height } = page.viewportSize();
            await page.touchscreen.tap(width * 0.2, height * 0.25);
            await page.waitForTimeout(450);
            assert.equal(await page.evaluate(() => qa.nextOn()), false, 'tap outside card dismisses Next Episode card');
            assert.equal(await page.evaluate(() => qa.nextLaunched), 0, 'tap outside card must not launch next episode');
            assert.equal(await page.evaluate(() => qa.osdShown()), false, 'tap outside card keeps OSD bar hidden');

            assert.equal(await page.evaluate(() => TV.osd.touchBack()), true, 'touchBack exits player cleanly');
            await page.waitForTimeout(150);
            assert.equal(await page.evaluate(() => TV.osd.isOpen()), false, 'Back after tap-dismiss exits player');
        }

        if (dev === 'port' || dev === 'land') {
            await page.evaluate(() => qa.openEp(5, 6));
            await ready();
            await tick(2975000);
            await page.waitForFunction(() => qa.nextOn(), null, {timeout:4000});
            await page.locator('.pv__btn[aria-label="Start Over"]').tap({timeout:3000});
            assert.deepEqual(await page.evaluate(() => [qa.nextOn(), qa.nextLaunched]), [false,0]);
            await page.evaluate(() => TV.osd.close());
        }

        // --- Case 3: Episode 5 finishes near duration, user opens Episode 6 -> no stale Ep 7 popup ---
        await page.evaluate(() => qa.openEp(5, 6));
        await ready();
        await tick(2995000);
        await page.waitForFunction(() => qa.nextOn(), null, { timeout: 4000 });

        // Simulate Episode 5 ending and returning to episode screen while native still reports stale dur/pos
        await page.evaluate(() => TV.osd.close());
        assert.equal(await page.evaluate(() => TV.osd.isOpen()), false);
        assert.equal(await page.evaluate(() => qa.nextOn()), false, 'closing OSD clears Next Episode card');

        // Open Episode 6 (next = Episode 7) while native hasn't reset yet and before prepared/ticks arrive
        await page.evaluate(() => {
            qa.oldSession = qa.session;
            qa.openEp(6, 7);
            if (!qa.session || qa.session === qa.oldSession) throw Error('missing new playback session');
            __aplEvent('prepared', null, qa.oldSession);
            __aplEvent('time', 2995000);
        });
        assert.equal(await page.evaluate(() => TV.player.position()), 0, 'ignore ticks before prepare');
        await page.waitForTimeout(1250); // let clockTimer fire at least once during startup
        assert.equal(await page.evaluate(() => qa.nextOn()), false, 'must not show Ep 7 card while Ep 6 is starting');

        await ready();
        await page.evaluate(() => {
            __aplEvent('time', 2995000, qa.oldSession);
            __aplEvent('ended', null, qa.oldSession);
        });
        assert.deepEqual(await page.evaluate(() => [TV.osd.isOpen(), TV.player.position()]), [true,0]);
        await page.waitForTimeout(1150); // clockTimer after prepared, before first playback tick
        assert.equal(await page.evaluate(() => qa.nextOn()), false, 'must not show Ep 7 card before first Ep 6 tick');

        await tick(0);
        await tick(5000);
        await tick(30000);
        await page.waitForTimeout(1150);
        assert.equal(await page.evaluate(() => qa.nextOn()), false, 'must not show Ep 7 card during first minute of Ep 6');

        // Once Ep 6 genuinely reaches the end window, Ep 7 card should appear normally
        await tick(2970000);
        await page.waitForFunction(() => qa.nextOn(), null, { timeout: 4000 });
        assert.equal(await page.evaluate(() => qa.nextOn()), true, 'Ep 7 card appears normally near end of Ep 6');

        if (dev !== 'tv') {
            await page.locator('.osd__nextcard.is-on').tap({timeout:3000});
            assert.equal(await page.evaluate(() => qa.nextLaunched), 1, 'explicit card tap launches once');
        } else await page.evaluate(() => TV.osd.close());

        await page.evaluate(() => {
            TV.setPref('autoNext', true);
            qa.nextLaunched = 0;
            qa.openEp(8, 9);
            __aplEvent('prepared', null, qa.session);
            __aplEvent('time', 2995000, qa.session);
        });
        await page.waitForFunction(() => qa.nextOn(), null, {timeout:4000});
        assert.equal(await page.evaluate(() => TV.osd.voice.seekTo(200)), true);
        await tick(200000);
        assert.equal(await page.evaluate(() => qa.nextOn()), false);
        await page.waitForTimeout(5250);
        assert.equal(await page.evaluate(() => qa.nextLaunched), 0, 'no autoplay after leaving credits');
        await tick(2985000);
        await page.waitForFunction(() => qa.nextOn(), null, {timeout:4000});
        await page.evaluate(() => TV.osd.close());
        assert.deepEqual(await page.evaluate(() => qa.errors), []);
        console.log('OK', dev, 'Next Episode card dismissal and stale-position guard');
    } finally {
        await ctx.close();
    }
}

(async () => {
    await run('port');
    await run('land');
    await run('tv');
})().catch(e => { console.error('FAIL', e); process.exitCode = 1; }).finally(L.close);

// Real-Chrome E2E regression test for Continue Watching direct-play completion:
// 1. Movie stopped at 20% appears in Continue Watching; opening the movie directly on Detail (not via CW),
//    hitting Play, watching past 90%, and returning to Home removes it from Continue Watching immediately.
// 2. Returning to Home via Mobile bottom-bar Home tap (goTab("home") -> detail.dismiss -> homeTap) also removes it immediately.
// 3. Completing the same movie under a sibling item.id (same TMDB or title+year) removes the 20% entry immediately.
// 4. Series episode at 20% (with alias s1e1 key): completing finale removes the series immediately;
//    completing episode 1 when episode 2 exists updates the CW card immediately from S1 E1 (20%) to Next Episode S1 E2 (0%).
// 5. Movie onEnded (even if player position resets to 0 before finish()) keeps done=true and clears CW.
const assert = require('node:assert/strict');
const L = require('./lib');

async function mountHomeWithCw(page) {
    await page.evaluate(() => {
        const pic = '/icon.png', Y = new Date().getFullYear();
        const cat = TV.data.catalog();
        const mA = { id: 'cw:m1', src: 'fx', kind: 'movie', name: 'Test Movie Alpha', title: 'Test Movie Alpha', year: Y, tmdb: '90001', poster: pic, backdrop: pic, url: 'https://test.invalid/m1.mkv' };
        const mB = { id: 'cw:m1_alt', src: 'fx', kind: 'movie', name: 'Test Movie Alpha', title: 'Test Movie Alpha', year: Y, tmdb: '90001', poster: pic, backdrop: pic, url: 'https://test.invalid/m1_alt.mkv' };
        const m2 = { id: 'cw:m2', src: 'fx', kind: 'movie', name: 'Test Movie Beta', title: 'Test Movie Beta', year: Y, tmdb: '90002', poster: pic, backdrop: pic, url: 'https://test.invalid/m2.mkv' };
        const s1 = { id: 'cw:s1', src: 'fx', kind: 'series', name: 'Test Series One', title: 'Test Series One', year: Y, tmdb: '90003', poster: pic, backdrop: pic };
        cat.movies.items.push(mA, mB, m2);
        cat.movies.byId[mA.id] = mA; cat.movies.byId[mB.id] = mB; cat.movies.byId[m2.id] = m2;
        cat.series.items.push(s1); cat.series.byId[s1.id] = s1;
        window.qaTitles = { mA, mB, m2, s1 };
        TV.meta.lookup = async () => null;
        TV.meta.similar = async () => [];
        TV.meta.certs = async () => null;
        TV.data.vodInfo = async () => ({ info: {} });

        const v = TV.vodView({
            id: 'home',
            data: () => Promise.resolve({
                rows: [
                    {
                        title: 'Continue Watching',
                        keepHero: true,
                        kind: 'wide',
                        items: TV.data.continueWatching(),
                        make: x => {
                            const r = x.resume;
                            const sub = r.upNext ? ('Next Episode \u00b7 ' + (r.epLabel || '')) :
                                (r.epLabel || (r.dur ? Math.max(1, Math.round((r.dur - r.pos) / 60)) + ' min left' : ''));
                            return TV.card.wide(x.item, { sub, progress: r.upNext ? 0 : (r.dur ? r.pos / r.dur : 0) });
                        }
                    },
                    { title: 'Movies', kind: 'poster', items: [mA, m2], all: [mA, m2] },
                    { title: 'Series', kind: 'poster', items: [s1], all: [s1] }
                ]
            }),
            more: () => Promise.resolve(false),
            items: () => Promise.resolve([mA, m2, s1])
        });
        if (TV.views.home && TV.views.home.hide) TV.views.home.hide();
        TV.views.home = v;
        v.show();
        TV.shell.refreshView();
    });
    await page.waitForTimeout(350);
}

async function cwCards(page) {
    return page.evaluate(() => {
        const rows = [...document.querySelectorAll('#v-home .row')];
        const cw = rows.find(r => r._strip && r._strip._title === 'Continue Watching');
        if (!cw) return [];
        return cw._strip.items.map((x, i) => {
            const card = cw._strip.cards[i];
            const sub = card ? (card.querySelector('.card__wsub') || {}).textContent || '' : '';
            const bar = card ? card.querySelector('.card__bar i') : null;
            return { id: x.item.id, sub, width: bar ? bar.style.width : '' };
        });
    });
}

(async () => {
    const { page, ctx } = await L.open('port');
    await mountHomeWithCw(page);

    // Scenario 1: Movie stopped at 20% -> open movie directly on Detail -> play to 92% -> Back to Detail -> Back to Home
    await page.evaluate(() => {
        TV.data.setResume('cw:m1', { pos: 1080, dur: 5400, item: 'cw:m1', ep: null });
        TV.data.resumeChanged();
    });
    await page.waitForTimeout(150);
    let cards = await cwCards(page);
    assert.equal(cards.length, 1, 'Movie at 20% appears in Continue Watching');
    assert.equal(cards[0].id, 'cw:m1');
    assert.equal(cards[0].width, '20%');

    // Open movie directly on Detail (NOT via Continue Watching) and hit Start Over / Play to 92%
    await page.evaluate(() => {
        qa.time = 4968000; // 92% of 5400s
        TV.detail.open(window.qaTitles.mA);
    });
    await page.waitForTimeout(150);
    await page.evaluate(() => {
        TV.detail.play(window.qaTitles.mA, 0);
    });
    await page.waitForFunction(() => TV.player.state() === 'PLAYING', null, { timeout: 5000 });
    await page.evaluate(() => {
        if (window.__aplEvent) window.__aplEvent('time', 4968000);
    });
    await page.waitForTimeout(80);
    // Press Back from OSD -> returns to Detail; press Back from Detail -> returns to Home
    await L.key(page, 'BACKSPACE', 1, 150);
    await page.evaluate(() => { if (TV.osd.isOpen()) TV.osd.close(); });
    await page.waitForTimeout(80);
    await page.evaluate(() => { if (TV.detail.isOpen()) TV.detail.close(); });
    await page.waitForTimeout(150);
    cards = await cwCards(page);
    assert.equal(cards.length, 0, 'Completed movie disappears immediately from Home Continue Watching after Back from Detail');

    // Scenario 2: Movie at 20% -> open Detail -> play to 95% -> exit OSD -> tap Mobile bottom-bar Home button
    await page.evaluate(() => {
        TV.data.setResume('cw:m2', { pos: 1080, dur: 5400, item: 'cw:m2', ep: null });
        TV.data.resumeChanged();
    });
    await page.waitForTimeout(150);
    assert.equal((await cwCards(page)).length, 1, 'Second movie at 20% appears in Continue Watching');

    await page.evaluate(() => {
        qa.time = 5130000; // 95% of 5400s
        TV.detail.open(window.qaTitles.m2);
        TV.detail.play(window.qaTitles.m2, 0);
    });
    await page.waitForFunction(() => TV.player.state() === 'PLAYING', null, { timeout: 5000 });
    await page.evaluate(() => {
        if (window.__aplEvent) window.__aplEvent('time', 5130000);
        TV.osd.close();
    });
    await page.waitForTimeout(100);
    // Tap the mobile bottom bar Home button while Detail is still open
    await page.locator('.mbot__item[data-tab-id="home"]').tap();
    await page.waitForTimeout(200);
    assert.equal((await cwCards(page)).length, 0, 'Completed movie disappears immediately when returning via mobile Home button');

    // Scenario 3: Cross-ID sibling movie (20% saved on cw:m1, completed directly via cw:m1_alt)
    await page.evaluate(() => {
        TV.save('resume', {});
        TV.data.setResume('cw:m1', { pos: 1080, dur: 5400, item: 'cw:m1', ep: null });
        TV.data.resumeChanged();
    });
    await page.waitForTimeout(150);
    assert.equal((await cwCards(page)).length, 1, 'cw:m1 at 20% appears in Continue Watching');
    await page.evaluate(() => {
        qa.time = 5000000; // 92.6%
        TV.detail.play(window.qaTitles.mB, 0);
    });
    await page.waitForFunction(() => TV.player.state() === 'PLAYING', null, { timeout: 5000 });
    await page.evaluate(() => {
        if (window.__aplEvent) window.__aplEvent('time', 5000000);
        TV.osd.close();
    });
    await page.waitForTimeout(200);
    assert.equal((await cwCards(page)).length, 0, 'Completing sibling item ID removes original 20% movie from Continue Watching immediately');

    // Scenario 4 & 5: Series episode at 20% (with Trakt alias s1e1 key):
    //   (a) Complete S1 E1 when S1 E2 exists -> CW immediately updates from S1 E1 (20%) to Next Episode · S1 E2 (0%)
    //   (b) Complete S1 E2 (finale, no next) -> series disappears immediately from CW
    await page.evaluate(() => {
        TV.save('resume', {});
        const ep1 = { id: 'ep1', season: 1, episode: 1, title: 'Pilot', url: 'https://test.invalid/s1e1.mkv' };
        const ep2 = { id: 'ep2', season: 1, episode: 2, title: 'Finale', url: 'https://test.invalid/s1e2.mkv' };
        TV.data.setResume('cw:s1|s1e1', { pos: 600, dur: 3000, item: 'cw:s1', ep: 's1e1', s: 1, e: 1, epLabel: 'S1 E1' });
        TV.data.setResume('cw:s1|ep1', { pos: 600, dur: 3000, item: 'cw:s1', ep: 'ep1', s: 1, e: 1, epLabel: 'S1 E1' },
            'cw:s1', { pos: 600, dur: 3000, item: 'cw:s1', ep: 'ep1', s: 1, e: 1, epLabel: 'S1 E1', series: true });
        TV.data.resumeChanged();
        window.qaEps = { ep1, ep2 };
    });
    await page.waitForTimeout(150);
    cards = await cwCards(page);
    assert.equal(cards.length, 1);
    assert.equal(cards[0].sub, 'S1 E1');
    assert.equal(cards[0].width, '20%');

    // Complete S1 E1 directly (with next = S1 E2)
    await page.evaluate(() => {
        qa.time = 4752000; // 88% of 5400s
        TV.osd.vod({
            url: 'https://test.invalid/s1e1.mkv',
            item: window.qaTitles.s1,
            ep: window.qaEps.ep1,
            title: 'Test Series One',
            sub: 'S1 E1 · Pilot',
            resumeKey: 'cw:s1|ep1',
            start: 0,
            next: { ep: window.qaEps.ep2, label: 'S1 E2 · Finale' }
        });
    });
    await page.waitForFunction(() => TV.player.state() === 'PLAYING', null, { timeout: 5000 });
    await page.evaluate(() => {
        if (window.__aplEvent) window.__aplEvent('time', 4752000);
        TV.osd.close();
    });
    await page.waitForTimeout(200);
    cards = await cwCards(page);
    assert.equal(cards.length, 1, 'Series moves to Up Next when next episode exists');
    assert.match(cards[0].sub, /Next Episode.*S1 E2/, 'CW card immediately updated from S1 E1 (20%) to Next Episode S1 E2');
    assert.equal(cards[0].width, '', 'Up Next card no longer displays stale 20% bar');

    // Now complete S1 E2 (finale: no next episode) -> series disappears completely
    await page.evaluate(() => {
        qa.time = 4800000; // 89% of 5400s
        TV.osd.vod({
            url: 'https://test.invalid/s1e2.mkv',
            item: window.qaTitles.s1,
            ep: window.qaEps.ep2,
            title: 'Test Series One',
            sub: 'S1 E2 · Finale',
            resumeKey: 'cw:s1|ep2',
            start: 0,
            next: null
        });
    });
    await page.waitForFunction(() => TV.player.state() === 'PLAYING', null, { timeout: 5000 });
    await page.evaluate(() => {
        if (window.__aplEvent) window.__aplEvent('time', 4800000);
        TV.osd.close();
    });
    await page.waitForTimeout(200);
    assert.equal((await cwCards(page)).length, 0, 'Series disappears immediately from Continue Watching after finale completes');

    // Scenario 6: onEnded fires when player position has already reset to 0 -> must still mark done & clear CW
    await page.evaluate(() => {
        TV.save('resume', {});
        TV.data.setResume('cw:m1', { pos: 1080, dur: 5400, item: 'cw:m1', ep: null });
        TV.data.resumeChanged();
    });
    await page.waitForTimeout(150);
    assert.equal((await cwCards(page)).length, 1);
    await page.evaluate(() => {
        qa.time = 0;
        TV.detail.play(window.qaTitles.mA, 0);
    });
    await page.waitForFunction(() => TV.player.state() === 'PLAYING', null, { timeout: 5000 });
    await page.evaluate(() => {
        qa.time = 0;
        if (window.__aplEvent) window.__aplEvent('ended');
    });
    await page.waitForTimeout(150);
    await page.evaluate(() => { if (TV.osd.isOpen()) TV.osd.close(); });
    await page.waitForTimeout(200);
    assert.equal((await cwCards(page)).length, 0, 'Movie reaching onEnded (even with position=0) is marked done and removed from Continue Watching');

    assert.deepEqual(await page.evaluate(() => qa.errors), [], 'no page errors');
    console.log('PASS Continue Watching direct-play completion (Back, mobile Home button, cross-ID, episode Up Next/finale, onEnded)');
    await ctx.close();
})().catch(e => { console.error('FAIL', e); process.exitCode = 1; }).finally(L.close);

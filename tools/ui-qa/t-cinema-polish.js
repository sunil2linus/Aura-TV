// Verifies Option 1+4 Cinema Glass & Tactile Neo-Cinema in BOTH Light Mode OFF (rich) and Light Mode ON (crisp matte).
const assert = require('node:assert/strict');
const L = require('./lib');

async function run(dev) {
    const { page, ctx } = await L.open(dev);
    try {
        await L.mountHome(page, { hero: true, first: 12, n: 30 });

        // --- Light Mode OFF: rich Cinema Glass + ambient tint + Ken Burns + Detail depth/parallax ---
        await page.evaluate(() => {
            document.body.classList.remove('is-light', 'reduce-motion', 'is-scrolled', 'is-touch-moving');
            TV.bg('/icon.png');
        });
        await page.waitForFunction(() => {
            const bg = document.getElementById('bg');
            return bg && bg.classList.contains('has-aura') && !!bg.querySelector('.bg__img.is-on');
        }, null, { timeout: 5000 });

        const rich = await page.evaluate(() => {
            const rgb = getComputedStyle(document.documentElement).getPropertyValue('--aura-rgb').trim();
            const bgImg = document.querySelector('#bg .bg__img.is-on');
            const bgAnim = bgImg ? getComputedStyle(bgImg).animationName : '';
            const menuPanel = document.querySelector('.menu__panel');
            const blur = menuPanel ? (getComputedStyle(menuPanel).backdropFilter || getComputedStyle(menuPanel).webkitBackdropFilter || '') : '';
            return { rgb, bgAnim, blur };
        });
        assert.match(rich.rgb, /^\d+,\s*\d+,\s*\d+$/, 'Light Mode OFF computes valid --aura-rgb');
        assert.equal(rich.bgAnim, 'kenBurns', 'Light Mode OFF runs subtle Ken Burns on active hero backdrop');
        assert.match(rich.blur, /blur\(/, 'Light Mode OFF enables frosted backdrop-filter on panels');

        // Verify v144 UI fixes in Light Mode OFF:
        // 1. Focused current tab keeps bright focus background (not translucent glass)
        // 2. Outgoing fading backdrop keeps kenBurns animation instead of snapping back
        // 3. Hero title with .is-waiting does NOT animate opacity 0->1 under .is-hero-enter
        const v144Checks = await page.evaluate(() => {
            const tab = document.querySelector('.tab.is-current');
            const hadFocus = tab && tab.classList.contains('is-focused');
            if (tab) tab.classList.add('is-focused');
            const tabBg = tab ? getComputedStyle(tab).backgroundColor : '';
            if (tab && !hadFocus) tab.classList.remove('is-focused');

            const bgImg = document.querySelector('#bg .bg__img.is-on');
            if (bgImg) { bgImg.classList.remove('is-on'); bgImg.classList.add('is-fading'); }
            const fadeAnim = bgImg ? getComputedStyle(bgImg).animationName : '';
            if (bgImg) bgImg.classList.remove('is-fading');
            const idleAnim = bgImg ? getComputedStyle(bgImg).animationName : '';
            if (bgImg) bgImg.classList.add('is-on');

            const hero = document.querySelector('.hero');
            let waitAnim = 'none';
            if (hero) {
                const probe = document.createElement('div');
                probe.className = 'hero__title is-waiting';
                hero.classList.add('is-hero-enter');
                hero.appendChild(probe);
                waitAnim = getComputedStyle(probe).animationName;
                hero.removeChild(probe);
            }
            return { tabBg, fadeAnim, idleAnim, waitAnim };
        });
        assert.notEqual(v144Checks.tabBg, 'rgba(255, 255, 255, 0.16)', 'focused current tab keeps opaque focus background');
        assert.equal(v144Checks.fadeAnim, 'kenBurns', 'outgoing hero backdrop keeps kenBurns while fading');
        assert.equal(v144Checks.idleAnim, 'none', 'cleared/hidden background slot stops kenBurns animation');
        assert.equal(v144Checks.waitAnim, 'none', 'waiting hero title does not flash before logo arrives');

        // Open Detail page and verify depth-zoom entrance
        await page.evaluate(() => {
            const it = window.qaRows[0].items[0];
            TV.detail.open(it);
        });
        await page.waitForFunction(() => document.getElementById('detail').classList.contains('is-open'), null, { timeout: 3000 });
        const detailRich = await page.evaluate(() => getComputedStyle(document.getElementById('detail')).animationName);
        assert.equal(detailRich, 'depthViewIn', 'Light Mode OFF uses smooth depthViewIn on Detail open');
        await page.evaluate(() => TV.detail.close());

        // --- Light Mode ON: crisp matte, zero blur, zero Ken Burns, zero ambient tint, instant Detail open ---
        await page.evaluate(() => {
            document.body.classList.add('is-light');
            TV.ambientTint(null, '/icon.png');
        });
        const light = await page.evaluate(() => {
            const bg = document.getElementById('bg');
            const bgImg = document.querySelector('#bg .bg__img.is-on');
            const bgAnim = bgImg ? getComputedStyle(bgImg).animationName : '';
            const menuPanel = document.querySelector('.menu__panel');
            const blur = menuPanel ? (getComputedStyle(menuPanel).backdropFilter || getComputedStyle(menuPanel).webkitBackdropFilter || '') : '';
            return { hasAura: bg.classList.contains('has-aura'), bgAnim, blur };
        });
        assert.equal(light.hasAura, false, 'Light Mode ON skips ambient tint');
        assert.equal(light.bgAnim, 'none', 'Light Mode ON disables Ken Burns');
        assert.equal(light.blur, 'none', 'Light Mode ON disables backdrop-filter blur');

        await page.evaluate(() => TV.detail.open(window.qaRows[0].items[0]));
        await page.waitForFunction(() => document.getElementById('detail').classList.contains('is-open'), null, { timeout: 3000 });
        const detailLight = await page.evaluate(() => getComputedStyle(document.getElementById('detail')).animationName);
        assert.equal(detailLight, 'none', 'Light Mode ON opens Detail instantly without animation');
        await page.evaluate(() => TV.detail.close());

        // --- VOD player OSD bar must stay borderless & transparent in BOTH Light Mode OFF and ON ---
        for (const isLight of [false, true]) {
            await page.evaluate(light => {
                document.body.classList.toggle('is-light', light);
                TV.osd.vod({ title: 'T', url: 'https://test.invalid/m.mp4', id: 'v1', item: { id: 'v1', kind: 'movie' } });
            }, isLight);
            await page.waitForFunction(() => !!document.querySelector('#osd.osd--vod .osd__bar'), null, { timeout: 3000 });
            const vodBar = await page.evaluate(() => {
                const cs = getComputedStyle(document.querySelector('#osd.osd--vod .osd__bar'));
                return { bg: cs.backgroundColor, img: cs.backgroundImage, shadow: cs.boxShadow };
            });
            assert.equal(vodBar.bg, 'rgba(0, 0, 0, 0)', 'VOD OSD bar stays transparent (light=' + isLight + ')');
            assert.equal(vodBar.img, 'none', 'VOD OSD bar has no opaque gradient box (light=' + isLight + ')');
            assert.equal(vodBar.shadow, 'none', 'VOD OSD bar has no rectangular border/shadow (light=' + isLight + ')');
            await page.evaluate(() => TV.osd.close());
        }

        assert.deepEqual(await page.evaluate(() => qa.errors), []);
        console.log('OK', dev, 'Cinema Glass (Light Mode OFF) & Crisp Matte (Light Mode ON)');
    } finally {
        await ctx.close();
    }
}

(async () => {
    await run('tv');
    await run('port');
})().catch(e => { console.error('FAIL', e); process.exitCode = 1; }).finally(L.close);

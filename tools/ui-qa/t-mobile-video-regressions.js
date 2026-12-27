// Real-Chrome regressions for mobile playback:
// 1. Continue Watching / fullscreen playback hides #bg (Home Hero backdrop) immediately on frame 0
//    even while an async Debrid/Stremio link is still resolving (before body.has-video is added).
// 2. Exiting landscape fullscreen video (with camera cutout) back to portrait clears --sal/--sar/--sat/--sab
//    and ignores stale non-fullscreen Android insets so Home, side drawer, and bottom bar stay aligned.
// 3. TV.isWifi() treats undefined/unimplemented bridge methods as Wi-Fi (never cellular) while honoring boolean false.
const assert = require('node:assert/strict');
const L = require('./lib');

(async () => {
    const { page, ctx } = await L.open('port');
    await L.mountHome(page, { hero: true });

    // Confirm Home Hero backdrop is painted in #bg before launching playback
    await page.evaluate(() => {
        TV.bg('https://test.invalid/hero-poster.jpg');
        const a = document.getElementById('bgImgA');
        if (a) { a.style.backgroundImage = 'url("/icon.png")'; a.classList.add('is-on'); }
    });
    const bgBefore = await page.evaluate(() => {
        const bg = document.getElementById('bg');
        const cs = getComputedStyle(bg);
        return { op: cs.opacity, vis: cs.visibility };
    });
    assert.equal(bgBefore.op, '1', 'Hero #bg visible on Home before playback');
    assert.equal(bgBefore.vis, 'visible', 'Hero #bg visibility is visible before playback');

    // 1. Launch VOD with an async-resolving debrid:// URL (body.is-fullscreen is set before body.has-video)
    await page.evaluate(() => {
        qa.resolveLink = null;
        TV.stremio.resolve = () => new Promise(res => { qa.resolveLink = res; });
        TV.osd.vod({
            title: 'Continue Movie',
            url: 'debrid://rd/continue-123',
            resumeKey: 'cw1',
            start: 300,
            item: { id: 'cw1', kind: 'movie', title: 'Continue Movie' }
        });
    });

    // Immediately while debrid:// is still pending (is-fullscreen=true, has-video=false), #bg must already be hidden with 0s transition
    const bgWhileResolving = await page.evaluate(() => {
        const bg = document.getElementById('bg');
        const cs = getComputedStyle(bg);
        return {
            isFs: document.body.classList.contains('is-fullscreen'),
            hasVideo: document.body.classList.contains('has-video'),
            op: cs.opacity,
            vis: cs.visibility,
            dur: cs.transitionDuration
        };
    });
    assert.equal(bgWhileResolving.isFs, true, 'body.is-fullscreen active immediately on Continue Watching');
    assert.equal(bgWhileResolving.hasVideo, false, 'body.has-video not yet active while debrid:// resolves');
    assert.equal(bgWhileResolving.op, '0', '#bg opacity is immediately 0 during stream resolution (no Hero poster flash)');
    assert.equal(bgWhileResolving.vis, 'hidden', '#bg visibility is immediately hidden during stream resolution');
    assert.equal(bgWhileResolving.dur, '0s', '#bg has no fade-out delay when entering fullscreen');

    // Finish resolving link and confirm playback begins
    await page.evaluate(() => qa.resolveLink('https://test.invalid/resolved.mkv'));
    await page.waitForFunction(() => TV.player.state() === 'PLAYING', null, { timeout: 5000 });

    // 2. Simulate Android landscape fullscreen video with a Pixel left camera cutout (l=136)
    await L.setPhone(page, 1733, 780);
    const inLandFs = await page.evaluate(() => {
        window.__aplViewport(1733, 780, true, { t: 0, b: 0, l: 136, r: 0 }, 900);
        return getComputedStyle(document.documentElement).getPropertyValue('--sal').trim();
    });
    assert.ok(parseInt(inLandFs, 10) > 0, 'Fullscreen landscape applies left cutout --sal (' + inLandFs + ')');

    // Exit fullscreen video back to portrait — closeOsd() must clear inset vars immediately before rotation settles
    const rightAfterClose = await page.evaluate(() => {
        TV.osd.close();
        const st = document.documentElement.style;
        const bg = getComputedStyle(document.getElementById('bg'));
        return {
            sat: st.getPropertyValue('--sat').trim(),
            sab: st.getPropertyValue('--sab').trim(),
            sal: st.getPropertyValue('--sal').trim(),
            sar: st.getPropertyValue('--sar').trim(),
            bgVis: bg.visibility
        };
    });
    assert.equal(rightAfterClose.sal, '0px', '--sal cleared immediately on closeOsd');
    assert.equal(rightAfterClose.sar, '0px', '--sar cleared immediately on closeOsd');
    assert.equal(rightAfterClose.sat, '0px', '--sat cleared immediately on closeOsd');
    assert.equal(rightAfterClose.sab, '0px', '--sab cleared immediately on closeOsd');
    assert.equal(rightAfterClose.bgVis, 'visible', '#bg restored after exiting fullscreen');

    await L.setPhone(page, 720, 1600);

    // Even if an older Android APK sends a stale landscape cutout inset during portrait return,
    // touch.js drops non-fullscreen Android insets so Home, bottom bar, and side drawer never gain extra left padding.
    const portraitLayout = await page.evaluate(() => {
        window.__aplViewport(720, 1600, true, { t: 0, b: 0, l: 136, r: 0 }, 412);
        const root = getComputedStyle(document.documentElement);
        const mbot = document.querySelector('.mbot');
        const mdrawer = document.querySelector('.mdrawer');
        const hero = document.querySelector('#v-home .hero');
        return {
            sal: root.getPropertyValue('--sal').trim(),
            mbotPadL: mbot ? parseFloat(getComputedStyle(mbot).paddingLeft) : -1,
            mbotPadR: mbot ? parseFloat(getComputedStyle(mbot).paddingRight) : -1,
            drawerPadL: mdrawer ? parseFloat(getComputedStyle(mdrawer).paddingLeft) : -1,
            heroPadL: hero ? parseFloat(getComputedStyle(hero).paddingLeft) : -1,
            heroPadR: hero ? parseFloat(getComputedStyle(hero).paddingRight) : -1
        };
    });
    assert.equal(portraitLayout.sal, '0px', 'Stale landscape cutout dropped in portrait browsing');
    assert.equal(portraitLayout.mbotPadL, portraitLayout.mbotPadR, 'Bottom bar left/right padding stay symmetric (' + JSON.stringify(portraitLayout) + ')');
    assert.equal(portraitLayout.drawerPadL, 24, 'Side drawer keeps baseline 24px left padding');
    assert.equal(portraitLayout.heroPadL, portraitLayout.heroPadR, 'Home hero left/right padding stay symmetric');

    // 3. TV.isWifi() safety when bridge returns undefined vs explicit boolean
    const wifiChecks = await page.evaluate(() => {
        const orig = window.APLAndroid.isWifi;
        window.APLAndroid.isWifi = () => undefined;
        const onUndef = TV.isWifi();
        window.APLAndroid.isWifi = () => false;
        const onFalse = TV.isWifi();
        window.APLAndroid.isWifi = () => true;
        const onTrue = TV.isWifi();
        window.APLAndroid.isWifi = orig;
        return { onUndef, onFalse, onTrue };
    });
    assert.deepEqual(wifiChecks, { onUndef: true, onFalse: false, onTrue: true }, 'TV.isWifi() only treats explicit boolean false as cellular');

    assert.deepEqual(await page.evaluate(() => qa.errors), [], 'no page errors');
    console.log('PASS mobile video regressions (hero flash, portrait cutout leak, isWifi)');
    await ctx.close();
})().catch(e => { console.error('FAIL', e); process.exitCode = 1; }).finally(L.close);

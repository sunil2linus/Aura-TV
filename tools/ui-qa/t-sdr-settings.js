// SDR rows in Settings, the live panel and Stream Info, with a player of this version and an older one.
const assert = require('node:assert/strict');
const L = require('./lib');

(async () => {
    for (const player of ['android', 'older android', 'windows']) {
        const {page, ctx} = await L.open('tv');
        await page.addInitScript(player => {
            if (player === 'windows') window.APLAndroid.platform = () => 'windows';
            Object.assign(window.APLAndroid, {supportsExoSdr: () => true, supportsSdrBrightness: () => true, previewSdrSplit: () => true,
                toneSession: () => 7, toneMode: () => 'sdr', adjustTone: (id, values) => { (window.qaTones = window.qaTones || []).push(values); return true; }});
            if (player !== 'older android') window.APLAndroid.sdrFeatures = () => player === 'windows' ? 'scene' : 'scene,uhdhdr,hlg,film,av1';
            const prefs = JSON.parse(localStorage.getItem('apltv.prefs') || '{}');
            if (!prefs.sdrEnhance) Object.assign(prefs, {vodPlayer: 'exo_sdr', sdrEnhance: 'custom', sdrDetail: '20', sdrContrast: '40',
                sdrVibrance: '10', sdrDeband: '0', sdrBrightness: '0', sdr4kSdrMode: 'supersample'});
            localStorage.setItem('apltv.prefs', JSON.stringify(prefs));
        }, player);
        await page.reload();
        await page.waitForFunction(() => window.TV_BOOT_OK && TV.shell && TV.shell.current());
        await page.evaluate(player => { if (player === 'windows') TV.WINDOWS = true; }, player);
        const rows = async () => {
            await page.evaluate(() => { TV.shell.go('settings', true); });
            await page.locator('#v-settings .set2__cat').filter({hasText: 'Playback & Video'}).evaluate(el => el._catRun());
            return page.locator('#v-settings .srow').allInnerTexts();
        };
        const has = (list, text) => list.some(r => r.includes(text));
        const pref = key => page.evaluate(key => TV.pref(key), key);

        let list = await rows();
        assert.equal(has(list, 'SDR Scene Adaptation'), player !== 'older android', player + ' scene row');
        assert.ok(has(list, 'SDR Brightness') && !has(list, 'Restore picture from before Projector'));
        if (player === 'android') {
            assert.match(list.find(r => r.includes('4K SDR on 1080p TVs')), /Supersampled/);
            assert.match(list.find(r => r.includes('4K HDR on 1080p TVs')), /Supersampled/, 'the shared choice covered HDR');
            assert.equal(await pref('sdr4kHdrMode'), 'supersample');
        } else assert.equal(has(list, '4K Playback on 1080p TVs'), player === 'older android');

        // HDR formats: only what the app lists, all off, and one choice sends one name
        for (const [text, there] of [['HLG to SDR', true], ['AV1 HDR to SDR', true], ['Film Brightness Data', true], ['VP9 HDR to SDR', false]]) {
            assert.equal(has(list, text), player === 'android' && there, player + ' ' + text);
            if (player === 'android' && there) assert.match(list.find(r => r.includes(text)), /Off/, text + ' starts off');
        }
        assert.equal(await page.evaluate(() => TV.hdrPaths()), '');
        if (player === 'android') {
            await page.evaluate(() => { TV.setPref('sdrHlg', 'on'); TV.setPref('sdrVp9Hdr', 'on'); });
            assert.equal(await page.evaluate(() => TV.hdrPaths()), 'hlg', 'a path this device lacks is never asked for');
            assert.match((await rows()).find(r => r.includes('HLG to SDR')), /On/);
        }

        // the live panel: choose Projector, leave without saving, then save it and go back
        await page.evaluate(() => {
            TV.meta.lookup = async () => null; TV.fetchJSON = async () => ({});
            APLAndroid.stats = () => JSON.stringify({w: 3840, h: 2160, sdrSize: '3840 × 2160 → 1920 × 1080', sdrRange: 'Limited, expanded once',
                sdrQuality: 'High · 4K above 35 fps', sdrScene: 'Auto · running', hdrPath: window.qaHdr});
            TV.osd.vod({title: 'Movie', id: 'test', url: 'https://test.invalid/movie.mkv', item: {kind: 'movie', id: 'test'}, onClose: () => {}});
        });
        await page.waitForFunction(() => TV.player.state() === 'PLAYING');
        const item = text => page.locator('.osd__popitem').filter({hasText: text});
        const icon = kind => page.evaluate(kind => TV.osd.desktopIcon([...document.querySelectorAll('.pv__btn')].findIndex(b => b.dataset.kind === kind)), kind);
        const open = async () => {
            await icon('picture');
            await item('Enhance SDR picture').waitFor({timeout: 3000});
        };
        const act = (text, step) => page.evaluate(([text, step]) => {
            const all = [...document.querySelectorAll('.osd__popitem')], i = all.findIndex(e => e.innerText.includes(text));
            if (i < 0) throw new Error('no ' + text + ' in ' + all.map(e => e.innerText));
            if (document.querySelector('.osd__pop.is-tone')) TV.osd.toneAction(i, step || 0); else TV.osd.desktopPopItem(i);
        }, [text, step]);
        await open();
        await act('Enhance SDR picture');
        assert.equal(await item('SDR Scene Adaptation').count(), player === 'older android' ? 0 : 1);
        await act('SDR Cinema Enhancement', -1);
        assert.match(await item('SDR Cinema Enhancement').innerText(), /Projector/);
        assert.match(await page.evaluate(() => qaTones.at(-1)), /,90,0,20,0,auto,60$/, 'previewed live');
        assert.equal(await pref('sdrEnhance'), 'custom', 'not saved yet');
        await page.evaluate(() => TV.osd.touchBack());
        assert.match(await page.evaluate(() => qaTones.at(-1)), /,20,40,10,0,auto$/, 'Back cancels');
        await open();
        await act('Enhance SDR picture');
        await act('SDR Cinema Enhancement', -1);
        await act('Save and close');
        assert.equal(await pref('sdrEnhance'), 'projector');
        await open();
        await act('Restore picture from before Projector');
        assert.match(await page.evaluate(() => qaTones.at(-1)), /,20,40,10,0,auto$/);
        assert.deepEqual([await pref('sdrEnhance'), await pref('sdrContrast')], ['custom', '40']);

        await icon('info');
        for (const text of ['3840 × 2160 → 1920 × 1080', 'Limited, expanded once', 'High · 4K above 35 fps', 'Auto · running'])
            assert.equal(await item(text).count(), 1, text);
        for (const [path, want] of [
            [{signal: 'hlg', code: 'hlg', converts: true, peak: 1000, peakSource: 'reference'}, ['HLG to SDR', '1000 nits · HLG reference']],
            [{signal: 'pq', code: 'pq', converts: true, peak: 4000, peakSource: 'mastering'}, ['HDR10 to SDR', '4000 nits · from the film (mastering screen)']],
            [{signal: 'pq', code: 'pq', converts: true, peak: 10000, peakSource: 'default'}, ['HDR10 to SDR', '10000 nits · full range']],
            [{signal: 'hlg', code: 'off_hlg', converts: false}, ['Not converted: HLG to SDR is off in Settings']],
            [{signal: 'unknown', code: 'dv_profile', converts: false}, ['Not converted: This Dolby Vision profile has no HDR10 picture inside']]]) {
            await page.evaluate(path => { window.qaHdr = path; TV.osd.touchBack(); }, path);
            await icon('info');
            for (const text of want) assert.equal(await item(text).count(), 1, text + ' in ' + await page.locator('.osd__pop').innerText());
        }
        await page.evaluate(() => TV.osd.close());

        // the same from Settings
        await page.evaluate(() => TV.setPref('sdrEnhance', 'projector') || TV.save('sdrBeforeProjector', ['custom', '20', '40', '10', '0', 'auto', '0', 'auto']));
        list = await rows();
        assert.ok(!has(list, 'SDR Scene Adaptation'), 'Projector uses no contrast, so there is nothing to adapt');
        await page.locator('#v-settings .srow').filter({hasText: 'Restore picture from before Projector'}).evaluate(el => el.click());
        await page.waitForFunction(() => TV.pref('sdrEnhance') === 'custom');
        assert.ok(!has(await rows(), 'Restore picture from before Projector'));
        assert.deepEqual(await page.evaluate(() => qa.errors), []);
        console.log('PASS SDR settings', player);
        await ctx.close();
    }
})().catch(error => { console.error(error); process.exitCode = 1; }).finally(L.close);

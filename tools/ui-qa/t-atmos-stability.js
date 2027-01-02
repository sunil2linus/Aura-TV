// Atmos in a film's quiet scenes, a renderer that gave up, and an audio track nothing can decode.
const assert = require('node:assert/strict');
const L = require('./lib');

(async () => {
    for (const platform of ['android', 'windows']) {
        const {page, ctx} = await L.open('tv');
        try {
            await page.evaluate(platform => {
                TV.WINDOWS = platform === 'windows';
                TV.meta.lookup = async () => null;
                TV.fetchJSON = async () => ({});
                qa.opens = []; qa.props = {}; qa.switches = []; qa.stages = []; qa.selected = [];
                qa.status = {objectPack: 'ready', isHeadphones: true, atmosSwitch: true, atmosOn: true, objectActive: true,
                    rendererReady: true, objectsConfirmed: true, audioObjects: 11, objectFallback: ''};
                APLAndroid.openSession = url => { qa.opens.push(url); qa.atmosAtOpen = null; };
                APLAndroid.property = (key, value) => { qa.props[key] = value; };
                APLAndroid.stats = () => JSON.stringify({acodec: 'audio/true-hd', channels: 8, atmosEligible: true, audioAtmos: true});
                APLAndroid.audioStatus = () => JSON.stringify(qa.status);
                APLAndroid.adjustAudioStage = spec => { qa.stages.push(spec); return true; };
                APLAndroid.setAuraAtmos = on => { qa.switches.push(on); return !!qa.status.atmosSwitch; };
                APLAndroid.select = (type, index) => { qa.selected.push([type, index]); };
                TV.osd.vod({title: 'Movie', id: 'test', url: 'https://test.invalid/movie.mkv', item: {kind: 'movie', id: 'test'}, onClose: () => {}});
            }, platform);
            await page.waitForFunction(() => TV.player.state() === 'PLAYING');
            await page.evaluate(() => { qa.time = 32400; __aplEvent('time', qa.time); });

            // The panel open through a quiet scene: still there, still working
            await page.evaluate(() => {
                TV.osd.desktopIcon(2);
                const rows = [...document.querySelectorAll('.osd__popitem')];
                TV.osd.desktopPopItem(rows.findIndex(r => /Atmos Soundstage/.test(r.textContent)));
            });
            const panel = page.locator('.osd__pop.is-stage');
            assert.equal(await panel.count(), 1);
            await page.evaluate(() => { qa.status.audioObjects = 0; qa.stages = []; TV.osd.toneAction(1, 1); });
            assert.equal(await page.evaluate(() => qa.stages.length), 1, 'quiet scene: adjusts live');
            const focus = () => page.evaluate(() => [...document.querySelectorAll('.osd__pop .osd__popitem')].findIndex(r => r.classList.contains('is-focused')));
            const at = await focus();

            // The sound changes to one without objects: panel, focus and values stay, nothing is sent
            await page.evaluate(() => { qa.status.objectsConfirmed = false; qa.stages = []; qa.props = {}; TV.osd.toneAction(1, 1); TV.osd.toneAction(4, 1); TV.osd.toneAction(1, 1); });
            assert.equal(await panel.count(), 1);
            assert.equal(await focus(), at);
            assert.match(await panel.innerText(), /settings are kept/);
            assert.deepEqual(await page.evaluate(() => [qa.stages.length, qa.props.AURA_HEADPHONE_BASS]), [0, undefined]);
            await page.evaluate(() => { qa.status.objectsConfirmed = true; TV.osd.toneAction(1, 1); });
            assert.equal(await page.evaluate(() => qa.stages.length), 1, 'works again');
            await page.evaluate(() => TV.osd.touchBack());

            if (platform === 'android') {
                // The renderer gave up: said, kept off when the stream is opened again by itself, back on request only
                await page.evaluate(() => {
                    Object.assign(qa.status, {atmosSwitch: false, objectActive: false, objectsConfirmed: false, audioObjects: 0, objectFallback: 'damaged_audio'});
                    TV.osd.desktopIcon(2);
                });
                const row = page.locator('.osd__popitem').filter({hasText: 'Aura Atmos'});
                assert.match(await row.innerText(), /Stopped for this video[\s\S]*damaged[\s\S]*Off/);
                assert.equal(await page.evaluate(() => TV.pref('auraAtmos')), 'on', 'the setting is not changed');
                const opens = await page.evaluate(() => { qa.props = {}; TV.osd.touchBack(); __aplEvent('error', 'ERROR_CODE_IO_NETWORK'); return qa.opens.length; });
                await page.waitForFunction(n => qa.opens.length === n + 1 && qa.props.AURA_ATMOS, opens, {timeout: 9000});
                assert.equal(await page.evaluate(() => qa.props.AURA_ATMOS), 'off', 'no renderer after a reconnection');
                await page.waitForFunction(() => TV.player.state() === 'PLAYING');
                await page.evaluate(() => { qa.time = 33000; __aplEvent('time', qa.time); qa.status.objectFallback = ''; qa.props = {}; TV.osd.desktopIcon(2); });
                await page.evaluate(() => {
                    const rows = [...document.querySelectorAll('.osd__popitem')];
                    TV.osd.desktopPopItem(rows.findIndex(r => /Aura Atmos/.test(r.textContent)));
                });
                await page.waitForFunction(() => qa.props.AURA_ATMOS);
                assert.equal(await page.evaluate(() => qa.props.AURA_ATMOS), 'on', 'asked for: tried again');
                assert.equal(await page.evaluate(() => TV.pref('auraAtmos')), 'on');
                await page.waitForFunction(() => TV.player.state() === 'PLAYING');

                // The ordinary decoder fails as well: the audio tracks, in the same playback
                const before = await page.evaluate(() => {
                    qa.time = 34000; __aplEvent('time', qa.time);
                    const t = (index, file) => ({index, file, type: 'AUDIO', extra_info: JSON.stringify({language: index ? 'fr' : 'en', channels: '6'})});
                    APLAndroid.tracks = () => JSON.stringify([t(0, '1/0'), t(1, '2/0')]);
                    APLAndroid.current = () => JSON.stringify([t(0, '1/0')]);
                    __aplEvent('error', 'AUDIO_DECODER_FAILED');
                    return qa.opens.length;
                });
                assert.match(await page.locator('.osd__pop.is-on').innerText(), /French|Français/i);
                await page.evaluate(() => {
                    const rows = [...document.querySelectorAll('.osd__popitem')];
                    TV.osd.desktopPopItem(rows.findIndex(r => /French|Français/i.test(r.textContent)));
                });
                assert.deepEqual(await page.evaluate(() => qa.selected[qa.selected.length - 1]), ['AUDIO', 1]);
                assert.equal(await page.evaluate(() => qa.opens.length), before, 'the video is not opened again');
            }
            assert.deepEqual(await page.evaluate(() => qa.errors), []);
            console.log('OK', platform);
        } finally { await ctx.close(); }
    }
})().catch(e => { console.error(e); process.exitCode = 1; }).finally(L.close);

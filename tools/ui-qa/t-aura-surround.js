// Aura Surround: the setting, the player's Audio menu and Stream Info, on both apps, and an app that does not know it.
const assert = require('node:assert/strict');
const L = require('./lib');

(async () => {
    for (const platform of ['android', 'windows', 'older']) {
        const {page, ctx} = await L.open('tv');
        try {
            await page.evaluate(platform => {
                TV.WINDOWS = platform === 'windows';
                TV.meta.lookup = async () => null;
                TV.fetchJSON = async () => ({});
                qa.opens = []; qa.sent = [];
                qa.around = {requested: false, eligible: false, running: false, processor: 'ordinary', reason: 'off', channels: 6, bass: 0, latencyUs: 250, output: 'Headset <1>'};
                // The native side in short: what is asked for runs, unless the test says why not
                qa.why = '';
                const decide = () => {
                    const a = qa.around, allowed = qa.allowed === a.output;
                    a.reason = qa.why && !(qa.why === 'spatial_unknown' && allowed) ? qa.why : a.requested ? '' : 'off';
                    a.eligible = a.running = !a.reason; a.processor = a.reason ? 'ordinary' : 'surround';
                };
                APLAndroid.openSession = url => { qa.opens.push(url); };
                APLAndroid.property = (key, value) => {
                    qa.sent.push([key, value]);
                    if (key === 'AURA_SURROUND') { qa.around.requested = value.startsWith('auto'); qa.around.bass = +value.split(',')[3]; }
                    if (key === 'AURA_SURROUND_OUTPUT') qa.allowed = value;
                };
                APLAndroid.stats = () => { decide(); return JSON.stringify({acodec: 'audio/eac3', channels: 6, rate: 48000, surround: platform === 'older' ? undefined : qa.around}); };
                APLAndroid.audioStatus = () => { decide(); return JSON.stringify(Object.assign({objectPack: 'available', isHeadphones: true}, platform === 'older' ? {} : {surround: qa.around})); };
                TV.osd.vod({title: 'Movie', id: 'test', url: 'https://test.invalid/movie.mkv', item: {kind: 'movie', id: 'test'}, onClose: () => {}});
            }, platform);
            await page.waitForFunction(() => TV.player.state() === 'PLAYING');
            await page.evaluate(() => { qa.time = 32400; __aplEvent('time', qa.time); TV.osd.desktopIcon(2); });
            const rows = () => page.evaluate(() => [...document.querySelectorAll('.osd__pop.is-on .osd__popitem')].map(r => r.innerText.replace(/\s+/g, ' ')));
            const press = text => page.evaluate(text => {
                TV.osd.desktopPopItem([...document.querySelectorAll('.osd__pop.is-on .osd__popitem')].findIndex(r => r.textContent.includes(text)));
            }, text);
            const last = key => page.evaluate(key => (qa.sent.filter(x => x[0] === key).pop() || [])[1], key);

            if (platform === 'older') {
                assert.ok(!(await rows()).some(r => /Surround/.test(r)), 'an older app shows nothing of it');
                assert.equal(await last('AURA_SURROUND'), undefined, 'and is sent nothing');
                await page.evaluate(() => { TV.osd.touchBack(); TV.setPref('auraSurround', 'auto'); });
                assert.equal(await last('AURA_SURROUND'), undefined);
                assert.deepEqual(await page.evaluate(() => qa.errors), []);
                console.log('OK', platform);
                continue;
            }

            assert.equal(await last('AURA_SURROUND'), 'off,normal,front,0', 'off unless asked for');
            assert.equal((await rows()).filter(r => /Surround/.test(r)).length, 1, 'one row while it is off');
            const opens = await page.evaluate(() => qa.opens.length);
            await press('Aura Surround');
            assert.equal(await last('AURA_SURROUND'), 'auto,normal,front,0');
            await page.waitForFunction(() => /Surround Width/.test(document.querySelector('.osd__pop.is-on').innerText));
            await press('Surround Width');
            await press('Surround Dialogue');
            await press('Surround Bass');
            await press('Surround Bass');
            assert.equal(await last('AURA_SURROUND'), 'auto,wide,direct,2');
            assert.match((await rows()).join('|'), /Surround Width Wide\|Surround Dialogue Direct\|Surround Bass \+2 dB/);
            assert.equal(await page.evaluate(() => qa.opens.length), opens, 'the video is never opened again for it');

            if (process.env.SHOT) await page.screenshot({path: process.env.SHOT + platform + '-player.png'});

            // It gave up: said, and the setting stays
            await page.evaluate(() => { qa.why = 'underruns'; TV.osd.touchBack(); TV.osd.desktopIcon(2); });
            assert.match((await rows()).join('|'), /Aura Surround[^|]*could not keep up/);
            assert.ok(!(await rows()).some(r => /Surround Width/.test(r)), 'no controls without effect');
            assert.equal(await page.evaluate(() => TV.pref('auraSurround')), 'auto');

            // The system does not answer: only this output, only when asked for
            await page.evaluate(() => { qa.why = 'spatial_unknown'; TV.osd.touchBack(); TV.osd.desktopIcon(2); });
            assert.match((await rows()).join('|'), /does not say[^|]*Headset <1>/);
            assert.equal(await page.evaluate(() => qa.around.running), false);
            await press('Use Aura Surround with');
            assert.equal(await last('AURA_SURROUND_OUTPUT'), 'Headset <1>');
            await page.waitForFunction(() => /Surround Width/.test(document.querySelector('.osd__pop.is-on').innerText));

            // Where it has nothing to do, it is not shown
            for (const why of ['objects', 'not_headphones', 'explicit_output', 'stereo', 'live']) {
                await page.evaluate(why => { qa.why = why; TV.osd.touchBack(); TV.osd.desktopIcon(2); }, why);
                assert.ok(!(await rows()).some(r => /Surround/.test(r)), why);
            }
            await page.evaluate(() => { qa.why = ''; TV.osd.touchBack(); });

            // Stream Info says what is heard
            const info = async () => {
                await page.evaluate(() => { TV.osd.desktopIcon([...document.querySelectorAll('#osd .pv__btn')].length - 1); });
                const text = await page.locator('.osd__pop.is-info.is-on').innerText();
                await page.evaluate(() => TV.osd.touchBack());
                return text.replace(/\s+/g, ' ');
            };
            assert.match(await info(), /5\.1 → Aura Surround → Headphones 2\.0/);
            await page.evaluate(() => { qa.why = 'decoder_stereo'; });
            assert.match(await info(), /Aura Surround The decoder on this device only gives two channels/);
            await page.evaluate(() => { qa.why = ''; });

            // Stopped Atmos: the next opening says that the bed is all there is
            assert.match(await page.evaluate(() => TV.surround.spec({_atmosFailed: 'damaged_audio'})), /,bed$/);

            // Bass follows the Atmos bass unless it has its own
            await page.evaluate(() => { TV.setPref('surroundBass', 'same'); TV.setPref('winBass', '6'); });
            assert.equal(await last('AURA_SURROUND'), 'auto,wide,direct,6');

            // Settings: the same values, no second copy
            await page.evaluate(() => { TV.player.stop(); TV.osd.close && TV.osd.close(); TV.settings.openUpdates(); });
            await page.getByText('Audio & Subtitles').first().click();
            const settings = page.locator('#v-settings');
            await page.waitForFunction(() => /Surround Bass/.test(document.querySelector('#v-settings').innerText));
            assert.match((await settings.innerText()).replace(/\s+/g, ' '), /Aura Surround Automatic.*Surround Width Wide.*Surround Dialogue Direct.*Surround Bass Same as Atmos/);
            if (process.env.SHOT) await page.screenshot({path: process.env.SHOT + platform + '.png'});
            await page.evaluate(() => { TV.setPref('auraSurround', 'off'); });
            assert.deepEqual(await page.evaluate(() => qa.errors), []);
            console.log('OK', platform);
        } finally { await ctx.close(); }
    }
})().catch(e => { console.error(e); process.exitCode = 1; }).finally(L.close);

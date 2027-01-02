// "Aura Atmos" in the player's Audio menu and in Settings: in place when the player holds both decoders, else the same link again.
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
                qa.opens = []; qa.props = {}; qa.switches = [];
                qa.status = {objectPack: 'ready', isHeadphones: true, atmosSwitch: true, atmosOn: true, objectActive: true, audioObjects: 11};
                APLAndroid.method = value => { qa.picture = value; };
                APLAndroid.openSession = url => { qa.opens.push(url); };
                APLAndroid.property = (key, value) => { qa.props[key] = value; };
                APLAndroid.stats = () => JSON.stringify({acodec: 'truehd', channels: 8, audioAtmos: true});
                APLAndroid.audioStatus = () => JSON.stringify(qa.status);
                APLAndroid.setAuraAtmos = on => {
                    qa.switches.push(on);
                    if (!qa.status.atmosSwitch) return false;
                    Object.assign(qa.status, {atmosOn: on, objectActive: on, audioObjects: on ? 11 : 0});
                    return true;
                };
                TV.osd.vod({title: 'Movie', id: 'test', url: 'https://test.invalid/movie.mkv', item: {kind: 'movie', id: 'test'}, onClose: () => {}});
            }, platform);
            await page.waitForFunction(() => TV.player.state() === 'PLAYING');
            await page.evaluate(() => { qa.time = 32400; __aplEvent('time', qa.time); });
            assert.equal(await page.evaluate(() => qa.props.AURA_ATMOS), 'on');
            const opens = await page.evaluate(() => qa.opens.length);
            await page.evaluate(() => TV.osd.desktopIcon(2));
            const row = page.locator('.osd__popitem').filter({hasText: 'Aura Atmos'});
            assert.match(await row.innerText(), /On/);

            // in place: nothing opens again, the menu stays to go back and forth
            await page.evaluate(() => TV.osd.desktopPopItem(0));
            assert.match(await row.innerText(), /Ordinary sound[\s\S]*Off/);
            await page.evaluate(() => TV.osd.desktopPopItem(0));
            assert.match(await row.innerText(), /On/);
            await page.evaluate(() => TV.osd.desktopPopItem(0));
            assert.deepEqual(await page.evaluate(() => qa.switches), [false, true, false]);
            assert.equal(await page.evaluate(() => qa.opens.length), opens, 'no reload');
            assert.equal(await page.evaluate(() => TV.player.state()), 'PLAYING');
            assert.equal(await page.evaluate(() => TV.pref('auraAtmos')), 'off', 'the choice is kept');

            // this player has no Atmos renderer (Audio Output set to an ordinary one): same link, same moment
            await page.evaluate(() => {
                TV.setPref(TV.WINDOWS ? 'winAudioMode' : 'androidAudioMode', TV.WINDOWS ? 'spatial' : 'pcm');
                Object.assign(qa.status, {atmosSwitch: false, atmosOn: false, objectActive: false});
                TV.setPref("pictureMode", "fill");
                qa.props = {};
                TV.osd.touchBack();
                TV.osd.desktopIcon(2);
                TV.osd.desktopPopItem(0);
            });
            
            await page.waitForFunction(() => qa.props.AURA_START_MS === '32400');
            assert.deepEqual(await page.evaluate(() => [qa.opens.length, qa.opens[qa.opens.length - 1], qa.props.AURA_AUDIO_MODE, qa.props.AURA_ATMOS]),
                [opens + 1, 'https://test.invalid/movie.mkv', platform === 'windows' ? 'spatial' : 'pcm', 'compare']);
            assert.equal(await page.evaluate(() => qa.picture), 'PLAYER_DISPLAY_MODE_FULL_SCREEN', 'audio comparison keeps the selected crop');
            assert.notEqual(await page.evaluate(() => TV.pref(TV.WINDOWS ? 'winAudioMode' : 'androidAudioMode')), 'objects', 'Settings stay');

            await page.waitForFunction(() => TV.player.state() === 'PLAYING');
            await page.evaluate(() => {
                Object.assign(qa.status, {atmosSwitch: true, atmosCompare: true, atmosOn: true, objectActive: true, audioObjects: 11});
                qa.time = 41700; __aplEvent('time', qa.time);
                TV.osd.desktopIcon(2);
                TV.osd.desktopPopItem(0);
            });
            await page.waitForFunction(() => qa.props.AURA_START_MS === '41700');
            assert.deepEqual(await page.evaluate(() => [qa.opens.length, qa.props.AURA_AUDIO_MODE, qa.props.AURA_ATMOS, qa.picture]),
                [opens + 2, platform === 'windows' ? 'spatial' : 'pcm', 'off', 'PLAYER_DISPLAY_MODE_FULL_SCREEN']);
            await page.evaluate(() => Object.assign(qa.status, {atmosCompare: false, atmosSwitch: false, objectActive: false, atmosOn: false}));
            // The wrapper becomes eligible only after a positive time callback,
            // which can arrive later than the native PLAYING state.
            await page.waitForFunction(() => TV.player.state() === 'PLAYING');
            await page.evaluate(() => { qa.time = 42000; __aplEvent('time', qa.time); });
            if (platform === 'android') {
                assert.deepEqual(await page.evaluate(() => {
                    const read = () => TV.player.auraAtmos();
                    const original = APLAndroid.stats;
                    APLAndroid.stats = () => JSON.stringify({acodec:'audio/eac3', atmosEligible:false, audioAtmos:true});
                    const labelOnly = read();
                    APLAndroid.stats = () => JSON.stringify({acodec:'audio/true-hd', atmosEligible:false});
                    const plain = read();
                    APLAndroid.stats = original;
                    qa.status.atmosAllowed = false;
                    const blocked = read();
                    qa.status.atmosAllowed = true;
                    return [labelOnly, plain, blocked, !!read()];
                }), [null, null, null, true]);
            }
            // receivers and speakers: not offered
            await page.waitForFunction(() => TV.player.state() === 'PLAYING');
            await page.evaluate(() => { qa.status.isHeadphones = false; TV.osd.desktopIcon(2); });
            assert.equal(await row.count(), 0);
            assert.deepEqual(await page.evaluate(() => qa.errors), []);
            console.log('OK', platform);
        } finally { await ctx.close(); }
    }
    const {page, ctx} = await L.open('port');
    try {
        await page.evaluate(() => {
            APLAndroid.audioStatus = () => JSON.stringify({objectPack: 'ready', isHeadphones: true});
            APLAndroid.setAuraAtmos = () => false;
            TV.shell.go('settings', true);
        });
        await page.locator('#v-settings .set2__cat').filter({hasText: 'Audio & Subtitles'}).evaluate(el => el._catRun());
        const row = page.locator('#v-settings .srow').filter({hasText: 'Aura Atmos'});
        assert.match(await row.innerText(), /On/);
        await row.tap();
        await page.waitForTimeout(300);
        assert.match(await row.innerText(), /Off/);
        assert.equal(await page.evaluate(() => TV.pref('auraAtmos')), 'off');
        console.log('OK settings');
    } finally { await ctx.close(); }
})().catch(e => { console.error(e); process.exitCode = 1; }).finally(L.close);

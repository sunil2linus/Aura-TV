// Verify the shared player sends saved overrides and pauses before teardown.
const assert = require('node:assert/strict');
const L = require('./lib');
(async () => {
    for (const platform of ['android', 'ios', 'windows']) {
        const {page, ctx} = await L.open(platform === 'ios' ? 'port' : 'tv', {ios:platform === 'ios'});
        try {
            await page.evaluate(platform => {
                TV.WINDOWS = platform === 'windows';
                TV.meta.lookup = async () => null;
                TV.fetchJSON = async () => ({});
                qa.events = [];
                qa.props = {};
                APLAndroid.openSession = url => { qa.stream = url; };
                APLAndroid.pause = () => qa.events.push('pause');
                APLAndroid.stop = () => qa.events.push('stop');
                APLAndroid.property = (key, value) => { qa.props[key] = value; };
                APLAndroid.stats = () => JSON.stringify({
                    acodec:'truehd', channels:8, audioAtmos:true,
                    audioEndpoint:'HDMI fixture', audioOutput:'PCM 16-bit · 2 ch',
                    audioProcessing:'Automatic', audioDelivery:'PCM downmix',
                    audioMetadata:'Output unverified'
                });
                qa.openMovie = () => TV.osd.vod({title:'Movie', id:'test', url:'https://test.invalid/movie.mkv',
                    item:{kind:'movie', id:'test'}, onClose:() => qa.events.push('close')});
                qa.openMovie();
            }, platform);
            await page.waitForFunction(() => TV.player.state() === 'PLAYING');
            assert.equal(await page.evaluate(() => qa.props.AURA_AUDIO_MODE), 'auto');
            if (platform === 'windows') {
                const adjusted = await page.evaluate(() => {
                    APLAndroid.audioStatus = () => JSON.stringify({objectActive:true, audioObjects:15});
                    APLAndroid.adjustAudioStage = value => { qa.stage = value; return true; };
                    TV.osd.desktopIcon(2);
                    TV.osd.desktopPopItem(0);
                    TV.osd.toneAction(4, 1);
                    return qa.props.AURA_HEADPHONE_BASS;
                });
                assert.equal(adjusted, '1', 'live bass');
                await L.key(page, 'RETURN');
                assert.equal(await page.evaluate(() => qa.props.AURA_HEADPHONE_BASS), '0', 'cancel restores bass');
                assert.equal(await page.evaluate(() => qa.stage), 'cinema,50,40,cube', 'cancel restores stage');
                assert.equal(await page.evaluate(() => TV.player.state()), 'PLAYING', 'adjustment Back keeps playing');
                await page.evaluate(() => {
                    qa.time = 32400;
                    __aplEvent('time', qa.time);
                    APLAndroid.audioRouteChanged = () => {
                        APLAndroid.audioRouteChanged = () => false;
                        return true;
                    };
                });
                await page.waitForFunction(() => qa.props.AURA_START_MS === '32400' && TV.player.state() === 'PLAYING', null, {timeout:7500});
                assert.equal(await page.evaluate(() => qa.stream), 'https://test.invalid/movie.mkv');
            }
            if (platform === 'android') {
                await L.key(page, 'INFO');
                const info = await page.locator('.osd__pop.is-info').innerText();
                for (const term of ['Source audio', 'HDMI fixture', 'PCM downmix', 'Output unverified'])
                    assert.ok(info.toLowerCase().includes(term.toLowerCase()), term);
                await L.key(page, 'RETURN');
                assert.equal(await page.evaluate(() => TV.player.state()), 'PLAYING', 'menu Back must not pause');
            }
            const events = await page.evaluate(() => {
                qa.events = [];
                TV.osd.touchBack();
                return qa.events;
            });
            assert.deepEqual(events.slice(0,3), ['pause','stop','close'], platform);
            await page.evaluate(platform => {
                const key = {windows:'winAudioMode',android:'androidAudioMode',ios:'iosAudioMode'}[platform];
                TV.setPref(key, 'stereo');
                TV.setPref('winBass', '3');
                qa.props = {};
                qa.openMovie();
            }, platform);
            await page.waitForFunction(() => TV.player.state() === 'PLAYING');
            assert.equal(await page.evaluate(() => qa.props.AURA_AUDIO_MODE), 'stereo');
            if (platform === 'windows') assert.equal(await page.evaluate(() => qa.props.AURA_HEADPHONE_BASS), '3');
            if (platform === 'ios') {
                assert.equal(await page.evaluate(() => qa.props.AURA_IOS_SDR), '0', 'HDR stays native by default');
                await page.evaluate(() => { TV.setPref('iosHdrOutput', 'sdr'); qa.props = {}; qa.openMovie(); });
                await page.waitForFunction(() => TV.player.state() === 'PLAYING');
                assert.equal(await page.evaluate(() => qa.props.AURA_IOS_SDR), '1');
            } else assert.equal(await page.evaluate(() => 'AURA_IOS_SDR' in qa.props), false);
            assert.deepEqual(await page.evaluate(() => qa.errors), []);
            console.log('OK', platform, 'output mode and pause before Back');
        } finally { await ctx.close(); }
    }
})().catch(e => { console.error(e); process.exitCode = 1; }).finally(L.close);

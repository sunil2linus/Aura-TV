// Settings row of the Android Atmos headphone pack: offer, download, retry, and devices that cannot use it.
const assert = require('node:assert/strict');
const L = require('./lib');

(async () => {
    const {page, ctx} = await L.open('port');
    const show = async status => {
        await page.evaluate(status => {
            qa.pack = status;
            qa.installs = qa.installs || 0;
            APLAndroid.audioStatus = () => JSON.stringify(qa.pack);
            APLAndroid.installObjectPack = () => { qa.installs++; qa.pack = {objectPack: 'installing'}; return true; };
            TV.shell.go('live', true);
            TV.shell.go('settings', true);
        }, status);
        await page.locator('#v-settings .set2__cat').filter({hasText: 'Audio & Subtitles'}).evaluate(el => el._catRun());
        return page.locator('#v-settings .srow').filter({hasText: 'Atmos headphone pack'});
    };
    try {
        assert.equal(await (await show({objectPack: 'unavailable'})).count(), 0, 'older or unknown state shows nothing');
        let row = await show({objectPack: 'available', objectPackLimit: ''});
        assert.match(await row.innerText(), /Install · \d+ MB/);
        await row.tap();
        await page.waitForTimeout(300);
        assert.equal(await page.evaluate(() => qa.installs), 1, 'one press installs');
        assert.match(await row.innerText(), /Downloading/);
        await row.tap();
        await page.waitForTimeout(300);
        assert.equal(await page.evaluate(() => qa.installs), 1, 'no second download while one runs');
        await page.evaluate(() => { qa.pack = {objectPack: 'ready', isHeadphones: true}; });
        await page.locator('#v-settings .srow').filter({hasText: 'Atmos Soundstage'}).waitFor({timeout: 5000});
        assert.equal(await row.count(), 0, 'installed: the row gives way to the sound controls');
        row = await show({objectPack: 'download failed', objectPackLimit: ''});
        assert.match(await row.innerText(), /Retry · download failed/);
        row = await show({objectPack: 'incapable', objectPackLimit: 'not_arm64'});
        assert.match(await row.innerText(), /Not supported/);
        await row.tap();
        await page.waitForTimeout(300);
        assert.equal(await page.evaluate(() => qa.installs), 1, 'nothing to install on a 32-bit system');
        assert.deepEqual(await page.evaluate(() => qa.errors), []);
        console.log('PASS Atmos headphone pack settings');
    } finally { await ctx.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; }).finally(L.close);

// Exercise the search screen with controlled catalog replies and availability checks.
const assert = require('node:assert/strict');
const L = require('./lib');

(async () => {
    const {page, ctx} = await L.open('tv');
    try {
        await page.clock.install();
        await page.evaluate(() => {
            TV.WINDOWS = true;
            TV.shell.go('search', true);
            TV.meta.setKey('offline');
            TV.data.sources = () => [{type:'stremio', id:'fixture', authKey:'test', addons:[{m:{catalogs:[]}}]}];
            TV.data.search = () => ({live:[], movies:[], series:[]});
            qa.movie = {id:49047, media_type:'movie', title:'Gravity', release_date:'2013-10-04', original_language:'en'};
            qa.cineMovie = {id:'tt1454468', type:'movie', name:'Gravity', releaseInfo:'2013'};
            qa.catalog = (metas = []) => ({status:200, text:JSON.stringify({metas})});
            qa.slowTmdb = new Promise(resolve => { qa.reply = resolve; });
            TV.fetchJSON = async url => {
                if (url.includes('/search/multi')) return qa.slowTmdb;
                if (url.includes('/find/tt1454468')) return {movie_results:[{id:49047, original_language:'en'}]};
                return {};
            };
            TV.http = async () => qa.catalog();
            TV.stremio._test.setHasEntry('m49047', [1,Date.now(),0,'4K']);
            qa.state = () => document.querySelector('#v-search .empty__text')?.textContent || '';
            qa.movies = () => document.querySelector('#v-search .row')?._strip.items.map(it => [it.name,it.year]) || [];
        });
        const input = page.locator('#v-search input');
        await input.fill('gravity');
        await input.press('Enter');
        await page.clock.runFor(9000);
        assert.match(await page.evaluate(() => qa.state()), /Searching|Loading/, 'catalog still pending after eight seconds');
        await page.evaluate(() => qa.reply({results:[qa.movie]}));
        await page.clock.runFor(300);
        assert.deepEqual(await page.evaluate(() => qa.movies()), [['Gravity',2013]]);

        // The series endpoint must not hold up a ready movie.
        await page.evaluate(() => {
            qa.slowTmdb = {results:[]};
            TV.http = async url => url.includes('/catalog/movie/') ? qa.catalog([qa.cineMovie])
                : new Promise(resolve => { qa.seriesReply = resolve; });
            TV.search.ask('gravity');
        });
        await page.clock.runFor(600);
        assert.deepEqual(await page.evaluate(() => qa.movies()), [['Gravity',2013]]);
        await page.evaluate(() => {
            qa.seriesReply(qa.catalog());
            qa.slowTmdb = {results:[qa.movie]};
            TV.http = async url => qa.catalog(url.includes('/catalog/movie/') ? [qa.cineMovie] : []);
            TV.stremio.knownHas = () => qa.playable ?? null;
            TV.stremio.wantHas = (_,id,cb) => { if (cb) qa.checked = cb; };
            TV.stremio.wantHasImdb = (_,id,cb) => { qa.checkedImdb = cb; };
            TV.search.ask('gravity');
        });
        await page.clock.runFor(9000);
        await page.evaluate(() => qa.checkedImdb(false));
        assert.match(await page.evaluate(() => qa.state()), /Searching|Loading/, 'TMDB availability still pending');
        await page.evaluate(() => { qa.playable = true; qa.checked(true); });
        await page.clock.runFor(300);
        assert.deepEqual(await page.evaluate(() => qa.movies()), [['Gravity',2013]]);

        await page.evaluate(() => { qa.playable = false; TV.search.ask('gravity'); });
        await page.clock.runFor(600);
        await page.evaluate(() => qa.checked(false));
        assert.match(await page.evaluate(() => qa.state()), /Searching|Loading/, 'IMDb availability still pending');
        await page.evaluate(() => qa.checkedImdb(false));
        await page.clock.runFor(300);
        assert.match(await page.evaluate(() => qa.state()), /No results/, 'both checks finished without a match');

        // A paused background queue offers a retry. A late reply must not
        // overwrite a second request, even when the query text is identical.
        await page.evaluate(() => {
            TV.http = async () => qa.catalog();
            qa.slowTmdb = new Promise(resolve => { qa.oldReply = resolve; });
            TV.search.ask('gravity');
        });
        await page.clock.runFor(600);
        await page.clock.fastForward(45000);
        assert.match(await page.evaluate(() => qa.state()), /Try again/);
        await page.evaluate(() => {
            qa.playable = true;
            qa.slowTmdb = new Promise(resolve => { qa.newReply = resolve; });
        });
        await input.press('Enter');
        await page.evaluate(() => qa.oldReply({results:[]}));
        await page.clock.runFor(600);
        assert.match(await page.evaluate(() => qa.state()), /Searching/);
        await page.evaluate(() => qa.newReply({results:[qa.movie]}));
        await page.clock.runFor(300);
        assert.deepEqual(await page.evaluate(() => qa.movies()), [['Gravity',2013]]);
        assert.deepEqual(await page.evaluate(() => qa.errors), []);
        console.log('OK delayed Gravity catalog, independent movie results, availability and genuine empty results');
    } finally { await ctx.close(); }
})().catch(e => { console.error(e); process.exitCode = 1; }).finally(L.close);

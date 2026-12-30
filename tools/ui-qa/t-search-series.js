// Use the real search strips and catalog adapters with offline provider responses.
const assert = require('node:assert/strict');
const L = require('./lib');

(async () => {
    const {page, ctx} = await L.open('tv');
    try {
        await page.evaluate(() => {
            TV.shell.go('search', true);
            TV.meta.setKey('offline');
            TV.data.sources = () => [{type:'stremio', id:'fixture', authKey:'test', addons:[{m:{catalogs:[]}}]}];
            TV.data.search = () => ({live:[], movies:[], series:[]});
            qa.strip = () => document.querySelector('#v-search .row')?._strip;
            qa.search = q => TV.search.ask(q, 'series');
            qa.calls = [];
            qa.playable = new Set([10001]);
            qa.waiting = {};
            TV.stremio.knownHas = (_,id) => qa.playable.has(+id);
            TV.stremio.wantHas = (_,id,cb) => { qa.waiting[id] = cb; };
            TV.stremio.wantHasImdb = (_,id,cb) => { qa.waiting[id] = cb; };
            TV.detail.open = it => { qa.opened = it; };
            qa.tmdb = [{id:10001,media_type:'tv',name:'Part Timers',first_air_date:'2016-01-01',original_language:'en'}];
            qa.cine = [
                {id:'tt44841089',type:'series',name:'Part Timers',releaseInfo:'2026'},
                {id:'tt5371474',type:'series',name:'Part Timers',releaseInfo:'2016'},
                {id:'tt12345',type:'series',name:'Part Timers',releaseInfo:'2024',adult:true},
                {id:'tt12346',type:'series',name:'Unrelated',releaseInfo:'2020'}
            ];
            TV.fetchJSON = async url => {
                if (url.endsWith('/meta/series/tt44841089.json'))
                    return {meta:{name:'Part Timers',videos:[{season:1,episode:1,id:'tt44841089:1:1'}]}};
                if (url.includes('/search/multi')) return {results:qa.tmdb};
                if (url.includes('/find/tt44841089')) return {tv_results:[{id:10002,original_language:'te'}]};
                if (url.includes('/find/tt5371474')) return {tv_results:[{id:10001,original_language:'en'}]};
                return {};
            };
            TV.http = async url => {
                qa.calls.push(url);
                const metas = url.includes('/catalog/series/') ? qa.cine : [];
                return {status:200,text:JSON.stringify({metas})};
            };
            qa.search('part-timers');
        });
        await page.waitForFunction(() => qa.strip()?.cards.length === 1 && qa.waiting.tt44841089, null, {timeout:6000});
        await L.key(page, 'DOWN');
        const rendered = await page.evaluate(() => {
            const s = qa.strip(), first = s.cards[0];
            qa.waiting.tt44841089(true);
            return [s.cards.map(c => c._artSub.textContent), first === s.cards[0], s.current().year,
                s.cards[1].getBoundingClientRect().width > 0, !!qa.waiting.tt12345, !!qa.waiting.tt12346];
        });
        assert.deepEqual(rendered, [['2016 · English','2026 · Telugu'],true,2016,true,false,false]);
        await L.key(page, 'RIGHT');
        assert.deepEqual(await page.evaluate(async () => {
            TV.views.search.ok();
            const x = qa.opened;
            const info = await TV.stremio.seriesInfo(TV.stremio.account(), x);
            return [x.year,x.seriesId,x.imdb,info.seasons[1][0].id];
        }), [2026,'tt44841089','tt44841089','tt44841089:1:1']);
        // A late TMDB confirmation for the same title must not duplicate the IMDb card.
        await page.evaluate(() => {
            qa.tmdb.push({id:10002,media_type:'tv',name:'Part-Timers',first_air_date:'2026-01-01',original_language:'te'});
            qa.waiting = {};
            qa.search('part timers');
        });
        await page.waitForFunction(() => qa.waiting[10002] && qa.waiting.tt44841089, null, {timeout:6000});
        await page.evaluate(() => {
            qa.waiting.tt44841089(true);
            qa.playable.add(10002);
            qa.waiting[10002](true);
        });
        await page.waitForTimeout(450);
        assert.deepEqual(await page.evaluate(() => qa.strip().items.map(x => x.year)), [2016,2026]);
        await page.evaluate(() => {
            qa.tmdb = [];
            qa.search('another title');
            qa.waiting.tt44841089(true);
        });
        await page.waitForTimeout(750);
        assert.equal(await page.locator('#v-search .row').count(), 0, 'stale confirmations ignored');
        // Without TMDB, preserve distinct IMDb IDs even for a same-year namesake.
        await page.evaluate(() => {
            TV.meta.setKey('');
            qa.waiting = {};
            qa.cine = ['tt1234001','tt1234002','tt1234003','tt1234004'].map(id =>
                ({id,type:'series',name:'Namesake',releaseInfo:'2024'}));
            const hidden = TV.data.isHidden;
            TV.data.isHidden = it => it.imdb === 'tt1234004' || hidden(it);
            qa.search('namesake');
        });
        await page.waitForFunction(() => qa.waiting.tt1234003, null, {timeout:6000});
        assert.deepEqual(await page.evaluate(() => {
            qa.waiting.tt1234001(true);
            qa.waiting.tt1234002(true);
            qa.waiting.tt1234003(false);
            return [qa.strip().items.map(it => it.imdb), !!qa.waiting.tt1234004];
        }), [['tt1234001','tt1234002'],false]);
        await page.evaluate(() => {
            qa.calls = [];
            TV.profiles.isKids = () => true;
            qa.search('part timers');
        });
        await page.waitForTimeout(750);
        assert.equal(await page.evaluate(() => qa.calls.filter(u => u.includes('/catalog/')).length), 0);
        assert.deepEqual(await page.evaluate(() => qa.errors), []);
        console.log('OK late series, language, IMDb playback identity, deduplication, stale results and Kids');
    } finally { await ctx.close(); }
})().catch(e => { console.error(e); process.exitCode = 1; }).finally(L.close);

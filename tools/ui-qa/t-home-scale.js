// Compare selection sizes in the same TV WebView fixture. No provider calls.
const assert = require('node:assert/strict');
const L = require('./lib');

async function run(large) {
    const {page,ctx} = await L.open('tv');
    try {
        await page.evaluate(large => {
            TV.save('tmdbKey', 'offline');
            TV.stremio.account = () => ({id:'fixture'});
            TV.stremio.knownHas = () => true;
            TV.stremio.imdbOf = async () => '';
            TV.meta.img = () => '/icon.png';
            let serial = 0;
            qa.requests = 0;
            TV.meta.tmdbReq = async url => {
                const q = new URL(url).searchParams;
                qa.requests++;
                if (q.has('air_date.gte')) return {total_pages:1,results:[]};
                return {total_pages:4, results:Array.from({length:20}, () => {
                    const id = ++serial;
                    return {id, title:'Fixture '+id, name:'Fixture '+id, original_language:q.get('with_original_language') || 'en',
                        genre_ids:[28,35], vote_count:300, vote_average:8, poster_path:'/p', backdrop_path:'/b',
                        overview:'Local plot. '.repeat(20), release_date:'2026-01-01', first_air_date:'2026-01-01'};
                })};
            };
            const get = localStorage.getItem, find = TV.data.findTitles;
            qa.reads = qa.refs = 0;
            localStorage.getItem = function (k) {
                if (k.startsWith('aura_cache_')) qa.reads++;
                return get.call(this,k);
            };
            TV.data.findTitles = function (kind, refs, only) {
                qa.refs += refs.length;
                return find.call(this,kind,refs,only);
            };
            const categories = (large ? ['en','ko','id'] : ['te','hi']).map(code=>({kind:'lang',code,type:'both',genres:[]}));
            if (large) categories.push(...[8,9].map(id=>({kind:'service',id,type:'both'})),
                ...[28,35].map(id=>({kind:'genre',id,type:'both'})));
            TV.homeConfig.save({categories,showRecommended:false});
            TV.views.home.show();
            TV.shell.refreshView();
        },large);
        await page.waitForFunction(n=>document.querySelectorAll('#v-home .row').length>=n,large?15:5,{timeout:8000});
        await page.waitForTimeout(900);
        await page.evaluate(()=>TV.shell.toView());
        await L.key(page,'DOWN',1,1000);
        const results = await page.evaluate(async () => {
            const wait = ms => new Promise(resolve=>setTimeout(resolve,ms));
            const rows = document.querySelectorAll('#v-home .row').length - 1;
            const selected = () => document.querySelector('#v-home .row.is-active .card.is-focused')._vodItem.id;
            const first = selected();
            const lastRow = () => document.querySelectorAll('#v-home .row')[rows-1]._strip;
            const unavailable = lastRow().items[0].tmdb;
            TV.stremio.knownHas = (_, id) => String(id) !== unavailable;
            qa.refs = qa.reads = 0;
            const gaps = [];
            let last, running = true;
            requestAnimationFrame(function sample(t) {
                if (last) gaps.push(t-last);
                last = t;
                if (running) requestAnimationFrame(sample);
            });
            for (const key of ['DOWN','DOWN','UP','UP']) {
                __aplKey('keydown',TV.KEY[key],false);
                __aplKey('keyup',TV.KEY[key],false);
                // Simulate another discovery page finishing during each transition.
                TV.views.home.changed();
                await wait(480);
            }
            running = false;
            const during = {cacheReads:qa.reads, matchedRefs:qa.refs};
            await wait(1600);
            return {rows, requests:qa.requests, during, totalReads:qa.reads, totalRefs:qa.refs,
                sameFocus:first === selected(), updated:lastRow().items[0].tmdb !== unavailable,
                peakMs:Math.round(Math.max(...gaps)), errors:qa.errors};
        });
        console.log(large?'Large':'Small', JSON.stringify(results));
        assert.deepEqual(results.errors,[]);
        assert.deepEqual(results.during,{cacheReads:0,matchedRefs:0});
        assert.ok(results.sameFocus && results.updated, 'availability updates without losing focus');
        assert.ok(results.totalReads < results.rows, 'fresh discovery caches reused');
        assert.ok(results.totalRefs>0, 'pending refresh completed');
        return results;
    } finally { await ctx.close(); }
}
(async()=>{
    const small=await run(false), large=await run(true);
    assert.ok(large.rows>small.rows);
})().catch(e=>{console.error(e);process.exitCode=1;}).finally(L.close);

// Windows: what the page offers with a new and with an older program, the Mini-Player button, ASS subtitles, Auto Sync.
const assert=require('node:assert/strict'),L=require('./lib'),fs=require('node:fs'),path=require('node:path');
(async()=>{
 const {page:p}=await L.open('tv');
 const input=fs.readFileSync(path.join(__dirname,'../../windows/DesktopInput.js'),'utf8').replace("location.origin !== 'https://auratv.local'",'false');
 await p.context().addInitScript(input);
 const start=async has=>{
  await p.context().addInitScript(has=>{APLAndroid.platform=()=>'windows';if(has===null)APLAndroid.helperFeatures=undefined;else APLAndroid.helperFeatures=()=>has;},has);
  await p.reload();await p.waitForFunction(()=>window.TV_BOOT_OK&&TV.shell&&TV.shell.current());await p.waitForTimeout(500);
 };
 const offered=()=>p.evaluate(()=>['epg','epgMatch','imdb','editStart','tsStart','tsUrl','relay','best','subsGet','session'].filter(k=>TV.helper[k]).join());

 await start(null);
 assert.equal(await offered(),'subsGet,session','a program from before 1.5.0.200 offers nothing new');
 assert.equal(await p.evaluate(()=>TV.helper.lacks.yt),true);
 await start('epg,later');
 assert.equal(await offered(),'epg,epgMatch,subsGet,session','only what the program names');
 await start('epg,imdb,edit,ts,yt');
 assert.equal(await offered(),'epg,epgMatch,imdb,editStart,tsStart,tsUrl,subsGet,session');
 assert(!await p.evaluate(()=>TV.helper.lacks.yt));

 // Mini-Player: the button, its state from the program, and Esc
 await p.evaluate(()=>{window.calls=[];APLAndroid.toggleMiniPlayer=()=>calls.push('mini');APLAndroid.toggleFullscreen=()=>calls.push('full');});
 const mini=p.locator('#winMiniBtn'),full=p.locator('#winFsBtn');
 assert.equal(await mini.getAttribute('title'),'Mini-Player (Ctrl+M)');
 const a=await mini.boundingBox(),b=await full.boundingBox();
 assert(a.x+a.width<=b.x&&a.x>1500,'beside the full screen button '+JSON.stringify([a,b]));
 const covered=await p.evaluate(()=>{const r=document.getElementById('winMiniBtn').getBoundingClientRect();return [...document.querySelectorAll('#clock,.status>*,.tabs .tab')].filter(e=>{const q=e.getBoundingClientRect();return q.width&&q.right>r.left&&q.left<r.right&&q.bottom>r.top&&q.top<r.bottom}).map(e=>e.id||e.className)});
 assert.deepEqual(covered,[],'covers nothing');
 if(process.env.SHOT)await p.screenshot({path:process.env.SHOT});
 await mini.click();assert.deepEqual(await p.evaluate(()=>calls.splice(0)),['mini']);
 await p.evaluate(()=>{window.__auraMini=true;__aplMiniChanged(true);});
 assert.equal(await mini.getAttribute('aria-pressed'),'true');assert.match(await mini.getAttribute('title'),/Leave/);
 const c=await mini.boundingBox(),d=await full.boundingBox();assert(c.x+c.width<=d.x+1&&d.x+d.width<=1920,'larger, and still apart '+JSON.stringify([c,d]));
 await p.keyboard.press('Escape');assert.deepEqual(await p.evaluate(()=>calls.splice(0)),['mini'],'Esc leaves the Mini-Player');
 await p.evaluate(()=>{window.__auraMini=false;__aplMiniChanged(false);});
 await p.keyboard.press('Escape');assert.deepEqual(await p.evaluate(()=>calls.splice(0)),[]);
 await p.keyboard.press('Control+m');assert.deepEqual(await p.evaluate(()=>calls.splice(0)),['mini']);

 // Pausing a channel is offered only with the recorder
 const icons=()=>p.evaluate(()=>{const c=qa.catalog.live.chans;TV.osd.live(c[0],c.slice(0,5),()=>{},()=>{});const n=[...document.querySelectorAll('.osd__liveicons .pv__btn')].length;TV.osd.close();return n;});
 const withTs=await icons();await p.evaluate(()=>{TV.helper.tsStartKept=TV.helper.tsStart;delete TV.helper.tsStart;});
 assert.equal(withTs-await icons(),1,'one icon more');

 // ASS: times, italics, commas in the text, drawings left out, and nothing of it is markup
 const ass='[Script Info]\nTitle: x\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n'+
  'Dialogue: 0,0:00:05.50,0:00:07.25,Top,,0,0,0,,{\\an8\\i1}Ça va{\\i0}, toi ?\\NOui\n'+
  'Comment: 0,0:00:01.00,0:00:02.00,Top,,0,0,0,,not shown\nDialogue: 0,0:00:01.00,0:00:02.00,Top,,0,0,0,,{\\p1}m 0 0 l 9 9{\\p0}\n'+
  'Dialogue: 0,1:02:03.04,1:02:04.00,Top,,0,0,0,,<img src=x onerror=alert(1)>\n';
 const cues=await p.evaluate(t=>TV.subtitles.parse(t),ass);
 assert.deepEqual(cues[0],{s:5500,e:7250,h:'<i>Ça va</i>, toi ?<br>Oui'});
 assert.equal(cues.length,2);assert.equal(cues[1].s,3723040);assert(!/<img/.test(cues[1].h));
 assert.equal((await p.evaluate(()=>TV.subtitles.parse('1\n00:00:01,000 --> 00:00:02,000\nDialogue: later'))).length,1,'an .srt that says Dialogue stays one');

 // The levels that windows/WindowsSpeech.cs gives are the ones Auto Sync reads
 const sync=await p.evaluate(()=>{
  const cues=[],bins=[];for(let t=3000,i=0;t<60000;t+=1700+(i*733)%2300,i++)cues.push({s:t,e:t+900+(i*311)%700,h:'words '+i});
  for(let t=0;t<45000;t+=100)bins.push([t,cues.some(c=>t>=c.s+1500&&t<c.e+1500)?60:2]);
  return TV.subtitles.correlateVad({step:100,passthrough:false,posMs:45000,bins},cues);});
 assert.equal(sync.status,'ok');assert(Math.abs(sync.delayMs-1500)<=200,JSON.stringify(sync));
 assert.equal(await p.evaluate(()=>TV.subtitles.correlateVad({step:100,passthrough:true,bins:[]},[{s:1,e:2,h:'a'}]).status),'passthrough');
 console.log('Windows desktop page passed');
 await L.close();
})().catch(async e=>{console.error(e);await L.close();process.exit(1);});

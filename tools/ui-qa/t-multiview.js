// Multiview: what may open it, two players that stop on their own, who has the sound, and what happens when the
// window, the decoder or a channel gives way. The app's own players are a stand-in that counts what is open.
const assert=require('node:assert/strict'),L=require('./lib'),fs=require('node:fs'),path=require('node:path');
const app=(players,size)=>({players,size});
async function open(dev,cap,{ios=false,windows=false}={}){
 const {page:p,ctx}=await L.open(dev,{ios});
 await ctx.addInitScript(({cap,windows})=>{
  const mv=window.mv={tiles:{},log:[],rects:[],main:null,rect:null};
  const A=window.APLAndroid;if(windows)A.platform=()=>'windows';
  A.viewportInfo=()=>JSON.stringify({w:screen.width,h:screen.height,mobile:!A.isTv(),tv:A.isTv()});      // the page's own size is the scaled one
  A.supportsNativeMultiview=()=>true;
  A.mvPlay=(s,u,x,y,w,h)=>{mv.log.push('play'+s);mv.tiles[s]=u;mv.rects[s]=[x,y,w,h];return true;};
  A.mvStop=s=>{if(mv.tiles[s]){mv.log.push('stop'+s);delete mv.tiles[s];}};A.mvStopAll=()=>{mv.tiles={};};
  A.rect=(x,y,w,h)=>{mv.rect=[x,y,w,h];};
  if(cap){mv.cap=cap;A.mvCapacity=()=>JSON.stringify(Object.assign({players:mv.cap.players},mv.cap.size||{}));
   A.mvRect=(s,x,y,w,h)=>{mv.log.push('move'+s);mv.rects[s]=[x,y,w,h];};}
 },{cap,windows});
 await p.reload();await p.waitForFunction(()=>window.TV_BOOT_OK&&TV.shell&&TV.shell.current());await p.waitForTimeout(500);
 await p.evaluate(()=>{window.ch=qa.catalog.live.chans;window.plays=[];const was=TV.player.play;TV.player.play=(u,o)=>{plays.push(u);window.mainOpts=o;return was.call(TV.player,u,o);};
  window.toasts=[];TV.toast=t=>toasts.push(t);});
 return {p,ctx};
}
const S=p=>p.evaluate(()=>({open:TV.multiview.isOpen(),tiles:Object.keys(mv.tiles).length,log:mv.log.splice(0),plays:plays.splice(0).length,toasts:toasts.splice(0),n:document.querySelectorAll('.mvt').length,
 audio:(document.querySelector('.mvt.is-audio .mvt__label')||{}).textContent||'',err:[...document.querySelectorAll('.mvt__err')].map(e=>e.textContent),nav:TV.topNav()===TV.shell.screen}));
const mv=(p,n=2)=>p.evaluate(n=>TV.multiview.open(ch.slice(0,n)),n);
const inside=(a,w,h)=>a.every(r=>r[0]>=0&&r[1]>=0&&r[0]+r[2]<=w+1&&r[1]+r[3]<=h+1&&r[2]>0&&r[3]>0);
const apart=([a,b])=>a[0]+a[2]<=b[0]+1||b[0]+b[2]<=a[0]+1||a[1]+a[3]<=b[1]+1||b[1]+b[3]<=a[1]+1;
(async()=>{
 // Who may
 const may=async(dev,cap,o,size)=>{const {p,ctx}=await open(dev,cap,o);if(size){await p.setViewportSize(size);await p.waitForTimeout(300);}const r=await p.evaluate(()=>[TV.multiview.capacity(),TV.multiview.menuItem(()=>{}).length]);await ctx.close();return r;};
 const phone={width:412,height:915},fold={width:673,height:841},ipad={width:1024,height:1366},half={width:507,height:1366},third={width:320,height:1366};
 assert.deepEqual(await may('tv',null),[{players:4,why:''},1],'a television as before, also with an older app');
 assert.deepEqual(await may('tv',app(16)),[{players:4,why:''},1]);assert.deepEqual(await may('tv',app(2)),[{players:2,why:''},1]);
 assert.deepEqual(await may('tv',app(1)),[{players:1,why:'device'},0]);
 assert.deepEqual(await may('port',null,{},ipad),[{players:1,why:'device'},0],'an older app on a tablet');
 for(const [size,n,ios] of [[phone,1],[{width:915,height:412},1],[fold,2],[ipad,2,true],[{width:1366,height:1024},2,true],[half,2,true],[third,1,true]])
  assert.deepEqual(await may('port',app(8),{ios:!!ios},size),[{players:n,why:n>1?'':'window'},n>1?1:0],JSON.stringify(size));
 assert.deepEqual(await may('tv',app(2,{w:480,h:270}),{windows:true}),[{players:1,why:'window'},0],'the Mini-Player');
 assert.deepEqual(await may('tv',app(2,{w:1280,h:720}),{windows:true}),[{players:2,why:''},1]);

 // A phone keeps the ordinary player
 {const {p,ctx}=await open('port',app(8));await p.setViewportSize(phone);await p.waitForTimeout(300);await mv(p,1);await p.waitForTimeout(200);
  const s=await S(p);assert(!s.open&&s.tiles===0&&s.plays===1&&/larger window/.test(s.toasts[0]),JSON.stringify(s));await ctx.close();}

 // Remote: open, swap, decoder gone, unavailable, slow, Back; nothing stays open
 {const {p,ctx}=await open('tv',app(4));
  for(let i=0;i<6;i++){await mv(p);await p.waitForTimeout(40);assert.equal((await S(p)).tiles,1);await L.key(p,'BACKSPACE',1,60);const s=await S(p);assert(!s.open&&s.tiles===0,'closed '+JSON.stringify(s));
   await p.evaluate(()=>{TV.osd.close();TV.player.stop();});}
  const navs=await p.evaluate(()=>TV.topNav()===TV.shell.screen);assert(navs,'back at the page');
  await mv(p);let s=await S(p);assert.deepEqual([s.n,s.tiles,s.plays],[2,1,1]);const first=s.audio;
  await L.key(p,'RIGHT');await L.key(p,'ENTER');s=await S(p);
  assert.deepEqual(s.log,['stop1','play1']);assert.equal(s.plays,1,'two restarts for a swap, no more');assert.notEqual(s.audio,first,'the sound goes with the focus');
  // a late word about the channel before is not for this one
  await p.evaluate(()=>TV.multiview._onTileError(1,'decoder','http://old'));assert.deepEqual((await S(p)).err,[]);
  // not available: only that tile, no limit
  await p.evaluate(()=>TV.multiview._onTileError(1,'stream',mv.tiles[1]));s=await S(p);assert.deepEqual(s.err,['This channel did not start.']);assert(s.open&&s.tiles===0&&s.plays===0);
  assert.equal(await p.evaluate(()=>TV.multiview.capacity().players),4);
  // no decoder: the limit is what did play, the channel with sound goes on
  await p.evaluate(()=>TV.multiview.close());await mv(p,3);s=await S(p);assert.deepEqual([s.n,s.tiles],[4,2]);
  await p.evaluate(()=>TV.multiview._onTileError(2,'decoder',mv.tiles[2]));s=await S(p);
  assert.match(s.err[0],/cannot play one more/);assert.equal(s.plays,0);assert.deepEqual(await p.evaluate(()=>TV.multiview.capacity()),{players:2,why:'seen'});
  assert.equal(await p.evaluate(()=>TV.multiview.addChannel(ch[3])),false);
  await p.evaluate(()=>TV.multiview.close());
  // the channel with sound loses its decoder: tried alone, and it goes on alone
  await mv(p);await S(p);await p.evaluate(()=>mainOpts.onError('decoder'));s=await S(p);assert.deepEqual([s.tiles,s.plays],[0,1]);
  await p.evaluate(()=>mainOpts.onPlaying());s=await S(p);assert(s.open&&/cannot play/.test(s.err[0])&&s.tiles===0);assert.equal(await p.evaluate(()=>TV.multiview.can()),false);
  await p.evaluate(()=>{const n=Date.now;Date.now=()=>n()+301000;});assert.equal(await p.evaluate(()=>TV.multiview.can()),true,'asked again later');
  await p.evaluate(()=>TV.multiview.close());
  // it does not play alone either: then the other one comes back
  await mv(p);await S(p);s=await p.evaluate(()=>{mainOpts.onError('404');mainOpts.onError('404');return [Object.keys(mv.tiles).length,[...document.querySelectorAll('.mvt__err')].map(e=>e.textContent)]});
  assert.deepEqual(s,[1,['This channel did not start.']]);
  // stop one: the other takes the sound
  await p.evaluate(()=>TV.multiview.touch(document.querySelector('.mvt')));
  await p.evaluate(()=>TV.multiview.close());await mv(p);await S(p);await L.key(p,'RIGHT');
  assert.equal((await p.evaluate(()=>{const s=TV.topNav();s.longOk();return [...document.querySelectorAll('#menu .menu__item')].map(e=>e.textContent)})).length,3);
  await L.key(p,'DOWN',2);await L.key(p,'ENTER');s=await S(p);assert(s.open&&s.tiles===0&&s.plays===0,'the sound goes on '+JSON.stringify(s));
  await ctx.close();}

 // A slow channel says so, and the word goes when it plays
 {const {p,ctx}=await open('tv',app(4));await p.clock.install();await mv(p);await p.clock.runFor(21000);let s=await S(p);assert.deepEqual(s.err,['Still waiting for this channel…']);assert.equal(s.tiles,1,'still trying');
  await p.evaluate(()=>TV.multiview._onTileReady(1,mv.tiles[1]));assert.deepEqual((await S(p)).err,[]);
  await p.evaluate(()=>{mv.tiles={};TV.multiview._onSuspend();});s=await S(p);assert(!s.open&&s.nav,'the app went away');await ctx.close();}

 // Fingers, and a window that changes
 for(const ios of [false,true]){
  const {p,ctx}=await open('port',app(8),{ios});await p.setViewportSize(ipad);await p.waitForTimeout(400);
  await mv(p);await p.waitForTimeout(100);let s=await S(p);assert.deepEqual([s.n,s.tiles],[2,1]);
  const rects=()=>p.evaluate(()=>[mv.rect,mv.rects[1]]);
  let r=await rects();assert(inside(r,1920,1080)&&apart(r),JSON.stringify(r));
  const boxes=()=>p.evaluate(()=>[...document.querySelectorAll('.mvt')].map(t=>{const b=t.getBoundingClientRect(),d=document.documentElement;return [b.x*1920/d.clientWidth,b.y*1080/d.clientHeight,b.width*1920/d.clientWidth,b.height*1080/d.clientHeight]}));
  const same=async()=>{const a=await rects(),b=await boxes();a.forEach((x,i)=>x.forEach((v,k)=>assert(Math.abs(v-b[i][k])<3,'the picture is under its tile '+JSON.stringify([a,b]))));};
  await same();if(process.env.SHOT)await p.screenshot({path:process.env.SHOT+(ios?'-ios':'')+'-port.png'});
  const small=await p.evaluate(()=>[...document.querySelectorAll('.mvui__close,.mvt__stop')].filter(e=>{const b=e.getBoundingClientRect();return b.height<56||b.width<56}).length);assert.equal(small,0);
  const a=s.audio;await L.tapEl(p,'.mvt',1);s=await S(p);assert(s.audio!==a&&s.plays===1,'a tap gives it the sound');
  await p.setViewportSize({width:1366,height:1024});await p.waitForTimeout(500);s=await S(p);
  assert(s.open&&s.log.includes('move1')&&!s.log.includes('play1')&&s.plays===0,'turned without opening again '+JSON.stringify(s));await same();
  if(process.env.SHOT)await p.screenshot({path:process.env.SHOT+(ios?'-ios':'')+'-land.png'});
  await L.tapEl(p,'.mvt__stop',1);s=await S(p);assert(s.open&&s.tiles===0&&s.plays===0);
  await L.tapEl(p,'.mvt',1);assert(await p.evaluate(()=>!!document.querySelector('.mvui .osd__list .crow')),'the list of channels');
  if(process.env.SHOT)await p.screenshot({path:process.env.SHOT+(ios?'-ios':'')+'-pick.png'});
  await L.tapEl(p,'.mvui .crow',2);s=await S(p);assert(s.tiles===1&&s.n===2,JSON.stringify(s));
  // held: its options
  const b=await p.locator('.mvt').nth(1).boundingBox(),c=await p.context().newCDPSession(p);
  await c.send('Input.dispatchTouchEvent',{type:'touchStart',touchPoints:[{x:b.x+b.width/2,y:b.y+b.height/2}]});await p.waitForTimeout(650);await c.send('Input.dispatchTouchEvent',{type:'touchEnd',touchPoints:[]});await p.waitForTimeout(350);
  assert(await p.evaluate(()=>document.getElementById('menu').classList.contains('is-open')));await p.evaluate(()=>__aplKey('keydown',TV.KEY.BACKSPACE,false));await p.waitForTimeout(200);
  assert((await S(p)).open,'Back closes the menu only');
  // folded: the one with sound goes on by itself
  const on=(await S(p)).audio;await p.setViewportSize(phone);await p.waitForTimeout(600);s=await S(p);
  assert(!s.open&&s.tiles===0&&/no room/.test(s.toasts[0])&&on.includes(s.toasts[0].split('. ')[1].replace(' plays on.','')),JSON.stringify([on,s]));
  assert(await p.evaluate(()=>TV.osd.isOpen()));
  await ctx.close();
 }
 // The way out with a finger
 {const {p,ctx}=await open('port',app(8));await p.setViewportSize(ipad);await p.waitForTimeout(300);await mv(p);await p.waitForTimeout(450);await L.tapEl(p,'.mvui__close');const s=await S(p);assert(!s.open&&s.tiles===0);await ctx.close();}
 // Windows: a mouse, and an edge dragged until two no longer fit
 {const {p,ctx}=await open('tv',app(2,{w:1280,h:720}),{windows:true});await mv(p);await p.waitForTimeout(300);let s=await S(p);assert.deepEqual([s.n,s.tiles],[2,1]);
  if(process.env.SHOT)await p.screenshot({path:process.env.SHOT+'-win.png'});
  await L.key(p,'DOWN');assert.equal((await S(p)).n,2,'two to start with');
  await p.locator('.mvt').nth(1).click();s=await S(p);assert.deepEqual(s.log,['stop1','play1']);
  await p.evaluate(()=>{mv.cap.size={w:640,h:360};dispatchEvent(new Event('resize'));});await p.waitForTimeout(500);s=await S(p);assert(!s.open&&s.toasts.length===1,JSON.stringify(s));await ctx.close();}
 console.log('Multiview passed');
 await L.close();
})().catch(async e=>{console.error(e);await L.close();process.exit(1);});

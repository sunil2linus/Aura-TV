// iPhone and iPad picture controls: absent in an older app, off until chosen, and honest about when they rest.
const assert=require('node:assert/strict'),L=require('./lib');
(async()=>{
 for(const old of [true,false]){
  const {page:p,ctx}=await L.open('port',{ios:true});
  await ctx.addInitScript(old=>{window.sent=[];if(!old)APLAndroid.sdrPicture=()=>'contrast,vibrance,brightness';APLAndroid.property=(k,v)=>{if(k==='AURA_SDR_PICTURE')sent.push(v);};},old);
  await p.reload();await p.waitForFunction(()=>window.TV_BOOT_OK&&TV.shell&&TV.shell.current());
  const rows=async()=>{await p.evaluate(()=>TV.shell.go('settings',true));await p.locator('#v-settings .set2__cat').filter({hasText:'Playback & Video'}).evaluate(e=>e._catRun());return (await p.locator('#v-settings .srow').allInnerTexts()).filter(t=>/SDR/.test(t));};
  const play=live=>p.evaluate(live=>{sent.length=0;TV.player.play('https://test.invalid/a.mkv',{live});TV.player.stop();return sent.slice();},live);
  const r=await rows();
  if(old){assert.deepEqual(r,[]);assert.deepEqual(await play(false),[]);await ctx.close();continue;}
  assert.equal(r.length,1);assert.match(r[0],/Off/);assert.deepEqual(await play(false),['off']);
  await p.evaluate(()=>TV.setPref('iosPicture','on'));
  assert.equal((await rows()).length,4);assert.deepEqual(await play(false),['50,40,0']);
  await p.locator('#v-settings .srow').filter({hasText:'SDR Brightness'}).evaluate(e=>e._srowRun());await p.waitForTimeout(200);
  await p.evaluate(()=>sent.length=0);await p.locator('#menu .menu__item').filter({hasText:/^60%$/}).tap();await p.waitForTimeout(300);
  assert.deepEqual(await p.evaluate(()=>sent),['50,40,60'],'a choice reaches the film that plays');
  await p.evaluate(()=>TV.setPref('iosContrast','999'));assert.equal(await p.evaluate(()=>TV.iosPicture.value()),'50,40,60','a stored value it does not know');
  const why=await p.evaluate(()=>['','hdr','apple','pip','hot','power','slow','next','live','format'].map(why=>TV.iosPicture.why({why})));
  assert.equal(new Set(why).size,10);
  await ctx.close();
 }
 console.log('iOS picture controls page passed');await L.close();
})().catch(async e=>{console.error(e);await L.close();process.exit(1);});

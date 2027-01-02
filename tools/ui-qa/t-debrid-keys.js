// A Real-Debrid or TorBox key the device could not store: said so, never shown as saved. An older app package answers nothing.
const L=require('./lib'),assert=require('node:assert/strict');
(async()=>{
 const {page:p}=await L.open('tv');
 const result=await p.evaluate(async()=>{
  const k=TV.settings.keys,said=[],calls=[];let answer;
  TV.toast=t=>said.push(t);TV.stremio.auraCall=async()=>({ok:true});
  APLAndroid.setDebridKeys=(r,t)=>{calls.push([r,t]);return answer;};
  const out=[];
  for(answer of [undefined,true,false]){said.length=0;out.push([await k.takeDebridKeys('','tb-key'),said[said.length-1]]);}
  APLAndroid.setDebridKeys=()=>{throw Error('bridge')};said.length=0;
  out.push([await k.verifyDebridKey('rd','Real-Debrid','x'),said[said.length-1]]);
  return {out,calls};
 });
 assert.deepEqual(result.calls,[[null,'tb-key'],[null,'tb-key'],[null,'tb-key']]);
 assert.deepEqual(result.out.map(x=>x[0]),[true,true,false,false]);
 assert.match(result.out[0][1],/key saved/);assert.match(result.out[2][1],/nothing was changed/);assert.match(result.out[3][1],/nothing was changed/);
 // The saved key's state in Settings
 const labels=async s=>{await p.evaluate(s=>{APLAndroid.debridStatus=()=>JSON.stringify(s);TV.settings.openUpdates();},s);await p.getByText('Sources & API Keys').first().click();await p.waitForTimeout(300);return p.evaluate(()=>document.querySelector('#v-settings').innerText);};
 assert.match(await labels({rd:false,tb:true,scrapers:true}),/TorBox/);
 assert.match(await labels({rd:false,tb:true,tbState:'locked',scrapers:true}),/TorBox/);
 assert.match(await labels({rd:false,tb:false,tbState:'lost',scrapers:true}),/Add the key again/);
 console.log('Debrid key storage passed');
 await L.close();
})().catch(async e=>{console.error(e);process.exitCode=1;await L.close();});

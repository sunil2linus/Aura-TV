// Windows: what each update is called, which one is offered, and every state the native updater reports.
const assert=require('node:assert/strict'),L=require('./lib');
(async()=>{
 const {page:p}=await L.open('port');
 const ready=async()=>{await p.reload();await p.waitForFunction(()=>window.TV&&TV.updater&&TV.$('alert'));assert.equal(await p.evaluate(()=>TV.WINDOWS),true);};
 await p.context().addInitScript(()=>{APLAndroid.platform=()=>'windows';});await ready();
 const state=(state,more)=>p.evaluate(st=>__aplUpdateState(st),{state,...more});
 const text=q=>p.locator('#alert.is-open '+q).textContent();
 const tap=async i=>{await p.waitForTimeout(400);await L.tapEl(p,'#alert.is-open .upd__btns .alert__btn',i);};
 const check=(native,pack,web,running,opt={})=>p.evaluate(async([native,pack,web,running,opt])=>{
  const n=v=>'1.5.0.'+v;
  TV_UPDATE.running=n(running);TV_UPDATE.installed=n(opt.installed||native);
  APLAndroid.version=()=>n(native);
  for(const k of ['packageVerified','skippedUpdateVer','packageToldV2'])TV.setPref(k,'');
  const assets=[{name:'aura-tv-windows-x64.zip',state:'uploaded',size:9}];
  if(!opt.undescribed)assets.push({name:`aura-tv-windows-x64-${n(pack)}.json`,state:'uploaded',size:9});
  window.asked=[];
  window.fetch=async url=>({ok:true,text:async()=>{asked.push(url);return JSON.stringify(url.includes('/releases/tags/')?{body:'Aura TV '+n(web)+' for Windows',assets}:{version:n(web),loader:opt.loader,platforms:{windows:{package:n(pack)}}})}});
  await TV.updater.check(true);const a=TV.updater.available();return a&&[a.kind,a.version.slice(6)];
 },[native,pack,web,running,opt]);
 await p.evaluate(()=>{window.TV_UPDATE_RAW='/fixture/';TV.setPref('autoUpdate',false);window.calls=[];window.toasts=[];TV.toast=t=>toasts.push(t);
  Object.assign(APLAndroid,{installPackageUpdate:v=>calls.push('package '+v),installApkUpdate:u=>calls.push('address '+u),reopenApkInstaller:()=>calls.push('restart'),showUpdatePackage:()=>{calls.push('show');return true}});});

 // Three versions, compared separately
 assert.deepEqual(await check(195,196,196,195),['apk','196'],'a new program');
 assert.equal(await text('.upd__badge'),'Windows Update');assert.match(await text('.upd__ver'),/v1\.5\.0\.195 → v1\.5\.0\.196/);
 await tap(1);
 assert.deepEqual(await check(196,196,197,196),['ota','197'],'only the web part is newer');
 assert.equal(await text('.upd__badge'),'Web Update');await tap(1);
 assert.equal(await check(196,196,196,196),null,'same version again');
 assert.deepEqual(await check(196,196,196,194),['ota','196'],'web part rolled back: the program is not offered again');
 await tap(1);
 assert.equal(await check(196,196,197,196,{loader:99}),null,'a program nobody published is not offered');
 assert.equal(await check(195,196,196,195,{undescribed:true}),null,'not offered before its description is published');
 assert.match(await p.evaluate(()=>toasts.pop()),/Windows download is not confirmed/);

 // The native updater's states
 await check(195,196,196,195);await tap(0);
 assert.deepEqual(await p.evaluate(()=>calls.splice(0)),['package 1.5.0.196'],'asks for the version, not an address');
 await state('downloading',{pct:40});assert.match(await text('.upd__pct'),/40%/);
 await state('checking',{pct:97});assert.equal(await text('.upd__primary'),'Checking the update…');
 await tap(0);assert.deepEqual(await p.evaluate(()=>calls),[],'one download');
 await state('ready');assert.equal(await text('.upd__primary'),'Restart Now');assert.doesNotMatch(await text('.upd'),/Android/);
 await tap(0);assert.deepEqual(await p.evaluate(()=>calls.splice(0)),['restart']);
 await state('installing');assert.doesNotMatch(await text('.upd'),/Android/);
 await state('error',{error:"The update's signature is not valid."});
 assert.match(await text('.upd__status'),/signature is not valid/);assert.equal(await text('.upd__primary'),'Try Again');
 await tap(0);await state('manual',{reason:'unsigned',path:'C:\\D\\a.zip',folder:'C:\\Aura'});
 assert.match(await text('.upd__status'),/C:\\D\\a\.zip.*C:\\Aura/);assert.doesNotMatch(await text('.upd__status'),/protects/);
 await p.evaluate(()=>calls.splice(0));await tap(0);assert.deepEqual(await p.evaluate(()=>calls.splice(0)),['show'],'by hand: shows the files');
 await state('manual',{reason:'protected',path:'a',folder:'b'});assert.match(await text('.upd__status'),/Windows protects/);
 await tap(1);assert.equal(await p.locator('#alert.is-open').count(),0);
 await p.evaluate(()=>TV.updater.promptUpdate(true));assert.equal(await text('.upd__primary'),'Show the Files','still there when opened again');await tap(1);

 // A program from before 1.5.0.195 still gets the address
 await p.evaluate(()=>{APLAndroid.installPackageUpdate=null;__aplUpdateState({state:'error'});});
 assert.deepEqual(await check(194,196,196,194,{undescribed:true}),['apk','196']);await tap(0);
 assert.match((await p.evaluate(()=>calls.splice(0)))[0],/^address https:.*aura-tv-windows-x64\.zip$/);

 // An update that was put back: said once, not offered by itself again
 await p.context().addInitScript(()=>{let once='{"version":"1.5.0.196","reason":"start"}';APLAndroid.takeUndoneUpdate=()=>{const u=once;once='';return u;};});
 await ready();
 assert.equal(await p.evaluate(()=>TV.pref('skippedUpdateVer')),'apk:1.5.0.196');
 await p.waitForFunction(()=>/version from before was put back/.test(document.body.textContent),null,{timeout:10000});
 console.log('Windows update names, choices and states passed');
 await L.close();
})().catch(async e=>{console.error(e);process.exitCode=1;await L.close();});

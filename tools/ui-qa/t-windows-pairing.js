// The real Windows helper (built from windows/HelperServer.cs), the app's real helper.js on its own origin, and the
// real phone page in a browser. 127.0.0.2 stands for the home network's address. Needs a .NET 8 SDK.
const {chromium}=require('playwright'),assert=require('node:assert/strict'),{spawn,spawnSync}=require('node:child_process');
const fs=require('node:fs'),os=require('node:os'),path=require('node:path');
const ROOT=path.join(__dirname,'..','..');
(async()=>{
 if(!/^(8|9|[1-9]\d)\./m.test(spawnSync('dotnet',['--list-sdks'],{encoding:'utf8'}).stdout||'')){console.log('SKIP: no .NET 8 SDK');return;}
 const out=fs.mkdtempSync(path.join(os.tmpdir(),'aura-pairing-'));
 let helper,browser;
 try{
  const project=path.join(ROOT,'tools/qa/windows/portable/portable.csproj');
  const built=spawnSync('dotnet',['build',project,'--artifacts-path',out,'-v','q'],{encoding:'utf8'});
  assert.equal(built.status,0,built.stdout);
  helper=spawn('dotnet',[path.join(out,'bin','portable','debug','portable.dll'),'--serve'],{stdio:['pipe','pipe','inherit']});
  const [port,token]=await new Promise((ok,no)=>{helper.stdout.once('data',d=>ok(String(d).trim().split(' ')));helper.once('exit',c=>no(Error('helper left: '+c)));});
  browser=await chromium.launch({channel:process.env.QA_BROWSER||undefined});
  const tvCtx=await browser.newContext();
  await tvCtx.grantPermissions(['local-network-access'],{origin:'https://auratv.local'});      // WebView2's app window; a website would have to ask
  const tv=await tvCtx.newPage();
  tv.on('pageerror',e=>console.log('[pageerror]',e.message));
  await tv.route('https://auratv.local/**',r=>{
   const p=new URL(r.request().url()).pathname;
   if(p==='/')return r.fulfill({contentType:'text/html',body:'<body><script src=/js/i18n.js></script><script src=/js/core.js></script><script src=/js/helper.js></script>'});
   if(!/^\/js\/[\w.-]+\.js$/.test(p))return r.abort();
   return r.fulfill({contentType:'application/javascript',body:fs.readFileSync(path.join(ROOT,'app',p),'utf8')});
  });
  await tv.addInitScript(t=>{window.APLAndroid={platform:()=>'windows',startHelper(){},helperToken:()=>t,helperFeatures:()=>'epg,imdb,edit,ts,yt'};},token);
  await tv.goto('https://auratv.local/');
  const session=()=>tv.evaluate(()=>TV.helper.session());
  const pending=t=>tv.evaluate(t=>TV.helper.pending(t),t);
  assert.equal(await tv.evaluate(()=>[TV.WINDOWS,!!TV.helper.relay,!!TV.helper.best,!!TV.helper.subsGet].join()),'true,false,false,true');

  const phoneCtx=await browser.newContext({viewport:{width:390,height:844},isMobile:true,hasTouch:true});
  const phone=await phoneCtx.newPage();
  const sent=[];
  phone.on('request',r=>{if(r.method()==='POST')sent.push(r.postData());});
  const s=await session(),link=s.urls[0]+'&mode=debrid#'+s.pairingKey;
  assert.equal(new URL(link).hostname,'127.0.0.2');
  await phone.goto(link);
  assert.equal(new URL(phone.url()).hash,'');
  assert.match(await phone.locator('#form').innerText(),/trusted Wi-Fi/);
  await phone.locator('#tbKey').fill('synthetic-torbox-key');
  await phone.locator('#go').tap();
  await phone.locator('#done:visible').waitFor();
  assert(sent.length===1&&!sent[0].includes('synthetic')&&/^\{"sealed":/.test(sent[0]),'the key crosses the network encrypted');
  const got=await pending(s.token);
  assert.deepEqual(got.items.map(i=>[i.type,i.tbKey]),[['key','synthetic-torbox-key']]);
  assert.equal((await pending(s.token)).expired,true);

  // Opened again, cancelled, then a playlist
  const s2=await session();
  await tv.evaluate(t=>TV.helper.close(t),s2.token);
  const closed=await phoneCtx.newPage();
  await assert.rejects(closed.goto(s2.urls[0]+'#'+s2.pairingKey));
  const s3=await session();
  await phone.goto(s3.urls[0]);                      // the address without the QR code's key
  await phone.locator('#server').fill('http://iptv.test:8080');await phone.locator('#user').fill('u');await phone.locator('#pass').fill('p');
  await phone.locator('#go').tap();
  await phone.locator('#msg').filter({hasText:'Scan the QR code again'}).waitFor();
  assert.deepEqual((await pending(s3.token)).items,[]);
  await phone.goto('about:blank');
  await phone.goto(s3.urls[0]+'#'+s3.pairingKey);
  await phone.locator('#server').fill('http://iptv.test:8080');await phone.locator('#user').fill('u');await phone.locator('#pass').fill('p');
  await phone.locator('#go').tap();
  await phone.locator('#done:visible').waitFor();
  assert.equal((await pending(s3.token)).items[0].server,'http://iptv.test:8080');

  // The playlist editor: the page reads the list, and what it sends back is encrypted with the QR code's key
  const list={v:1,kinds:{live:[{key:'k1',name:'News',count:2,off:false},{key:'k2',name:'Sport',count:3,off:false}]},groups:[],favs:['c1'],names:{},hidden:[],chans:[['c1','One','News','One']]};
  const ed=await tv.evaluate(l=>TV.helper.editStart(l),list);
  sent.length=0;
  await phone.goto('about:blank');
  await phone.goto(ed.urls[0]+'#'+ed.pairingKey);
  await phone.locator('#cats >> text=Sport').waitFor();
  assert.equal(new URL(phone.url()).hash,'');
  await phone.locator('[data-a=sw]').nth(1).tap();
  await phone.locator('#send').tap();
  await phone.locator('.done').waitFor();
  assert(sent.length===1&&/^\{"sealed":/.test(sent[0])&&!sent[0].includes('k2'),'the changes cross the network encrypted');
  const back=await tv.evaluate(t=>TV.helper.editPending(t),ed.token);
  assert.deepEqual(back.data.kinds.live,[{key:'k1',off:false},{key:'k2',off:true}]);
  await tv.evaluate(()=>TV.helper.editClose());
  assert.equal((await tv.evaluate(t=>TV.helper.editPending(t),ed.token)).expired,true);

  // The guide through the page's own caller
  const guide=await tv.evaluate(()=>TV.helper.epg('http://127.0.0.1:1/none',[],0,1,false).then(()=>'ok',e=>e.message));
  assert.equal(guide,'guide: no answer');

  // Another website in a browser on this PC
  const evilCtx=await browser.newContext();
  await evilCtx.grantPermissions(['local-network-access'],{origin:'https://evil.example'});
  const evil=await evilCtx.newPage();
  await evil.route('https://evil.example/**',r=>r.fulfill({contentType:'text/html',body:'x'}));
  await evil.goto('https://evil.example/');
  const blocked=await evil.evaluate(async([p,t])=>{const r=[];for(const h of [{}, {'X-Aura-Token':t}])for(const u of ['/ping','/fetch?u=http://x/','/pending?k=x'])
   r.push(await fetch('http://127.0.0.1:'+p+u,{headers:h}).then(x=>x.status,()=>'blocked'));return r;},[port,token]);
  assert(blocked.every(x=>x==='blocked'),'another website reads nothing: '+blocked);
  console.log('Windows phone pairing passed in a real browser');
 }finally{if(browser)await browser.close();if(helper)helper.kill();fs.rmSync(out,{recursive:true,force:true});}
})().catch(e=>{console.error(e);process.exitCode=1;});

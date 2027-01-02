// Run with node tools/test-windows-input.js. Uses the desktop host's actual input script.
const fs = require('node:fs'), vm = require('node:vm'), assert = require('node:assert/strict');
const events = {}, calls = [], screen = {};
let playing = false, popup = false, volume = 0.5, now = 0;
const document = { documentElement:{style:{}}, querySelector:()=>null };
const w = {
    document, location:{origin:'https://auratv.local'}, performance:{now:()=>now+=100},
    innerWidth:960,innerHeight:540,
    addEventListener:(name,fn)=>{events[name]=fn;},
    APLAndroid:{toggleFullscreen:()=>calls.push('fullscreen'),toggleMiniPlayer:()=>calls.push('mini'),
        getVolume:()=>volume,setVolume:v=>{volume=v;}},
    __aplKey:(event,code)=>{if(event==='keydown')calls.push(code);},
    TV:{shell:{screen,focusOn:()=>'view',current:()=>'home',go:id=>calls.push(id)},views:{home:{}},
        topNav:()=>screen, KEY:{ESC:27,UP:38,DOWN:40,LEFT:37,RIGHT:39},toast:()=>{},
        $:()=>({classList:{contains:()=>false}}),
        osd:{isOpen:()=>playing,ownsInput:()=>true,hasPop:()=>popup,
            touchBack:()=>{calls.push('back');return true;},togglePlay:()=>calls.push('pause'),
            close:()=>{playing=false;calls.push('close');}}}
};
w.window=w.top=w;
vm.runInNewContext(fs.readFileSync(__dirname+'/../windows/DesktopInput.js','utf8'),w);
const target = {matches:()=>false,closest:()=>null};
function fire(name,props,expected){
    calls.length=0;
    events[name]({target,preventDefault(){},stopImmediatePropagation(){},...props});
    assert.deepEqual(calls,expected);
}
fire('resize',{},[]);
assert.equal(document.documentElement.style.zoom,'0.5');
w.innerWidth=1920;w.innerHeight=1080;
fire('resize',{},[]);
assert.equal(document.documentElement.style.zoom,'');
fire('keydown',{key:'F11'},['fullscreen']);
fire('keydown',{key:'F11',repeat:true},[]);
fire('keydown',{key:'Enter',altKey:true},['fullscreen']);
fire('keydown',{key:'ArrowLeft',altKey:true},[27]);
fire('mouseup',{button:3},[27]);
fire('wheel',{deltaX:0,deltaY:120},[40]);
fire('wheel',{deltaX:0,deltaY:-120,shiftKey:true},[37]);
fire('wheel',{deltaX:100,deltaY:2},[39]);
w.__auraMini=true;
fire('keydown',{key:'Escape'},['mini']);
w.__auraMini=false;
fire('keydown',{key:'Escape'},[]);
fire('keydown',{ctrlKey:true,key:'m'},['mini']);
playing=true;
fire('keydown',{key:' ',code:'Space',target:{matches:()=>true}},[]);
fire('keydown',{key:' ',code:'Space'},['pause']);
fire('keydown',{key:' ',code:''},['pause']);
fire('mouseup',{button:3},['back']);
fire('wheel',{deltaX:0,deltaY:120},[]);
assert.equal(volume,0.45);
popup=true;
fire('wheel',{deltaX:0,deltaY:120},[40]);
assert.equal(volume,0.45);
fire('keydown',{ctrlKey:true,key:'k'},['close','search']);
console.log('Windows desktop input checks passed');

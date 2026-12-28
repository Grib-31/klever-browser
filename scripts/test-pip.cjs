const vm=require('node:vm'), fs=require('node:fs'), assert=require('node:assert/strict');
const script=fs.readFileSync(require('node:path').join(__dirname,'..','ui','picture-in-picture.js'),'utf8');
class Element {
 constructor(tag){this.tag=tag;this.children=[];this.attrs={};this.handlers={};this.props={};this.style={setProperty:(k,v)=>this.props[k]=v};this.isConnected=true;}
 append(...children){for(const c of children){this.children.push(c);c.parent=this;c.isConnected=true}}
 setAttribute(k,v){this.attrs[k]=v}
 attachShadow(){this.shadow=new Element('shadow');return this.shadow}
 addEventListener(name,fn){this.handlers[name]=fn}
 contains(e){return this===e||this.children.some(c=>c.contains(e))}
 getBoundingClientRect(){return this.rect}
 matches(){return false}
}
class Video extends Element {
 constructor(id,left){super('video');this.id=id;this.readyState=4;this.videoWidth=400;this.disablePictureInPicture=false;this.rect={left,top:50,right:left+400,bottom:275}}
 async requestPictureInPicture(){calls.push(this.id);doc.pictureInPictureElement=this}
}
const calls=[];let observer, now=0,id=0;const timers=new Map();
function timeout(fn,ms){timers.set(++id,{fn,at:now+ms});return id}
function advance(ms){const end=now+ms;while(true){const next=[...timers].sort((a,b)=>a[1].at-b[1].at)[0];if(!next||next[1].at>end)break;now=next[1].at;timers.delete(next[0]);next[1].fn();}now=end}
const a=new Video('a',20), b=new Video('b',480), body=new Element('body'),html=new Element('html');html.append(body);body.append(a,b);
let videos=[a,b];
const doc={pictureInPictureEnabled:true,pictureInPictureElement:null,documentElement:html,body,hidden:false,fullscreenElement:null,handlers:{},
 createElement(tag){const e=new Element(tag);if(tag==='div')e.isConnected=false;return e},createElementNS:(ns,tag)=>{const e=new Element(tag);e.namespaceURI=ns;return e},
 addEventListener(n,f){this.handlers[n]=f},querySelectorAll:()=>videos,
 elementsFromPoint(x,y){const host=html.children.find(e=>e.attrs['data-klever-pip']!==undefined);if(host&&host.props.display==='block'&&host.shadow.children[0].props['pointer-events']==='auto'&&x>=parseInt(host.props.left)&&x<parseInt(host.props.left)+38&&y>=parseInt(host.props.top)&&y<parseInt(host.props.top)+32)return [host,a,body,html];const v=videos.find(v=>v.isConnected&&x>=v.rect.left&&x<=v.rect.right&&y>=v.rect.top&&y<=v.rect.bottom);return v?[v,body,html]:[body,html]},
 async exitPictureInPicture(){this.pictureInPictureElement=null}
};
const win={handlers:{},addEventListener(n,fn){this.handlers[n]=fn}};
const ctx={document:doc,window:win,HTMLVideoElement:Video,innerWidth:1000,innerHeight:700,
 requestAnimationFrame:cb=>cb(),getComputedStyle:()=>({visibility:'visible',display:'block',opacity:'1'}),
 MutationObserver:class{constructor(cb){observer=cb}observe(){}disconnect(){}},setTimeout:timeout,clearTimeout:i=>timers.delete(i)};
vm.runInNewContext(script,ctx);
function pref(enabled,revision){win.handlers['klever:pip-preference']({detail:{enabled,revision}})}
function move(x,y){doc.handlers.pointermove({clientX:x,clientY:y,pointerType:'mouse'})}
function host(){return html.children.find(e=>e.attrs['data-klever-pip']!==undefined)}
function click(trusted){return host().shadow.children[0].handlers.click({isTrusted:trusted,preventDefault(){},stopPropagation(){}})}
(async()=>{
 move(120,150);assert.equal(host(),undefined,'default closed before host config');
 pref(true,0);move(121,150);assert.equal(host().props.display,'block');assert.equal(host().props.top,'58px');assert.equal(host().props.left,'374px');
 advance(2999);assert.equal(host().props.opacity,'1');
 advance(1);assert.equal(host().props.opacity,'0');assert.equal(host().props.display,'block');assert.equal(host().shadow.children[0].props['pointer-events'],'none');
 advance(239);assert.equal(host().props.display,'block');advance(1);assert.equal(host().props.display,'none');
 move(123,150);assert.equal(host().props.opacity,'1');assert.equal(host().props.display,'block');
 advance(2000);move(124,150);advance(2000);assert.equal(host().props.opacity,'1','movement resets timer');
 await click(false);assert.equal(calls.length,0);
 await click(true);assert.deepEqual(calls,['a']);assert.equal(doc.pictureInPictureElement,a);
 pref(false,1);assert.equal(doc.pictureInPictureElement,null);assert.equal(host().props.display,'none');
 move(126,150);assert.equal(host().props.display,'none');
 pref(true,0);move(127,150);assert.equal(host().props.display,'none','stale config ignored');
 pref(true,2);move(128,150);assert.equal(host().props.display,'block');
 move(600,150);assert.equal(host().props.left,'834px');await click(true);assert.deepEqual(calls,['a','b']);
 await click(true);assert.equal(doc.pictureInPictureElement,null);
 b.disablePictureInPicture=true;move(620,140);assert.equal(host().props.display,'none');
 move(120,150);assert.equal(host().props.display,'block');a.isConnected=false;observer();assert.equal(host().props.display,'none');
 console.log('PASS: off by default before host state; right/top; 3s idle then 240ms fade; mouse reappearance/reset; no invisible click capture; toggle closes owned PiP; stale updates ignored; disabled video and removal.');
})().catch(err=>{console.error(err);process.exitCode=1});

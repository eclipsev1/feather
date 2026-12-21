const $=id=>document.getElementById(id);
const body=document.body;
const model={state:'listening',lightning:false,level:0,action:''};
const reduced=()=>matchMedia('(prefers-reduced-motion: reduce)').matches;
const native=location.hash==='#overlay'||new URLSearchParams(location.search).has('overlay');
if(!native)body.classList.add('preview');
const orb=$('orb'),widget=$('widget'),pill=$('pill'),statusLabel=$('status'),field=$('prompt');
const stopButton=$('stop');
function emit(name,detail={}){
  window.dispatchEvent(new CustomEvent('feather:'+name,{detail}));
}
// Precompute continuous light with subpixel coverage. No stepped radial stops.
// A fixed, high-frequency threshold avoids both contour bands and temporal noise.
function cornerLight(){
  const surface=document.createElement('canvas');
  const w=surface.width=600,h=surface.height=480;
  const ctx=surface.getContext('2d');
  const img=ctx.createImageData(w,h),pixels=img.data;
  let seed=863;
  const rand=()=>((seed=(Math.imul(seed,1664525)+1013904223)>>>0)/4294967296);
  for(let y=0;y<h;y++){
    for(let x=0;x<w;x++){
      const u=x/w,v=y/h,i=(y*w+x)*4;
      const edge=Math.exp(-6.8*(u*u+v*v)-1.65*u*v);
      const pool=Math.exp(-3.6*(u*u+v*v));
      const alpha=(47*edge+12*pool)*(1-u**4)*(1-v**4);
      const dust=(rand()+rand()-1)*3.7*Math.min(1,alpha*.3);
      pixels[i]=Math.round(92+163*u); pixels[i+1]=Math.round(212-72*u+26*edge); pixels[i+2]=Math.round(255-125*u+18*v);
      pixels[i+3]=Math.floor(alpha+dust+rand());
    }
  }
  ctx.putImageData(img,0,0);
  $('sun').style.setProperty('--light','url('+surface.toDataURL()+')');
  for(let k=0;k<4;k++)$('sun').append(document.createElement('i'));
}
cornerLight();

function play(target,frames,ms){
  target.getAnimations().filter(a=>!(a instanceof CSSTransition)).forEach(a=>a.cancel());
  if(!reduced()&&frames.length)target.animate(frames,{duration:ms,easing:'cubic-bezier(.23,.68,.24,1)'});
}
function currentLabel(){
  return model.action||(model.lightning&&model.state==='listening'?'Ultrafast':profiles[model.state][0]);
}
function setSpeedMode(enabled){
  const fast=Boolean(enabled);
  if(model.lightning===fast)return;
  model.lightning=fast;
  body.classList.toggle('gold',fast);
  statusLabel.textContent=currentLabel();
  layout();
  wakeMotion();
  play($('pulse'),fast?[{opacity:0,scale:.5},{opacity:.85,scale:1.1,offset:.34},{opacity:0,scale:1.65}]:[],780);
  play($('sun'),fast?[{opacity:0},{opacity:.98,offset:.46},{opacity:.67}]:[],1180);
  play(orb,fast?[{scale:1},{scale:.95,offset:.14},{scale:1.1,offset:.44},{scale:1}]:[],560);
  emit('speed',{enabled:fast});
}
// Receive one utterance at a time. Only finalized text is actionable.
function setTranscript(text,isFinal=true){
  if(!isFinal)return;
  const s=String(text??'').toLowerCase().replace(/[’']/g,'').replace(/[^a-z0-9]+/g,' ').trim();
  const slower=/\b(?:slow (?:it )?down|go slow(?:er)?|normal (?:mode|speed)|standard (?:mode|speed)|regular speed|(?:turn |switch )?(?:off|disable|stop|cancel|exit|end) (?:lightning|ultrafast|ultra fast)|(?:lightning|ultrafast|ultra fast)(?: mode)? off|back to normal|no more (?:lightning|ultrafast|ultra fast))\b/;
  const faster=/\b(?:go (?:even )?(?:faster|fastest|lightning|ultrafast|ultra fast|fast)|(?:do|make|run|work|move) (?:it |this )?(?:even )?faster|as fast as (?:you can|possible)|speed (?:it )?up|(?:lightning|ultrafast|ultra fast) (?:mode|on)|(?:enable|activate|turn on) (?:lightning|ultrafast|ultra fast)|fastest mode)\b|^(?:faster|fastest|lightning|ultrafast|ultra fast)(?: please)?$/;
  let choice;
  for(const part of s.split(/\b(?:then|actually|instead|but)\b/)){
    if(/\b(?:dont|never|do not|not)\b/.test(part))continue;
    if(slower.test(part))choice=false;
    else if(faster.test(part))choice=true;
  }
  if(choice!==undefined)setSpeedMode(choice);
  return choice;
}
function setAudioLevel(level){model.level=clamp(Number(level)||0);if(model.level>0.01)wakeMotion();}
const ruler=document.createElement('canvas').getContext('2d');
ruler.font='600 12.25px "Segoe UI Semibold","Segoe UI",system-ui,sans-serif';
let position={x:.5,y:.5},width=172;
function layout(){
  const room=Math.max(120,innerWidth-16);
  const label=currentLabel();
  const measured=Math.ceil(ruler.measureText(label).width)+104;
  width=Math.min(room,field.hidden?clamp(measured,162,396):clamp(112+ruler.measureText(field.value).width,220,396));
  pill.style.width=width+'px';
  const edge=width/2+4;
  widget.style.left=clamp(position.x*innerWidth,edge,innerWidth-edge)+'px';
  widget.style.top=clamp(position.y*innerHeight,26,innerHeight-26)+'px';
}
let settle;
function setState(value){
  const name=String(value).toLowerCase();
  const state=name==='working'?'acting':name;
  if(!Object.hasOwn(profiles,state))return false;
  clearTimeout(settle);
  if(state!=='acting')model.action='';
  const changed=state!==model.state;
  body.dataset.state=model.state=state;
  const resting=['paused','interrupted','idle','error'].includes(state);
  stopButton.classList.toggle('resume',resting);
  stopButton.setAttribute('aria-label',resting?'Resume listening':'Stop');
  statusLabel.textContent=currentLabel();
  if(resting){setAudioLevel(0);closeEntry()}
  layout();
  wakeMotion();
  if(changed){
    play(statusLabel,[{opacity:.28,transform:'translateY(2px)'},{opacity:1,transform:'translateY(0)'}],180);
    if(state==='interrupted')play(orb,[{scale:.92},{scale:1}],155);
    if(state==='success')play(orb,[{scale:1},{scale:1.10},{scale:1}],420);
    emit('state',{state});
  }
  return true;
}
function setAction(description){
  const next=String(description??'').trim();
  const changed=next!==model.action;
  model.action=next;
  setState('acting');
  if(changed&&next)play(statusLabel,[{opacity:.35,transform:'translateY(1.5px)'},{opacity:1,transform:'translateY(0)'}],170);
}
function interrupt(){
  closeEntry();
  setState('interrupted');
  setSpeedMode(false);
  settle=setTimeout(()=>setState('paused'),520);
  emit('interrupt');
}
function closeEntry(){
  field.hidden=true;field.value='';
  statusLabel.hidden=false;
  layout();
}
let openedAt=0;
function enter(){
  if(!field.hidden){closeEntry();return}
  if(stopButton.classList.contains('resume'))setState('listening');
  openedAt=performance.now();
  statusLabel.hidden=true;field.hidden=false;layout();field.focus({preventScroll:true});
}
field.oninput=layout;
field.onblur=()=>{if(performance.now()-openedAt<260){field.focus({preventScroll:true});return}closeEntry()};
field.onkeydown=e=>{
  if(e.key==='Enter'&&!e.isComposing){
    const text=field.value.trim();
    closeEntry();
    if(text){if(!native)setTranscript(text,true);emit('command',{text})}
  }
};
stopButton.onpointerdown=e=>e.preventDefault();
stopButton.onclick=()=>{
  if(stopButton.classList.contains('resume')){setState('listening');emit('resume')}
  else interrupt();
};
let drag,moved=false;
orb.onpointerdown=e=>{
  if(e.button!==0)return;
  moved=false;
  drag={x:e.clientX,y:e.clientY,cx:widget.offsetLeft,cy:widget.offsetTop};
  orb.setPointerCapture(e.pointerId);
};
orb.onpointermove=e=>{
  if(!drag)return;
  const x=e.clientX-drag.x,y=e.clientY-drag.y;
  if(Math.hypot(x,y)<4&&!moved)return;
  moved=true;
  position.x=clamp((drag.cx+x)/innerWidth);
  position.y=clamp((drag.cy+y)/innerHeight);
  layout();
};
orb.onlostpointercapture=()=>drag=null;
orb.onclick=e=>{if(!moved||!e.detail)enter();moved=false};
addEventListener('resize',layout);
addEventListener('keydown',e=>{
  if(e.key==='Escape'){if(field.hidden)interrupt();else closeEntry()}
});
const api=Object.freeze({setState,setAudioLevel,setSpeedMode,setTranscript,setAction,interrupt,getState:()=>({...model})});
window.Feather=api;
Object.assign(window,api);
setState('listening');
startMotion(body,model,reduced);

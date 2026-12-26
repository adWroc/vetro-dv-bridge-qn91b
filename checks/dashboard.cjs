'use strict';
const assert=require('assert'),vm=require('vm');
const html=require('../stage1-ui').renderPage({version:'0.2.0'});
assert(html.includes('1700 nits (65&quot; default)')&&html.includes('English')&&html.includes('Polski'));
assert(!html.includes('pq-bridge')&&!html.includes('Test LIVE B'));
for(const k of ['Live Status &amp; Coexistence','Module TOP 1 Configuration','URL Probe','id="reportCard"','id="reportOut"','Recent Logs','Stop &amp; Restore Stock'])assert(html.includes(k));
const values={lang:'en',transportMode:'layer0a-muse',targetNits:'1700',idleTimeoutSec:'15',enabled:'',probeUrl:'https://example.com/movie.mkv'};
const els={};
const localized=[];
function unescape(s){return s.replace(/&amp;/g,'&').replace(/&quot;/g,'"').replace(/&rarr;/g,'→');}
for(const m of html.matchAll(/<([a-z0-9]+)\b([^<>]*?)data-pl="([^"]*)"([^<>]*)>([^<>]*)<\/\1>/gi)){
 const id=/\bid="([^"]+)"/.exec(m[2]+m[4]);
 localized.push({id:id?id[1]:'',textContent:unescape(m[5]),getAttribute:()=>unescape(m[3])});
}
for(const m of html.matchAll(/id="([^"]+)"/g))els[m[1]]={id:m[1],value:values[m[1]]||'',checked:false,disabled:false,textContent:'',innerHTML:'',getAttribute(){return'';}};
for(const el of localized){if(el.id&&els[el.id]){Object.assign(els[el.id],el);} }
let status={ok:true,running:true,selectedMode:'none',canChangeTarget:true,auto:{state:'disabled',enabled:false,restoreVerified:true},dashboardConfig:{enabled:false,targetNits:1700,transportMode:'layer0a-muse',listenPort:47726,idleTimeoutSec:15,stripDvRpu:true,stripProfile7El:true}};
const calls=[];let interval,stored='';
const doc={getElementById:id=>{assert(els[id],id);return els[id];},querySelectorAll:()=>localized.map(el=>el.id&&els[el.id]?els[el.id]:el),documentElement:{},body:{appendChild(){}}};
async function fetch(url,opt){
  calls.push([url,opt]);let response=status;
  if(url.startsWith('dashboard-config')){
    const cfg=JSON.parse(opt.body).config;
    status={...status,selectedMode:cfg.enabled?(cfg.transportMode==='http-proxy'?'http':'auto'):'none',canChangeTarget:!cfg.enabled,dashboardConfig:{...status.dashboardConfig,...cfg},auto:{enabled:cfg.enabled,restoreVerified:!cfg.enabled,state:cfg.enabled?'converting':'disabled'}};
    response=status;
  }
  if(url.startsWith('dashboard-stop')){
    status={...status,selectedMode:'none',canChangeTarget:true,dashboardConfig:{...status.dashboardConfig,enabled:false},auto:{enabled:false,state:'disabled',restoreVerified:true}};
    response=status;
  }
  return {ok:true,json:async()=>JSON.parse(JSON.stringify(response))};
}
const ctx={document:doc,location:{search:'?token=test'},fetch,localStorage:{getItem:()=>stored,setItem:(k,v)=>{stored=v;}},navigator:{clipboard:{writeText:async()=>{}}},setInterval:fn=>{interval=fn;}};
vm.runInNewContext(html.match(/<script>([\s\S]*?)<\/script>/)[1],ctx);
const flush=()=>new Promise(r=>setImmediate(r));
(async()=>{
 await flush(); assert.equal(els.targetNits.value,'1700');assert.equal(els.transportMode.value,'layer0a-muse');assert(!els.enabled.disabled);
 els.lang.value='pl';els.lang.onchange();assert.equal(doc.documentElement.lang,'pl');assert.equal(stored,'pl');assert(localized.some(x=>x.textContent==='Raport'));assert(localized.some(x=>x.textContent==='1700 nitów (domyślnie dla 65" )'.replace('" )','")')));assert.equal(els.reportOut.textContent,'(brak raportu)');
 els.enabled.checked=true;els.enabled.onchange();await interval();await flush();assert(els.enabled.checked);
 await els.btnSave.onclick();assert.equal(status.selectedMode,'auto');assert.equal(JSON.parse(calls.find(x=>x[0].startsWith('dashboard-config'))[1].body).config.targetNits,1700);assert(els.targetNits.disabled);
 els.enabled.checked=false;els.enabled.onchange();await interval();await flush();assert(!els.enabled.checked&&!els.btnSave.disabled);
 await els.btnSave.onclick();assert.equal(status.selectedMode,'none');
 els.transportMode.value='http-proxy';els.transportMode.onchange();assert(!els.idleTimeoutSec.disabled);els.enabled.checked=true;els.enabled.onchange();await els.btnSave.onclick();assert.equal(status.selectedMode,'http');
 await els.btnStop.onclick();assert.equal(status.selectedMode,'none');
 await els.btnDiag.onclick();assert(!els.copyReport.disabled);assert(els.reportOut.textContent.includes('selectedMode'));
 const before=els.reportOut.textContent;els.lang.value='en';els.lang.onchange();assert.equal(els.reportOut.textContent,before);
 await els.btnProbe.onclick();assert.equal(els.reportOut.textContent,before);assert(els.probeOut.textContent.includes('selectedMode'));assert(calls.some(x=>x[0].startsWith('dashboard-http-probe')));
 assert(html.includes('id="probeOut"'));assert(html.includes('layer0a-universal'));assert(html.indexOf('Enter an HTTP/HTTPS')<html.indexOf('id="reportCard"'));
 els.transportMode.value='layer0a-universal';els.transportMode.onchange();assert(els.idleTimeoutSec.disabled);els.enabled.checked=true;els.enabled.onchange();await els.btnSave.onclick();assert.equal(status.dashboardConfig.transportMode,'layer0a-universal');await els.btnStop.onclick();await els.btnVerifyStock.onclick();assert(calls.some(x=>x[0].startsWith('stage3-verify')));
 assert(calls.every(x=>x[0].endsWith('?token=test')));
 console.log('PASS: upstream dashboard, bilingual selection, default 1700, live enable/disable, edit preservation during polling, proxy mode, diagnostics');
})().catch(e=>{console.error(e);process.exit(1);});

'use strict';
// UI adapted from Vetro Dolby Vision Bridge (MIT, see LICENSE).
var config=require('./config.js');
function renderPage(opts){
    var version=String((opts||{}).version||'0.2.0').replace(/[^a-zA-Z0-9.\-]/g,'');
    var targets=config.VALID_TARGET_NITS.map(function(n){
        var isDefault=n===config.DEFAULTS.targetNits;
        return '<option value="'+n+'"'+(isDefault?' selected data-pl="'+n+' nitów (domyślnie dla 65&quot;)"':' data-pl="'+n+' nitów"')+'>'+n+' nits'+(isDefault?' (65&quot; default)':'')+'</option>';
    }).join('');
    return `<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Dolby Vision Bridge v${version}</title>
<style>
:root{--bg:#0d1016;--card:#151a24;--bd:#252d3d;--fg:#e8edf5;--mut:#8d99ae;--ac:#4ea8de;--ok:#4ade80;--warn:#fbbf24;--err:#f87171}
*{box-sizing:border-box}body{margin:0;padding:18px;font:14px/1.45 system-ui,-apple-system,sans-serif;background:var(--bg);color:var(--fg);max-width:860px}
h1{margin:0 0 4px;font-size:20px}h2{margin:0 0 10px;font-size:15px;color:var(--ac)}.sub{color:var(--mut);margin:0 0 16px}
.card{background:var(--card);border:1px solid var(--bd);border-radius:10px;padding:14px 16px;margin-bottom:14px}
.row{display:flex;flex-wrap:wrap;gap:10px;align-items:center;margin:8px 0}
.grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(175px,1fr));gap:8px}
.kv{background:#10141d;border:1px solid var(--bd);border-radius:8px;padding:8px 10px}
.kv b{display:block;font-size:11px;color:var(--mut);text-transform:uppercase;letter-spacing:.04em}
.kv span{font-size:14px;font-weight:600}
label{display:flex;align-items:center;gap:8px;margin:6px 0}
input[type=text],input[type=number],select{background:#0e121a;color:var(--fg);border:1px solid var(--bd);border-radius:6px;padding:6px 9px;font:inherit}
input[type=text]{flex:1;min-width:220px}
button{background:#1d2636;color:var(--fg);border:1px solid var(--bd);border-radius:7px;padding:7px 12px;font:inherit;cursor:pointer}
button.pri{background:var(--ac);color:#091018;border-color:var(--ac);font-weight:600}
button:disabled{opacity:.5;cursor:default}
pre{background:#090c11;border:1px solid var(--bd);border-radius:8px;padding:10px;overflow:auto;max-height:220px;font:12px/1.4 ui-monospace,monospace;white-space:pre-wrap}
.pill{display:inline-block;padding:2px 8px;border-radius:99px;font-size:12px;font-weight:600;border:1px solid var(--bd)}
.ok{color:var(--ok);border-color:#22543d}.warn{color:var(--warn);border-color:#744210}.err{color:var(--err);border-color:#742a2a}
select{max-width:100%}label{flex-wrap:wrap;min-width:0}label select{min-width:0}pre{overflow-wrap:anywhere}input[type=text]{min-width:0}.row>*{max-width:100%}.kv{min-width:0;overflow-wrap:anywhere}.head{display:flex;justify-content:space-between;align-items:flex-start;gap:8px;flex-wrap:wrap}a{color:var(--ac)}@media(max-width:420px){body{padding:10px}.card{padding:12px}.grid{grid-template-columns:repeat(auto-fit,minmax(125px,1fr))}}
</style></head><body>
<div class="head"><h1>Dolby Vision Bridge <span class="pill">v${version}</span></h1><label><select id="lang" aria-label="Language / Język"><option value="en">English</option><option value="pl">Polski</option></select></label></div>
<p class="sub" data-pl="Most Dolby Vision działający na telewizorze QN91B (Tizen 6.5), w pamięci RAM. Moduł TOP 1 konwertuje RPU P8.1 i P7 MEL/FEL-BL na HDR10+ (SMPTE ST 2094-40), bez ponownego kodowania obrazu. Warstwa FEL nie jest rekonstruowana.">100% on-TV RAM-only bridge for QN91B (Tizen 6.5): Module TOP 1 converts DV P8.1 &amp; P7 MEL/FEL-BL RPU to native hardware HDR10+ (SMPTE ST 2094-40) with zero video re-encoding. FEL residual is not reconstructed.</p>
<div class="card"><h2 data-pl="Stan pracy i zgodność usług">Live Status &amp; Coexistence</h2><div class="grid" id="metrics"></div>
<div class="row" style="margin-top:10px"><span id="msg" class="sub" style="margin:0" role="status" data-pl="Wczytywanie…">Loading…</span></div></div>
<div class="card"><h2 data-pl="Konfiguracja modułu TOP 1 (DV RPU → HDR10+ ST 2094-40)">Module TOP 1 Configuration (DV RPU &rarr; HDR10+ ST 2094-40)</h2>
<label><input type="checkbox" id="enabled" disabled><span data-pl="Włącz konwersję Dolby Vision">Enable Dolby Vision bridge</span></label>
<div class="row"><label><span data-pl="Docelowa jasność szczytowa (nity)">Target Peak Nits</span><select id="targetNits" disabled>${targets}</select></label>
<label><span data-pl="Port proxy">Proxy Port</span><input type="number" id="listenPort" value="47726" readonly style="width:90px"></label>
<label><span data-pl="Wyłączenie proxy po bezczynności (s)">Idle Auto-Exit (s)</span><input type="number" id="idleTimeoutSec" min="5" max="120" value="15" disabled style="width:72px"></label></div>
<div class="row"><label><input type="checkbox" id="stripDvRpu" disabled><span data-pl="Usuń UNSPEC62 (DV RPU) po wstawieniu ST 2094-40">Strip UNSPEC62 (DV RPU) after ST 2094-40 injection</span></label>
<label><input type="checkbox" id="stripProfile7El" disabled><span data-pl="Usuń UNSPEC63 (warstwa EL profilu 7), pozostawiając BL">Strip UNSPEC63 (Profile 7 EL) for clean BL</span></label></div>
<div class="row"><label><span data-pl="Tryb przesyłania">Transport Mode</span><select id="transportMode" disabled>
<option value="http-proxy" data-pl="Stage 1: Proxy HTTP na żądanie :47726 (lokalne)">Stage 1: On-Demand HTTP Proxy :47726 (local only)</option>
<option value="layer0a-muse" data-pl="Stage 2: Systemowa konwersja DVDE QN91B (domyślnie)" selected>Stage 2: System-Wide Layer-0A (QN91B DVDE hook, default)</option>
<option value="layer0a-universal" data-pl="Stage 3: Uniwersalna konwersja DVDE (eksperymentalna)">Stage 3: Universal DVDE conversion (experimental)</option></select></label></div>
<div class="row"><label><span data-pl="Moduł TOP 2 (Profile 5 IPTPQc2)">Module TOP 2 (Profile 5 IPTPQc2)</span><select id="profile5Mode" disabled><option value="passthrough" data-pl="Bez konwersji (0 zapisów MMIO)">Passthrough (0 MMIO writes)</option></select></label></div>
<p class="sub" id="modeHint"></p>
<div class="row"><button class="pri" id="btnSave" disabled data-pl="Zapisz konfigurację">Save Config</button><button id="btnPreflight" disabled data-pl="Kontrola wstępna">Preflight</button><button id="btnSelfTest" disabled data-pl="Autotest">Self-Test</button><button id="btnVerifyStock" disabled data-pl="Sprawdź stan oryginalny">Verify Stock</button><button id="btnStop" disabled data-pl="Zatrzymaj i przywróć stan oryginalny">Stop &amp; Restore Stock</button></div></div>
<div class="card"><h2 data-pl="Analiza URL (MKV / MP4)">URL Probe (MKV / MP4)</h2><div class="row"><input type="text" id="probeUrl" aria-label="Stream URL / Adres URL strumienia" placeholder="http://192.168.1.x:port/movie.mkv"><button id="btnProbe" disabled data-pl="Analizuj DV">Probe DV</button></div><p class="sub" style="margin:8px 0 0" data-pl="Wpisz adres URL strumienia MKV lub MP4 (HTTP/HTTPS), aby sprawdzić profil DV i metadane RPU.">Enter an HTTP/HTTPS MKV or MP4 stream URL to inspect the DV profile and RPU metadata.</p><pre id="probeOut" data-pl="(brak wyniku analizy URL)">(no URL probe result)</pre></div>
<div class="card" id="reportCard"><h2 data-pl="Raport">Report</h2><pre id="reportOut" data-pl="(brak raportu)">(no report yet)</pre><div class="row"><button id="btnDiag" disabled data-pl="Diagnostyka">Diagnostics</button><button id="copyReport" disabled data-pl="Kopiuj raport">Copy Report</button></div></div>
<div class="card"><h2 data-pl="Architektura konwersji">Architecture Roadmap (Ready Seams)</h2><div class="grid">
<div class="kv"><b data-pl="Moduł TOP 1 (aktywny)">Module TOP 1 (Active)</b><span>P8.1 / P7 MEL &amp; FEL-BL &rarr; ST 2094-40</span></div>
<div class="kv"><b data-pl="Hook Stage 2 (QN91B)">Stage 2 Hook (QN91B)</b><span data-pl="Layer-0A DVDE · jeden bufor zastępczy · kontrola SHA-256">Layer-0A DVDE · single replacement buffer · SHA-256 gate</span></div>
<div class="kv"><b data-pl="Moduł TOP 2 (wyłączony)">Module TOP 2 (Disabled)</b><span data-pl="Profile 5 bez konwersji">Profile 5 passthrough</span></div></div></div>
<div class="card"><h2 data-pl="Ostatnie logi">Recent Logs</h2><pre id="logs"></pre></div>
<script>(${client.toString()})();</script></body></html>`;
}
function client(){
  function $(id){return document.getElementById(id);}
  var lang='en',s=null,busy=false,reading=false,dirty=false,epoch=0,report='',message=null,reportChanged=false,probeChanged=false;
  try{if(localStorage.getItem('dv-bridge-qn91b-language')==='pl')lang='pl';}catch(e){}
  function t(en,pl){return lang==='pl'?pl:en;}
  var localized=Array.prototype.slice.call(document.querySelectorAll('[data-pl]'));
  localized.forEach(function(el){el._en=el.textContent;});
  $('lang').value=lang;
  function setMsg(en,pl){message=[en,pl||en];$('msg').textContent=t(message[0],message[1]);}
  function showReport(d){report=typeof d==='string'?d:JSON.stringify(d,null,2);reportChanged=true;$('reportOut').textContent=report;controls();}
  function localize(){
    document.documentElement.lang=lang;
    localized.forEach(function(el){if((el.id==='reportOut'&&reportChanged)||(el.id==='probeOut'&&probeChanged)||(el.id==='msg'&&message))return;el.textContent=lang==='pl'?el.getAttribute('data-pl'):el._en;});
    if(message)$('msg').textContent=t(message[0],message[1]);
    if(s)renderMetrics();
    controls();
  }
  $('lang').onchange=function(){lang=$('lang').value==='pl'?'pl':'en';try{localStorage.setItem('dv-bridge-qn91b-language',lang);}catch(e){}localize();};
  function api(p,body,post){
    var o={cache:'no-store'};
    if(post||body!==undefined){o.method='POST';if(body!==undefined){o.headers={'Content-Type':'application/json'};o.body=JSON.stringify(body);}}
    return fetch(p+location.search,o).then(function(r){return r.json().then(function(d){if(!r.ok||(d.ok===false&&!['dashboard-status','status'].includes(p)))throw Error(d.error||('HTTP '+r.status));return d;});});
  }
  function safe(v){return String(v==null?'—':v).replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;').replace(/"/g,'&quot;');}
  function kv(k,v){return '<div class="kv"><b>'+safe(k)+'</b><span>'+safe(v)+'</span></div>';}
  function stateLabel(v){
    if(lang!=='pl'||typeof v!=='string')return v;
    var labels={active:'aktywny',activating:'uruchamianie',inactive:'nieaktywny',deactivating:'zatrzymywanie',failed:'błąd',unknown:'nieznany',
      disabled:'wyłączony',idle:'bezczynny',starting:'uruchamianie',stopping:'zatrzymywanie',stopped:'zatrzymany',running:'aktywny',
      completed:'zakończony',error:'błąd','waiting-decoder':'oczekiwanie na dekoder',allocating:'alokacja',observing:'obserwacja',sampling:'analiza próbek',converting:'konwersja',
      passthrough:'bez konwersji'};
    return Object.prototype.hasOwnProperty.call(labels,v)?labels[v]:v;
  }
  function pick(){return $('transportMode').value;}
  function modeHint(){
    $('modeHint').textContent=pick()==='layer0a-universal'?t('Stage 3 automatically finds the active DVDE decoder owner. Experimental; only one native mode can run.','Stage 3 automatycznie wykrywa aktywny proces dekodera DVDE. Tryb eksperymentalny; działa tylko jeden tryb natywny.'):pick()==='layer0a-muse'?t('Stage 2 uses the verified continuous single-buffer mode. RPU/EL stripping is required; HTTP settings apply only to Stage 1.','Stage 2 używa zweryfikowanej konwersji ciągłej z jednym buforem. Usuwanie RPU/EL jest wymagane; ustawienia HTTP dotyczą tylko Stage 1.'):t('Stage 1 uses the local proxy; Stage 2 must be stopped before switching.','Stage 1 korzysta z lokalnego proxy; przed zmianą trybu zatrzymaj Stage 2.');
  }
  function controls(){
    var idle=!!s&&s.canChangeTarget===true,active=!!s&&s.selectedMode!=='none',ready=!!s&&s.running&&!busy,isHttp=pick()==='http-proxy';
    $('enabled').disabled=!ready||(!idle&&!active);
    $('targetNits').disabled=!ready||!idle;
    $('transportMode').disabled=!ready||!idle;
    ['idleTimeoutSec','stripDvRpu','stripProfile7El'].forEach(function(id){$(id).disabled=!ready||!idle||!isHttp;});
    // Save never changes configuration while a session is still active, except explicit disable.
    $('btnSave').disabled=!ready||(!idle&&$('enabled').checked);
    $('btnStop').disabled=!ready;
    $('btnPreflight').disabled=!ready||!idle;
    $('btnSelfTest').disabled=!ready||!idle;
    $('btnVerifyStock').disabled=!ready||!idle;
    $('btnDiag').disabled=!ready;
    $('btnProbe').disabled=!ready||(!idle&&s.selectedMode!=='http');
    $('copyReport').disabled=busy||!report;
    modeHint();
  }
  function renderMetrics(){
    var a=s.auto||{},r=a.report||{},p=r.live||r.lastLiveReport||{},h=s.httpDetails||{},c=h.coexistence||{},ht=h.helperTelemetry||{};
    var isHttp=s.selectedMode==='http'||(s.selectedMode==='none'&&s.dashboardConfig.transportMode==='http-proxy');
    var stage=r.stage===3||(!a.enabled&&pick()==='layer0a-universal')?3:2;
    var state=a.state||'disabled',hook=r.observerAttached?t('Attached','Podłączony')+' (pid '+(r.pid||'?')+(r.process?' · '+r.process:'')+(r.decoderDevice?' · '+r.decoderDevice:'')+')':stateLabel(state);
    var seen=isHttp?(ht.framesSeen||'—'):(p.examined==null?'—':p.examined),writes=isHttp?(ht.framesInjectedHdr10Plus||0):(r.bufferRewrites||0);
    $('metrics').innerHTML=kv('Proxy',h.proxyListening?(':'+h.listenPort+' '+t('(local-only)','(tylko lokalnie)')):t('Stopped','Zatrzymany'))+
    kv(t('Helper Unit','Usługa pomocnicza'),stateLabel(isHttp?(h.helperUnitState||'—'):(a.unitState||'—')))+
    kv(t('Stage '+stage+' Hook','Hook Stage '+stage),hook)+kv(t('Last DV Profile','Ostatni profil DV'),isHttp?(ht.lastProfile||'—'):(p.lastProfile||'—'))+
    kv(t('Frames Seen (last episode)','Przetworzone bufory (ostatnia sesja)'),seen)+kv(t('Frames Rewritten (total)','Przepisane bufory (łącznie)'),writes)+
    kv(t('Timeouts / Cache Hits','Przekroczenia czasu / trafienia cache'),isHttp?'—':((r.mailboxTimeouts||0)+' / '+(r.nativeCacheHits||0)))+
    kv(t('Profile 5 PQ / MMIO','Profile 5 PQ / MMIO'),stateLabel('passthrough')+' ('+(isHttp?(ht.mmioWrites||0):(r.mmioWrites||0))+')')+
    kv('Audio Bridge',stateLabel(c.audioBridge||'—'))+kv('Spatial / LLDV',stateLabel(c.spatialBridge||'—')+' / '+stateLabel(c.lldvBridge||'—'))+
    kv(t('Stock Restore','Przywrócenie stanu oryginalnego'),a.restoreVerified?t('Verified','Potwierdzone'):t('Not verified','Niepotwierdzone'));
    var logs=(h.logs||[]).slice();
    if(r.updatedUtc)logs.push(r.updatedUtc+' Stage '+stage+': '+stateLabel(r.phase||state)+(r.reason?' ('+r.reason+')':'')+' · '+(r.bufferRewrites||0)+t(' rewrites',' przepisanych buforów'));
    if(r.lastExit)logs.push(t('Last exit: ','Ostatnie zakończenie: ')+r.lastExit);
    if(a.error)logs.push(a.error);
    $('logs').textContent=logs.join('\n')||t('(no logs yet)','(brak logów)');
  }
  function render(next,reset){
    var previous=s; s=next;
    var c=s.dashboardConfig;
    if(!c)throw Error(t('Missing configuration','Brak konfiguracji'));
    if(reset||!dirty||!previous||previous.selectedMode!==s.selectedMode||previous.canChangeTarget!==s.canChangeTarget){
      $('enabled').checked=!!c.enabled;
      $('targetNits').value=String(c.targetNits);
      $('listenPort').value=String(c.listenPort);
      $('idleTimeoutSec').value=String(c.idleTimeoutSec);
      $('stripDvRpu').checked=c.transportMode!=='http-proxy'||c.stripDvRpu!==false;
      $('stripProfile7El').checked=c.transportMode!=='http-proxy'||c.stripProfile7El!==false;
      $('transportMode').value=c.transportMode;
      dirty=false;
    }
    renderMetrics();controls();
    if(s.error||s.auto&&s.auto.error)setMsg('Error: '+(s.error||s.auto.error),'Błąd: '+(s.error||s.auto.error));
    else if(!message)setMsg('Ready.','Gotowe.');
  }
  async function load(reset){
    if(reading||busy)return;
    reading=true;var token=epoch;
    try{
      var d=await api('dashboard-status');
      if(d.selectedMode==='http'&&!busy&&token===epoch)try{d.httpDetails=await api('http-status');}catch(e){}
      if(!busy&&token===epoch)render(d,reset);
    }catch(e){if(!busy&&token===epoch){s=null;setMsg('Load error: '+e.message,'Błąd odczytu: '+e.message);controls();}}finally{reading=false;}
  }
  async function job(fn){
    if(busy)return;
    busy=true;epoch++;controls();setMsg('Working…','Przetwarzanie…');
    try{await fn();}catch(e){setMsg('Error: '+e.message,'Błąd: '+e.message);}finally{busy=false;controls();await load(true);}
  }
  ['enabled','targetNits','idleTimeoutSec','stripDvRpu','stripProfile7El','transportMode'].forEach(function(id){
    $(id).onchange=function(){
      dirty=true;
      if(id==='transportMode'){
        var c=s&&s.dashboardConfig||{};
        $('stripDvRpu').checked=pick()!=='http-proxy'||c.stripDvRpu!==false;
        $('stripProfile7El').checked=pick()!=='http-proxy'||c.stripProfile7El!==false;
      }
      controls();
    };
  });
  $('btnSave').onclick=function(){
    if($('btnSave').disabled)return;
    var c={enabled:$('enabled').checked,targetNits:Number($('targetNits').value),transportMode:pick(),idleTimeoutSec:Number($('idleTimeoutSec').value),stripDvRpu:$('stripDvRpu').checked,stripProfile7El:$('stripProfile7El').checked};
    return job(async function(){render(await api('dashboard-config',{config:c}),true);setMsg('Saved.','Zapisano.');});
  };
  $('btnStop').onclick=function(){return job(async function(){var d=await api('dashboard-stop',undefined,true);render(d,true);setMsg(d.auto&&d.auto.restoreVerified?'Stopped; stock restore verified.':'Stopped; stock verification not available.',d.auto&&d.auto.restoreVerified?'Zatrzymano; przywrócenie potwierdzone.':'Zatrzymano; brak potwierdzenia przywrócenia.');});};
  function diagnostic(kind){
    return job(async function(){
      var path=pick()==='http-proxy'?'dashboard-http-'+(kind==='selftest'?'self-test':kind):(pick()==='layer0a-universal'?'stage3-':'auto-')+kind;
      var d=await api(path,undefined,true);showReport(d);setMsg('Completed.','Zakończono.');
    });
  }
  $('btnPreflight').onclick=function(){return diagnostic('preflight');};
  $('btnSelfTest').onclick=function(){return diagnostic('selftest');};
  $('btnVerifyStock').onclick=function(){return job(async function(){showReport(await api(pick()==='layer0a-universal'?'stage3-verify':'auto-verify',undefined,true));setMsg('Stock verification completed.','Sprawdzanie stanu oryginalnego zakończone.');});};
  $('btnDiag').onclick=function(){return job(async function(){var d=await api('status');showReport(d);if(pick()==='http-proxy'&&(s.canChangeTarget||s.selectedMode==='http')){d.httpDiagnostics=await api('dashboard-http-diagnostics/report',undefined,true);}showReport(d);setMsg('Diagnostics ready.','Raport gotowy.');});};
  $('btnProbe').onclick=function(){var u=$('probeUrl').value.trim();if(!u)return;return job(async function(){var d=await api('dashboard-http-probe',{url:u});probeChanged=true;$('probeOut').textContent=JSON.stringify(d,null,2);setMsg('Probe completed.','Sprawdzanie zakończone.');});};
  $('copyReport').onclick=async function(){try{
      if(navigator.clipboard&&navigator.clipboard.writeText)await navigator.clipboard.writeText(report);
      else{var x=document.createElement('textarea');x.value=report;document.body.appendChild(x);x.select();var ok=document.execCommand('copy');x.remove();if(!ok)throw Error('Clipboard unavailable');}
      setMsg('Report copied.','Skopiowano raport.');
    }catch(e){setMsg('Could not copy. Select the report manually.','Nie udało się skopiować. Zaznacz raport ręcznie.');}};
  localize();load(true);setInterval(function(){load(false);},2000);
}
module.exports={renderPage:renderPage};

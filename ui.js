'use strict';

function escHtml(s) {
    return String(s || '')
        .replace(/&/g, '&amp;')
        .replace(/</g, '&lt;')
        .replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;');
}

function renderPage(opts) {
    opts = opts || {};
    var ver = escHtml(opts.version || '0.1.0-beta.2');
    return '<!doctype html>\n' +
        '<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">\n' +
        '<title>Dolby Vision Bridge v' + ver + '</title>\n' +
        '<style>\n' +
        ':root{--bg:#0d1016;--card:#151a24;--bd:#252d3d;--fg:#e8edf5;--mut:#8d99ae;--ac:#4ea8de;--ok:#4ade80;--warn:#fbbf24;--err:#f87171}\n' +
        '*{box-sizing:border-box}body{margin:0;padding:18px;font:14px/1.45 system-ui,-apple-system,sans-serif;background:var(--bg);color:var(--fg);max-width:860px}\n' +
        'h1{margin:0 0 4px;font-size:20px}h2{margin:0 0 10px;font-size:15px;color:var(--ac)}.sub{color:var(--mut);margin:0 0 16px}\n' +
        '.card{background:var(--card);border:1px solid var(--bd);border-radius:10px;padding:14px 16px;margin-bottom:14px}\n' +
        '.row{display:flex;flex-wrap:wrap;gap:10px;align-items:center;margin:8px 0}\n' +
        '.grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(175px,1fr));gap:8px}\n' +
        '.kv{background:#10141d;border:1px solid var(--bd);border-radius:8px;padding:8px 10px}\n' +
        '.kv b{display:block;font-size:11px;color:var(--mut);text-transform:uppercase;letter-spacing:.04em}\n' +
        '.kv span{font-size:14px;font-weight:600}\n' +
        'label{display:flex;align-items:center;gap:8px;margin:6px 0}\n' +
        'input[type=text],input[type=number],select{background:#0e121a;color:var(--fg);border:1px solid var(--bd);border-radius:6px;padding:6px 9px;font:inherit}\n' +
        'input[type=text]{flex:1;min-width:220px}\n' +
        'button{background:#1d2636;color:var(--fg);border:1px solid var(--bd);border-radius:7px;padding:7px 12px;font:inherit;cursor:pointer}\n' +
        'button.pri{background:var(--ac);color:#091018;border-color:var(--ac);font-weight:600}\n' +
        'button:disabled{opacity:.5;cursor:default}\n' +
        'pre{background:#090c11;border:1px solid var(--bd);border-radius:8px;padding:10px;overflow:auto;max-height:220px;font:12px/1.4 ui-monospace,monospace;white-space:pre-wrap}\n' +
        '.pill{display:inline-block;padding:2px 8px;border-radius:99px;font-size:12px;font-weight:600;border:1px solid var(--bd)}\n' +
        '.ok{color:var(--ok);border-color:#22543d}.warn{color:var(--warn);border-color:#744210}.err{color:var(--err);border-color:#742a2a}\n' +
        '</style></head><body>\n' +
        '<h1>Dolby Vision Bridge <span class="pill">v' + ver + '</span></h1>\n' +
        '<p class="sub">100% on-TV RAM-only bridge: Module TOP 1 converts DV P8.1 &amp; P7 MEL/FEL-BL RPU to native hardware HDR10+ (SMPTE ST 2094-40) with zero video re-encoding; opt-in Module TOP 2 corrects Profile 5 IPTPQc2 via SPS VUI + DE_XVYCC Q3.13 + WCR_MAIN 17&sup3; with 1:1 RAM restore.</p>\n' +
        '<div class="card"><h2>Live Status &amp; Coexistence</h2><div class="grid" id="metrics"></div>\n' +
        '<div class="row" style="margin-top:10px"><span id="msg" class="sub" style="margin:0">Loading...</span></div></div>\n' +
        '<div class="card"><h2>Module TOP 1 Configuration (DV RPU &rarr; HDR10+ ST 2094-40)</h2>\n' +
        '<label><input type="checkbox" id="enabled"> Enable on-demand local DV remux proxy</label>\n' +
        '<div class="row"><label>Target Peak Nits <select id="targetNits"><option value="400">400 nits (classic HDR10+)</option><option value="600">600 nits</option><option value="1000">1000 nits (S90C QD-OLED)</option><option value="1300">1300 nits (S90C peak)</option></select></label>\n' +
        '<label>Proxy Port <input type="number" id="listenPort" min="1024" max="65534" style="width:90px"></label>\n' +
        '<label>Idle Auto-Exit (s) <input type="number" id="idleTimeoutSec" min="5" max="120" style="width:72px"></label></div>\n' +
        '<div class="row"><label><input type="checkbox" id="stripDvRpu"> Strip UNSPEC62 (DV RPU) after ST 2094-40 injection</label>\n' +
        '<label><input type="checkbox" id="stripProfile7El"> Strip UNSPEC63 (Profile 7 EL) for clean BL</label></div>\n' +
        '<div class="row"><label>Transport Mode <select id="transportMode">' +
        '<option value="http-proxy">Stage 1: On-Demand HTTP Proxy :47626 (default — 0 muse-server patches, 0 MB idle)</option>' +
        '<option value="layer0a-muse">Stage 2: System-Wide Layer-0A (muse-server DVDE hook for Nuvio/Plex/Jellyfin/USB/DLNA + :47626 fallback)</option>' +
        '</select></label></div>\n' +
        '<div class="row"><label>Module TOP 2 (Profile 5 IPTPQc2) <select id="profile5Mode">' +
        '<option value="passthrough">Passthrough (default — 0 MMIO writes)</option>' +
        '<option value="pq-bridge">PQ Bridge Opt-In (SPS VUI 9/16/9 + DE_XVYCC Q3.13 + WCR_MAIN 17&sup3; + ExecStopPost 1:1 restore)</option>' +
        '</select></label></div>\n' +
        '<div class="row"><button class="pri" id="btnSave">Save Config</button><button id="btnPreflight">Preflight</button><button id="btnSelfTest">Self-Test</button><button id="btnVerifyStock">Verify Stock</button><button id="btnStop">Stop &amp; Restore Stock</button><button id="btnDiag">Diagnostics</button></div></div>\n' +
        '<div class="card"><h2>URL Probe (MKV / MP4)</h2><div class="row"><input type="text" id="probeUrl" placeholder="http://192.168.1.x:port/movie.mkv"><button id="btnProbe">Probe DV</button></div><pre id="probeOut">(enter an HTTP/HTTPS MKV or MP4 stream URL to inspect DV profile &amp; RPU metadata)</pre></div>\n' +
        '<div class="card"><h2>Architecture Roadmap (Ready Seams)</h2><div class="grid">\n' +
        '<div class="kv"><b>Module TOP 1 (Active)</b><span>P8.1 / P7 MEL &amp; FEL-BL &rarr; ST 2094-40</span></div>\n' +
        '<div class="kv"><b>Stage 2 Hook (Ready)</b><span>Layer-0A libOMX.SDP.DVDE.Decoder.so (0% audio-bridge collision)</span></div>\n' +
        '<div class="kv"><b>Module TOP 2 (Opt-In)</b><span>Profile 5 IPTPQc2 DE_XVYCC Q3.13 + WCR_MAIN 17&sup3;</span></div>\n' +
        '</div></div>\n' +
        '<div class="card"><h2>Recent Logs</h2><pre id="logs"></pre></div>\n' +
        '<script>\n' +
        '(function(){\n' +
        'function $(id){return document.getElementById(id);}\n' +
        'function api(p,opt){return fetch(p,opt||{}).then(function(r){return r.json();});}\n' +
        'function setMsg(t){$("msg").textContent=t;}\n' +
        'function kv(k,v){return "<div class=\\"kv\\"><b>"+k+"</b><span>"+v+"</span></div>";}\n' +
        'function render(s){\n' +
        '  if(!s||!s.config)return;\n' +
        '  $("enabled").checked=!!s.config.enabled;\n' +
        '  $("targetNits").value=String(s.config.targetNits||1000);\n' +
        '  $("listenPort").value=String(s.config.listenPort||47626);\n' +
        '  $("idleTimeoutSec").value=String(s.config.idleTimeoutSec||15);\n' +
        '  $("stripDvRpu").checked=s.config.stripDvRpu!==false;\n' +
        '  $("stripProfile7El").checked=s.config.stripProfile7El!==false;\n' +
        '  $("transportMode").value=String(s.config.transportMode||"http-proxy");\n' +
        '  $("profile5Mode").value=String(s.config.profile5Mode||"passthrough");\n' +
        '  var c=s.coexistence||{};\n' +
        '  var ht=s.helperTelemetry||{};\n' +
        '  var s2=ht.stage2Telemetry||{};\n' +
        '  var lastProf=ht.lastProfile||s2.lastProfile||"none";\n' +
        '  var hookLbl=ht.stage2HookActive?("Attached (pid "+(s2.musePid||"?")+")"):(s.config.transportMode==="layer0a-muse"?"Standby/Waiting":"HTTP Proxy Only");\n' +
        '  var fSeen=s2.framesSeen||0;\n' +
        '  var fRew=s2.framesDvRewritten||ht.framesInjectedHdr10Plus||0;\n' +
        '  $("metrics").innerHTML=\n' +
        '    kv("Proxy",s.proxyListening?(":"+s.listenPort+" (local-only)"):"Stopped")+\n' +
        '    kv("Helper Unit",s.helperUnitState||"inactive")+\n' +
        '    kv("Stage 2 Hook",hookLbl)+\n' +
        '    kv("Last DV Profile",lastProf)+\n' +
        '    kv("Frames (Seen / Rewritten)",fSeen+" / "+fRew)+\n' +
        '    kv("Profile 5 PQ / MMIO",(ht.module2P5Status||s.config.profile5Mode||"passthrough")+" ("+(ht.mmioWrites||0)+")")+\n' +
        '    kv("Audio Bridge",c.audioBridge||"inactive")+\n' +
        '    kv("Spatial / LLDV",(c.spatialBridge||"inactive")+" / "+(c.lldvBridge||"inactive"));\n' +
        '  $("logs").textContent=(s.logs||[]).join("\\n")||"(no logs yet)";\n' +
        '  var p5Warn=(lastProf==="dv-p5-iptpqc2"&&s.config.profile5Mode==="passthrough")?"WARN: Profile 5 detected in passthrough (purple/green) — switch Module TOP 2 to PQ Bridge Opt-In and Save Config!":null;\n' +
        '  setMsg(s.lastError?("Error: "+s.lastError):(p5Warn||("Endpoint: "+(s.endpointUrl||""))));\n' +
        '}\n' +
        'function load(){api("status").then(render).catch(function(e){setMsg("Load error: "+e);});}\n' +
        '$("btnSave").onclick=function(){\n' +
        '  setMsg("Saving...");\n' +
        '  api("config",{method:"POST",headers:{"Content-Type":"application/json"},body:JSON.stringify({\n' +
        '    enabled:$("enabled").checked,\n' +
        '    targetNits:parseInt($("targetNits").value,10),\n' +
        '    listenPort:parseInt($("listenPort").value,10),\n' +
        '    idleTimeoutSec:parseInt($("idleTimeoutSec").value,10),\n' +
        '    stripDvRpu:$("stripDvRpu").checked,\n' +
        '    stripProfile7El:$("stripProfile7El").checked,\n' +
        '    transportMode:$("transportMode").value,\n' +
        '    profile5Mode:$("profile5Mode").value\n' +
        '  })}).then(function(r){render(r);setMsg("Saved.");}).catch(function(e){setMsg("Save failed: "+e);});\n' +
        '};\n' +
        '$("btnPreflight").onclick=function(){setMsg("Running preflight...");api("preflight",{method:"POST"}).then(function(r){render(r.status);$("probeOut").textContent=JSON.stringify(r.preflight,null,2);setMsg("Preflight done.");});};\n' +
        '$("btnSelfTest").onclick=function(){setMsg("Running self-test...");api("self-test",{method:"POST"}).then(function(r){render(r.status);$("probeOut").textContent=JSON.stringify(r.selfTest,null,2);setMsg(r.ok?"Self-test PASS":"Self-test FAIL");});};\n' +
        '$("btnVerifyStock").onclick=function(){setMsg("Verifying 1:1 r-xp stock SHA-256...");api("verify-stock",{method:"POST"}).then(function(r){render(r.status);$("probeOut").textContent=JSON.stringify(r.verifyStock,null,2);setMsg(r.ok?"Stock r-xp 1:1 PASS":"Modified/mismatch");});};\n' +
        '$("btnStop").onclick=function(){setMsg("Stopping helper...");api("stop",{method:"POST"}).then(function(r){render(r.status);setMsg("Helper stopped & /tmp cleaned.");});};\n' +
        '$("btnDiag").onclick=function(){setMsg("Collecting read-only diagnostics...");api("diagnostics/report",{method:"POST"}).then(function(r){$("probeOut").textContent=r.report||JSON.stringify(r);setMsg("Diagnostics ready ("+(r.bytes||0)+" B).");});};\n' +
        '$("btnProbe").onclick=function(){var u=$("probeUrl").value.trim();if(!u)return;setMsg("Probing...");api("probe",{method:"POST",headers:{"Content-Type":"application/json"},body:JSON.stringify({url:u})}).then(function(r){$("probeOut").textContent=JSON.stringify(r.probe||r,null,2);setMsg(r.ok?"Probe OK":"Probe error");});};\n' +
        'load();\n' +
        '})();\n' +
        '</script></body></html>\n';
}

module.exports = {
    renderPage: renderPage
};

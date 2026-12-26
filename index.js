'use strict';
var autoFactory=require('./auto-manager.js').create;
var stage1Factory=require('./stage1-index.js'),configLib=require('./config.js');
var stage1Ui=require('./stage1-ui.js');
var VERSION='0.2.0';
function json(res,code,body){
    if(res.writableEnded||res.finished)return;
    res.writeHead(code,{'Content-Type':'application/json; charset=utf-8','Cache-Control':'no-store'});res.end(JSON.stringify(body));
}
function html(res,body){res.writeHead(200,{'Content-Type':'text/html; charset=utf-8','Cache-Control':'no-store'});res.end(body);}
function readSetting(req,key,validator,message,maxBytes){
    return new Promise(function(resolve,reject){
        var chunks=[],size=0,done=false;
        req.on('data',function(chunk){if(done)return;var b=Buffer.from(chunk);size+=b.length;if(size>(maxBytes||1024)){done=true;reject(Error('Zbyt duże żądanie'));return;}chunks.push(b);});
        req.on('end',function(){if(done)return;done=true;try{var d=JSON.parse(Buffer.concat(chunks).toString('utf8'));if(!d||!validator(d[key]))throw Error(message);resolve(d[key]);}catch(e){reject(e);}});
        req.on('error',function(e){if(!done){done=true;reject(e);}});req.on('aborted',function(){if(!done){done=true;reject(Error('Żądanie przerwane'));}});
    });
}
function page(){return stage1Ui.renderPage({version:VERSION});}
module.exports=function(ctx,factories){
    ctx=ctx||{};factories=factories||{};var raw={};
    try{raw=ctx.config&&ctx.config.get()||{};}catch(e){}
    var previousAuto=raw.autoEnabled===true,wanted=false,cfg=configLib.normalize(Object.assign({},raw.httpConfig,{enabled:false}));
    // Older native installations used 1000 independently of HTTP settings. Do not silently
    // change the active user's picture on migration.
    var target=configLib.validTargetNits(raw.targetNits)?raw.targetNits:(previousAuto?1000:(configLib.validTargetNits(cfg.targetNits)?cfg.targetNits:configLib.DEFAULTS.targetNits));
    // Correct the accidentally shipped 0.1.2 default on upgrade. Other saved choices stay intact.
    if(raw.felModeRevision==="0.1.2"&&raw.targetNits===1600)target=configLib.DEFAULTS.targetNits;
    cfg.targetNits=target;
    var felMode="live-buffer";
    var dashboardTransport=["http-proxy","layer0a-muse","layer0a-universal"].includes(raw.dashboardTransport)?raw.dashboardTransport:"layer0a-muse";
    var running=false,mode='unknown',httpStarted=false,lastError=null,queue=Promise.resolve();
    function persist(){if(ctx.config&&typeof ctx.config.set==='function')ctx.config.set({autoEnabled:wanted,targetNits:target,felMode:felMode,felModeRevision:VERSION,dashboardTransport:dashboardTransport,httpConfig:Object.assign({},cfg,{enabled:false,targetNits:target})});}
    var s1ctx=Object.assign({},ctx,{config:{get:function(){return Object.assign({},cfg);},set:function(v){cfg=configLib.normalize(Object.assign({},v,{targetNits:target}));persist();}}});
    var s1=(factories.stage1||stage1Factory)(s1ctx),auto=(factories.auto||autoFactory)({execute:ctx.execute&&ctx.execute.bind(ctx)});
    function serial(fn){var next=queue.then(fn,fn);queue=next.catch(function(){});return next;}
    function canChangeTarget(){return running&&!wanted&&!auto.status().enabled&&!httpStarted&&mode==='none';}
    function getStatus(){return {ok:!lastError,version:VERSION,running:running,autoEnabled:wanted||auto.status().enabled,selectedMode:mode,error:lastError,targetNits:target,allowedTargets:configLib.VALID_TARGET_NITS,canChangeTarget:canChangeTarget(),felMode:felMode,allowedFelModes:configLib.VALID_FEL_MODES,canChangeFelMode:false,auto:auto.status(),http:s1.status()};}
    async function enable(){
        if(mode==="auto"||wanted||auto.status().enabled)throw Error("Stop & Restore Stock before changing native mode.");
        if(mode==="unknown"){await auto.stop();mode="none";}
        if(!running)throw Error('Wtyczka zatrzymana');
        if(httpStarted){await s1.stop();httpStarted=false;}
        mode='auto';lastError=null;
        try{await auto.start(target,'live-buffer',dashboardTransport==='layer0a-universal'?'layer0a-universal':'layer0a-muse');wanted=false;persist();}
        catch(e){wanted=false;persist();lastError=String(e.message||e);throw e;}
        return getStatus();
    }
    async function disable(){
        wanted=false;persist();lastError=null;
        // Do not change HTTP state if it is already the selected transport.
        if(mode==='http')return getStatus();
        try{await auto.stop();mode='none';}
        catch(e){mode='unknown';lastError=String(e.message||e);throw e;}
        return getStatus();
    }
    async function setTarget(nits){
        if(!canChangeTarget())throw Error('Zatrzymaj materiał i wyłącz Stage 1 oraz Stage 2 przed zmianą jasności.');
        await auto.confirmIdle();
        if(!ctx.config||typeof ctx.config.set!=='function')throw Error('Brak zapisu konfiguracji Vetro');
        var old=target;
        target=nits;cfg.targetNits=nits;
        try{persist();}catch(e){target=old;cfg.targetNits=old;throw e;}
        return getStatus();
    }
    async function diagnostic(kind,transport){
        if(!canChangeTarget())throw Error('Zatrzymaj materiał i wyłącz oba tryby przed diagnostyką.');
        return auto.diagnostic(kind,target,transport||"layer0a-muse");
    }
    async function stopHttp(){
        if(mode==='auto'||mode==='unknown'||wanted||auto.status().enabled)throw Error('Najpierw wyłącz Stage 2.');
        await s1.stop();httpStarted=false;
        mode='none';return getStatus();
    }
    async function startHttp(){
        if(wanted||auto.status().enabled||mode==='auto')throw Error('Najpierw wyłącz automatyczną konwersję.');
        if(mode==='unknown'){await auto.stop();mode='none';}
        if(!httpStarted){await s1.start();httpStarted=true;}
        mode='http';
    }
    function dashboardStatus(){
        var s=getStatus(),a=s.auto||{};
        var transport=mode==='http'?'http-proxy':mode==='auto'?(dashboardTransport==='layer0a-universal'?'layer0a-universal':'layer0a-muse'):dashboardTransport;
        s.dashboardConfig={enabled:mode==='http'?cfg.enabled===true:a.enabled===true,
            targetNits:target,transportMode:transport,listenPort:cfg.listenPort,idleTimeoutSec:cfg.idleTimeoutSec,
            stripDvRpu:cfg.stripDvRpu,stripProfile7El:cfg.stripProfile7El,profile5Mode:'passthrough'};
        s.httpDetails=typeof s1.dashboardStatus==='function'?s1.dashboardStatus():null;
        return s;
    }
    function dashboardValid(v){
        return !!v&&typeof v==='object'&&typeof v.enabled==='boolean'&&configLib.validTargetNits(v.targetNits)&&
            ['http-proxy','layer0a-muse','layer0a-universal'].includes(v.transportMode)&&Number.isInteger(v.idleTimeoutSec)&&
            v.idleTimeoutSec>=5&&v.idleTimeoutSec<=120&&typeof v.stripDvRpu==='boolean'&&typeof v.stripProfile7El==='boolean';
    }
    async function dashboardStop(){
        if(mode==='http'||httpStarted){await stopHttp();cfg.enabled=false;}
        return disable();
    }
    async function dashboardSave(c){
        // Never change a live target or transport. Saving a disabled config
        // explicitly stops first. All operations share the existing queue.
        if(!canChangeTarget()){
            if(c.enabled)throw Error('Stop & Restore Stock before changing an active configuration.');
            await dashboardStop();
        }
        if(!canChangeTarget())throw Error('Stop & Restore Stock before saving.');
        await auto.confirmIdle();
        if(!ctx.config||typeof ctx.config.set!=='function')throw Error('Configuration storage unavailable');
        var prev={target:target,cfg:cfg,felMode:felMode,dashboardTransport:dashboardTransport};
        target=c.targetNits;dashboardTransport=c.transportMode;
        cfg=configLib.normalize(Object.assign({},cfg,{enabled:false,targetNits:target},c.transportMode==='http-proxy'?{idleTimeoutSec:c.idleTimeoutSec,stripDvRpu:c.stripDvRpu,stripProfile7El:c.stripProfile7El}:{}));
        try{persist();}catch(e){target=prev.target;cfg=prev.cfg;felMode=prev.felMode;dashboardTransport=prev.dashboardTransport;throw e;}
        if(c.enabled){
            if(c.transportMode!=='http-proxy')await enable();
            else{
                cfg.enabled=true;
                try{
                    await startHttp();
                    if(s1.status().state!=='running')throw Error(s1.status().summary||'HTTP proxy did not start');
                }catch(e){
                    cfg.enabled=false;
                    try{await stopHttp();}catch(stopError){mode='unknown';lastError=String(stopError.message||stopError);throw stopError;}
                    lastError=String(e.message||e);throw e;
                }
            }
        }
        return dashboardStatus();
    }
    function forward(req,res,p){
        // Wait for the HTTP handler's actual response, so a config update
        // cannot race a native enable or plugin shutdown.
        return new Promise(function(resolve,reject){
            var end=res.end,done=false;
            res.end=function(){try{return end.apply(res,arguments);}finally{if(!done){done=true;resolve();}}};
            try{if(!s1.route(req,res,p))json(res,404,{ok:false,error:'Nieznana operacja'});}catch(e){reject(e);}
        });
    }
    return {
        start:function(){
            running=true;
            return serial(async function(){
                // Production live mode never autostarts on plugin reload or migration.
                try{await auto.stop();mode='none';}
                catch(e){mode='unknown';lastError=String(e.message||e);}
            });
        },
        stop:function(){
            running=false;
            return serial(async function(){
                // Preserve preference on normal Vetro unload; service is detached.
                if(httpStarted){await s1.stop();httpStarted=false;}
                try{await auto.stop();mode='none';}
                catch(e){mode='unknown';lastError=String(e.message||e);throw e;}
            });
        },
        status:function(){var a=auto.status();return {state:!running?'stopped':lastError||a.error?'error':a.enabled?'running':mode==='http'?s1.status().state:'idle',summary:!running?'Stopped':lastError||a.error||('QN91B · '+(mode==='http'?s1.status().summary:a.state))};},
        route:function(req,res,subPath){
            var clean=String(subPath||'').split('?')[0].replace(/^\/+/, '').replace(/^api\//,'');
            var method=String(req.method||'GET').toUpperCase();
            if(method==='GET'&&['','ui','index.html','stage2','stage1','stage3'].includes(clean)){html(res,page());return true;}
            if(method==='GET'&&clean==='dashboard-status'){json(res,200,dashboardStatus());return true;}
            if(method==='GET'&&['status','auto-status'].includes(clean)){json(res,200,getStatus());return true;}
            if(!running){json(res,409,{ok:false,error:'Wtyczka zatrzymana'});return true;}
            var fn=null,p=clean.slice(5);
            if(method==='POST'&&clean==='dashboard-config'){
                var dashboardBody=readSetting(req,'config',dashboardValid,'Invalid configuration');dashboardBody.catch(function(){});
                fn=async function(){json(res,200,await dashboardSave(await dashboardBody));};
            }
            else if(method==='POST'&&clean==='dashboard-stop')fn=async function(){await dashboardStop();json(res,200,dashboardStatus());};
            else if(method==='POST'&&['dashboard-http-preflight','dashboard-http-self-test','dashboard-http-probe','dashboard-http-diagnostics/report'].includes(clean)){
                var probeBody=clean==='dashboard-http-probe'?readSetting(req,'url',function(u){return typeof u==='string'&&u.length>0&&u.length<=30000;},'Invalid URL',32768):null;
                if(probeBody)probeBody.catch(function(){});
                fn=async function(){
                    if(wanted||auto.status().enabled||mode==='auto'||mode==='unknown')throw Error('Stop & Restore Stock before using HTTP diagnostics.');
                    if(mode==='none')await auto.confirmIdle();
                    var input=req;
                    if(probeBody){input=require('stream').Readable.from([Buffer.from(JSON.stringify({url:await probeBody}))]);input.method='POST';}
                    await forward(input,res,clean.slice('dashboard-http-'.length));
                };
            }
            else if(method==='POST'&&clean==='auto-enable')fn=async function(){json(res,200,await enable());};
            else if(method==='POST'&&clean==='auto-disable')fn=async function(){json(res,200,await disable());};
            else if(method==='POST'&&clean==='target-config'){
                // Attach body listeners immediately, then serialize writes with lifecycle.
                var body=readSetting(req,"targetNits",configLib.validTargetNits,"Nieobsługiwana jasność");body.catch(function(){});
                fn=async function(){json(res,200,await setTarget(await body));};
            }
            else if(method==='POST'&&['auto-preflight','auto-selftest','auto-verify','stage3-preflight','stage3-selftest','stage3-verify'].includes(clean))
                fn=async function(){var universal=clean.startsWith('stage3-');json(res,200,await diagnostic(clean.slice(universal?7:5),universal?'layer0a-universal':'layer0a-muse'));};
            else if(method==='POST'&&clean==='http-stop')fn=async function(){json(res,200,await stopHttp());};
            else if(clean.indexOf('http-')===0&&
                (method==='GET'&&['status','diagnostics/report.txt'].includes(p)||method==='POST'&&['config','preflight','self-test','probe','stop','diagnostics/report'].includes(p))){
                fn=async function(){
                    if(method==='POST')await startHttp();
                    else if(wanted||mode==='auto'||auto.status().enabled)throw Error('Wyłącz automatyczną konwersję, aby użyć proxy.');
                    await forward(req,res,p);
                };
            }
            if(!fn)return false;
            serial(async function(){if(!running)throw Error('Wtyczka zatrzymana');await fn();}).catch(function(e){json(res,409,{ok:false,error:String(e.message||e)});});
            return true;
        }
    };
};

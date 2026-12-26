'use strict';
// Vetro lifecycle, not browser polling, owns the lease of the automatic helper.
var fs=require('fs'),path=require('path'),config=require('./config.js');
var VERSION='0.2.0',DIR='/tmp/vetro-dv-bridge-qn91b-auto090',UNIT='vetro-qn91b-auto090';
var DLL=DIR+'/dv-bridge.dll',DOTNET='/usr/bin/dotnet';
var FOREIGN=['vetro-dv-bridge','vetro-dv-bridge-qn91b-stage1','vetro-qn91b-session070','vetro-dv-bridge-qn91b-integrated-http'];
var RUNTIME=JSON.stringify({runtimeOptions:{tfm:'netcoreapp3.1',rollForward:'Major',framework:{name:'Microsoft.NETCore.App',version:'3.1.0'},configProperties:{'System.Globalization.Invariant':true,'System.GC.Concurrent':false,'System.GC.ConserveMemory':9,'System.Runtime.TieredCompilation':false,'System.Reflection.Metadata.MetadataUpdater.IsSupported':false,'System.Resources.UseSystemResourceKeys':true}}});
function quote(s){return "'"+String(s).replace(/'/g,"'\"'\"'")+"'";}
function parse(r){
    var lines=String(r&&r.stdout||'').trim().split(/\r?\n/),out={state:'unknown',status:null,restore:null,finishing:false};
    lines.forEach(function(line){
        if(line.indexOf('STATE=')===0)out.state=line.slice(6).trim();
        if(line==='FINISH=1')out.finishing=true;
        if(line.indexOf('STATUS=')===0)try{out.status=JSON.parse(line.slice(7));}catch(e){}
        if(line.indexOf('RESTORE=')===0)try{out.restore=JSON.parse(line.slice(8));}catch(e){}
    });
    if(!['active','activating','deactivating','inactive','failed','unknown'].includes(out.state))throw Error('Nieznany stan systemd');
    return out;
}
function inactive(s){return ['inactive','failed','unknown'].includes(s);}
function valid(d){return d&&d.version===VERSION;}
// Keep the service identity; ABI 20 uses one dynamically sized replacement buffer.
 // Previous restore may be accepted only as historical proof of detach, never
 // as authorization to adopt an older running helper as version 0.2.0.
function validRewrites(d){return Number.isSafeInteger(d.bufferRewrites)&&d.bufferRewrites>=0;}
function runtimeMatches(d,nits,felMode,transport){
    return felMode==='live-buffer'&&valid(d)&&d.transportMode===transport&&d.targetPeakNits===nits&&d.conversionMode==='live-buffer'&&d.liveEligible===true&&
        d.pageAbiVersion===20&&[0,1].includes(d.nativeMode)&&
        ['waiting-decoder','allocating','observing','sampling','converting'].includes(d.phase)&&
        validRewrites(d)&&d.live&&d.replacementSlots===1&&
        d.live.maxWrites===0&&d.live.substituteBuffer===true&&d.live.continuousSingleBuffer===true&&
        d.live.driverHashVerified===true&&d.live.driverSha256==='d239940267d094c2279479765be51c9eaa6ff2b72ed04b80b9fe5bbfa1eabdc6'&&d.live.dqHookActive===false;
}
function continuousTerminal(d,mode){
    return mode==='live-buffer'&&valid(d)&&d.pageAbiVersion===20&&d.conversionMode==='live-buffer'&&d.terminal===true&&d.live&&
        d.live.maxWrites===0&&d.live.substituteBuffer===true&&d.live.continuousSingleBuffer===true&&validRewrites(d);
}
// This validates the production helper, not an unused simulation library.
function validSelfTest(d,nits){
    return !!(d&&d.ok===true&&d.mode==='continuous-observer-offline'&&d.autoControllerVersion===VERSION&&d.unifiedHelper===true&&
        d.pageAbiVersion===20&&d.singleBufferEmitterVerified===true&&d.driverHashGateForSingleBuffer===true&&
        d.replacementSlots===1&&d.continuousMaxWrites===0&&d.mailboxMonitorVerified===true&&d.callerWindowPolicyVerified===true&&d.dynamicBufferEmitterVerified===true&&d.maxInputBytes===4194304&&
        d.monitorPeriodMs===200&&d.monitorWatchdogMs===2000&&d.nativeCacheRefresh===17&&d.liveDeadWorkerMisses===12&&
        d.observerSlotOffset===256&&d.storageBytes===8192&&d.libraryRwWrites===0&&d.mmioWrites===0&&
        d.profileAndCrcVerified===true&&d.l1RegressionVerified===true&&
        Number.isInteger(d.continuousBlobBytes)&&d.continuousBlobBytes>=128&&d.continuousBlobBytes<=2880&&d.continuousBlobBytes%2===0&&
        Number.isInteger(d.observerBytes)&&d.observerBytes>=d.continuousBlobBytes&&d.observerBytes<=3168&&
        Number.isInteger(d.bootstrapBytes)&&d.bootstrapBytes>=64&&d.bootstrapBytes<=256&&
        d.targetPeakNits===nits&&Array.isArray(d.targetsVerified)&&d.targetsVerified.includes(nits));
}
function restored(d){return !!(d&&(d.version===VERSION||d.version==='0.1.3'||d.version==='0.1.0'||d.version==='0.1.2'||d.version==='0.1.1'||d.version==='0.9.18'||d.version==='0.9.17'||d.version==='0.9.16'||d.version==='0.9.15-buffer'||d.version==='0.9.14'||d.version==='0.9.13'||d.version==='0.9.12'||d.version==='0.9.11'||d.version==='0.9.10'||d.version==='0.9.9'||d.version==='0.9.8-a'||d.version==='0.9.8-b'||d.version==='0.9.7'||d.version==='0.9.6'||d.version==='0.9.5'||d.version==='0.9.4'||d.version==='0.9.3'||d.version==='0.9.2'||d.version==='0.9.1'||d.version==='0.9.0')&&d.ok===true&&d.originalCallsiteRestored===true);}
function create(opts){
    opts=opts||{};var exec=opts.execute,pluginDir=opts.pluginDir||__dirname;
    var state='disabled',report=null,error=null,timer=null,busy=false,started=false,beatErrors=0;
    var enabled=false,ops=Promise.resolve(),lastRead=null,beatInterval=0,activeTarget=null,activeFelMode=null,activeTransport=null;
    var delay=opts.delay||function(ms){return new Promise(function(r){setTimeout(r,ms);});};
    var schedule=opts.schedule||function(fn,ms){return setInterval(fn,ms);};
    var unschedule=opts.unschedule||clearInterval;
    function serial(fn){var p=ops.then(fn,fn);ops=p.catch(function(){});return p;}
    async function checked(cmd,ms){
        if(typeof exec!=='function')throw Error('Vetro root exec niedostępny');
        var r=await exec(cmd,ms||6000);
        if(!r||r.timed_out||r.exit_code!==0){
            const out=String(r&&r.stdout||''),err=String(r&&r.stderr||'');
            let detail='';
            try{const lines=out.trim().split(/\r?\n/);const parsed=JSON.parse(lines[lines.length-1]);if(parsed.error)detail=String(parsed.error);}catch(e){}
            if(!detail)detail=[out,err].filter(Boolean).join(' | ')||'timeout';
            throw Error('Root command failed (exit '+(r&&r.exit_code!=null?r.exit_code:'?')+'): '+detail.slice(0,2000));
        }
        return r;
    }
    function stateCmd(heartbeat){
        return 'command -v systemctl >/dev/null || exit 1; s=$(systemctl is-active '+UNIT+'.service 2>/dev/null); printf "STATE=%s\\n" "$s"; '+
            (heartbeat?'case "$s" in active|activating) test ! -f '+DIR+'/finish && touch '+DIR+'/lease || true;; esac; ':'')+
            'if test -f '+DIR+'/finish; then echo FINISH=1; fi; if test -s '+DIR+'/auto-status.json; then printf STATUS=; cat '+DIR+'/auto-status.json; echo; fi; '+
            'if test -s '+DIR+'/auto-restore.json; then printf RESTORE=; cat '+DIR+'/auto-restore.json; echo; fi; true';
    }
    async function inspect(heartbeat){var r=parse(await checked(stateCmd(heartbeat)));lastRead=r;if(valid(r.status))report=r.status;return r;}
    function clearTimer(){if(timer!==null){unschedule(timer);timer=null;}beatInterval=0;}
    async function beat(){
        if(busy||!enabled)return;busy=true;
        try{
            var s=await inspect(true);beatErrors=0;
            if(continuousTerminal(s.status,activeFelMode)){
                clearTimer();enabled=false;
                state=s.status.originalCallsiteRestored===true&&s.status.ok===true?'completed':'error';
                error=state==='completed'?null:(s.status.reason||'Continuous conversion stop not verified');
                return;
            }
            if(inactive(s.state)||s.finishing||!valid(s.status)||s.status.terminal||!runtimeMatches(s.status,activeTarget,activeFelMode,activeTransport)){
                clearTimer();enabled=false;
                state='error';error=(report&&report.reason)||'Usługa zakończyła się';
            }else if(valid(s.status)){state=s.status.phase;error=null;if(enabled&&beatInterval!==desiredInterval())heartbeat();}
        }catch(e){if(++beatErrors>=3){clearTimer();enabled=false;state='error';error='Utracono kontakt z TV. Dzierżawa usługi wygasa automatycznie.';}}
        finally{busy=false;}
    }
    function desiredInterval(){return state==='converting'?5000:1500;}
    function heartbeat(){clearTimer();beatInterval=desiredInterval();timer=schedule(beat,beatInterval);if(timer&&typeof timer.unref==='function')timer.unref();}
    function foreignGuard(){
        return 'command -v systemctl >/dev/null && command -v systemd-run >/dev/null || exit 1; for u in '+FOREIGN.join(' ')+
            '; do s=$(systemctl is-active "$u.service" 2>/dev/null || true); case "$s" in inactive|failed|unknown) ;; *) echo "active-conflicting-service=$u"; exit 1;; esac; done; ';
    }
    function requireTarget(n){if(!config.validTargetNits(n))throw Error("Nieobsługiwana jasność docelowa");return n;}
    async function stage(nits){
        requireTarget(nits);
        var parts=[1,2,3].map(i=>path.join(pluginDir,'dv-bridge.part'+i+'.b64'));
        if(parts.some(p=>!fs.existsSync(p)))throw Error('Brak skompilowanego helpera 0.2.0');
        await checked('set -e; '+foreignGuard()+'s=$(systemctl is-active '+UNIT+'.service 2>/dev/null || true); case "$s" in inactive|failed|unknown) ;; *) exit 1;; esac; '+
            'umask 077; mkdir -p '+DIR+'; chmod 0700 '+DIR+'; chsmack -a "_" '+DIR+' >/dev/null 2>&1 || true; '+
            'printf %s '+quote(Buffer.from(RUNTIME).toString('base64'))+' | base64 -d > '+DIR+'/dv-bridge.runtimeconfig.json.tmp; '+
            'cat '+parts.map(quote).join(' ')+' | base64 -d | gzip -dc > '+DLL+'.tmp; test -s '+DLL+'.tmp; '+
            'chsmack -a "_" '+DLL+'.tmp '+DIR+'/dv-bridge.runtimeconfig.json.tmp >/dev/null 2>&1 || true; '+
            'mv -f '+DLL+'.tmp '+DLL+'; mv -f '+DIR+'/dv-bridge.runtimeconfig.json.tmp '+DIR+'/dv-bridge.runtimeconfig.json',15000);
        var r=await checked('COMPlus_TieredCompilation=0 COMPlus_EnableDiagnostics=0 '+DOTNET+' '+DLL+' --qn91b-observer-selftest --target-nits '+String(nits),30000);
        var lines=String(r.stdout||'').trim().split(/\r?\n/),d=JSON.parse(lines[lines.length-1]);
        if(!validSelfTest(d,nits))throw Error('Production helper self-test failed');
        return d;
    }
    async function startImpl(nits,felMode,transport){
        transport=transport||"layer0a-muse";
        if(!["layer0a-muse","layer0a-universal"].includes(transport))throw Error("Unsupported native transport");
        requireTarget(nits);if(!config.validFelMode(felMode))throw Error("Only continuous conversion is supported");state='starting';error=null;
        try{
            var s=await inspect(false);
            if(!inactive(s.state)){
                if(s.state==='deactivating'||s.finishing||!valid(s.status)||s.status.terminal||!runtimeMatches(s.status,nits,felMode,transport))throw Error('Poprzednia usługa działa / kończy pracę. Najpierw ją wyłącz i potwierdź restore.');
                started=true;activeTarget=nits;activeFelMode=felMode;activeTransport=transport;enabled=true;await inspect(true);state=s.status.phase;heartbeat();return getStatus();
            }
            // Never replace an active helper. Restore previous owned code first
            // if its earlier termination was not verified (including Vetro crash).
            if((s.status||s.restore)&&!restored(s.restore)){
                await restoreInactive();
            }
            await stage(nits);report=null;activeTarget=nits;activeFelMode=felMode;activeTransport=transport;
            var post=DOTNET+' '+DLL+' --qn91b-auto-restore';
            await checked(foreignGuard()+'s=$(systemctl is-active '+UNIT+'.service 2>/dev/null); case "$s" in inactive|failed|unknown) ;; *) exit 1;; esac; '+
                'rm -f '+DIR+'/auto-status.json '+DIR+'/auto-restore.json '+DIR+'/finish; touch '+DIR+'/lease && '+
                '(systemctl reset-failed '+UNIT+'.service >/dev/null 2>&1 || true) && systemd-run --unit='+UNIT+' --no-block '+
                '-p Environment=QN91B_AUTO=090 -p Environment=COMPlus_TieredCompilation=0 -p Environment=COMPlus_EnableDiagnostics=0 '+
                '-p '+quote('ExecStopPost='+post)+' '+DOTNET+' '+DLL+(transport==='layer0a-universal'?' --qn91b-stage3-run':' --qn91b-auto-run')+' --target-nits '+String(nits)+' --fel-mode '+quote(felMode),12000);
            started=true;
            for(var i=0;i<20;i++){
                await delay(500);s=await inspect(true);
                if(continuousTerminal(s.status,felMode)&&s.status.ok===true&&s.status.originalCallsiteRestored===true){enabled=false;state='completed';return getStatus();}
                if(valid(s.status)&&s.status.terminal)throw Error(s.status.reason||'Helper zakończył pracę');
                if(s.state==='active'&&valid(s.status)&&!s.status.terminal&&!runtimeMatches(s.status,nits,felMode,transport))throw Error('Helper uruchomiony z nieoczekiwanymi ustawieniami lub stanem');
                if(s.state==='active'&&valid(s.status)&&!s.status.terminal){enabled=true;state=s.status.phase;heartbeat();return getStatus();}
                if(i>=3&&inactive(s.state))throw Error('Usługa nie wystartowała');
            }
            throw Error('Brak potwierdzenia uruchomienia');
        }catch(e){
            enabled=false;clearTimer();state='error';error=String(e.message||e);
            if(started)try{await checked('test ! -d '+DIR+' || touch '+DIR+'/finish');}catch(ignore){}
            throw e;
        }
    }
    async function restoreInactive(){
        await checked('s=$(systemctl is-active '+UNIT+'.service 2>/dev/null); case "$s" in inactive|failed|unknown) ;; *) exit 1;; esac; test -s '+DLL+' && '+DOTNET+' '+DLL+' --qn91b-auto-restore',20000);
        var s=await inspect(false);if(!inactive(s.state)||!restored(s.restore))throw Error('Niezweryfikowane odłączenie hooka');
    }
    async function stopImpl(){
        enabled=false;clearTimer();state='stopping';error=null;
        // A running heartbeat cannot renew the lease indefinitely after finish.
        try{
            await checked('test ! -d '+DIR+' || touch '+DIR+'/finish');
            var s;
            for(var i=0;i<30;i++){
                s=await inspect(false);
                if(inactive(s.state))break;
                await delay(500);
            }
            if(!s||!inactive(s.state))throw Error('Usługa jeszcze się kończy; spróbuj ponownie wyłączyć');
            if(!restored(s.restore)){
                // No history/no staged helper means this installation did not run.
                if(started||s.status||s.restore)await restoreInactive();
                else {
                    var r=await checked('if test -s '+DLL+'; then echo STAGED; else echo ABSENT; fi');
                    if(String(r.stdout||'').trim()==='STAGED')await restoreInactive();
                    else if(String(r.stdout||'').trim()!=='ABSENT')throw Error('Nieznany stan helpera');
                }
            }
            state='disabled';started=false;activeTarget=null;activeFelMode=null;activeTransport=null;error=null;return getStatus();
        }catch(e){state='error';error=String(e.message||e);throw e;}
    }
    async function idleImpl(){
        var s=await inspect(false);
        if(enabled||!inactive(s.state)||((s.status||s.restore)&&!restored(s.restore)))
            throw Error('Najpierw wyłącz Stage 2 i potwierdź bezpieczne odłączenie.');
        await checked(foreignGuard()+'true');
        return true;
    }
    async function diagnosticImpl(kind,nits,transport){
        transport=transport||"layer0a-muse";
        if(!["layer0a-muse","layer0a-universal"].includes(transport))throw Error("Unsupported native transport");
        requireTarget(nits);await idleImpl();
        var selftest=await stage(nits);
        if(kind==='selftest')return selftest;
        if(kind!=='preflight'&&kind!=='verify')throw Error('Nieznana diagnostyka');
        var r=await checked(foreignGuard()+'s=$(systemctl is-active '+UNIT+'.service 2>/dev/null || true); case "$s" in inactive|failed|unknown) ;; *) exit 1;; esac; '+DOTNET+' '+DLL+(transport==='layer0a-universal'?' --qn91b-stage3-verify':' --qn91b-auto-verify'),20000);
        var lines=String(r.stdout||'').trim().split(/\r?\n/),verify=JSON.parse(lines[lines.length-1]);
        if(!verify.ok||verify.version!==VERSION||verify.mode!=='qn91b-read-only-stock-check')throw Error('Weryfikacja niezaliczona');
        return kind==='preflight'?{ok:true,version:VERSION,selftest:selftest,stock:verify}:verify;
    }
    function getStatus(){return {ok:!error,version:VERSION,enabled:enabled,state:state,error:error,report:report,unitState:lastRead&&lastRead.state,restoreVerified:lastRead?restored(lastRead.restore):false};}
    return {start:function(nits,felMode,transport){return serial(function(){return startImpl(nits,felMode,transport);});},stop:function(){return serial(stopImpl);},status:getStatus,beat:beat,confirmIdle:function(){return serial(idleImpl);},diagnostic:function(kind,nits,transport){return serial(function(){return diagnosticImpl(kind,nits,transport);});}};
}
module.exports={create:create,parse:parse,inactive:inactive,restored:restored};

module.exports.validSelfTest=validSelfTest;

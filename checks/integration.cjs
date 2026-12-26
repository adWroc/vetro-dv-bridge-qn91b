'use strict';
const assert=require('assert'),fs=require('fs'),os=require('os'),path=require('path'),vm=require('vm'),{EventEmitter}=require('events');
const make=require('../auto-manager').create,makeRoot=require('../index');
const v='0.2.0';
async function managerTests(){
    const dir=fs.mkdtempSync(path.join(__dirname,'auto090-test-'));
    for(const i of [1,2,3])fs.writeFileSync(path.join(dir,'dv-bridge.part'+i+'.b64'),'test');
    let unit='inactive',status=null,restore=null,finishing=false,staged=false,foreign=false,failRestore=false,heartbeat=null,interval=0,launches=0,commands=[],wrongTarget=false,wrongMode=false,wrongLoader=false,failLoader=false;
    function reply(stdout='',exit_code=0){return Promise.resolve({stdout,exit_code});}
    async function exec(cmd){
        commands.push(cmd);
        if(cmd.includes('printf "STATE=')){
            return reply('STATE='+unit+'\n'+(finishing?'FINISH=1\n':'')+(status?'STATUS='+JSON.stringify(status)+'\n':'')+(restore?'RESTORE='+JSON.stringify(restore)+'\n':''));
        }
        if(cmd.includes('test ! -d')&&cmd.includes('/finish')){
            finishing=true;
            if(unit==='active'){unit='inactive';status={version:v,terminal:true,phase:'stopped',originalCallsiteRestored:!failRestore};restore={ok:!failRestore,version:v,originalCallsiteRestored:!failRestore};}
            return reply();
        }
        if(cmd.includes('echo STAGED'))return reply(staged?'STAGED':'ABSENT');
        if(cmd.includes('--qn91b-observer-selftest')){if(failLoader)return reply(JSON.stringify({ok:false,error:'native-fel-arm-load [mprotect-rx]: '+'x'.repeat(250)+' errno=13'}),1);let n=Number(cmd.match(/--target-nits (\d+)/)[1]);return reply(JSON.stringify({ok:true,mode:'continuous-observer-offline',autoControllerVersion:v,unifiedHelper:true,pageAbiVersion:20,singleBufferEmitterVerified:!wrongLoader,driverHashGateForSingleBuffer:true,replacementSlots:1,continuousMaxWrites:0,mailboxMonitorVerified:true,callerWindowPolicyVerified:true,dynamicBufferEmitterVerified:true,maxInputBytes:4194304,monitorPeriodMs:200,monitorWatchdogMs:2000,nativeCacheRefresh:17,liveDeadWorkerMisses:12,observerSlotOffset:256,storageBytes:8192,libraryRwWrites:0,mmioWrites:0,profileAndCrcVerified:true,l1RegressionVerified:true,continuousBlobBytes:1800,observerBytes:2200,bootstrapBytes:128,targetPeakNits:n,targetsVerified:[n]}));}
        if(cmd.includes('--qn91b-auto-verify')||cmd.includes('--qn91b-stage3-verify'))return reply(JSON.stringify({ok:true,version:v,mode:'qn91b-read-only-stock-check',decoderMapped:true,originalCallsiteRestored:true}));
        if(cmd.includes('systemd-run --unit=')){
            if(foreign)return reply('active-conflicting-service',1);
            unit='active';finishing=false;status={version:v,transportMode:cmd.includes('--qn91b-stage3-run')?'layer0a-universal':'layer0a-muse',phase:'waiting-decoder',terminal:false,targetPeakNits:wrongTarget?1000:Number(cmd.match(/--target-nits (\d+)/)[1]),conversionMode:wrongMode?'a':'live-buffer',liveEligible:true,pageAbiVersion:20,replacementSlots:1,nativeMode:0,bufferRewrites:0,live:{maxWrites:0,substituteBuffer:true,continuousSingleBuffer:true,driverHashVerified:true,driverSha256:'d239940267d094c2279479765be51c9eaa6ff2b72ed04b80b9fe5bbfa1eabdc6',dqHookActive:false}};restore=null;launches++;return reply();
        }
        if(cmd.includes('gzip -dc')){
            if(foreign)return reply('active-conflicting-service',1);
            const indexes=[1,2,3].map(i=>cmd.indexOf('dv-bridge.part'+i+'.b64'));
            assert(indexes.every(i=>i>=0)&&indexes[0]<indexes[1]&&indexes[1]<indexes[2]);
            staged=true;return reply();
        }
        if(cmd.includes('active-conflicting-service=')&&cmd.endsWith('true'))return foreign?reply('active-conflicting-service',1):reply();
        if(cmd.includes('--qn91b-auto-restore')){
            restore={ok:!failRestore,version:v,originalCallsiteRestored:!failRestore};return reply('',failRestore?1:0);
        }
        throw Error('Unhandled command: '+cmd);
    }
    const a=make({pluginDir:dir,execute:exec,delay:async()=>{},schedule:(fn,ms)=>{heartbeat=fn;interval=ms;return 1;},unschedule:()=>{heartbeat=null;interval=0;}});
    try{
        await a.stop();assert.equal(a.status().state,'disabled');
        // Legacy experiments are no longer launchable through the plugin.
        for(const m of ['a','b','compare','trial-b','trial-buffer','live','a; reboot'])await assert.rejects(a.start(1500,m));
        assert.equal(launches,0);
        failLoader=true;await assert.rejects(a.start(1500,'live-buffer'),/errno=13/);assert.equal(launches,0);assert(a.status().error.includes('mprotect-rx')&&a.status().error.includes('errno=13'));failLoader=false;
        wrongLoader=true;await assert.rejects(a.start(1500,'live-buffer'));assert.equal(launches,0);wrongLoader=false;
        await a.stop();
        foreign=true;await assert.rejects(a.start(1500,'live-buffer'));assert.equal(launches,0);foreign=false;
        await a.start(1500,'live-buffer');assert(a.status().enabled&&heartbeat&&launches===1&&interval===1500);
        assert(commands.some(x=>x.includes('ExecStopPost=')&&x.includes('--qn91b-auto-restore')));
        status={...status,phase:'observing'};await heartbeat();assert.equal(a.status().state,'observing');await assert.rejects(a.confirmIdle());await assert.rejects(a.diagnostic('verify',1500));
        assert(commands.some(x=>x.includes("--qn91b-auto-run --target-nits 1500 --fel-mode 'live-buffer'")));
        const count=commands.length;a.status();a.status();assert.equal(commands.length,count);
        status={...status,phase:'converting',nativeMode:1,bufferRewrites:15000};await heartbeat();assert(a.status().enabled&&interval===5000);
        await a.stop();assert(!a.status().enabled&&a.status().restoreVerified&&heartbeat===null);
        await a.start(1500,'live-buffer');assert.equal(launches,2);failRestore=true;await assert.rejects(a.stop());assert(!a.status().restoreVerified&&a.status().state==='error');
        failRestore=false;await a.stop();assert(a.status().restoreVerified);
        await a.start(1500,'live-buffer');status={...status,phase:'error',terminal:true};unit='failed';await heartbeat();assert.equal(a.status().state,'error');assert(!a.status().enabled&&heartbeat===null);
        assert.equal(launches,3);await a.stop();
        unit='active';finishing=false;status={...status,version:v,phase:'converting',terminal:false,pageAbiVersion:19,liveEligible:true};restore=null;await assert.rejects(a.start(1500,'live-buffer'));assert.equal(launches,3);
        unit='active';finishing=false;status={version:'0.9.6',phase:'converting'};restore=null;await assert.rejects(a.start(1500,'live-buffer'));assert.equal(launches,3);
        unit='inactive';status={version:'0.9.6',terminal:true};restore={ok:true,version:'0.9.6',originalCallsiteRestored:true};
        await a.start(1500,'live-buffer');assert.equal(launches,4);await a.stop();
        await a.confirmIdle();let pre=await a.diagnostic('preflight',1500);assert(pre.ok&&pre.stock.originalCallsiteRestored&&pre.selftest.targetPeakNits===1500);
        await assert.rejects(a.start(1750,'live-buffer'));await assert.rejects(a.start('1500','live-buffer'));assert.equal(launches,4);
        wrongTarget=true;await assert.rejects(a.start(1500,'live-buffer'));assert(!a.status().enabled);assert.equal(launches,5);await a.stop();
        wrongTarget=false;wrongMode=true;await assert.rejects(a.start(1500,'live-buffer'));assert(!a.status().enabled);assert.equal(launches,6);await a.stop();wrongMode=false;
        await a.start(1500,'live-buffer');status={...status,phase:'converting',nativeMode:3};await heartbeat();assert(!a.status().enabled);await a.stop();
        await a.start(1500,'live-buffer');status={...status,phase:'stopped',terminal:true,ok:true,originalCallsiteRestored:true,bufferRewrites:15000,live:{maxWrites:0,continuousSingleBuffer:true,substituteBuffer:true,writes:15000,accepted:15000,reuseCount:14999,driverHashVerified:true,dqHookActive:false,ioctlReturn:0}};unit='inactive';restore={version:v,ok:true,originalCallsiteRestored:true};await heartbeat();
        assert.equal(a.status().state,'completed');assert(a.status().restoreVerified);await a.stop();
        await a.start(1700,'live-buffer','layer0a-universal');
        assert(a.status().enabled&&commands.some(x=>x.includes('--qn91b-stage3-run --target-nits 1700')));
        await assert.rejects(a.start(1700,'live-buffer','layer0a-muse'));
        await a.stop();
        await a.diagnostic('verify',1700,'layer0a-universal');
        assert(commands.some(x=>x.includes('--qn91b-stage3-verify')));

        for(const old of ['0.1.0','0.1.1','0.1.2','0.1.3','0.9.17','0.9.16','0.9.15-buffer','0.9.8-a','0.9.8-b','0.9.10','0.9.11','0.9.12','0.9.13','0.9.14'])assert(require('../auto-manager').restored({version:old,ok:true,originalCallsiteRestored:true}));
    }finally{fs.rmSync(dir,{recursive:true,force:true});}
}
async function rootTests(){
    let settings={},events=[],aEnabled=false,failDetach=false,failStart=false,httpActive=false,receivedTarget=null,receivedMode=null,receivedTransport=null,httpCtx=null,persistFail=false;
    const fakeAuto=()=>({start:async(n,m,t)=>{receivedTarget=n;receivedMode=m;receivedTransport=t;events.push('auto-start');if(failStart)throw Error('start-refused');aEnabled=true;},
        stop:async()=>{events.push('auto-stop');if(failDetach)throw Error('detach-refused');aEnabled=false;},
        status:()=>({enabled:aEnabled,state:aEnabled?'observing':'disabled'}),confirmIdle:async()=>{if(aEnabled)throw Error('active');},diagnostic:async(k,n)=>({ok:true,kind:k,targetPeakNits:n})});
    const fakeHttp=(ctx)=>(httpCtx=ctx,{start:async()=>{events.push('http-start');httpActive=true;},stop:async()=>{events.push('http-stop');httpActive=false;},
        status:()=>({state:httpActive?'running':'stopped'}),route:(req,res,p)=>{events.push('http-'+p);res.writeHead(200,{});res.end('{"ok":true}');return true;}});
    const ctx={config:{get:()=>settings,set:x=>{if(persistFail)throw Error('persistence failed');settings=x;}}};
    const root=makeRoot(ctx,{stage1:fakeHttp,auto:fakeAuto});
    function req(method,p,body){return new Promise((resolve,reject)=>{
        const req=new EventEmitter;req.method=method;
        const res={writeHead(c){this.code=c;},end(raw){this.finished=true;resolve({code:this.code,body:JSON.parse(raw)});}};
        if(!root.route(req,res,p))reject(Error('missing route '+p));if(body!==undefined){req.emit('data',Buffer.from(JSON.stringify(body)));req.emit('end');}
    });}
    await root.start();assert.deepEqual(events,['auto-stop']);
    let r=await req('GET','status');assert(r.body.canChangeTarget&&r.body.targetNits===1700&&r.body.felMode==='live-buffer'&&!r.body.canChangeFelMode);
    assert.deepEqual(r.body.allowedFelModes,['live-buffer']);
    assert.equal(root.route({method:'POST'},{},'fel-config'),false);
    assert.equal(root.route({method:'POST'},{},'observe-trial-live'),false);
    let dashboard=await req('GET','dashboard-status');assert.equal(dashboard.body.dashboardConfig.transportMode,'layer0a-muse');assert.equal(dashboard.body.dashboardConfig.targetNits,1700);assert(!dashboard.body.dashboardConfig.enabled);
    const dashboardCfg={enabled:true,targetNits:1500,transportMode:'layer0a-muse',idleTimeoutSec:15,stripDvRpu:true,stripProfile7El:true};
    r=await req('POST','dashboard-config',{config:dashboardCfg});assert.equal(r.code,200);assert(aEnabled&&receivedMode==='live-buffer'&&receivedTarget===1500);
    assert.equal(settings.autoEnabled,false);
    r=await req('POST','dashboard-config',{config:{...dashboardCfg,targetNits:1600}});assert.equal(r.code,409);
    r=await req('POST','dashboard-http-preflight');assert.equal(r.code,409);
    r=await req('POST','http-config');assert.equal(r.code,409);
    r=await req('POST','target-config',{targetNits:1600});assert.equal(r.code,409);
    failDetach=true;r=await req('POST','dashboard-stop');assert.equal(r.code,409);assert(aEnabled);
    failDetach=false;r=await req('POST','dashboard-stop');assert.equal(r.code,200);assert(!aEnabled&&r.body.canChangeTarget);
    r=await req('POST','dashboard-config',{config:{...dashboardCfg,transportMode:'http-proxy'}});assert.equal(r.code,200);assert(httpActive&&!aEnabled&&r.body.dashboardConfig.enabled);
    r=await req('POST','dashboard-stop');assert.equal(r.code,200);assert(!httpActive&&r.body.canChangeTarget);
    r=await req('POST','dashboard-config',{config:{...dashboardCfg,transportMode:'layer0a-universal'}});
    assert.equal(r.code,200);assert.equal(receivedTransport,'layer0a-universal');assert.equal(r.body.dashboardConfig.transportMode,'layer0a-universal');
    r=await req('POST','dashboard-config',{config:dashboardCfg});assert.equal(r.code,409);
    r=await req('POST','dashboard-stop');assert.equal(r.code,200);
    r=await req('POST','stage3-verify');assert.equal(r.code,200);

    r=await req('POST','dashboard-config',{config:{...dashboardCfg,enabled:false}});assert.equal(r.code,200);assert(!aEnabled&&!httpActive);
    r=await req('POST','target-config',{targetNits:1750});assert.equal(r.code,409);
    r=await req('POST','target-config',{targetNits:'1500'});assert.equal(r.code,409);
    r=await req('POST','target-config',{targetNits:1600});assert.equal(r.code,200);assert.equal(settings.targetNits,1600);assert.equal(httpCtx.config.get().targetNits,1600);
    persistFail=true;r=await req('POST','target-config',{targetNits:1800});assert.equal(r.code,409);assert.equal(httpCtx.config.get().targetNits,1600);persistFail=false;
    r=await req('POST','auto-preflight');assert.equal(r.code,200);assert.equal(r.body.targetPeakNits,1600);
    r=await req('POST','auto-enable');assert.equal(r.code,200);assert(aEnabled&&receivedMode==='live-buffer'&&receivedTarget===1600);
    await root.stop();assert(!aEnabled&&!settings.autoEnabled);
    const starts=events.filter(e=>e==='auto-start').length;await root.start();assert(!aEnabled&&events.filter(e=>e==='auto-start').length===starts);await root.stop();
    settings={targetNits:1600,felModeRevision:'0.1.2',dashboardTransport:'layer0a-muse'};
    const migrated=makeRoot(ctx,{stage1:fakeHttp,auto:fakeAuto});
    await migrated.start();
    await new Promise((resolve,reject)=>{let response={writeHead(c){assert.equal(c,200);},end(raw){try{assert.equal(JSON.parse(raw).targetNits,1700);resolve();}catch(e){reject(e);}}};migrated.route({method:'GET'},response,'status');});
    await migrated.stop();
    // Old simulation preference must never silently become active conversion.
    for(const mode of ['a','b','compare','trial-b','trial-buffer','live-buffer']){
        settings={autoEnabled:true,targetNits:1300,felMode:mode,felModeRevision:'0.9.10'};
        const upgraded=makeRoot(ctx,{stage1:fakeHttp,auto:fakeAuto});await upgraded.start();assert(!aEnabled&&events.filter(e=>e==='auto-start').length===starts);await upgraded.stop();
    }

}
async function httpHealthTests(){
    const helper=require('../stage1-helper-manager');
    let body={ok:true,port:47727,transportMode:'http-proxy',stage2HookActive:false,mmioWrites:0,targetPeakNits:1500,httpHelperRevision:v,httpHelperAbi:20,unifiedHelper:true};
    const m=helper.createHelperManager({probeHealth:async()=>({ok:true,body})});
    assert((await m.ensureServerRunning({targetNits:1500})).ok);
    await assert.rejects(m.ensureServerRunning({targetNits:1000}));
    body.unifiedHelper=false;await assert.rejects(m.ensureServerRunning({targetNits:1500}));body.unifiedHelper=true;
    body.httpHelperAbi=19;await assert.rejects(m.ensureServerRunning({targetNits:1500}));body.httpHelperAbi=20;
    body.httpHelperRevision='0.9.1';await assert.rejects(m.ensureServerRunning({targetNits:1500}));
}
async function httpAssetTests(){
    const helper=require('../stage1-helper-manager');
    const dir=fs.mkdtempSync(path.join(__dirname,'unified-http-'));
    const commands=[];
    try{
        for(let i=1;i<=3;i++)fs.writeFileSync(path.join(dir,'dv-bridge.part'+i+'.b64'),'test');
        const m=helper.createHelperManager({pluginDir:dir,execute:async cmd=>{commands.push(cmd);return {exit_code:0,stdout:'EXTRACTED_BYTES=12345'};}});
        assert(await m.stageBinaryInBackground());
        const cmd=commands.find(c=>c.includes('gzip -dc'));assert(cmd);
        const indexes=[1,2,3].map(i=>cmd.indexOf('dv-bridge.part'+i+'.b64'));
        assert(indexes.every(i=>i>=0)&&indexes[0]<indexes[1]&&indexes[1]<indexes[2]);
        assert(cmd.includes('unified-helper')&&!cmd.includes('dv-bridge-http.dll.gz.b64'));
        fs.unlinkSync(path.join(dir,'dv-bridge.part3.b64'));
        const missing=helper.createHelperManager({pluginDir:dir,execute:async()=>{throw Error('Unexpected root call without all parts');}});
        assert.equal(await missing.stageBinaryInBackground(),false);
    }finally{fs.rmSync(dir,{recursive:true,force:true});}
}
function packagingTests(){
    const pack=require('../pack.cjs'),crypto=require('crypto'),zlib=require('zlib');
    // Reproduce the reported limit: old two-part split would exceed 128 KiB.
    const helper=crypto.randomBytes(275000);helper.write('MZ');
    const compressed=zlib.gzipSync(helper,{level:9}).toString('base64');
    assert(compressed.length/2>=128*1024);
    const result=pack.assembleBundle(helper),bundle=JSON.parse(result.bytes);
    const parts=[1,2,3].map(i=>bundle.files['dv-bridge.part'+i+'.b64']);
    assert(parts.every(p=>p.length>0&&p.length%4===0&&p.length<128*1024));
    assert.deepEqual(zlib.gunzipSync(Buffer.from(parts.join(''),'base64')),helper);
    assert(!Object.hasOwn(bundle.files,'dv-bridge-http.dll.gz.b64'));
    assert(Object.keys(bundle.files).length<=20&&result.raw<524288&&Buffer.byteLength(result.bytes)<528384);
    assert.throws(()=>pack.splitHelperBase64('A'.repeat(3*128*1024)),/exceeds capacity/);
    console.log('PASS: three-part packaging round-trip, simulated old per-file limit, bundle bounds; '+parts.map(x=>x.length).join('/')+' bytes');
}
async function main(){
    packagingTests();
    const manifest=require('../manifest.json'),validate=require('../pack.cjs').validateManifest;
    assert(validate(manifest));
    assert.throws(()=>validate({...manifest,description:'x'.repeat(161)}),/description/);
    assert(validate({...manifest,description:'x'.repeat(160)}));
    const html=require('../stage1-ui').renderPage({version:'0.2.0'});
    for(const m of html.matchAll(/<script>([\s\S]*?)<\/script>/g))new vm.Script(m[1]);
    assert(!html.includes('fel-config')&&!html.includes('trial-buffer'));
    assert.deepEqual(require('../config').VALID_FEL_MODES,['live-buffer']);
    await managerTests();await rootTests();await httpHealthTests();await httpAssetTests();
    console.log('PASS: production-only mode, default 1700, transport guards, version/runtime checks, historical restores, HTTP exclusion and UI syntax');
}
main().catch(e=>{console.error(e);process.exit(1);});

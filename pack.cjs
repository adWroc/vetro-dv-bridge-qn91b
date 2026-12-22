'use strict';
const fs=require('fs'),path=require('path'),zlib=require('zlib'),crypto=require('crypto'),vm=require('vm'),cp=require('child_process');
const root=__dirname,manifest=JSON.parse(fs.readFileSync(path.join(root,'manifest.json'),'utf8'));
const out=path.join(root,'dist');
const names=['index.js','stage1-index.js','stage1-ui.js','stage1-helper-manager.js','config.js','address.js','diagnostics.js',
  'auto-manager.js','LICENSE.txt',
  'dv-bridge.part1.b64','dv-bridge.part2.b64','dv-bridge.part3.b64'];
const sha=b=>crypto.createHash('sha256').update(b).digest('hex');
// Match Vetro's documented manifest field limits before compiling or packing.
function validateManifest(m){
  if(!m||typeof m.id!=='string'||!/^[a-z][a-z0-9-]{1,31}$/.test(m.id)||['install','resume'].includes(m.id))throw Error('Invalid Vetro manifest id');
  if(m.apiVersion!==1)throw Error('Invalid Vetro apiVersion');
  for(const [field,limit] of [['name',40],['version',24],['description',160],['author',60]]){
    if(m[field]!==undefined&&(typeof m[field]!=='string'||m[field].length>limit))throw Error('Invalid Vetro manifest '+field+' (max '+limit+' characters)');
  }
  if(m.ui&&(typeof m.ui.label!=='string'||m.ui.label.length<1||m.ui.label.length>24))throw Error('Invalid Vetro manifest ui.label');
  if(!Array.isArray(m.permissions)||m.permissions.some(x=>x!=='exec')||m.permissions.length>1)throw Error('Invalid Vetro manifest permissions');
  if(m.main!=='index.js')throw Error('Invalid entrypoint');
  return true;
}

const helperDir=path.join(root,'helper','bin','Release','netcoreapp3.1');
function buildHelper() {
  const p=path.join(root,'helper');
  const r=cp.spawnSync(process.env.DOTNET_EXE||'dotnet',['build',path.join(p,'DvBridge.csproj'),'-c','Release','--nologo'],{stdio:'inherit'});
  if(r.error||r.status!==0)throw Error('Unified helper build failed');
  return fs.readFileSync(path.join(helperDir,'dv-bridge.dll'));
}
function verifyDll(encoded){
  const b=zlib.gunzipSync(Buffer.from(encoded,'base64'));
  if(b.length<10000||b[0]!==77||b[1]!==90)throw Error('Invalid DLL');
  return b;
}
// Vetro rejects an asset at or above 128 KiB. Base64 boundaries
// remain aligned to quartets, and all three parts are always installed.
function splitHelperBase64(b64) {
  if(typeof b64!=='string'||!b64.length||b64.length%4!==0)throw Error('Invalid native base64');
  const step=Math.ceil(b64.length/12)*4;
  if(step>=128*1024)throw Error('Unified helper exceeds capacity of three Vetro assets: '+b64.length+' bytes');
  return [b64.slice(0,step),b64.slice(step,2*step),b64.slice(2*step)];
}
function compactAsset(name,s) {
  if(['stage1-index.js','stage1-helper-manager.js'].includes(name)){
    if(s.includes('`')||/\\[\r\n]/.test(s))throw Error('Unsafe indentation compaction: '+name);
    return s.replace(/^[ \t]+/gm,'');
  }
  return s;
}
function assembleBundle(helperDll) {
  const b64=zlib.gzipSync(helperDll,{level:9}).toString('base64');
  const parts=splitHelperBase64(b64);
  const helperHash=sha(verifyDll(parts.join('')));
  const files={};
  for(const name of names){
    const part=/^dv-bridge\.part([1-3])\.b64$/.exec(name);
    let s=name==='LICENSE.txt'?fs.readFileSync(path.join(root,'LICENSE'),'utf8'):
      part?parts[Number(part[1])-1]:fs.readFileSync(path.join(root,name),'utf8');
    s=compactAsset(name,s);
    if(name.endsWith('.js'))new vm.Script(s,{filename:name});
    if(s.includes('\0')||Buffer.byteLength(s,'utf8')>=128*1024)throw Error('Incompatible asset: '+name);
    files[name]=s;
  }
  if(names.length>20)throw Error('Too many files for Vetro');
  const raw=Object.values(files).reduce((n,s)=>n+Buffer.byteLength(s,'utf8'),0);
  const bytes=JSON.stringify({format:'vetro-plugin',version:1,manifest,files})+'\n';
  if(raw>=524288||Buffer.byteLength(bytes,'utf8')>=528384)
    throw Error('Bundle exceeds upstream compatibility limits: payload='+raw+', serialized='+Buffer.byteLength(bytes,'utf8'));
  return {bytes,raw,helperHash};
}
function makeBundle(rebuild) {
  validateManifest(manifest);
  if(rebuild===false)throw Error('A fresh helper build is required');
  const helperDll=buildHelper();
  for(const arg of ['--self-test','--qn91b-observer-selftest']){
    const r=cp.spawnSync(process.env.DOTNET_EXE||'dotnet',[path.join(helperDir,'dv-bridge.dll'),arg],{encoding:'utf8',env:{...process.env,DOTNET_ROLL_FORWARD:'Major'}});
    if(r.error||r.status!==0)throw Error('Native self-test failed: '+arg+' '+r.stdout+' '+r.stderr);
    const report=JSON.parse(r.stdout.trim());
    if(arg==='--self-test'){
      if(!report.ok||report.unifiedHelper!==true||report.targetPeakNits!==1700||!report.targetSeiVerified||!report.l1RegressionVerified||!report.p5PassthroughDetected)throw Error('HTTP helper self-test failed');
    }else if(!require('./auto-manager.js').validSelfTest(report,1700)||JSON.stringify(report.targetsVerified)!==JSON.stringify(require('./config.js').VALID_TARGET_NITS))throw Error('Wrong native helper/self-test: '+arg);
  }
  const {bytes,raw,helperHash}=assembleBundle(helperDll);
  fs.mkdirSync(out,{recursive:true});
  const dest=path.join(out,manifest.id+'-'+manifest.version+'.vplugin');
  fs.writeFileSync(dest,bytes);
  console.log(JSON.stringify({version:manifest.version,prebuilt:false,path:dest,assets:names.length,rawBytes:raw,bundleBytes:Buffer.byteLength(bytes,'utf8'),sha256:sha(Buffer.from(bytes)),helperHash},null,2));
  return dest;
}
if(require.main===module){
  const args=process.argv.slice(2);
  if(args.some(a=>a!=='--rebuild'))throw Error('Usage: node pack.cjs [--rebuild]');
  makeBundle(true);
}
module.exports={makeBundle,assembleBundle,splitHelperBase64,validateManifest,compactAsset};

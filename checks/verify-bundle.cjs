'use strict';
const fs=require('fs'),path=require('path'),assert=require('assert'),vm=require('vm'),crypto=require('crypto'),zlib=require('zlib');
const r=path.join(__dirname,'..');
const m=JSON.parse(fs.readFileSync(path.join(r,'manifest.json'),'utf8'));
const dest=path.join(r,'dist',m.id+'-'+m.version+'.vplugin');
const raw=fs.readFileSync(dest),obj=JSON.parse(raw);
require('../pack.cjs').validateManifest(obj.manifest);
assert.equal(obj.format,'vetro-plugin');assert.equal(obj.version,1);assert.deepEqual(obj.manifest,m);assert.equal(obj.manifest.main,'index.js');
const assets=Object.keys(obj.files);assert(assets.length<=20&&raw.length<528384);
let payload=0;
for(const name of assets){
  assert(/^[a-zA-Z0-9_.-]+$/.test(name));const v=obj.files[name];assert(typeof v==='string'&&!v.includes('\0'));
  const n=Buffer.byteLength(v);assert(n<128*1024);payload+=n;
  if(name.endsWith('.js')){new vm.Script(v,{filename:name});assert.equal(v,require('../pack.cjs').compactAsset(name,fs.readFileSync(path.join(r,name),'utf8')));}
}
assert(payload<524288);
const parts=[1,2,3].map(i=>obj.files['dv-bridge.part'+i+'.b64']);
assert(parts.every(p=>typeof p==='string'&&p.length>0&&p.length%4===0));
const helper=zlib.gunzipSync(Buffer.from(parts.join(''),'base64'));
const sha=b=>crypto.createHash('sha256').update(b).digest('hex');
assert(helper.toString('ascii',0,2)==='MZ');
assert(!Object.keys(obj.files).includes('dv-bridge-http.dll.gz.b64'));
assert.equal(sha(helper),sha(fs.readFileSync(path.join(r,'helper/bin/Release/netcoreapp3.1/dv-bridge.dll'))));
console.log('Bundle integrity PASS: '+assets.length+' assets, '+raw.length+' bytes; SHA256 '+sha(raw));

'use strict';

var fs = require('fs');
var os = require('os');
var path = require('path');
var zlib = require('zlib');
var crypto = require('crypto');
var vm = require('vm');
var childProcess = require('child_process');

var pluginHostPath = process.env.VETRO_PLUGIN_HOST || 'e:/VETRO/app/service/plugin-host.js';
var pluginHost = null;
try {
    pluginHost = require(pluginHostPath);
} catch (e) {
    pluginHost = null;
}

var PLUGIN_FILES = [
    'index.js',
    'config.js',
    'address.js',
    'helper-manager.js',
    'diagnostics.js',
    'ui.js',
    'dv-bridge.dll.gz.b64'
];

function resolveDotnetExe() {
    if (process.env.DOTNET_EXE) return process.env.DOTNET_EXE;
    var homeDotnet = path.join(os.homedir(), '.dotnet', process.platform === 'win32' ? 'dotnet.exe' : 'dotnet');
    if (fs.existsSync(homeDotnet)) return homeDotnet;
    return 'dotnet';
}

function buildHelper(rootDir) {
    var csproj = path.join(rootDir, 'helper', 'DvBridge.csproj');
    var res = childProcess.spawnSync(resolveDotnetExe(), ['build', csproj, '-c', 'Release', '--nologo'], {
        cwd: rootDir,
        encoding: 'utf8'
    });
    if (res.status !== 0) {
        throw new Error('dotnet build failed:\n' + (res.stdout || '') + '\n' + (res.stderr || ''));
    }
    var dllPath = path.join(rootDir, 'helper', 'bin', 'Release', 'netcoreapp3.1', 'dv-bridge.dll');
    var dllBuf = fs.readFileSync(dllPath);
    var gzBuf = zlib.gzipSync(dllBuf, { level: 9 });
    var b64 = gzBuf.toString('base64') + '\n';
    fs.writeFileSync(path.join(rootDir, 'dv-bridge.dll.gz.b64'), b64, 'utf8');
    return {
        dllPath: dllPath,
        dllBytes: dllBuf.length,
        gzBytes: gzBuf.length,
        b64Bytes: Buffer.byteLength(b64, 'utf8')
    };
}

function compactJsForBundle(source, filename) {
    var src = String(source || '').replace(/\r\n/g, '\n').replace(/\r/g, '\n');
    new vm.Script(src, { filename: filename || 'source.js' });
    var lines = src.split('\n');
    var out = [];
    for (var i = 0; i < lines.length; i++) {
        var trimmed = lines[i].replace(/^[ \t]+|[ \t]+$/g, '');
        if (!trimmed || trimmed.indexOf('//') === 0) continue;
        out.push(trimmed);
    }
    var compacted = out.join('\n') + '\n';
    new vm.Script(compacted, { filename: filename || 'bundle.js' });
    return compacted;
}

function buildBundle(rootDir, opts) {
    var dir = rootDir || __dirname;
    opts = opts || {};
    var helperInfo = opts.skipBuild ? null : buildHelper(dir);

    var manifest = JSON.parse(fs.readFileSync(path.join(dir, 'manifest.json'), 'utf8'));
    var files = {};
    var totalBytes = 0;

    for (var i = 0; i < PLUGIN_FILES.length; i++) {
        var name = PLUGIN_FILES[i];
        var full = path.join(dir, name);
        var buf = fs.readFileSync(full);
        if (buf.indexOf(0) >= 0) {
            throw new Error(name + ' contains binary null bytes');
        }
        var text = buf.toString('utf8');
        if (/\.js$/i.test(name)) {
            text = compactJsForBundle(text, name);
        } else {
            text = text.replace(/\r\n/g, '\n').replace(/\r/g, '\n');
        }
        files[name] = text;
        totalBytes += Buffer.byteLength(text, 'utf8');
    }

    var bundle = {
        format: 'vetro-plugin',
        version: 1,
        manifest: manifest,
        files: files
    };

    if (!pluginHost) {
        throw new Error('Vetro plugin-host.js not found at ' + pluginHostPath + ' (set VETRO_PLUGIN_HOST)');
    }
    var checkedNames = pluginHost.checkBundle(bundle);
    var outDir = path.join(dir, 'dist');
    if (!fs.existsSync(outDir)) fs.mkdirSync(outDir, { recursive: true });
    var outFile = path.join(outDir, manifest.id + '-' + manifest.version + '.vplugin');
    var serialized = JSON.stringify(bundle) + '\n';
    var bundleBytes = Buffer.byteLength(serialized, 'utf8');

    if (checkedNames.length > 20) {
        throw new Error('Vetro plugin file count exceeded: ' + checkedNames.length + ' > 20');
    }
    if (totalBytes >= 524288) {
        throw new Error('Vetro plugin raw payload exceeded: ' + totalBytes + ' >= 524288');
    }
    if (bundleBytes >= 528384) {
        throw new Error('Vetro plugin serialized bundle exceeded: ' + bundleBytes + ' >= 528384');
    }
    fs.writeFileSync(outFile, serialized, 'utf8');

    var sha256 = crypto.createHash('sha256').update(serialized, 'utf8').digest('hex');
    return {
        outFile: outFile,
        fileCount: checkedNames.length,
        filesBytes: totalBytes,
        bundleBytes: bundleBytes,
        sha256: sha256,
        helperInfo: helperInfo
    };
}

if (require.main === module) {
    var res = buildBundle(__dirname);
    console.log('PACK OK:', res.outFile);
    if (res.helperInfo) {
        console.log('Helper DLL:', res.helperInfo.dllBytes, 'B | gz:', res.helperInfo.gzBytes, 'B | b64:', res.helperInfo.b64Bytes, 'B');
    }
    console.log('Files:', res.fileCount, '| Payload bytes:', res.filesBytes, '| Bundle bytes:', res.bundleBytes);
    console.log('SHA-256:', res.sha256);
}

module.exports = {
    buildBundle: buildBundle,
    buildHelper: buildHelper,
    compactJsForBundle: compactJsForBundle,
    resolveDotnetExe: resolveDotnetExe,
    PLUGIN_FILES: PLUGIN_FILES
};

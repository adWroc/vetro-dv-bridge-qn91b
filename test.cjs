'use strict';

var assert = require('assert');
var fs = require('fs');
var path = require('path');
var http = require('http');

var configLib = require('./config.js');
var addressLib = require('./address.js');
var helperLib = require('./helper-manager.js');
var diagLib = require('./diagnostics.js');
var pluginFactory = require('./index.js');
var uiLib = require('./ui.js');
var packLib = require('./pack.cjs');

var passed = 0;
var failed = 0;

function run(name, fn) {
    try {
        var r = fn();
        if (r && typeof r.then === 'function') {
            return r.then(function () {
                passed++;
                console.log('[PASS]', name);
            }, function (err) {
                failed++;
                console.log('[FAIL]', name, ':', err && err.stack || err);
            });
        }
        passed++;
        console.log('[PASS]', name);
        return Promise.resolve();
    } catch (err) {
        failed++;
        console.log('[FAIL]', name, ':', err && err.stack || err);
        return Promise.resolve();
    }
}

function httpGet(port, urlPath) {
    return new Promise(function (resolve, reject) {
        var req = http.get({ hostname: '127.0.0.1', port: port, path: urlPath }, function (res) {
            var chunks = [];
            res.on('data', function (c) { chunks.push(c); });
            res.on('end', function () {
                resolve({ status: res.statusCode, body: Buffer.concat(chunks).toString('utf8') });
            });
        });
        req.on('error', reject);
    });
}

function main() {
    var chain = Promise.resolve();

    chain = chain.then(function () {
        return run('N1: Strict Node 4.4 ES5 audit across all plugin JS files', function () {
            var jsFiles = ['index.js', 'config.js', 'address.js', 'helper-manager.js', 'diagnostics.js', 'ui.js'];
            for (var i = 0; i < jsFiles.length; i++) {
                var src = fs.readFileSync(path.join(__dirname, jsFiles[i]), 'utf8');
                // Strip comments for simple ES6 keyword scan
                var clean = src.replace(/\/\/[^\n]*/g, '').replace(/\/\*[\s\S]*?\*\//g, '');
                assert.strictEqual(/\b(const|let)\s+[A-Za-z_$]/.test(clean), false, jsFiles[i] + ' uses const/let');
                assert.strictEqual(/=>/.test(clean), false, jsFiles[i] + ' uses arrow function');
                assert.strictEqual(/`/.test(clean), false, jsFiles[i] + ' uses template literal');
                assert.strictEqual(/\basync\s+function\b/.test(clean), false, jsFiles[i] + ' uses async/await');
            }
        });
    });

    chain = chain.then(function () {
        return run('N2: Config defaults, clamping, and zero port collision with spatial-bridge', function () {
            var d = configLib.normalize({});
            assert.strictEqual(d.enabled, false);
            assert.strictEqual(d.listenPort, 47626);
            assert.strictEqual(d.helperPort, 47627);
            assert.notStrictEqual(d.listenPort, 47622);
            assert.notStrictEqual(d.helperPort, 47623);
            assert.strictEqual(d.targetNits, 1000);
            assert.strictEqual(d.stripDvRpu, true);
            assert.strictEqual(d.stripProfile7El, true);
            assert.strictEqual(d.profile5Mode, 'passthrough');

            var clamped = configLib.normalize({ listenPort: 80, targetNits: 99999, idleTimeoutSec: 1, enabled: true });
            assert.strictEqual(clamped.listenPort, 1024);
            assert.strictEqual(clamped.helperPort, 1025);
            assert.strictEqual(clamped.targetNits, 4000);
            assert.strictEqual(clamped.idleTimeoutSec, 5);
            assert.strictEqual(clamped.enabled, true);
        });
    });

    chain = chain.then(function () {
        return run('N3: Local-only address guard (loopback + own LAN allowed, foreign rejected)', function () {
            addressLib._setInterfacesProviderForTest(function () {
                return { eth0: [{ address: '192.168.1.10', family: 'IPv4' }] };
            });
            assert.strictEqual(addressLib.isLocal('127.0.0.1'), true);
            assert.strictEqual(addressLib.isLocal('::ffff:127.0.0.1'), true);
            assert.strictEqual(addressLib.isLocal('::1'), true);
            assert.strictEqual(addressLib.isLocal('192.168.1.10'), true);
            assert.strictEqual(addressLib.isLocal('::ffff:192.168.1.10'), true);
            assert.strictEqual(addressLib.isLocal('192.168.1.99'), false);
            assert.strictEqual(addressLib.isLocal('8.8.8.8'), false);
            assert.strictEqual(addressLib.primaryLanIpv4(), '192.168.1.10');
            addressLib._setInterfacesProviderForTest(null);
        });
    });

    chain = chain.then(function () {
        return run('N4: Helper manager shell quoting, tmpfs paths, and coexistence status parsing', function () {
            assert.strictEqual(helperLib.WORK_DIR, '/tmp/vetro-dv-bridge');
            assert.strictEqual(helperLib.UNIT_NAME, 'vetro-dv-bridge');
            var q = helperLib.shellQuote("a'b");
            assert.strictEqual(q.indexOf('\\'), -1, 'shellQuote must be backslash-free');
            assert.strictEqual(helperLib.normalizeCoexistenceState('failed', 0), 'inactive');
            assert.strictEqual(helperLib.normalizeCoexistenceState('active', 1234), 'active');

            var stopCmd = helperLib.buildStopUnitCommand();
            assert(stopCmd.indexOf('vetro-dv-bridge.service') >= 0);
            assert(stopCmd.indexOf('rm -rf /tmp/vetro-dv-bridge') >= 0);

            var hm = helperLib.createHelperManager({
                pluginDir: __dirname,
                execute: function () {
                    return Promise.resolve({
                        exit_code: 0,
                        stdout: 'UNIT=inactive\nAUDIO=active AUDIO_PID=9255 SPATIAL=inactive LLDV=inactive\nSTAGED=1\n{"state":"active","mmioWrites":0}\n'
                    });
                }
            });
            return hm.readStatus().then(function (st) {
                assert.strictEqual(st.unitState, 'inactive');
                assert.strictEqual(st.audioBridgeState, 'active');
                assert.strictEqual(st.spatialBridgeState, 'inactive');
                assert.strictEqual(st.lldvBridgeState, 'inactive');
                assert.strictEqual(st.staged, true);
                assert.strictEqual(st.helper.mmioWrites, 0);
            });
        });
    });

    chain = chain.then(function () {
        return run('N5: UI & Diagnostics read-only report generation', function () {
            var html = uiLib.renderPage({ version: '0.1.0-beta.1' });
            assert(html.indexOf('Dolby Vision Bridge') >= 0);
            assert(html.indexOf('Target Peak Nits') >= 0);
            assert(html.indexOf('Profile 5 IPTPQc2') >= 0);

            var cmd = diagLib.buildDiagnosticsProbeCommand();
            assert(cmd.indexOf('vetro-audio-bridge') >= 0);
            assert(cmd.indexOf('vetro-lldv-bridge') >= 0);
            assert(cmd.indexOf('vetro-spatial-bridge') >= 0);

            var rep = diagLib.formatReport({ version: '0.1.0-beta.1', enabled: true, listenPort: 47626, targetNits: 1000 });
            assert(rep.indexOf('mmioWrites: 0') >= 0);
        });
    });

    chain = chain.then(function () {
        return run('N6: Plugin lifecycle, local proxy /dv/health, and URL validation', function () {
            var cfgStore = { enabled: true, listenPort: 47696, helperPort: 47697, targetNits: 1000 };
            var plugin = pluginFactory({
                dir: __dirname,
                config: {
                    get: function () { return cfgStore; },
                    set: function (v) { cfgStore = v; }
                },
                execute: function () { return Promise.resolve({ exit_code: 0, stdout: 'EXTRACTED_BYTES=1000\nUNIT_STOPPED=inactive\n' }); }
            });
            assert.strictEqual(pluginFactory._validateSourceUrl('http://192.168.1.5/movie.mkv').ok, true);
            assert.strictEqual(pluginFactory._validateSourceUrl('file:///etc/passwd').ok, false);
            assert.strictEqual(pluginFactory._validateSourceUrl('javascript:alert(1)').ok, false);

            return plugin.start().then(function () {
                var st = plugin.status();
                assert.strictEqual(st.state, 'running');
                return httpGet(47696, '/dv/health');
            }).then(function (resp) {
                assert.strictEqual(resp.status, 200);
                var data = JSON.parse(resp.body);
                assert.strictEqual(data.ok, true);
                assert.strictEqual(data.plugin, 'dv-bridge');
                assert.strictEqual(data.mmioWrites, 0);
                assert.strictEqual(data.targetNits, 1000);
                return plugin.stop();
            });
        });
    });

    chain = chain.then(function () {
        return run('N7: Stage 2 transportMode, Module TOP 2 opt-in, ExecStopPost <= 1997 B limit, and 0 MMIO default', function () {
            // Defaults MUST be http-proxy (0 muse patches) + passthrough (0 MMIO)
            assert.strictEqual(configLib.normalize({}).transportMode, 'http-proxy');
            assert.strictEqual(configLib.normalize({ transportMode: 'bogus' }).transportMode, 'http-proxy');
            assert.strictEqual(configLib.normalize({ transportMode: 'layer0a-muse' }).transportMode, 'layer0a-muse');
            assert.strictEqual(configLib.normalize({}).profile5Mode, 'passthrough');
            assert.strictEqual(configLib.normalize({ profile5Mode: 'invalid' }).profile5Mode, 'passthrough');
            assert.strictEqual(configLib.normalize({ profile5Mode: 'pq-bridge' }).profile5Mode, 'pq-bridge');
            assert.strictEqual(configLib.normalize({ profile5Mode: 'PQ-BRIDGE' }).profile5Mode, 'pq-bridge');

            // ExecStopPost hard byte budget check (<= 1997 B for Tizen systemd-run D-Bus limit)
            var espCmd = helperLib.buildExecStopPostCommand();
            var espProp = 'ExecStopPost=-' + espCmd;
            var espBytes = Buffer.byteLength(espProp, 'utf8');
            assert(espCmd.indexOf('--restore-all') >= 0, 'ExecStopPost invokes --restore-all (PQ + Stage 2 stock)');
            assert(espCmd.indexOf('--backup-file ' + helperLib.PQ_BACKUP_PATH) >= 0, 'ExecStopPost targets RAM pq-backup.bin');
            assert(espBytes <= helperLib.MAX_EXEC_STOP_POST_BYTES && espBytes <= 1997,
                'ExecStopPost exceeds 1997 B limit: ' + espBytes);

            // systemd-run args carry ExecStopPost + --profile5-mode + --transport-mode + --pq-backup-file
            var runArgs = helperLib.buildSystemdRunArgs({ transportMode: 'layer0a-muse', profile5Mode: 'pq-bridge', targetNits: 1000 });
            assert(runArgs.indexOf(espProp) >= 0, 'systemd-run includes ExecStopPost property');
            var tmIdx = runArgs.indexOf('--transport-mode');
            assert(tmIdx >= 0 && runArgs[tmIdx + 1] === 'layer0a-muse', 'systemd-run passes --transport-mode layer0a-muse');
            var p5Idx = runArgs.indexOf('--profile5-mode');
            assert(p5Idx >= 0 && runArgs[p5Idx + 1] === 'pq-bridge', 'systemd-run passes --profile5-mode pq-bridge');
            var bkIdx = runArgs.indexOf('--pq-backup-file');
            assert(bkIdx >= 0 && runArgs[bkIdx + 1] === helperLib.PQ_BACKUP_PATH, 'systemd-run passes --pq-backup-file');

            // buildStopUnitCommand runs --restore-all BEFORE rm -rf /tmp/vetro-dv-bridge
            var stopCmd = helperLib.buildStopUnitCommand();
            var idxRestore = stopCmd.indexOf('--restore-all');
            var idxRm = stopCmd.indexOf('rm -rf /tmp/vetro-dv-bridge');
            assert(idxRestore >= 0 && idxRm > idxRestore, 'stopHelper restores PQ & muse-server before deleting tmpfs work dir');

            // UI exposes both Stage 2 transportMode and opt-in Profile 5 selector + Verify Stock button
            var html = uiLib.renderPage({ version: '0.1.0-beta.1' });
            assert(html.indexOf('id="transportMode"') >= 0 && html.indexOf('value="layer0a-muse"') >= 0, 'UI exposes Stage 2 transportMode selector');
            assert(html.indexOf('id="profile5Mode"') >= 0 && html.indexOf('value="pq-bridge"') >= 0, 'UI exposes opt-in Profile 5 selector');
            assert(html.indexOf('id="btnVerifyStock"') >= 0, 'UI exposes Verify Stock button');
            console.log('       -> ExecStopPost property:', espBytes, 'B / 1997 B max (' + Math.round(espBytes * 100 / 1997) + '%)');
        });
    });

    chain = chain.then(function () {
        return run('N8: pack.cjs + Vetro plugin-host.js checkBundle() + < 528 384 B hard budget', function () {
            var res = packLib.buildBundle(__dirname, { skipBuild: false });
            assert(fs.existsSync(res.outFile), 'Built .vplugin exists');
            assert(res.fileCount <= 20, 'File count <= 20: ' + res.fileCount);
            assert(res.filesBytes < 524288, 'Raw payload < 524288 B: ' + res.filesBytes);
            assert(res.bundleBytes < 528384, 'Serialized bundle < 528384 B: ' + res.bundleBytes);
            console.log('       -> DLL:', res.helperInfo.dllBytes, 'B | gz:', res.helperInfo.gzBytes, 'B | b64:', res.helperInfo.b64Bytes, 'B | .vplugin:', res.bundleBytes, 'B (' + Math.round(res.bundleBytes * 100 / 528384) + '% of budget)');
        });
    });

    chain.then(function () {
        console.log('\nNODE TEST SUMMARY:', passed, 'passed,', failed, 'failed');
        process.exit(failed === 0 ? 0 : 1);
    });
}

main();

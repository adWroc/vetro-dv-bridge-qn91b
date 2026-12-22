'use strict';

var fs = require('fs');
var path = require('path');
var http = require('http');
var configLib = require('./config.js');

var WORK_DIR = '/tmp/vetro-dv-bridge-qn91b-integrated-http';
var DLL_PATH = WORK_DIR + '/dv-bridge.dll';
var RUNTIME_CFG_PATH = WORK_DIR + '/dv-bridge.runtimeconfig.json';
var STATUS_PATH = WORK_DIR + '/status.json';
var HELPER_MARKER = WORK_DIR + '/unified-helper';
var UNIT_NAME = 'vetro-dv-bridge-qn91b-integrated-http';
var DOTNET_BIN = '/usr/bin/dotnet';
var MAX_EXEC_STOP_POST_BYTES = 1997;

function toBuf(str, enc) {
    if (typeof Buffer.from === 'function') {
        try { return Buffer.from(str, enc); } catch (e) {}
    }
    return new Buffer(str, enc);
}

var RUNTIME_CONFIG_JSON = '{\n' +
    '  "runtimeOptions": {\n' +
    '    "tfm": "netcoreapp3.1",\n' +
    '    "rollForward": "Major",\n' +
    '    "framework": {\n' +
    '      "name": "Microsoft.NETCore.App",\n' +
    '      "version": "3.1.0"\n' +
    '    },\n' +
    '    "configProperties": {\n' +
    '      "System.Globalization.Invariant": true,\n' +
    '      "System.GC.Concurrent": false,\n' +
    '      "System.GC.ConserveMemory": 9,\n' +
    '      "System.Runtime.TieredCompilation": false,\n' +
    '      "System.Reflection.Metadata.MetadataUpdater.IsSupported": false,\n' +
    '      "System.Resources.UseSystemResourceKeys": true\n' +
    '    }\n' +
    '  }\n' +
    '}\n';

// Backslash-free POSIX single-quoting (safe under SamsungTvRootAgent)
function shellQuote(s) {
    return "'" + String(s || '').replace(/'/g, "'\"'\"'") + "'";
}

function parseJsonLine(stdout) {
    var lines = String(stdout || '').split(/\r?\n/);
    for (var i = lines.length - 1; i >= 0; i--) {
        var line = lines[i].replace(/^\s+|\s+$/g, '');
        if (line.charAt(0) === '{' && line.charAt(line.length - 1) === '}') {
            try { return JSON.parse(line); } catch (e) {}
        }
    }
    return null;
}

function buildStopUnitOnlyCommand() {
    var unit = UNIT_NAME + '.service';
    return 'u=' + unit + '; ' +
        'st=$(systemctl is-active $u 2>/dev/null || echo inactive); ' +
        'case "$st" in active*|activating*|reloading*) systemctl stop --no-block $u >/dev/null 2>&1 || true ;; esac; ' +
        'i=0; while [ $i -lt 15 ]; do ' +
        'st=$(systemctl is-active $u 2>/dev/null || echo inactive); ' +
        'case "$st" in inactive*|failed*|unknown*|"") break ;; esac; ' +
        '(sleep 0.1 2>/dev/null || sleep 1); i=$((i+1)); done; ' +
        'systemctl reset-failed $u >/dev/null 2>&1 || true; ' +
        'echo "UNIT_STOPPED=$st"';
}

function buildExecStopPostCommand() { return '/bin/true'; }

function buildStopUnitCommand() { return buildStopUnitOnlyCommand() + '; case "$st" in inactive*|failed*|unknown*|"") rm -rf ' + WORK_DIR + ' ;; *) exit 1 ;; esac'; }

function buildSystemdRunArgs(cfg) {
    var norm = configLib.normalize(cfg);
    return [
        'systemd-run',
        '--unit=' + UNIT_NAME,
        '--collect',
        '--no-block',
        '-p', 'TimeoutStopSec=6s',
        '-p', 'Environment=DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 DOTNET_ReadyToRun=1 DOTNET_TieredCompilation=0 COMPlus_TieredCompilation=0',
        '-p', 'StandardOutput=null',
        '-p', 'StandardError=null',
        DOTNET_BIN, DLL_PATH,
        '--serve',
        '--host', '127.0.0.1',
        '--port', String(norm.helperPort),
        '--idle-timeout-sec', String(norm.idleTimeoutSec),
        '--target-nits', String(norm.targetNits),
        '--strip-rpu', norm.stripDvRpu ? '1' : '0',
        '--strip-el', norm.stripProfile7El ? '1' : '0',
        '--profile5-mode', norm.profile5Mode,
        '--transport-mode', norm.transportMode,
        '--status-file', STATUS_PATH
    ];
}

function normalizeCoexistenceState(rawState, mainPid) {
    var st = String(rawState || 'inactive').replace(/^\s+|\s+$/g, '') || 'inactive';
    var pid = parseInt(mainPid, 10) || 0;
    if (st === 'failed' && pid <= 0) return 'inactive';
    return st;
}

function probeHelperHealth(port, timeoutMs) {
    return new Promise(function (resolve) {
        var done = false;
        var req = http.request({
            hostname: '127.0.0.1',
            port: port,
            path: '/internal/health',
            method: 'GET'
        }, function (res) {
            var chunks = [];
            res.on('data', function (c) { chunks.push(c); });
            res.on('end', function () {
                if (done) return;
                done = true;
                var raw = Buffer.concat(chunks).toString('utf8');
                var parsed = null;
                try { parsed = JSON.parse(raw); } catch (e) {}
                resolve({ ok: res.statusCode === 200, statusCode: res.statusCode, body: parsed });
            });
        });
        req.on('error', function () {
            if (done) return;
            done = true;
            resolve({ ok: false });
        });
        req.setTimeout(timeoutMs || 300, function () {
            if (done) return;
            done = true;
            try { req.abort(); } catch (e) {}
            resolve({ ok: false, timedOut: true });
        });
        req.end();
    });
}

function delayMs(ms) {
    return new Promise(function (resolve) { setTimeout(resolve, ms); });
}

function createHelperManager(opts) {
    opts = opts || {};
    var pluginDir = opts.pluginDir || __dirname;
    var execFn = opts.execute;
    var healthFn = typeof opts.probeHealth === 'function' ? opts.probeHealth : probeHelperHealth;
    var log = typeof opts.log === 'function' ? opts.log : function () {};
    var startInFlight = null;
    var stagingInFlight = null;
    var stagedReady = false;

    function ensureExec() {
        if (typeof execFn !== 'function') {
            return Promise.reject(new Error('exec permission unavailable'));
        }
        return Promise.resolve();
    }

    function execChecked(cmd, timeoutMs, label) {
        return ensureExec().then(function () {
            return execFn(cmd, timeoutMs);
        }).then(function (r) {
            if (r && r.timed_out) {
                throw new Error((label || 'exec') + ' timed out');
            }
            if (r && typeof r.exit_code === 'number' && r.exit_code !== 0) {
                var detail = String(r.stderr || r.stdout || '').replace(/\s+/g, ' ').trim();
                throw new Error((label || 'exec') + ' failed (rc=' + r.exit_code + ')' + (detail ? ': ' + detail.slice(0, 180) : ''));
            }
            return r;
        });
    }

    function extractBinary(force) {
        if (!force && stagedReady) return Promise.resolve(true);
        if (stagingInFlight) return stagingInFlight;
        stagingInFlight = ensureExec().then(function () {
            var parts = [1,2,3].map(function(i){return path.join(pluginDir, 'dv-bridge.part'+i+'.b64');});
            if (parts.some(function(p){return !fs.existsSync(p);})) {
                throw new Error('Missing unified helper asset');
            }
            var rtB64 = toBuf(RUNTIME_CONFIG_JSON, 'utf8').toString('base64');
            var cmd = 'set -e; mkdir -p ' + WORK_DIR + '; chmod 0755 ' + WORK_DIR + '; ' +
                'chsmack -a "_" ' + WORK_DIR + ' >/dev/null 2>&1 || true; ' +
                'printf %s ' + shellQuote(rtB64) + ' | base64 -d > ' + RUNTIME_CFG_PATH + '.tmp; ' +
                'chsmack -a "_" ' + RUNTIME_CFG_PATH + '.tmp >/dev/null 2>&1 || true; ' +
                'mv -f ' + RUNTIME_CFG_PATH + '.tmp ' + RUNTIME_CFG_PATH + '; ' +
                'rm -f ' + HELPER_MARKER + '; cat ' + parts.map(shellQuote).join(' ') + ' | base64 -d | gzip -dc > ' + DLL_PATH + '.tmp; test -s ' + DLL_PATH + '.tmp; ' +
                'chmod 0644 ' + DLL_PATH + '.tmp; ' +
                'chsmack -a "_" ' + DLL_PATH + '.tmp >/dev/null 2>&1 || true; ' +
                'mv -f ' + DLL_PATH + '.tmp ' + DLL_PATH + '; touch ' + HELPER_MARKER + '; ' +
                'echo "EXTRACTED_BYTES=$(wc -c < ' + DLL_PATH + ')"';
            return execChecked(cmd, 15000, 'extractBinary').then(function (r) {
                stagedReady = true;
                stagingInFlight = null;
                log('helper staged in RAM tmpfs: ' + String((r && r.stdout) || '').replace(/\s+/g, ' ').trim());
                return true;
            });
        }).catch(function (err) {
            stagingInFlight = null;
            stagedReady = false;
            throw err;
        });
        return stagingInFlight;
    }

    function stageBinaryInBackground() {
        if (typeof execFn !== 'function') return Promise.resolve(false);
        return extractBinary(false).catch(function (err) {
            log('background pre-stage skipped: ' + String(err && err.message || err));
            return false;
        });
    }

    function runOneShot(cliArgs, timeoutMs, label) {
        if (['--preflight', '--self-test', '--probe-url'].indexOf(cliArgs[0]) < 0) return Promise.reject(new Error('Stage 2 blocked'));
        return ensureExec().then(function () {
            var argList = [];
            for (var i = 0; i < cliArgs.length; i++) {
                var a = String(cliArgs[i]);
                argList.push(/^[A-Za-z0-9_./:=+-]+$/.test(a) ? a : shellQuote(a));
            }
            var runCmd = 'DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 DOTNET_TieredCompilation=0 COMPlus_TieredCompilation=0 ' +
                DOTNET_BIN + ' ' + DLL_PATH + ' ' + argList.join(' ');
            var checkCmd = 'if [ -f ' + DLL_PATH + ' ] && [ -f ' + RUNTIME_CFG_PATH + ' ] && [ -f ' + HELPER_MARKER + ' ]; then ' +
                runCmd + '; else echo \'{"ok":false,"error":"helper-not-staged"}\'; fi';
            return execFn(checkCmd, timeoutMs || 15000).then(function (r) {
                var parsed = parseJsonLine(r && r.stdout);
                if (parsed && parsed.error === 'helper-not-staged') {
                    stagedReady = false;
                    return extractBinary(true).then(function () {
                        return execFn(runCmd, timeoutMs || 15000);
                    }).then(function (r2) {
                        var parsed2 = parseJsonLine(r2 && r2.stdout);
                        if (!parsed2) {
                            throw new Error((label || 'oneShot') + ': unparseable reply: ' + String((r2 && (r2.stderr || r2.stdout)) || '').slice(0, 160));
                        }
                        return parsed2;
                    });
                }
                if (!parsed) {
                    throw new Error((label || 'oneShot') + ': unparseable reply: ' + String((r && (r.stderr || r.stdout)) || '').slice(0, 160));
                }
                stagedReady = true;
                return parsed;
            });
        });
    }

    function runPreflight(cfg) {
        var norm = configLib.normalize(cfg);
        return runOneShot(['--preflight', '--target-nits', String(norm.targetNits), '--profile5-mode', norm.profile5Mode], 15000, 'preflight');
    }

    function runSelfTest(cfg) {
        var norm = configLib.normalize(cfg);
        return runOneShot(['--self-test', '--target-nits', String(norm.targetNits)], 15000, 'selfTest');
    }

    function runProbeUrl(sourceUrl, cfg) {
        var norm = configLib.normalize(cfg);
        return runOneShot(['--probe-url', String(sourceUrl || ''), '--target-nits', String(norm.targetNits)], 15000, 'probeUrl');
    }

    function runVerifyStock() {
        return Promise.resolve({ok:false,error:'Stage 2 disabled in this build'});
    }

    function runRestoreAll() {
        return Promise.resolve({ok:false,error:'Stage 2 disabled in this build'});
    }

    function readStatus() {
        return ensureExec().then(function () {
            var cmd = 'u=$(systemctl is-active ' + UNIT_NAME + '.service 2>/dev/null || echo inactive); echo "UNIT=${u:-inactive}"; ' +
                'a=$(systemctl is-active vetro-audio-bridge.service 2>/dev/null || echo inactive); ' +
                'apid=$(systemctl show -p MainPID --value vetro-audio-bridge.service 2>/dev/null || echo 0); ' +
                's=$(systemctl is-active vetro-spatial-bridge.service 2>/dev/null || echo inactive); ' +
                'l=$(systemctl is-active vetro-lldv-bridge.service 2>/dev/null || echo inactive); ' +
                'echo "AUDIO=${a:-inactive} AUDIO_PID=${apid:-0} SPATIAL=${s:-inactive} LLDV=${l:-inactive}"; ' +
                'if [ -f ' + DLL_PATH + ' ] && [ -f ' + RUNTIME_CFG_PATH + ' ] && [ -f ' + HELPER_MARKER + ' ]; then echo "STAGED=1"; else echo "STAGED=0"; fi; ' +
                'if [ -f ' + STATUS_PATH + ' ]; then cat ' + STATUS_PATH + '; fi';
            return execFn(cmd, 4000).then(function (r) {
                var out = String((r && r.stdout) || '');
                var mUnit = /UNIT=([^\r\n]+)/.exec(out);
                var mAudio = /AUDIO=([^\s\r\n]+)/.exec(out);
                var mAudioPid = /AUDIO_PID=(\d+)/.exec(out);
                var mSpatial = /SPATIAL=([^\s\r\n]+)/.exec(out);
                var mLldv = /LLDV=([^\s\r\n]+)/.exec(out);
                var mStaged = /STAGED=([01])/.exec(out);
                if (mStaged) stagedReady = mStaged[1] === '1';
                return {
                    unitState: mUnit ? mUnit[1].replace(/^\s+|\s+$/g, '') : 'inactive',
                    audioBridgeState: normalizeCoexistenceState(mAudio ? mAudio[1] : 'inactive', mAudioPid ? mAudioPid[1] : 0),
                    spatialBridgeState: mSpatial ? mSpatial[1] : 'inactive',
                    lldvBridgeState: mLldv ? mLldv[1] : 'inactive',
                    staged: stagedReady,
                    helper: parseJsonLine(out)
                };
            });
        });
    }

    function stopHelper() {
        return ensureExec().then(function () {
            return execChecked(buildStopUnitCommand(), 8000, 'stopHelper').then(function (r) {
                stagedReady = false;
                log('helper stopped & RAM tmpfs cleaned');
                return { ok: true, output: String((r && r.stdout) || '').trim() };
            });
        });
    }

    function waitForHealthy(port, deadlineMs, nits) {
        var start = Date.now();
        function attempt() {
            return healthFn(port, 300).then(function (h) {
                if (h && h.ok) {if(!safeHealth(h,port,nits))throw Error('Unexpected HTTP helper; stop other bridges first');return h;}
                if (Date.now() - start >= deadlineMs) {
                    throw new Error('on-demand helper did not become ready on 127.0.0.1:' + port + ' within ' + deadlineMs + 'ms');
                }
                return delayMs(75).then(attempt);
            });
        }
        return attempt();
    }

    function safeHealth(h,port,nits) {
        return !!(h&&h.ok&&h.body&&h.body.ok===true&&h.body.port===port&&h.body.transportMode==='http-proxy'&&h.body.stage2HookActive===false&&h.body.mmioWrites===0&&h.body.targetPeakNits===nits&&h.body.httpHelperRevision==='0.1.0'&&h.body.httpHelperAbi===20&&h.body.unifiedHelper===true);
    }

    function ensureServerRunning(cfg) {
        var norm = configLib.normalize(cfg);
        return healthFn(norm.helperPort, 250).then(function (h) {
            if (h && h.ok) {if(!safeHealth(h,norm.helperPort,norm.targetNits))throw Error('Unexpected HTTP helper; stop other bridges first');return h;}
            if (startInFlight) return startInFlight;

            var t0 = Date.now();
            startInFlight = extractBinary(false).then(function () {
                var args = buildSystemdRunArgs(norm);
                var parts = [];
                for (var i = 0; i < args.length; i++) {
                    var a = String(args[i]);
                    parts.push(/^[A-Za-z0-9_./:=+-]+$/.test(a) ? a : shellQuote(a));
                }
                var runCmd = 'systemctl reset-failed ' + UNIT_NAME + '.service >/dev/null 2>&1 || true; ' + parts.join(' ');
                var guardedCmd = 'if [ ! -f ' + DLL_PATH + ' ] || [ ! -f ' + RUNTIME_CFG_PATH + ' ] || [ ! -f ' + HELPER_MARKER + ' ]; then echo "NEED_RESTAGE"; exit 42; fi; ' + runCmd;
                return execChecked(guardedCmd, 12000, 'startOnDemandHelper').catch(function (err) {
                    var msg = String(err && err.message || err);
                    if (/rc=42|NEED_RESTAGE/i.test(msg)) {
                        stagedReady = false;
                        return extractBinary(true).then(function () {
                            return execChecked(runCmd, 12000, 'startOnDemandHelperRestaged');
                        });
                    }
                    if (!/already exists|unitexists|file exists/i.test(msg)) throw err;
                    return healthFn(norm.helperPort, 300).then(function (h2) {
                        if (h2 && h2.ok) {if(!safeHealth(h2,norm.helperPort,norm.targetNits))throw Error('Unexpected HTTP helper; stop other bridges first');return { alreadyRunning: true };}
                        return execChecked(buildStopUnitOnlyCommand(), 5000, 'stopUnitOnly').then(function () {
                            return execChecked(runCmd, 12000, 'startOnDemandHelperRetry');
                        });
                    });
                });
            }).then(function () {
                return waitForHealthy(norm.helperPort, 12000,norm.targetNits);
            }).then(function (hReady) {
                log('on-demand helper ready on 127.0.0.1:' + norm.helperPort + ' in ' + (Date.now() - t0) + ' ms (idle exit ' + norm.idleTimeoutSec + 's)');
                startInFlight = null;
                return hReady;
            }, function (err) {
                startInFlight = null;
                throw err;
            });

            return startInFlight;
        });
    }

    function isStaged() { return stagedReady; }

    return {
        WORK_DIR: WORK_DIR,
        DLL_PATH: DLL_PATH,
        STATUS_PATH: STATUS_PATH,
        UNIT_NAME: UNIT_NAME,
        extractBinary: extractBinary,
        stageBinaryInBackground: stageBinaryInBackground,
        isStaged: isStaged,
        runPreflight: runPreflight,
        runSelfTest: runSelfTest,
        runProbeUrl: runProbeUrl,
        runVerifyStock: runVerifyStock,
        runRestoreAll: runRestoreAll,
        readStatus: readStatus,
        stopHelper: stopHelper,
        ensureServerRunning: ensureServerRunning
    };
}

module.exports = {
    WORK_DIR: WORK_DIR,
    DLL_PATH: DLL_PATH,
    STATUS_PATH: STATUS_PATH,
    UNIT_NAME: UNIT_NAME,
    MAX_EXEC_STOP_POST_BYTES: MAX_EXEC_STOP_POST_BYTES,
    RUNTIME_CONFIG_JSON: RUNTIME_CONFIG_JSON,
    shellQuote: shellQuote,
    parseJsonLine: parseJsonLine,
    buildExecStopPostCommand: buildExecStopPostCommand,
    buildSystemdRunArgs: buildSystemdRunArgs,
    buildStopUnitOnlyCommand: buildStopUnitOnlyCommand,
    buildStopUnitCommand: buildStopUnitCommand,
    normalizeCoexistenceState: normalizeCoexistenceState,
    probeHelperHealth: probeHelperHealth,
    createHelperManager: createHelperManager
};

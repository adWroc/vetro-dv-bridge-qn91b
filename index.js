'use strict';

var http = require('http');
var configLib = require('./config.js');
var addressLib = require('./address.js');
var helperLib = require('./helper-manager.js');
var diagnostics = require('./diagnostics.js');
var ui = require('./ui.js');

var VERSION = '0.1.0-beta.2';
var MAX_BODY = 16384;
var MAX_SOURCE_URL = 2048;

function readJsonBody(req, maxBytes) {
    return new Promise(function (resolve, reject) {
        var chunks = [];
        var total = 0;
        var done = false;
        req.on('data', function (chunk) {
            if (done) return;
            total += chunk.length;
            if (total > maxBytes) {
                done = true;
                reject(new Error('body too large'));
                return;
            }
            chunks.push(chunk);
        });
        req.on('end', function () {
            if (done) return;
            done = true;
            var raw = Buffer.concat(chunks).toString('utf8').replace(/^\s+|\s+$/g, '');
            if (!raw) { resolve({}); return; }
            try { resolve(JSON.parse(raw)); } catch (e) { reject(new Error('invalid JSON')); }
        });
        req.on('error', function (err) {
            if (done) return;
            done = true;
            reject(err);
        });
    });
}

function sendJson(res, code, obj) {
    if (res.writableEnded || res.finished) return;
    var body = JSON.stringify(obj);
    res.writeHead(code, {
        'Content-Type': 'application/json; charset=utf-8',
        'Cache-Control': 'no-store'
    });
    res.end(body);
}

function sendHtml(res, code, html) {
    if (res.writableEnded || res.finished) return;
    res.writeHead(code, {
        'Content-Type': 'text/html; charset=utf-8',
        'Cache-Control': 'no-store'
    });
    res.end(html);
}

function parseRequestTarget(rawTarget) {
    var s = String(rawTarget || '/');
    var qIdx = s.indexOf('?');
    var pathname = qIdx >= 0 ? s.slice(0, qIdx) : s;
    var search = qIdx >= 0 ? s.slice(qIdx) : '';
    var query = {};
    if (qIdx >= 0 && qIdx + 1 < s.length) {
        var pairs = s.slice(qIdx + 1).split('&');
        for (var i = 0; i < pairs.length; i++) {
            var p = pairs[i];
            if (!p) continue;
            var eq = p.indexOf('=');
            var k = eq >= 0 ? p.slice(0, eq) : p;
            var v = eq >= 0 ? p.slice(eq + 1) : '';
            try { k = decodeURIComponent(k.replace(/\+/g, ' ')); } catch (e) {}
            try { v = decodeURIComponent(v.replace(/\+/g, ' ')); } catch (e) {}
            query[k] = v;
        }
    }
    return { pathname: pathname || '/', search: search, query: query };
}

function validateSourceUrl(rawUrl) {
    var s = String(rawUrl || '').replace(/^\s+|\s+$/g, '');
    if (!s || s.length > MAX_SOURCE_URL) return { ok: false, error: 'missing-or-long-url' };
    if (/[\u0000-\u001f\u007f]/.test(s)) return { ok: false, error: 'invalid-url-chars' };
    if (!/^https?:\/\/[^/\s]+/i.test(s)) return { ok: false, error: 'only-http-https-supported' };
    return { ok: true, url: s };
}

module.exports = function (ctx) {
    ctx = ctx || {};
    var logs = [];
    var running = false;
    var lastError = null;
    var lastPreflight = null;
    var lastSelfTest = null;
    var lastDiagnosticReport = '';
    var lastStatus = {
        unitState: 'inactive',
        audioBridgeState: 'inactive',
        spatialBridgeState: 'inactive',
        lldvBridgeState: 'inactive',
        staged: false,
        helper: null
    };
    var proxyServer = null;
    var proxyListening = false;
    var proxyPortBound = 0;
    var activeStreams = 0;
    var totalStreamsServed = 0;
    var queue = Promise.resolve();

    function noop() {}
    function serial(fn) {
        var p = queue.then(fn, fn);
        queue = p.then(noop, noop);
        return p;
    }

    function log(msg) {
        var line = new Date().toISOString().slice(11, 19) + ' ' + String(msg);
        logs.push(line);
        if (logs.length > 80) logs.shift();
    }

    function readRawConfig() {
        try {
            if (ctx.config && typeof ctx.config.get === 'function') {
                return ctx.config.get();
            }
        } catch (e) {}
        return {};
    }

    function getConfig() {
        return configLib.normalize(readRawConfig());
    }

    function saveConfig(patch) {
        patch = patch && typeof patch === 'object' ? patch : {};
        var cur = getConfig();
        var merged = {};
        var ck = Object.keys(cur);
        for (var i = 0; i < ck.length; i++) merged[ck[i]] = cur[ck[i]];
        var pk = Object.keys(patch);
        for (var j = 0; j < pk.length; j++) merged[pk[j]] = patch[pk[j]];
        var next = configLib.normalize(merged);
        if (ctx.config && typeof ctx.config.set === 'function') {
            try { ctx.config.set(next); } catch (e) { log('config save error: ' + (e && e.message || e)); }
        }
        return next;
    }

    var helper = helperLib.createHelperManager({
        pluginDir: ctx.dir || __dirname,
        execute: ctx.execute,
        probeHealth: ctx.probeHealth,
        log: log
    });

    function proxyToHelper(req, res, cfg, helperPath) {
        activeStreams++;
        totalStreamsServed++;
        var settled = false;
        function finish() {
            if (settled) return;
            settled = true;
            if (activeStreams > 0) activeStreams--;
        }

        helper.ensureServerRunning(cfg).then(function () {
            var fwdHeaders = {};
            if (req.headers && req.headers.range) fwdHeaders.range = req.headers.range;
            if (req.headers && req.headers['user-agent']) fwdHeaders['user-agent'] = req.headers['user-agent'];
            fwdHeaders['x-vetro-local'] = '1';

            var upReq = http.request({
                hostname: '127.0.0.1',
                port: cfg.helperPort,
                path: helperPath,
                method: req.method || 'GET',
                headers: fwdHeaders
            }, function (upRes) {
                var outHeaders = {};
                var keys = Object.keys(upRes.headers || {});
                for (var i = 0; i < keys.length; i++) {
                    var k = keys[i];
                    if (k === 'connection' || k === 'keep-alive') continue;
                    outHeaders[k] = upRes.headers[k];
                }
                outHeaders['Access-Control-Allow-Origin'] = '*';
                res.writeHead(upRes.statusCode || 200, outHeaders);
                upRes.pipe(res);
                upRes.on('end', finish);
                upRes.on('close', finish);
                upRes.on('error', function () {
                    finish();
                    try { res.end(); } catch (e) {}
                });
            });

            upReq.on('error', function (err) {
                finish();
                lastError = 'helper proxy error: ' + String(err && err.message || err);
                log(lastError);
                sendJson(res, 502, { ok: false, error: lastError });
            });

            req.on('close', function () {
                finish();
                try { upReq.abort(); } catch (e) {}
            });

            upReq.end();
        }).catch(function (err) {
            finish();
            lastError = String(err && err.message || err);
            log('ensureServerRunning failed: ' + lastError);
            sendJson(res, 503, { ok: false, error: lastError });
        });
    }

    function handleProxyRequest(req, res) {
        if (!addressLib.isLocalRequest(req)) {
            sendJson(res, 403, { ok: false, error: 'local-only' });
            return;
        }
        if (req.method === 'OPTIONS') {
            res.writeHead(204, {
                'Access-Control-Allow-Origin': '*',
                'Access-Control-Allow-Methods': 'GET, HEAD, OPTIONS',
                'Access-Control-Allow-Headers': 'Range, Content-Type'
            });
            res.end();
            return;
        }

        var parsed = parseRequestTarget(req.url);
        var cfg = getConfig();

        if (parsed.pathname === '/dv/health' || parsed.pathname === '/health') {
            sendJson(res, 200, {
                ok: true,
                plugin: 'dv-bridge',
                version: VERSION,
                enabled: cfg.enabled,
                listenPort: proxyPortBound || cfg.listenPort,
                helperPort: cfg.helperPort,
                targetNits: cfg.targetNits,
                transportMode: cfg.transportMode,
                profile5Mode: cfg.profile5Mode,
                activeStreams: activeStreams,
                totalStreamsServed: totalStreamsServed,
                helperStaged: helper.isStaged(),
                mmioWrites: 0
            });
            return;
        }

        if (!cfg.enabled) {
            sendJson(res, 503, { ok: false, error: 'dv-bridge-disabled' });
            return;
        }

        if (parsed.pathname === '/dv/probe') {
            var pv = validateSourceUrl(parsed.query.url);
            if (!pv.ok) {
                sendJson(res, 400, { ok: false, error: pv.error });
                return;
            }
            proxyToHelper(req, res, cfg, '/dv/probe?url=' + encodeURIComponent(pv.url) + '&targetNits=' + cfg.targetNits);
            return;
        }

        if (parsed.pathname === '/dv/stream' || parsed.pathname === '/dv/stream.mkv' || parsed.pathname === '/dv/stream.mp4') {
            var sv = validateSourceUrl(parsed.query.url);
            if (!sv.ok) {
                sendJson(res, 400, { ok: false, error: sv.error });
                return;
            }
            var qs = '?url=' + encodeURIComponent(sv.url) +
                '&targetNits=' + (parsed.query.targetNits || cfg.targetNits) +
                '&stripRpu=' + (cfg.stripDvRpu ? '1' : '0') +
                '&stripEl=' + (cfg.stripProfile7El ? '1' : '0') +
                '&profile5Mode=' + encodeURIComponent(cfg.profile5Mode);
            if (parsed.query.start) qs += '&start=' + encodeURIComponent(parsed.query.start);
            proxyToHelper(req, res, cfg, parsed.pathname + qs);
            return;
        }

        sendJson(res, 404, { ok: false, error: 'not-found' });
    }

    function stopLocalProxy() {
        return new Promise(function (resolve) {
            if (!proxyServer) {
                proxyListening = false;
                proxyPortBound = 0;
                resolve();
                return;
            }
            var srv = proxyServer;
            proxyServer = null;
            proxyListening = false;
            proxyPortBound = 0;
            try {
                srv.close(function () { resolve(); });
            } catch (e) {
                resolve();
            }
        });
    }

    function startLocalProxy(port) {
        return stopLocalProxy().then(function () {
            return new Promise(function (resolve, reject) {
                var srv = http.createServer(handleProxyRequest);
                var settled = false;
                srv.on('error', function (err) {
                    if (!settled) {
                        settled = true;
                        reject(err);
                    } else {
                        lastError = 'proxy error: ' + String(err && err.message || err);
                        log(lastError);
                    }
                });
                srv.listen(port, '0.0.0.0', function () {
                    if (settled) return;
                    settled = true;
                    proxyServer = srv;
                    proxyListening = true;
                    var addr = srv.address();
                    proxyPortBound = addr && addr.port ? addr.port : port;
                    log('local DV proxy listening on :' + proxyPortBound + ' (local-only guard active, 0 helper RAM at idle)');
                    resolve(proxyPortBound);
                });
            });
        });
    }

    function buildStatusPayload() {
        var cfg = getConfig();
        var port = proxyPortBound || cfg.listenPort;
        var lanIp = addressLib.primaryLanIpv4();
        return {
            ok: true,
            plugin: 'dv-bridge',
            version: VERSION,
            running: running,
            enabled: cfg.enabled,
            proxyListening: proxyListening,
            listenPort: port,
            helperPort: cfg.helperPort,
            endpointUrl: 'http://127.0.0.1:' + port + '/dv/stream?url=',
            lanEndpointUrl: lanIp ? ('http://' + lanIp + ':' + port + '/dv/stream?url=') : null,
            activeStreams: activeStreams,
            totalStreamsServed: totalStreamsServed,
            config: cfg,
            helperUnitState: lastStatus.unitState,
            helperStaged: lastStatus.staged || helper.isStaged(),
            helperTelemetry: lastStatus.helper,
            coexistence: {
                audioBridge: lastStatus.audioBridgeState,
                spatialBridge: lastStatus.spatialBridgeState,
                lldvBridge: lastStatus.lldvBridgeState
            },
            modules: {
                top1Hdr10Plus: 'active-mvp',
                stage2MuseVideoHook: cfg.transportMode === 'layer0a-muse' ? 'active-layer0a-dvde-zero-collision' : 'ready-standby-http-proxy',
                top2Profile5Pq: cfg.profile5Mode === 'pq-bridge' ? 'active-opt-in-ram-only' : 'standby-opt-in-0-mmio'
            },
            lastPreflight: lastPreflight,
            lastSelfTest: lastSelfTest,
            lastError: lastError,
            logs: logs.slice(-25)
        };
    }

    function refreshStatus() {
        if (typeof ctx.execute !== 'function') return Promise.resolve();
        return helper.readStatus().then(function (st) {
            lastStatus = st;
        }).catch(function () {});
    }

    function applyConfigLifecycle(cfg) {
        if (!running) return Promise.resolve();
        if (cfg.enabled) {
            return startLocalProxy(cfg.listenPort).then(function () {
                if (cfg.transportMode === 'layer0a-muse' && typeof ctx.execute === 'function') {
                    return helper.ensureServerRunning(cfg).catch(function (err) {
                        lastError = String(err && err.message || err);
                        log('Stage 2 Layer-0A start failed (HTTP proxy fallback still active): ' + lastError);
                    });
                }
                helper.stageBinaryInBackground();
            }).then(function () {
                return refreshStatus();
            }).catch(function (err) {
                lastError = String(err && err.message || err);
                log('failed to start proxy: ' + lastError);
            });
        }
        return stopLocalProxy().then(function () {
            if (typeof ctx.execute === 'function') {
                return helper.stopHelper().catch(function () {});
            }
        }).then(function () {
            return refreshStatus();
        });
    }

    return {
        start: function () {
            return serial(function () {
                running = true;
                lastError = null;
                var cfg = getConfig();
                log('dv-bridge v' + VERSION + ' starting (enabled=' + cfg.enabled + ', port=' + cfg.listenPort + ', targetNits=' + cfg.targetNits + ')');
                return applyConfigLifecycle(cfg);
            });
        },

        stop: function () {
            return serial(function () {
                running = false;
                return stopLocalProxy().then(function () {
                    if (typeof ctx.execute === 'function') {
                        return helper.stopHelper().catch(function () {});
                    }
                }).then(function () {
                    log('dv-bridge stopped cleanly');
                });
            });
        },

        status: function () {
            var cfg = getConfig();
            if (!running) return { state: 'stopped', summary: 'Stopped' };
            if (!cfg.enabled) return { state: 'idle', summary: 'Disabled (0 MB idle)' };
            return {
                state: proxyListening ? 'running' : 'error',
                summary: proxyListening
                    ? ('Ready :' + (proxyPortBound || cfg.listenPort) + ' (' + cfg.targetNits + ' nit HDR10+)')
                    : ('Error: ' + (lastError || 'proxy not bound'))
            };
        },

        route: function (req, res, subPath) {
            var parsed = parseRequestTarget(subPath || '');
            var clean = parsed.pathname.replace(/^\/+/, '').replace(/^api\//, '');
            var method = (req.method || 'GET').toUpperCase();

            if (method === 'GET' && (clean === '' || clean === 'ui' || clean === 'index.html')) {
                sendHtml(res, 200, ui.renderPage({ version: VERSION }));
                return true;
            }

            if (method === 'GET' && clean === 'status') {
                refreshStatus().then(function () { sendJson(res, 200, buildStatusPayload()); });
                return true;
            }

            if (method === 'POST' && clean === 'config') {
                readJsonBody(req, MAX_BODY).then(function (body) {
                    return serial(function () {
                        var prev = getConfig();
                        var next = saveConfig(body);
                        var needProxyRestart = prev.enabled !== next.enabled ||
                            prev.listenPort !== next.listenPort ||
                            prev.helperPort !== next.helperPort;
                        var needHelperRestart = prev.profile5Mode !== next.profile5Mode ||
                            prev.transportMode !== next.transportMode ||
                            prev.idleTimeoutSec !== next.idleTimeoutSec ||
                            prev.targetNits !== next.targetNits ||
                            prev.stripDvRpu !== next.stripDvRpu ||
                            prev.stripProfile7El !== next.stripProfile7El;
                        if (needProxyRestart) {
                            return applyConfigLifecycle(next).then(function () {
                                sendJson(res, 200, buildStatusPayload());
                            });
                        }
                        if (needHelperRestart && typeof ctx.execute === 'function') {
                            return helper.stopHelper().catch(function () {}).then(function () {
                                if (next.enabled && next.transportMode === 'layer0a-muse') {
                                    return helper.ensureServerRunning(next).catch(function (err) {
                                        lastError = String(err && err.message || err);
                                    });
                                }
                            }).then(function () {
                                return refreshStatus();
                            }).then(function () {
                                sendJson(res, 200, buildStatusPayload());
                            });
                        }
                        return refreshStatus().then(function () {
                            sendJson(res, 200, buildStatusPayload());
                        });
                    });
                }).catch(function (err) {
                    sendJson(res, 400, { ok: false, error: String(err && err.message || err) });
                });
                return true;
            }

            if (method === 'POST' && clean === 'preflight') {
                serial(function () {
                    var cfg = getConfig();
                    return helper.runPreflight(cfg).then(function (resObj) {
                        lastPreflight = resObj;
                        lastError = null;
                        log('preflight OK (module1Ready=' + Boolean(resObj && resObj.module1Ready) + ')');
                        return refreshStatus().then(function () {
                            sendJson(res, 200, { ok: true, preflight: resObj, status: buildStatusPayload() });
                        });
                    });
                }).catch(function (err) {
                    lastError = String(err && err.message || err);
                    sendJson(res, 500, { ok: false, error: lastError });
                });
                return true;
            }

            if (method === 'POST' && clean === 'self-test') {
                serial(function () {
                    var cfg = getConfig();
                    return helper.runSelfTest(cfg).then(function (resObj) {
                        lastSelfTest = resObj;
                        lastError = null;
                        log('self-test ' + (resObj && resObj.ok ? 'PASS' : 'FAIL'));
                        return refreshStatus().then(function () {
                            sendJson(res, 200, { ok: Boolean(resObj && resObj.ok), selfTest: resObj, status: buildStatusPayload() });
                        });
                    });
                }).catch(function (err) {
                    lastError = String(err && err.message || err);
                    sendJson(res, 500, { ok: false, error: lastError });
                });
                return true;
            }

            if (method === 'POST' && clean === 'probe') {
                readJsonBody(req, MAX_BODY).then(function (body) {
                    var v = validateSourceUrl(body && body.url);
                    if (!v.ok) {
                        sendJson(res, 400, { ok: false, error: v.error });
                        return;
                    }
                    var cfg = getConfig();
                    return helper.runProbeUrl(v.url, cfg).then(function (probe) {
                        sendJson(res, 200, { ok: Boolean(probe && probe.ok), probe: probe });
                    });
                }).catch(function (err) {
                    sendJson(res, 500, { ok: false, error: String(err && err.message || err) });
                });
                return true;
            }

            if (method === 'POST' && clean === 'stop') {
                serial(function () {
                    return helper.stopHelper().then(function (r) {
                        lastStatus.unitState = 'inactive';
                        lastStatus.staged = false;
                        sendJson(res, 200, { ok: true, result: r, status: buildStatusPayload() });
                    });
                }).catch(function (err) {
                    sendJson(res, 500, { ok: false, error: String(err && err.message || err) });
                });
                return true;
            }

            if (method === 'POST' && clean === 'verify-stock') {
                serial(function () {
                    return helper.runVerifyStock().then(function (v) {
                        return refreshStatus().then(function () {
                            sendJson(res, 200, { ok: Boolean(v && v.ok), verifyStock: v, status: buildStatusPayload() });
                        });
                    });
                }).catch(function (err) {
                    sendJson(res, 500, { ok: false, error: String(err && err.message || err) });
                });
                return true;
            }

            if (method === 'POST' && clean === 'restore') {
                serial(function () {
                    return helper.stopHelper().catch(function () {}).then(function () {
                        return helper.runRestoreAll();
                    }).then(function (r) {
                        lastStatus.unitState = 'inactive';
                        sendJson(res, 200, { ok: Boolean(r && r.ok), restore: r, status: buildStatusPayload() });
                    });
                }).catch(function (err) {
                    sendJson(res, 500, { ok: false, error: String(err && err.message || err) });
                });
                return true;
            }

            if (method === 'POST' && clean === 'diagnostics/report') {
                serial(function () {
                    var cfg = getConfig();
                    var probeP = typeof ctx.execute === 'function'
                        ? ctx.execute(diagnostics.buildDiagnosticsProbeCommand(), 10000)
                        : Promise.resolve({ stdout: '(exec unavailable)' });
                    return probeP.then(function (r) {
                        var report = diagnostics.formatReport({
                            version: VERSION,
                            enabled: cfg.enabled,
                            proxyListening: proxyListening,
                            listenPort: proxyPortBound || cfg.listenPort,
                            helperPort: cfg.helperPort,
                            targetNits: cfg.targetNits,
                            stripDvRpu: cfg.stripDvRpu,
                            stripProfile7El: cfg.stripProfile7El,
                            profile5Mode: cfg.profile5Mode,
                            transportMode: cfg.transportMode,
                            helperUnitState: lastStatus.unitState,
                            helperStaged: lastStatus.staged || helper.isStaged(),
                            audioBridgeState: lastStatus.audioBridgeState,
                            spatialBridgeState: lastStatus.spatialBridgeState,
                            lldvBridgeState: lastStatus.lldvBridgeState,
                            probeOutput: (r && (r.stdout || r.stderr)) || ''
                        });
                        lastDiagnosticReport = report;
                        sendJson(res, 200, { ok: true, report: report, bytes: Buffer.byteLength(report, 'utf8') });
                    });
                }).catch(function (err) {
                    sendJson(res, 500, { ok: false, error: String(err && err.message || err) });
                });
                return true;
            }

            if (method === 'GET' && clean === 'diagnostics/report.txt') {
                if (!lastDiagnosticReport) {
                    sendJson(res, 404, { ok: false, error: 'no-report-yet' });
                    return true;
                }
                res.writeHead(200, {
                    'Content-Type': 'text/plain; charset=utf-8',
                    'Cache-Control': 'no-store'
                });
                res.end(lastDiagnosticReport);
                return true;
            }

            return false;
        }
    };
};

module.exports._validateSourceUrl = validateSourceUrl;
module.exports._parseRequestTarget = parseRequestTarget;
module.exports.VERSION = VERSION;

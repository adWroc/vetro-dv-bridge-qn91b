'use strict';

var DEFAULTS = {
    enabled: false,
    listenPort: 47726,
    helperPort: 47727,
    targetNits: 1700,
    idleTimeoutSec: 15,
    stripDvRpu: true,
    stripProfile7El: true,
    profile5Mode: 'passthrough',
    transportMode: 'http-proxy'
};

var VALID_FEL_MODES = ["live-buffer"];
function validFelMode(v){return typeof v==="string"&&VALID_FEL_MODES.indexOf(v)>=0;}
var VALID_TARGET_NITS = [400, 600, 1000, 1300, 1500, 1600, 1700, 1800, 2000];
function validTargetNits(v) { return typeof v === "number" && VALID_TARGET_NITS.indexOf(v) >= 0; }
var VALID_PROFILE5_MODES = ['passthrough'];
var VALID_TRANSPORT_MODES = ['http-proxy'];

function clampInt(val, min, max, fallback) {
    var n = typeof val === 'number' ? val : parseInt(val, 10);
    if (isNaN(n) || !isFinite(n)) return fallback;
    n = Math.round(n);
    if (n < min) return min;
    if (n > max) return max;
    return n;
}

function normalize(raw) {
    raw = raw && typeof raw === 'object' ? raw : {};

    var listenPort = clampInt(
        raw.listenPort !== undefined ? raw.listenPort : DEFAULTS.listenPort,
        1024, 65534, DEFAULTS.listenPort
    );
    var helperPort = clampInt(
        raw.helperPort !== undefined ? raw.helperPort : (listenPort === 65534 ? 65533 : listenPort + 1),
        1024, 65535, DEFAULTS.helperPort
    );
    if (helperPort === listenPort) {
        helperPort = listenPort < 65535 ? listenPort + 1 : listenPort - 1;
    }

    var targetNits = clampInt(
        raw.targetNits !== undefined ? raw.targetNits : DEFAULTS.targetNits,
        100, 4000, DEFAULTS.targetNits
    );
    var idleTimeoutSec = clampInt(
        raw.idleTimeoutSec !== undefined ? raw.idleTimeoutSec : DEFAULTS.idleTimeoutSec,
        5, 120, DEFAULTS.idleTimeoutSec
    );

    var profile5Mode = String(raw.profile5Mode || DEFAULTS.profile5Mode).toLowerCase();
    if (VALID_PROFILE5_MODES.indexOf(profile5Mode) < 0) profile5Mode = DEFAULTS.profile5Mode;

    var transportMode = String(raw.transportMode || DEFAULTS.transportMode).toLowerCase();
    if (VALID_TRANSPORT_MODES.indexOf(transportMode) < 0) transportMode = DEFAULTS.transportMode;

    return {
        enabled: raw.enabled === true,
        listenPort: DEFAULTS.listenPort,
        helperPort: DEFAULTS.helperPort,
        targetNits: targetNits,
        idleTimeoutSec: idleTimeoutSec,
        stripDvRpu: raw.stripDvRpu !== false,
        stripProfile7El: raw.stripProfile7El !== false,
        profile5Mode: DEFAULTS.profile5Mode,
        transportMode: DEFAULTS.transportMode
    };
}

module.exports = {
    DEFAULTS: DEFAULTS,
    VALID_TARGET_NITS: VALID_TARGET_NITS,
    VALID_FEL_MODES: VALID_FEL_MODES,
    validFelMode: validFelMode,
    validTargetNits: validTargetNits,
    VALID_PROFILE5_MODES: VALID_PROFILE5_MODES,
    VALID_TRANSPORT_MODES: VALID_TRANSPORT_MODES,
    normalize: normalize
};

'use strict';

var os = require('os');

// Local-only connection guard (loopback + TV's own active LAN interface IPs).
// Required on Tizen 9+ WRT where internal webapps may connect via the TV's LAN IP.
var LOOPBACK_V4_RE = /^(::ffff:)?127\.\d{1,3}\.\d{1,3}\.\d{1,3}$/i;
var MAPPED_V4_RE = /^::ffff:/i;
var ZONE_ID_RE = /%.*$/;
var OWN_TTL_MS = 5000;

var ownCache = { at: 0, list: [] };
var interfacesProvider = function () { return os.networkInterfaces(); };

function stripAddress(addr) {
    var s = String(addr || '').replace(/^\s+|\s+$/g, '');
    if (!s) return '';
    s = s.replace(ZONE_ID_RE, '').toLowerCase();
    if (MAPPED_V4_RE.test(s)) {
        s = s.replace(MAPPED_V4_RE, '');
    }
    return s;
}

function ownAddresses(forceRefresh) {
    var now = Date.now();
    if (!forceRefresh && now - ownCache.at < OWN_TTL_MS && now >= ownCache.at) {
        return ownCache.list;
    }
    var list = [];
    try {
        var nets = interfacesProvider() || {};
        var names = Object.keys(nets);
        for (var i = 0; i < names.length; i++) {
            var entries = nets[names[i]] || [];
            for (var j = 0; j < entries.length; j++) {
                var n = entries[j];
                if (!n || !n.address) continue;
                var norm = stripAddress(n.address);
                if (!norm || norm === '0.0.0.0' || norm === '::') continue;
                if (list.indexOf(norm) < 0) list.push(norm);
            }
        }
    } catch (e) {
        list = [];
    }
    ownCache = { at: now, list: list };
    return list;
}

function primaryLanIpv4() {
    var list = ownAddresses();
    for (var i = 0; i < list.length; i++) {
        var ip = list[i];
        if (/^\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}$/.test(ip) && !LOOPBACK_V4_RE.test(ip) && ip.indexOf('169.254.') !== 0) {
            return ip;
        }
    }
    return null;
}

function isLocal(remoteAddress) {
    var raw = String(remoteAddress || '').replace(/^\s+|\s+$/g, '');
    if (!raw) return false;
    var norm = stripAddress(raw);
    if (!norm) return false;
    if (norm === '::1' || LOOPBACK_V4_RE.test(norm)) return true;
    return ownAddresses().indexOf(norm) >= 0;
}

function isLocalRequest(req) {
    var addr = req && req.socket && req.socket.remoteAddress
        ? req.socket.remoteAddress
        : (req && req.connection && req.connection.remoteAddress ? req.connection.remoteAddress : '');
    return isLocal(addr);
}

function setInterfacesProviderForTest(fn) {
    interfacesProvider = typeof fn === 'function' ? fn : function () { return os.networkInterfaces(); };
    ownCache = { at: 0, list: [] };
}

module.exports = {
    stripAddress: stripAddress,
    ownAddresses: ownAddresses,
    primaryLanIpv4: primaryLanIpv4,
    isLocal: isLocal,
    isLocalRequest: isLocalRequest,
    _setInterfacesProviderForTest: setInterfacesProviderForTest
};

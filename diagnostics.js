'use strict';

// 100% read-only diagnostics probe for Samsung QN91B.
// Zero MMIO writes, zero flash writes, zero RO partition writes.
function buildDiagnosticsProbeCommand() {
    return 'echo "=== UNAME ==="; uname -a 2>/dev/null; ' +
        'echo "=== CPUINFO ==="; ' +
        'cores=$(grep -c "^processor" /proc/cpuinfo 2>/dev/null || echo 0); ' +
        'echo "cpu_cores=$cores"; ' +
        'grep -m 4 -E "^(model name|Hardware|CPU part|CPU architecture|Features)" /proc/cpuinfo 2>/dev/null || true; ' +
        'echo "=== DOTNET ==="; ' +
        'ls -la /usr/bin/dotnet 2>/dev/null || echo "(no /usr/bin/dotnet)"; ' +
        '/usr/bin/dotnet --list-runtimes 2>/dev/null || true; ' +
        'echo "=== SERVICES (COEXISTENCE) ==="; ' +
        'echo "dv-bridge=$(systemctl is-active vetro-dv-bridge.service 2>/dev/null || echo inactive)"; ' +
        'echo "spatial-bridge=$(systemctl is-active vetro-spatial-bridge.service 2>/dev/null || echo inactive)"; ' +
        'echo "lldv-bridge=$(systemctl is-active vetro-lldv-bridge.service 2>/dev/null || echo inactive)"; ' +
        'ab=$(systemctl is-active vetro-audio-bridge.service 2>/dev/null || echo inactive); ' +
        'abpid=$(systemctl show -p MainPID --value vetro-audio-bridge.service 2>/dev/null || echo 0); ' +
        'echo "audio-bridge=$ab mainPid=$abpid"; ' +
        'echo "=== VIDEO_PIPELINE ==="; ' +
        'ls -la /dev/video60 /dev/video61 /dev/dri/card2 2>/dev/null || true; ' +
        'echo "=== TMP_STATUS ==="; ' +
        'ls -la /tmp/vetro-dv-bridge-qn91b-integrated-http 2>/dev/null || echo "(not staged)"; ' +
        'cat /tmp/vetro-dv-bridge-qn91b-integrated-http/status.json 2>/dev/null || echo "(idle/none)"';
}

function formatReport(info) {
    info = info || {};
    var lines = [
        'vetro-dv-bridge diagnostics report',
        'version: ' + String(info.version || 'unknown'),
        'timestamp: ' + String(info.timestamp || new Date().toISOString()),
        'enabled: ' + String(Boolean(info.enabled)),
        'proxyListening: ' + String(Boolean(info.proxyListening)),
        'listenPort: ' + String(info.listenPort || 0),
        'helperPort: ' + String(info.helperPort || 0),
        'targetNits: ' + String(info.targetNits || 1000),
        'stripDvRpu: ' + String(info.stripDvRpu !== false),
        'stripProfile7El: ' + String(info.stripProfile7El !== false),
        'profile5Mode: ' + String(info.profile5Mode || 'passthrough'),
        'transportMode: ' + String(info.transportMode || 'http-proxy'),
        'helperUnitState: ' + String(info.helperUnitState || 'inactive'),
        'helperStaged: ' + String(Boolean(info.helperStaged)),
        'audioBridgeState: ' + String(info.audioBridgeState || 'inactive'),
        'spatialBridgeState: ' + String(info.spatialBridgeState || 'inactive'),
        'lldvBridgeState: ' + String(info.lldvBridgeState || 'inactive'),
        'mmioWrites: 0',
        '',
        String(info.probeOutput || '')
    ];
    return lines.join('\n') + '\n';
}

module.exports = {
    buildDiagnosticsProbeCommand: buildDiagnosticsProbeCommand,
    formatReport: formatReport
};

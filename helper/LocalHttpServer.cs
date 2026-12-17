using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DvBridge
{
    internal sealed class OnDemandServerOptions
    {
        public string Host { get; set; } = "127.0.0.1";
        public int Port { get; set; } = 47627;
        public int IdleTimeoutSec { get; set; } = 15;
        public int TargetPeakNits { get; set; } = 1000;
        public bool StripDvRpuNal { get; set; } = true;
        public bool StripProfile7ElNal { get; set; } = true;
        public string Profile5Mode { get; set; } = "passthrough"; // "passthrough" (0 MMIO) | "pq-bridge" (opt-in Module TOP 2)
        public string TransportMode { get; set; } = "http-proxy"; // "http-proxy" (default, 0 muse patches) | "layer0a-muse" (Stage 2 system-wide + proxy fallback)
        public string? PqBackupFilePath { get; set; }
        public string? StatusFilePath { get; set; }
    }

    /// <summary>
    /// On-demand, 100% RAM-only HTTP/1.1 streaming remux server for Module TOP 1
    /// (DV Profile 8.1 / Profile 7 MEL &amp; FEL-BL -> native hardware HDR10+ SMPTE ST 2094-40).
    /// Enforces LocalAddressGuard.IsLocal() on every connection and exits automatically
    /// after IdleTimeoutSec of zero active streams (0 MB RAM / 0% CPU at idle).
    /// </summary>
    internal sealed class LocalHttpServer : IDisposable
    {
        internal static readonly HttpClient UpstreamHttp = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(45)
        };

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false
        };

        private readonly OnDemandServerOptions _opts;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly IP5PqCorrectionEngine _p5Engine;
        private readonly IDvMuseVideoHook _stage2Hook;
        private readonly MuseVideoHookEngine? _liveStage2Engine;
        private readonly Lazy<(DeXvyccMatrixQ313 Mat, uint[] Lut)> _p5Tables = new Lazy<(DeXvyccMatrixQ313, uint[])>(() =>
            (Profile5ColorMath.ComputeDeXvyccMatrixQ313(), Profile5ColorMath.BuildWcrMain17x17x17Lut()));

        private int _activeRequests;
        private int _activeP5Streams;
        private int _totalServed;
        private long _totalFramesInjected;
        private long _totalElStripped;
        private long _totalProfile5Seen;
        private string _lastProfile = "none";
        private long _lastActivityTicks;
        private int _boundPort;

        public int BoundPort => _boundPort;

        public LocalHttpServer(OnDemandServerOptions opts, IP5PqCorrectionEngine? customP5Engine = null, IDvMuseVideoHook? customStage2Hook = null)
        {
            _opts = opts;
            _p5Engine = customP5Engine ?? (string.Equals(opts.Profile5Mode, "pq-bridge", StringComparison.OrdinalIgnoreCase)
                ? (IP5PqCorrectionEngine)new Profile5PqEngine(new LinuxDriCard2PqBackend(), opts.PqBackupFilePath)
                : new PassiveP5PqEngineStub());

            if (customStage2Hook != null)
            {
                _stage2Hook = customStage2Hook;
                _liveStage2Engine = customStage2Hook as MuseVideoHookEngine;
            }
            else if (string.Equals(opts.TransportMode, "layer0a-muse", StringComparison.OrdinalIgnoreCase))
            {
                var tOpts = new DvTransformOptions
                {
                    TargetPeakNits = opts.TargetPeakNits,
                    StripDvRpuNal = opts.StripDvRpuNal,
                    StripProfile7ElNal = opts.StripProfile7ElNal,
                    EnableProfile5VuiPatch = string.Equals(opts.Profile5Mode, "pq-bridge", StringComparison.OrdinalIgnoreCase)
                };
                _liveStage2Engine = new MuseVideoHookEngine(new LinuxMuseProcessMemory(), tOpts, _p5Engine);
                _stage2Hook = _liveStage2Engine;
            }
            else
            {
                _stage2Hook = new Stage2MuseVideoHookSkeleton();
            }

            IPAddress bindAddr = string.Equals(opts.Host, "0.0.0.0", StringComparison.Ordinal)
                ? IPAddress.Any
                : IPAddress.Parse(opts.Host);
            _listener = new TcpListener(bindAddr, opts.Port);
            _lastActivityTicks = DateTime.UtcNow.Ticks;
        }

        public async Task RunAsync(CancellationToken externalCt = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, externalCt);
            _listener.Start();
            _boundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            TouchActivity();
            WriteStatusFile("active");

            var idleTask = RunIdleWatchdogAsync(linked.Token);
            Task stage2Task = _liveStage2Engine != null
                ? _liveStage2Engine.RunWatcherLoopAsync(linked.Token)
                : Task.CompletedTask;
            try
            {
                while (!linked.Token.IsCancellationRequested)
                {
                    TcpClient client;
                    try
                    {
                        var acceptTask = _listener.AcceptTcpClientAsync();
                        var done = await Task.WhenAny(acceptTask, Task.Delay(Timeout.Infinite, linked.Token));
                        if (done != acceptTask) break;
                        client = await acceptTask;
                    }
                    catch (ObjectDisposedException) { break; }
                    catch (SocketException) when (linked.Token.IsCancellationRequested) { break; }

                    _ = Task.Run(() => HandleClientAsync(client, linked.Token));
                }
            }
            finally
            {
                try { _listener.Stop(); } catch { }
                _cts.Cancel();
                try { await idleTask; } catch { }
                try { await stage2Task; } catch { }
                try { _liveStage2Engine?.RestoreToStock(out _); } catch { }
                try { _p5Engine.RestoreDefault(); } catch { }
                WriteStatusFile("stopped");
            }
        }

        public void RequestStop()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
        }

        private void TouchActivity() => Interlocked.Exchange(ref _lastActivityTicks, DateTime.UtcNow.Ticks);

        private async Task RunIdleWatchdogAsync(CancellationToken ct)
        {
            int timeoutSec = Math.Clamp(_opts.IdleTimeoutSec, 2, 300);
            int wdTick = 0;
            string lastStatusSig = "";
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(500, ct); } catch (OperationCanceledException) { break; }
                bool isOneSecTick = (++wdTick & 1) == 0;
                // 1 Hz Module TOP 2 picture-mode watchdog while Profile 5 stream is active
                if (isOneSecTick && Volatile.Read(ref _activeP5Streams) > 0 && _p5Engine.IsActive)
                {
                    try { _p5Engine.CheckWatchdogTick(); } catch { }
                }
                // In Layer-0A system-wide mode keep watcher alive and publish live Stage 2 telemetry to status.json
                if (_liveStage2Engine != null)
                {
                    TouchActivity();
                    if (isOneSecTick)
                    {
                        var st2 = _liveStage2Engine.ReadTelemetry();
                        string sig = $"{st2.Attached}|{st2.FramesSeen}|{st2.FramesDvRewritten}|{st2.LastProfile}|{_p5Engine.Status}|{_p5Engine.MmioWriteCount}";
                        if (!string.Equals(sig, lastStatusSig, StringComparison.Ordinal))
                        {
                            lastStatusSig = sig;
                            WriteStatusFile("active");
                        }
                    }
                    continue;
                }
                if (Volatile.Read(ref _activeRequests) > 0)
                {
                    TouchActivity();
                    continue;
                }
                long last = Interlocked.Read(ref _lastActivityTicks);
                double idle = (DateTime.UtcNow.Ticks - last) / (double)TimeSpan.TicksPerSecond;
                if (idle >= timeoutSec)
                {
                    RequestStop();
                    break;
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                client.NoDelay = true;
                var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
                if (!LocalAddressGuard.IsLocal(remoteIp))
                    return;

                Interlocked.Increment(ref _activeRequests);
                TouchActivity();
                try
                {
                    using var ns = client.GetStream();
                    ns.ReadTimeout = 15000;
                    ns.WriteTimeout = 30000;

                    var req = await ReadHttpRequestAsync(ns, ct);
                    if (req == null) return;

                    string method = req.Method.ToUpperInvariant();
                    if (method != "GET" && method != "HEAD")
                    {
                        await WriteJsonAsync(ns, 405, new { ok = false, error = "method-not-allowed" }, method == "HEAD");
                        return;
                    }

                    if (req.Path == "/internal/health" || req.Path == "/dv/health")
                    {
                        await WriteJsonAsync(ns, 200, BuildHealthPayload(), method == "HEAD");
                        return;
                    }

                    if (req.Path == "/dv/probe")
                    {
                        await HandleProbeAsync(ns, req, method == "HEAD");
                        return;
                    }

                    if (req.Path == "/dv/stream" || req.Path == "/dv/stream.mkv" || req.Path == "/dv/stream.mp4")
                    {
                        Interlocked.Increment(ref _totalServed);
                        await HandleStreamAsync(ns, req, method == "HEAD");
                        return;
                    }

                    await WriteJsonAsync(ns, 404, new { ok = false, error = "not-found", path = req.Path }, method == "HEAD");
                }
                catch { }
                finally
                {
                    Interlocked.Decrement(ref _activeRequests);
                    TouchActivity();
                    WriteStatusFile("active");
                }
            }
        }

        private object BuildHealthPayload()
        {
            var st2 = _liveStage2Engine?.ReadTelemetry();
            long stage2Hdr10p = (st2 != null && !string.Equals(st2.LastProfile, "dv-p5-iptpqc2", StringComparison.Ordinal))
                ? st2.FramesDvRewritten : 0;
            long stage2P5Seen = (st2 != null && string.Equals(st2.LastProfile, "dv-p5-iptpqc2", StringComparison.Ordinal))
                ? st2.FramesSeen : 0;
            string effectiveProfile = (st2 != null && !string.IsNullOrEmpty(st2.LastProfile) && st2.LastProfile != "none")
                ? st2.LastProfile : _lastProfile;

            return new
            {
                ok = true,
                state = "active",
                port = _boundPort,
                activeRequests = Volatile.Read(ref _activeRequests),
                totalServed = Volatile.Read(ref _totalServed),
                targetPeakNits = _opts.TargetPeakNits,
                stripDvRpuNal = _opts.StripDvRpuNal,
                stripProfile7ElNal = _opts.StripProfile7ElNal,
                framesInjectedHdr10Plus = Interlocked.Read(ref _totalFramesInjected) + stage2Hdr10p,
                elNalsStripped = Interlocked.Read(ref _totalElStripped),
                profile5FramesSeen = Interlocked.Read(ref _totalProfile5Seen) + stage2P5Seen,
                lastProfile = effectiveProfile,
                stage2HookTarget = $"{_stage2Hook.TargetElement}:{_stage2Hook.TargetPad}",
                stage2HookActive = _stage2Hook.IsAttached,
                stage2HookStatus = _stage2Hook.Status,
                stage2Telemetry = st2,
                transportMode = _opts.TransportMode,
                module2P5Status = _p5Engine.Status,
                mmioWrites = _p5Engine.MmioWriteCount,
                ramOnly = true
            };
        }

        private async Task HandleProbeAsync(NetworkStream ns, ParsedRequest req, bool headOnly)
        {
            if (!req.Query.TryGetValue("url", out string? rawUrl) || string.IsNullOrWhiteSpace(rawUrl))
            {
                await WriteJsonAsync(ns, 400, new { ok = false, error = "missing-url" }, headOnly);
                return;
            }
            try
            {
                using var src = OpenSource(rawUrl, req.Headers.TryGetValue("user-agent", out var ua) ? ua : null);
                var tOpts = BuildTransformOptions(req);
                var probe = ProbeAny(src, tOpts);
                await WriteJsonAsync(ns, probe.Ok ? 200 : 422, probe, headOnly);
            }
            catch (Exception ex)
            {
                await WriteJsonAsync(ns, 502, new { ok = false, error = ex.Message }, headOnly);
            }
        }

        private async Task HandleStreamAsync(NetworkStream ns, ParsedRequest req, bool headOnly)
        {
            if (!req.Query.TryGetValue("url", out string? rawUrl) || string.IsNullOrWhiteSpace(rawUrl))
            {
                await WriteJsonAsync(ns, 400, new { ok = false, error = "missing-url" }, headOnly);
                return;
            }

            double startSec = 0.0;
            if (req.Query.TryGetValue("start", out string? stStr) &&
                double.TryParse(stStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedStart) &&
                parsedStart > 0)
            {
                startSec = parsedStart;
            }

            var tOpts = BuildTransformOptions(req);

            try
            {
                using var src = OpenSource(rawUrl, req.Headers.TryGetValue("user-agent", out var ua) ? ua : null);
                string container = DetectContainer(src);
                if (container == "unknown")
                {
                    await WriteJsonAsync(ns, 415, new { ok = false, error = "unsupported-container" }, headOnly);
                    return;
                }

                string contentType = container == "mkv" ? "video/x-matroska" : "video/mp4";

                if (headOnly)
                {
                    string h = $"HTTP/1.1 200 OK\r\nContent-Type: {contentType}\r\nAccept-Ranges: bytes\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
                    byte[] hb = Encoding.ASCII.GetBytes(h);
                    await ns.WriteAsync(hb, 0, hb.Length);
                    return;
                }

                // Check for bounded prefix Range probe (e.g. Range: bytes=0-65535 or bytes=0-1048575 from AVPlay/ffprobe)
                if (req.Headers.TryGetValue("range", out string? rangeHdr) && TryParsePrefixRange(rangeHdr, out long rangeStart, out long rangeEnd))
                {
                    long maxNeeded = rangeEnd + 1;
                    // For bounded probes (<= 4 MB), remux into a small RAM prefix and return clean 206 Partial Content!
                    if (rangeStart >= 0 && maxNeeded <= 4 * 1024 * 1024)
                    {
                        using var ms = new MemoryStream((int)Math.Min(maxNeeded + 65536, 4 * 1024 * 1024));
                        DvRemuxSummary sum = container == "mkv"
                            ? MkvRemuxer.Remux(src, ms, tOpts, startSec, maxOutputBytes: maxNeeded)
                            : Mp4Remuxer.RemuxToFmp4(src, ms, tOpts, startSec, maxOutputBytes: maxNeeded);
                        RecordStats(sum);

                        byte[] buf = ms.ToArray();
                        if (rangeStart >= buf.Length)
                        {
                            string h416 = "HTTP/1.1 416 Range Not Satisfiable\r\nConnection: close\r\n\r\n";
                            byte[] b416 = Encoding.ASCII.GetBytes(h416);
                            await ns.WriteAsync(b416, 0, b416.Length);
                            return;
                        }
                        long actualEnd = Math.Min(rangeEnd, buf.Length - 1);
                        int sliceLen = (int)(actualEnd - rangeStart + 1);
                        string totalStr = sum.OutputBytes >= maxNeeded ? "*" : buf.Length.ToString(CultureInfo.InvariantCulture);
                        string h206 = $"HTTP/1.1 206 Partial Content\r\nContent-Type: {contentType}\r\nAccept-Ranges: bytes\r\nContent-Range: bytes {rangeStart}-{actualEnd}/{totalStr}\r\nContent-Length: {sliceLen}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
                        byte[] b206 = Encoding.ASCII.GetBytes(h206);
                        await ns.WriteAsync(b206, 0, b206.Length);
                        await ns.WriteAsync(buf, (int)rangeStart, sliceLen);
                        await ns.FlushAsync();
                        return;
                    }
                }

                // Full live streaming response (chunked transfer encoding — zero full-file buffering!)
                string hdr200 = $"HTTP/1.1 200 OK\r\nContent-Type: {contentType}\r\nAccept-Ranges: bytes\r\nTransfer-Encoding: chunked\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
                byte[] hdrBytes = Encoding.ASCII.GetBytes(hdr200);
                await ns.WriteAsync(hdrBytes, 0, hdrBytes.Length);

                bool activatedP5 = false;
                void OnProfile(DvProfileKind prof, DvRpuMetadata? _)
                {
                    if (prof == DvProfileKind.Profile5IptPqc2 && tOpts.EnableProfile5VuiPatch && !activatedP5)
                    {
                        activatedP5 = true;
                        Interlocked.Increment(ref _activeP5Streams);
                        var (mat, lut) = _p5Tables.Value;
                        _p5Engine.TryActivateProfile5(mat, lut);
                    }
                }

                try
                {
                    using var chunked = new ChunkedTransferStream(ns);
                    DvRemuxSummary summary = container == "mkv"
                        ? MkvRemuxer.Remux(src, chunked, tOpts, startSec, onProfileDetected: OnProfile)
                        : Mp4Remuxer.RemuxToFmp4(src, chunked, tOpts, startSec, onProfileDetected: OnProfile);
                    chunked.Finish();
                    RecordStats(summary);
                }
                finally
                {
                    if (activatedP5 && Interlocked.Decrement(ref _activeP5Streams) <= 0)
                    {
                        _p5Engine.RestoreDefault();
                    }
                }
            }
            catch { }
        }

        private void RecordStats(DvRemuxSummary s)
        {
            if (s.FramesInjectedHdr10Plus > 0) Interlocked.Add(ref _totalFramesInjected, s.FramesInjectedHdr10Plus);
            if (s.ElNalsStripped > 0) Interlocked.Add(ref _totalElStripped, s.ElNalsStripped);
            if (s.Profile5FramesSeen > 0) Interlocked.Add(ref _totalProfile5Seen, s.Profile5FramesSeen);
            if (!string.IsNullOrEmpty(s.DetectedDvProfile) && s.DetectedDvProfile != "none")
                _lastProfile = s.DetectedDvProfile;
        }

        private DvTransformOptions BuildTransformOptions(ParsedRequest req)
        {
            int targetNits = _opts.TargetPeakNits;
            if (req.Query.TryGetValue("targetNits", out string? tnStr) && int.TryParse(tnStr, out int tn))
                targetNits = Math.Clamp(tn, 100, 4000);

            bool stripRpu = _opts.StripDvRpuNal;
            if (req.Query.TryGetValue("stripRpu", out string? sr)) stripRpu = sr != "0";

            bool stripEl = _opts.StripProfile7ElNal;
            if (req.Query.TryGetValue("stripEl", out string? se)) stripEl = se != "0";

            bool p5Enabled = string.Equals(_opts.Profile5Mode, "pq-bridge", StringComparison.OrdinalIgnoreCase);
            if (req.Query.TryGetValue("profile5Mode", out string? p5m))
                p5Enabled = string.Equals(p5m, "pq-bridge", StringComparison.OrdinalIgnoreCase);

            return new DvTransformOptions
            {
                TargetPeakNits = targetNits,
                StripDvRpuNal = stripRpu,
                StripProfile7ElNal = stripEl,
                EnableProfile5VuiPatch = p5Enabled
            };
        }

        internal static IRangeReadableSource OpenSource(string target, string? userAgent = null)
        {
            if (Uri.TryCreate(target, UriKind.Absolute, out Uri? uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                return new HttpRangeSource(UpstreamHttp, uri, userAgent);
            }
            if (File.Exists(target))
            {
                return new StreamRangeSource(File.OpenRead(target), leaveOpen: false);
            }
            throw new FileNotFoundException($"Source not reachable: {target}");
        }

        internal static string DetectContainer(IRangeReadableSource src)
        {
            byte[] head = new byte[16];
            int n = src.ReadAt(0, head, 16);
            if (MkvRemuxer.IsMkvMagic(head, n)) return "mkv";
            if (Mp4Remuxer.IsMp4Magic(head, n)) return "mp4";
            return "unknown";
        }

        internal static DvProbeResult ProbeAny(IRangeReadableSource src, DvTransformOptions? opts = null)
        {
            string c = DetectContainer(src);
            if (c == "mkv") return MkvRemuxer.Probe(src, opts);
            if (c == "mp4") return Mp4Remuxer.Probe(src, opts);
            return new DvProbeResult { Ok = false, Container = "unknown", Error = "unsupported-container-magic" };
        }

        private static bool TryParsePrefixRange(string header, out long start, out long end)
        {
            start = 0; end = -1;
            if (string.IsNullOrWhiteSpace(header)) return false;
            string s = header.Trim();
            if (!s.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return false;
            string spec = s.Substring(6).Split(',')[0].Trim();
            int dash = spec.IndexOf('-');
            if (dash < 0) return false;
            string a = spec.Substring(0, dash).Trim();
            string b = spec.Substring(dash + 1).Trim();
            if (!long.TryParse(a, out start) || start < 0) return false;
            if (string.IsNullOrEmpty(b)) return false; // open-ended range -> use full stream
            if (!long.TryParse(b, out end) || end < start) return false;
            return true;
        }

        private void WriteStatusFile(string state)
        {
            if (string.IsNullOrWhiteSpace(_opts.StatusFilePath)) return;
            try
            {
                var st2 = _liveStage2Engine?.ReadTelemetry();
                long stage2Hdr10p = (st2 != null && !string.Equals(st2.LastProfile, "dv-p5-iptpqc2", StringComparison.Ordinal))
                    ? st2.FramesDvRewritten : 0;
                long stage2P5Seen = (st2 != null && string.Equals(st2.LastProfile, "dv-p5-iptpqc2", StringComparison.Ordinal))
                    ? st2.FramesSeen : 0;
                string effectiveProfile = (st2 != null && !string.IsNullOrEmpty(st2.LastProfile) && st2.LastProfile != "none")
                    ? st2.LastProfile : _lastProfile;

                string json = JsonSerializer.Serialize(new
                {
                    state,
                    port = _boundPort,
                    activeRequests = Volatile.Read(ref _activeRequests),
                    totalServed = Volatile.Read(ref _totalServed),
                    targetPeakNits = _opts.TargetPeakNits,
                    transportMode = _opts.TransportMode,
                    framesInjectedHdr10Plus = Interlocked.Read(ref _totalFramesInjected) + stage2Hdr10p,
                    elNalsStripped = Interlocked.Read(ref _totalElStripped),
                    profile5FramesSeen = Interlocked.Read(ref _totalProfile5Seen) + stage2P5Seen,
                    lastProfile = effectiveProfile,
                    stage2HookActive = _stage2Hook.IsAttached,
                    stage2HookStatus = _stage2Hook.Status,
                    stage2Telemetry = st2,
                    module2P5Status = _p5Engine.Status,
                    mmioWrites = _p5Engine.MmioWriteCount,
                    updatedUtc = DateTime.UtcNow.ToString("O")
                }, JsonOpts);
                string tmp = _opts.StatusFilePath + ".tmp";
                File.WriteAllText(tmp, json + "\n", Utf8NoBom);
                File.Move(tmp, _opts.StatusFilePath, overwrite: true);
            }
            catch { }
        }

        private static async Task WriteJsonAsync(NetworkStream ns, int statusCode, object payload, bool headOnly)
        {
            string reason = statusCode switch
            {
                200 => "OK",
                400 => "Bad Request",
                404 => "Not Found",
                405 => "Method Not Allowed",
                415 => "Unsupported Media Type",
                422 => "Unprocessable Entity",
                502 => "Bad Gateway",
                _ => "Error"
            };
            byte[] body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOpts));
            string hdr = $"HTTP/1.1 {statusCode} {reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
            byte[] hb = Encoding.ASCII.GetBytes(hdr);
            await ns.WriteAsync(hb, 0, hb.Length);
            if (!headOnly) await ns.WriteAsync(body, 0, body.Length);
            await ns.FlushAsync();
        }

        private sealed class ParsedRequest
        {
            public string Method = "GET";
            public string Path = "/";
            public Dictionary<string, string> Query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        private static async Task<ParsedRequest?> ReadHttpRequestAsync(NetworkStream ns, CancellationToken ct)
        {
            var buf = new byte[8192];
            int total = 0;
            int headerEnd = -1;
            while (total < buf.Length)
            {
                int n = await ns.ReadAsync(buf, total, buf.Length - total, ct);
                if (n <= 0) break;
                total += n;
                for (int i = 0; i <= total - 4; i++)
                {
                    if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                    {
                        headerEnd = i;
                        break;
                    }
                }
                if (headerEnd >= 0) break;
            }
            if (headerEnd < 0) return null;

            string raw = Encoding.ASCII.GetString(buf, 0, headerEnd);
            string[] lines = raw.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0) return null;
            string[] reqParts = lines[0].Split(' ');
            if (reqParts.Length < 2) return null;

            var pr = new ParsedRequest { Method = reqParts[0] };
            string target = reqParts[1];
            int qIdx = target.IndexOf('?');
            if (qIdx >= 0)
            {
                pr.Path = target.Substring(0, qIdx);
                string qs = target.Substring(qIdx + 1);
                foreach (var pair in qs.Split('&'))
                {
                    if (string.IsNullOrEmpty(pair)) continue;
                    int eq = pair.IndexOf('=');
                    string k = Uri.UnescapeDataString((eq >= 0 ? pair.Substring(0, eq) : pair).Replace('+', ' '));
                    string v = eq >= 0 ? Uri.UnescapeDataString(pair.Substring(eq + 1).Replace('+', ' ')) : "";
                    pr.Query[k] = v;
                }
            }
            else
            {
                pr.Path = target;
            }

            for (int i = 1; i < lines.Length; i++)
            {
                int col = lines[i].IndexOf(':');
                if (col > 0)
                {
                    string k = lines[i].Substring(0, col).Trim().ToLowerInvariant();
                    string v = lines[i].Substring(col + 1).Trim();
                    pr.Headers[k] = v;
                }
            }
            return pr;
        }

        private sealed class ChunkedTransferStream : Stream
        {
            private readonly Stream _inner;
            private readonly byte[] _buf = new byte[65536];
            private int _count;
            private bool _finished;

            public ChunkedTransferStream(Stream inner) => _inner = inner;
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count)
            {
                int pos = offset;
                int rem = count;
                while (rem > 0)
                {
                    int space = _buf.Length - _count;
                    int take = Math.Min(rem, space);
                    Buffer.BlockCopy(buffer, pos, _buf, _count, take);
                    _count += take;
                    pos += take;
                    rem -= take;
                    if (_count == _buf.Length) FlushChunk();
                }
            }

            public override void Flush()
            {
                FlushChunk();
                _inner.Flush();
            }

            public void Finish()
            {
                if (_finished) return;
                _finished = true;
                FlushChunk();
                byte[] zero = Encoding.ASCII.GetBytes("0\r\n\r\n");
                _inner.Write(zero, 0, zero.Length);
                _inner.Flush();
            }

            private void FlushChunk()
            {
                if (_count <= 0) return;
                byte[] hdr = Encoding.ASCII.GetBytes(_count.ToString("X", CultureInfo.InvariantCulture) + "\r\n");
                _inner.Write(hdr, 0, hdr.Length);
                _inner.Write(_buf, 0, _count);
                _inner.WriteByte((byte)'\r');
                _inner.WriteByte((byte)'\n');
                _count = 0;
            }
        }

        public void Dispose()
        {
            RequestStop();
            _liveStage2Engine?.Dispose();
            _p5Engine.Dispose();
            _cts.Dispose();
        }
    }
}

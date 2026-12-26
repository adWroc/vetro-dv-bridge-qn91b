using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DvBridge
{
    internal static class Program
    {
        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false
        };

        public static async Task<int> Main(string[] args)
        {
            // Each invocation has exactly one command. Never interpret HTTP arguments as native commands.
            if (args.Length != 0 && args[0].StartsWith("--qn91b-", StringComparison.Ordinal))
                return RunNativeCommand(args);

            if (!string.Equals(GetStringArg(args, "--profile5-mode") ?? "passthrough", "passthrough", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(GetStringArg(args, "--transport-mode") ?? "http-proxy", "http-proxy", StringComparison.OrdinalIgnoreCase) ||
                GetIntArg(args, "--profile5-vui", 0) != 0)
            {
                PrintJson(new { ok = false, error = "unsupported-mode" });
                return 2;
            }

            string command = args.Length == 0 ? "--preflight" : args[0];
            switch (command)
            {
                case "--preflight": return RunPreflight(GetIntArg(args, "--target-nits", 1700));
                case "--self-test": return RunSelfTest(GetIntArg(args, "--target-nits", 1700));
                case "--probe-url": return RunProbeUrl(args);
                case "--remux-file": return RunRemuxFile(args);
                case "--serve": return await RunServeAsync(args);
                default:
                    PrintJson(new { ok = false, error = "unknown-command" });
                    return 2;
            }
        }

        private static int RunNativeCommand(string[] args)
        {
            // QN91B automatic helper. Only the QN91B continuous conversion and its safety commands are available.
            // One immutable, explicitly validated value for the entire automatic service.
            if (args.Length==5 && (args[0]=="--qn91b-auto-run"||args[0]=="--qn91b-stage3-run") && args[1]=="--target-nits" &&
                int.TryParse(args[2],NumberStyles.None,CultureInfo.InvariantCulture,out int runTarget) &&
                Qn91bObserver.IsAllowedTarget(runTarget) && args[3]=="--fel-mode" && args[4]=="live-buffer")
                return Qn91bObserver.RunAutomatic(runTarget,args[0]=="--qn91b-stage3-run");
            if (args.Length == 3 && args[1] == "--target-nits" &&
                int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out int target) &&
                Qn91bObserver.IsAllowedTarget(target))
            {
                if(args[0]=="--qn91b-observer-selftest") return Qn91bObserver.SelfTest(target,false);
            }
            if (args.Length == 1)
            {
                switch (args[0])
                {
                    case "--qn91b-auto-restore": return Qn91bObserver.RestoreAutomatic();
                    case "--qn91b-auto-verify": return Qn91bObserver.VerifyAutomatic();
                    case "--qn91b-stage3-verify": return Qn91bObserver.VerifyAutomatic(true);
                    case "--qn91b-observer-selftest": return Qn91bObserver.SelfTest();
                }
            }

            PrintJson(new { ok = false, error = "unknown-command" });
            return 2;
        }

        private static int RunPreflight(int targetNits)
        {
            var cpu = CpuInfo.Read();
            PrintJson(new
            {
                ok = true,
                module1Ready = true,
                module2Ready = false,
                stage2Layer0AReady = false,
                targetPeakNits = Math.Clamp(targetNits, 100, 4000),
                supportedProfiles = new[] { "dv-p8.1", "dv-p7-mel", "dv-p7-fel-bl" },
                passthroughProfiles = new[] { "dv-p5-iptpqc2" },
                supportedContainers = new[] { "mkv", "mp4", "fmp4" },
                zeroReencode = true,
                profile5Mode = "passthrough",
                cpuCores = cpu.Cores,
                architecture = cpu.Architecture,
                cpuModel = cpu.Model,
                cpuFeatures = cpu.Features,
                cpuSource = cpu.Source,
                os = RuntimeInformation.OSDescription,
                mmioWrites = 0,
                ramOnly = true
            });
            return 0;
        }

        private static int RunSelfTest(int targetNits)
        {
            try
            {
                Qn91bL1Regression.SelfTest();
                var opts = new DvTransformOptions { TargetPeakNits = Math.Clamp(targetNits, 100, 4000) };
                var rewriter = new HevcAccessUnitRewriter(opts);

                // 1. Test Profile 8.1 bright 4000-nit scene with L2 1000-nit trim
                byte[] rpuP81 = DvRpuParser.BuildSyntheticRpuNal(
                    l1MinPq: 62, l1MaxPq: 3696, l1AvgPq: 1850,
                    profile7: false, mel: true,
                    l2Trim: new DvTrimPass
                    {
                        TargetMaxPq = Hdr10PlusConverter.NitsToPq12(1000),
                        TrimSlope = 2150, TrimOffset = 2048, TrimPower = 2000,
                        TrimChromaWeight = 2048, TrimSatGain = 2048, MsWeight = 2048
                    });

                var parsedP81 = DvRpuParser.ParseNal(rpuP81, 0, rpuP81.Length, strictCrc: true);
                if (parsedP81 == null || !parsedP81.CrcValid || !parsedP81.HasL1 || parsedP81.Trims.Count != 1)
                    throw new InvalidOperationException("Profile 8.1 RPU round-trip failed.");

                // 2. Test Profile 7 MEL and FEL classification + EL NAL stripping
                byte[] rpuP7Mel = DvRpuParser.BuildSyntheticRpuNal(62, 2970, 1600, profile7: true, mel: true);
                byte[] rpuP7Fel = DvRpuParser.BuildSyntheticRpuNal(62, 3696, 1900, profile7: true, mel: false);
                var p7Mel = DvRpuParser.ParseNal(rpuP7Mel, 0, rpuP7Mel.Length, strictCrc: true);
                var p7Fel = DvRpuParser.ParseNal(rpuP7Fel, 0, rpuP7Fel.Length, strictCrc: true);
                if (p7Mel?.ClassifyProfile(true) != DvProfileKind.Profile7Mel)
                    throw new InvalidOperationException("Profile 7 MEL classification failed.");
                if (p7Fel?.ClassifyProfile(true) != DvProfileKind.Profile7FelBl)
                    throw new InvalidOperationException("Profile 7 FEL-BL classification failed.");

                // 3. Test Profile 5 detection & safe passthrough
                byte[] rpuP5 = DvRpuParser.BuildSyntheticRpuNal(62, 3079, 1700, profile5: true);
                var p5 = DvRpuParser.ParseNal(rpuP5, 0, rpuP5.Length, strictCrc: true);
                if (p5?.ClassifyProfile(false) != DvProfileKind.Profile5IptPqc2)
                    throw new InvalidOperationException("Profile 5 classification failed.");

                // 4. Test length-prefixed AU rewrite (fake IDR slice + UNSPEC63 EL + UNSPEC62 RPU -> PREFIX_SEI + IDR)
                byte[] fakeIdr = { 0x26, 0x01, 0xAF, 0x11, 0x22, 0x33 };
                byte[] fakeEl = { 0x7E, 0x01, 0xAA, 0xBB, 0xCC }; // UNSPEC63
                using var msAu = new MemoryStream();
                HevcAccessUnitRewriter.WriteBeLength(msAu, fakeIdr.Length, 4); msAu.Write(fakeIdr, 0, fakeIdr.Length);
                HevcAccessUnitRewriter.WriteBeLength(msAu, fakeEl.Length, 4); msAu.Write(fakeEl, 0, fakeEl.Length);
                HevcAccessUnitRewriter.WriteBeLength(msAu, rpuP7Mel.Length, 4); msAu.Write(rpuP7Mel, 0, rpuP7Mel.Length);
                byte[] inAu = msAu.ToArray();

                var stats = new DvStreamStats();
                byte[] outAu = rewriter.TransformLengthPrefixedAu(inAu, 0, inAu.Length, 4, stats);
                // Run second identical frame to verify shot cache hit
                byte[] outAu2 = rewriter.TransformLengthPrefixedAu(inAu, 0, inAu.Length, 4, stats);
                _ = outAu2;

                // Verify PREFIX_SEI is first NAL, followed by IDR, and UNSPEC62/63 are stripped
                int seiLen = HevcAccessUnitRewriter.ReadBeLength(outAu, 0, 4);
                bool seiValid = Hdr10PlusConverter.IsSt2094_40PrefixSei(outAu, 4, seiLen);
                byte[] rbsp = HevcCodecUtils.RemoveEpb(outAu, 6, seiLen - 2);
                var bits = new HevcBitReader(rbsp, 9);
                bool targetSeiVerified = rbsp.Length >= 13 && rbsp[0] == 4 &&
                    rbsp[1] + 3 == rbsp.Length && bits.ReadBits(2) == 1 &&
                    bits.ReadBits(27) == (uint)opts.TargetPeakNits;
                if (!targetSeiVerified) throw new InvalidOperationException("Serialized Stage 1 target mismatch.");
                if (!seiValid || stats.FramesInjectedHdr10Plus != 2 || stats.FramesCacheHit != 1 || stats.ElNalsStripped != 2)
                    throw new InvalidOperationException("AU rewrite verification failed.");

                PrintJson(new
                {
                    ok = true,
                    targetPeakNits = opts.TargetPeakNits,
                    unifiedHelper = true,
                    p81CrcValid = parsedP81.CrcValid,
                    p7MelClassified = true,
                    p7FelClassified = true,
                    p5PassthroughDetected = true,
                    st2094SeiBytes = seiLen,
                    st2094Verified = seiValid,
                    targetSeiVerified,
                    l1RegressionVerified = true,
                    shotCacheHitVerified = stats.FramesCacheHit == 1,
                    elNalsStripped = stats.ElNalsStripped,
                    mmioWrites = 0,
                    ramOnly = true
                });
                return 0;
            }
            catch (Exception ex)
            {
                PrintJson(new { ok = false, error = ex.Message });
                return 1;
            }
        }

        private static int RunProbeUrl(string[] args)
        {
            string? target = GetStringArg(args, "--probe-url");
            if (string.IsNullOrWhiteSpace(target))
            {
                PrintJson(new { ok = false, error = "missing-url" });
                return 2;
            }
            try
            {
                using var src = LocalHttpServer.OpenSource(target);
                var opts = new DvTransformOptions { TargetPeakNits = GetIntArg(args, "--target-nits", 1700) };
                PrintJson(LocalHttpServer.ProbeAny(src, opts));
                return 0;
            }
            catch (Exception ex)
            {
                PrintJson(new { ok = false, error = ex.Message });
                return 1;
            }
        }

        private static int RunRemuxFile(string[] args)
        {
            string? inPath = GetStringArg(args, "--in");
            string? outPath = GetStringArg(args, "--out");
            if (string.IsNullOrWhiteSpace(inPath) || string.IsNullOrWhiteSpace(outPath))
            {
                PrintJson(new { ok = false, error = "missing-in-or-out" });
                return 2;
            }
            double startSec = GetDoubleArg(args, "--start", 0.0);
            var opts = new DvTransformOptions
            {
                TargetPeakNits = GetIntArg(args, "--target-nits", 1700),
                StripDvRpuNal = GetIntArg(args, "--strip-rpu", 1) != 0,
                StripProfile7ElNal = GetIntArg(args, "--strip-el", 1) != 0,
                EnableProfile5VuiPatch = false
            };

            try
            {
                using var src = LocalHttpServer.OpenSource(inPath);
                string container = LocalHttpServer.DetectContainer(src);
                using var outFs = File.Create(outPath);
                DvRemuxSummary sum = container switch
                {
                    "mkv" => MkvRemuxer.Remux(src, outFs, opts, startSec),
                    "mp4" => Mp4Remuxer.RemuxToFmp4(src, outFs, opts, startSec),
                    _ => new DvRemuxSummary { Ok = false, Container = container, Error = "unsupported-container" }
                };
                PrintJson(sum);
                return sum.Ok ? 0 : 1;
            }
            catch (Exception ex)
            {
                PrintJson(new { ok = false, error = ex.Message });
                return 1;
            }
        }

        private static async Task<int> RunServeAsync(string[] args)
        {
            var opts = new OnDemandServerOptions
            {
                Host = GetStringArg(args, "--host") ?? "127.0.0.1",
                Port = GetIntArg(args, "--port", 47727),
                IdleTimeoutSec = GetIntArg(args, "--idle-timeout-sec", 15),
                TargetPeakNits = GetIntArg(args, "--target-nits", 1700),
                StripDvRpuNal = GetIntArg(args, "--strip-rpu", 1) != 0,
                StripProfile7ElNal = GetIntArg(args, "--strip-el", 1) != 0,
                Profile5Mode = GetStringArg(args, "--profile5-mode") ?? "passthrough",
                TransportMode = GetStringArg(args, "--transport-mode") ?? "http-proxy",
                StatusFilePath = GetStringArg(args, "--status-file")
            };

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { cts.Cancel(); } catch { } };

            using var srv = new LocalHttpServer(opts);
            await srv.RunAsync(cts.Token);
            return 0;
        }

        private static void PrintJson(object o) => Console.WriteLine(JsonSerializer.Serialize(o, JsonOpts));

        private static string? GetStringArg(string[] args, string flag)
        {
            for (int i = 0; i < args.Length - 1; i++)
                if (string.Equals(args[i], flag, StringComparison.Ordinal)) return args[i + 1];
            return null;
        }

        private static int GetIntArg(string[] args, string flag, int fallback)
        {
            string? s = GetStringArg(args, flag);
            return s != null && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;
        }

        private static double GetDoubleArg(string[] args, string flag, double fallback)
        {
            string? s = GetStringArg(args, flag);
            return s != null && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : fallback;
        }
    }
}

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
            if (args.Length == 0 || HasFlag(args, "--preflight"))
                return RunPreflight(
                    GetIntArg(args, "--target-nits", 1000),
                    GetStringArg(args, "--profile5-mode") ?? "passthrough");

            if (HasFlag(args, "--self-test"))
                return RunSelfTest(GetIntArg(args, "--target-nits", 1000));

            if (HasFlag(args, "--restore-pq") || HasFlag(args, "--restore-all"))
                return RunRestoreAll(args, restoreMuseHook: HasFlag(args, "--restore-all"));

            if (HasFlag(args, "--verify-stock"))
                return RunVerifyStock(args);

            if (HasFlag(args, "--probe-url"))
                return RunProbeUrl(args);

            if (HasFlag(args, "--remux-file"))
                return RunRemuxFile(args);

            if (HasFlag(args, "--serve"))
                return await RunServeAsync(args);

            PrintJson(new { ok = false, error = "unknown-command" });
            return 2;
        }

        private static int RunPreflight(int targetNits, string profile5Mode)
        {
            var cpu = CpuInfo.Read();
            using var hook = new Stage2MuseVideoHookSkeleton();
            using var p5 = new PassiveP5PqEngineStub();
            var dvdePlan = File.Exists(ElfSymbolDiscovery.DefaultDvdeLibPath)
                ? ElfSymbolDiscovery.DiscoverFromFile(ElfSymbolDiscovery.DefaultDvdeLibPath)
                : null;
            string normP5 = string.Equals(profile5Mode, "pq-bridge", StringComparison.OrdinalIgnoreCase)
                ? "pq-bridge"
                : "passthrough";
            PrintJson(new
            {
                ok = true,
                module1Ready = true,
                module2Ready = true,
                stage2Layer0AReady = dvdePlan != null && dvdePlan.IsValid,
                targetPeakNits = Math.Clamp(targetNits, 100, 4000),
                supportedProfiles = new[] { "dv-p8.1", "dv-p7-mel", "dv-p7-fel-bl", "dv-p5-iptpqc2" },
                supportedContainers = new[] { "mkv", "mp4", "fmp4" },
                zeroReencode = true,
                stage2MuseHook = new
                {
                    active = hook.IsAttached,
                    elfDiscovered = dvdePlan != null && dvdePlan.IsValid,
                    target = $"{hook.TargetElement}:{hook.TargetPad}",
                    streamFormat = hook.ExpectedStreamFormat,
                    callsiteOffset = dvdePlan != null && dvdePlan.IsValid ? $"0x{dvdePlan.HookCallsiteOffset:X4}" : null,
                    codeCaveOffset = dvdePlan != null && dvdePlan.IsValid ? $"0x{dvdePlan.CodeCaveFileOffset:X4}" : null,
                    shmRwVaddr = dvdePlan != null && dvdePlan.IsValid ? $"0x{dvdePlan.ShmRwVaddr:X5}" : null,
                    excludedAudioBridgeTargets = hook.ExcludedAudioBridgeTargets
                },
                module2P5Engine = new
                {
                    configuredMode = normP5,
                    status = normP5 == "pq-bridge" ? "opt-in-ready-0-mmio-preflight" : p5.Status,
                    active = false,
                    mmioWrites = p5.MmioWriteCount
                },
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

        private static int RunRestoreAll(string[] args, bool restoreMuseHook)
        {
            string backupPath = GetStringArg(args, "--backup-file") ?? "/tmp/vetro-dv-bridge/pq-backup.bin";
            string dvdePath = GetStringArg(args, "--dvde-lib") ?? ElfSymbolDiscovery.DefaultDvdeLibPath;
            try
            {
                bool pqRestored = false;
                int pqWrites = 0;
                if (File.Exists(backupPath))
                {
                    using var backend = new LinuxDriCard2PqBackend();
                    pqRestored = Profile5PqEngine.RestoreFromBackupFile(backend, backupPath, out pqWrites);
                }

                bool museRestored = true;
                string museMsg = "skipped";
                if (restoreMuseHook)
                {
                    using var p5Stub = new PassiveP5PqEngineStub();
                    using var eng = new MuseVideoHookEngine(new LinuxMuseProcessMemory(), new DvTransformOptions(), p5Stub, dvdePath);
                    museRestored = eng.RestoreToStock(out museMsg);
                }

                bool ok = (!File.Exists(backupPath) || pqRestored) && museRestored;
                PrintJson(new
                {
                    ok,
                    restored = pqRestored || (restoreMuseHook && museRestored),
                    pqRestored,
                    museHookRestored = restoreMuseHook && museRestored,
                    museMessage = museMsg,
                    backupPath,
                    mmioWrites = pqWrites,
                    ramOnly = true
                });
                return ok ? 0 : 1;
            }
            catch (Exception ex)
            {
                PrintJson(new { ok = false, restored = false, backupPath, error = ex.Message });
                return 1;
            }
        }

        private static int RunVerifyStock(string[] args)
        {
            string dvdePath = GetStringArg(args, "--dvde-lib") ?? ElfSymbolDiscovery.DefaultDvdeLibPath;
            try
            {
                using var p5Stub = new PassiveP5PqEngineStub();
                using var eng = new MuseVideoHookEngine(new LinuxMuseProcessMemory(), new DvTransformOptions(), p5Stub, dvdePath);
                var verify = eng.VerifyStockRxp();
                PrintJson(verify);
                return verify.Ok ? 0 : 1;
            }
            catch (Exception ex)
            {
                PrintJson(new { ok = false, error = ex.Message });
                return 1;
            }
        }

        private static int RunSelfTest(int targetNits)
        {
            try
            {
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
                if (!seiValid || stats.FramesInjectedHdr10Plus != 2 || stats.FramesCacheHit != 1 || stats.ElNalsStripped != 2)
                    throw new InvalidOperationException("AU rewrite verification failed.");

                // 5. Test Module TOP 2 offline math (DE_XVYCC Q3.13 + WCR_MAIN 17^3 + mock 1:1 restore, 0 HW MMIO writes)
                var mat = Profile5ColorMath.ComputeDeXvyccMatrixQ313();
                uint[] lut = Profile5ColorMath.BuildWcrMain17x17x17Lut();
                int midGrayIdx = 8 * 17 * 17 + 8 * 17 + 8;
                if (lut.Length != Profile5ColorMath.WcrLutPaddedWords || lut[0] != 0 || lut[midGrayIdx] != 0)
                    throw new InvalidOperationException("Profile 5 WCR_MAIN 17^3 LUT verification failed.");

                using var passiveP5 = new PassiveP5PqEngineStub();
                passiveP5.TryActivateProfile5(mat, lut);
                if (passiveP5.MmioWriteCount != 0)
                    throw new InvalidOperationException("Passive P5 engine wrote MMIO.");

                using var mockHw = new InMemoryMockPqBackend();
                uint[] origRegsSnap = mockHw.SnapshotTargetRegs();
                using var mockEngine = new Profile5PqEngine(mockHw, backupFilePath: null);
                if (!mockEngine.TryActivateProfile5(mat, lut) || !mockEngine.IsActive)
                    throw new InvalidOperationException("Mock Profile 5 PQ activation failed.");
                mockEngine.RestoreDefault();
                if (mockEngine.IsActive || !mockHw.MatchesTargetRegs(origRegsSnap))
                    throw new InvalidOperationException("Mock Profile 5 PQ 1:1 restore failed.");

                PrintJson(new
                {
                    ok = true,
                    targetPeakNits = opts.TargetPeakNits,
                    p81CrcValid = parsedP81.CrcValid,
                    p7MelClassified = true,
                    p7FelClassified = true,
                    p5PassthroughDetected = true,
                    p5MatrixAndLutVerified = true,
                    p5MockRestoreVerified = true,
                    st2094SeiBytes = seiLen,
                    st2094Verified = seiValid,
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
                var opts = new DvTransformOptions { TargetPeakNits = GetIntArg(args, "--target-nits", 1000) };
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
                TargetPeakNits = GetIntArg(args, "--target-nits", 1000),
                StripDvRpuNal = GetIntArg(args, "--strip-rpu", 1) != 0,
                StripProfile7ElNal = GetIntArg(args, "--strip-el", 1) != 0,
                EnableProfile5VuiPatch = GetIntArg(args, "--profile5-vui", 0) != 0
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
                Port = GetIntArg(args, "--port", 47627),
                IdleTimeoutSec = GetIntArg(args, "--idle-timeout-sec", 15),
                TargetPeakNits = GetIntArg(args, "--target-nits", 1000),
                StripDvRpuNal = GetIntArg(args, "--strip-rpu", 1) != 0,
                StripProfile7ElNal = GetIntArg(args, "--strip-el", 1) != 0,
                Profile5Mode = GetStringArg(args, "--profile5-mode") ?? "passthrough",
                TransportMode = GetStringArg(args, "--transport-mode") ?? "http-proxy",
                PqBackupFilePath = GetStringArg(args, "--pq-backup-file"),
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

        private static bool HasFlag(string[] args, string flag)
        {
            for (int i = 0; i < args.Length; i++)
                if (string.Equals(args[i], flag, StringComparison.Ordinal)) return true;
            return false;
        }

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

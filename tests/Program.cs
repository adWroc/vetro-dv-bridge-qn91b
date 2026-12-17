using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DvBridge;

static class TestRunner
{
    private static int _passed;
    private static int _failed;

    static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception("ASSERT FAILED: " + msg);
    }

    static void Run(string name, Action fn)
    {
        try
        {
            fn();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}: {ex.Message}");
        }
    }

    static async Task RunAsync(string name, Func<Task> fn)
    {
        try
        {
            await fn();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}: {ex.Message}");
        }
    }

    static async Task<int> Main()
    {
        Run("T1: ST.2084 PQ EOTF round-trip accuracy (0.005..10000 nits)", () =>
        {
            double[] samples = { 0.005, 0.05, 1.0, 10.0, 100.0, 400.0, 1000.0, 4000.0, 10000.0 };
            foreach (double nits in samples)
            {
                int pq = Hdr10PlusConverter.NitsToPq12(nits);
                double back = Hdr10PlusConverter.Pq12ToNits(pq);
                int pq2 = Hdr10PlusConverter.NitsToPq12(back);
                Assert(Math.Abs(pq - pq2) <= 1, $"PQ round-trip drift for {nits} nits: {pq} vs {pq2}");
            }
            Assert(Hdr10PlusConverter.NitsToPq12(1000.0) is >= 3070 and <= 3090, "1000 nits PQ12 expected ~3079");
            Assert(Hdr10PlusConverter.NitsToPq12(4000.0) is >= 3685 and <= 3710, "4000 nits PQ12 expected ~3696");
        });

        Run("T2: HEVC EPB round-trip & MPEG-2 CRC32", () =>
        {
            byte[] tricky = { 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x02, 0x00, 0x00, 0x03, 0x42, 0x00, 0x00, 0x00 };
            byte[] esc = HevcCodecUtils.InsertEpb(tricky);
            // Verify no unescaped 0x00 0x00 0x00..0x02 remains
            for (int i = 0; i + 2 < esc.Length; i++)
                Assert(!(esc[i] == 0 && esc[i + 1] == 0 && esc[i + 2] <= 2), "Unescaped start-code emulation sequence!");
            byte[] unesc = HevcCodecUtils.RemoveEpb(esc, 0, esc.Length);
            Assert(unesc.Length == tricky.Length, "EPB round-trip length mismatch");
            for (int i = 0; i < tricky.Length; i++)
                Assert(unesc[i] == tricky[i], $"EPB round-trip mismatch at {i}");

            byte[] checkStr = System.Text.Encoding.ASCII.GetBytes("123456789");
            uint crc = HevcCodecUtils.ComputeCrc32Mpeg2(checkStr, 0, checkStr.Length);
            Assert(crc == 0x0376E6E7u, $"MPEG-2 CRC32 check value mismatch: 0x{crc:X8} != 0x0376E6E7");
        });

        Run("T3: DV RPU parser (P8.1, P7 MEL, P7 FEL-BL, P5 IPTPQc2, corrupt CRC)", () =>
        {
            var trim1000 = new DvTrimPass
            {
                TargetMaxPq = Hdr10PlusConverter.NitsToPq12(1000),
                TrimSlope = 2250, TrimOffset = 2100, TrimPower = 1950,
                TrimChromaWeight = 2048, TrimSatGain = 2048, MsWeight = 2048
            };
            byte[] p81Nal = DvRpuParser.BuildSyntheticRpuNal(62, 3696, 1850, profile7: false, l2Trim: trim1000, l6MaxMasterNits: 4000, l6MaxCll: 3900, l6MaxFall: 410);
            var p81 = DvRpuParser.ParseNal(p81Nal, 0, p81Nal.Length, strictCrc: true);
            Assert(p81 != null && p81.Valid && p81.CrcValid, "P8.1 valid + CRC");
            Assert(p81!.ClassifyProfile(false) == DvProfileKind.Profile81, "P8.1 classification");
            Assert(p81.HasL1 && p81.L1MinPq == 62 && p81.L1MaxPq == 3696 && p81.L1AvgPq == 1850, "P8.1 L1 values");
            Assert(p81.Trims.Count == 1 && p81.Trims[0].TrimSlope == 2250 && p81.Trims[0].TrimOffset == 2100, "P8.1 L2 trim");
            Assert(p81.HasL6 && p81.L6MaxDisplayMasteringNits == 4000 && p81.L6MaxCll == 3900 && p81.L6MaxFall == 410, "P8.1 L6");

            byte[] p7MelNal = DvRpuParser.BuildSyntheticRpuNal(62, 2970, 1600, profile7: true, mel: true);
            var p7Mel = DvRpuParser.ParseNal(p7MelNal, 0, p7MelNal.Length, strictCrc: true);
            Assert(p7Mel != null && p7Mel.ClassifyProfile(true) == DvProfileKind.Profile7Mel, "P7 MEL classification");

            byte[] p7FelNal = DvRpuParser.BuildSyntheticRpuNal(62, 3696, 1900, profile7: true, mel: false);
            var p7Fel = DvRpuParser.ParseNal(p7FelNal, 0, p7FelNal.Length, strictCrc: true);
            Assert(p7Fel != null && p7Fel.ClassifyProfile(true) == DvProfileKind.Profile7FelBl, "P7 FEL-BL classification");

            byte[] p5Nal = DvRpuParser.BuildSyntheticRpuNal(62, 3079, 1700, profile5: true);
            var p5 = DvRpuParser.ParseNal(p5Nal, 0, p5Nal.Length, strictCrc: true);
            Assert(p5 != null && p5.ClassifyProfile(false) == DvProfileKind.Profile5IptPqc2, "P5 classification");

            // Corrupt 1 bit before CRC -> strict rejects, tolerant flags CrcValid=false
            byte[] corrupt = (byte[])p81Nal.Clone();
            corrupt[corrupt.Length - 3] ^= 0x01;
            Assert(DvRpuParser.ParseNal(corrupt, 0, corrupt.Length, strictCrc: true) == null, "Strict CRC rejects corruption");
            var soft = DvRpuParser.ParseNal(corrupt, 0, corrupt.Length, strictCrc: false);
            Assert(soft != null && !soft.CrcValid, "Tolerant CRC flags CrcValid=false");
        });

        Run("T4: ST 2094-40 Bezier monotonicity, dark scene bypass, L2 trim influence, target 400 vs 1000", () =>
        {
            byte[] brightNoTrimNal = DvRpuParser.BuildSyntheticRpuNal(62, 3696, 1850);
            byte[] brightTrimNal = DvRpuParser.BuildSyntheticRpuNal(62, 3696, 1850, l2Trim: new DvTrimPass
            {
                TargetMaxPq = Hdr10PlusConverter.NitsToPq12(1000),
                TrimSlope = 2600, TrimOffset = 2400, TrimPower = 1800,
                TrimChromaWeight = 2048, TrimSatGain = 2048, MsWeight = 2048
            });
            byte[] darkNal = DvRpuParser.BuildSyntheticRpuNal(62, 2220, 1150); // ~150 nits

            var rNoTrim = DvRpuParser.ParseNal(brightNoTrimNal, 0, brightNoTrimNal.Length, true)!;
            var rTrim = DvRpuParser.ParseNal(brightTrimNal, 0, brightTrimNal.Length, true)!;
            var rDark = DvRpuParser.ParseNal(darkNal, 0, darkNal.Length, true)!;

            var m1000 = Hdr10PlusConverter.ComputeMetadata(rNoTrim, new DvTransformOptions { TargetPeakNits = 1000 });
            var m1000Trim = Hdr10PlusConverter.ComputeMetadata(rTrim, new DvTransformOptions { TargetPeakNits = 1000 });
            var m400 = Hdr10PlusConverter.ComputeMetadata(rNoTrim, new DvTransformOptions { TargetPeakNits = 400 });
            var mDark = Hdr10PlusConverter.ComputeMetadata(rDark, new DvTransformOptions { TargetPeakNits = 1000 });

            Assert(m1000.ToneMappingFlag, "Bright 4000-nit scene enables tone_mapping_flag at 1000 target");
            Assert(!mDark.ToneMappingFlag, "Dark 150-nit scene sets tone_mapping_flag=false at 1000 target");
            Assert(m1000.KneePointX != m1000Trim.KneePointX || m1000.KneePointY != m1000Trim.KneePointY, "L2 trim shifts knee point");
            Assert(m400.TargetSystemDisplayMaxNits == 400 && m1000.TargetSystemDisplayMaxNits == 1000, "Target nits propagated");

            for (int i = 1; i < 9; i++)
            {
                Assert(m1000.BezierAnchors[i] >= m1000.BezierAnchors[i - 1], "Bezier anchors strictly non-decreasing (1000)");
                Assert(m400.BezierAnchors[i] >= m400.BezierAnchors[i - 1], "Bezier anchors strictly non-decreasing (400)");
            }

            byte[] sei400 = Hdr10PlusConverter.BuildPrefixSeiNal(m400, 1);
            byte[] sei1000 = Hdr10PlusConverter.BuildPrefixSeiNal(m1000, 1);
            Assert(Hdr10PlusConverter.IsSt2094_40PrefixSei(sei400, 0, sei400.Length), "SEI 400 passes detector");
            Assert(Hdr10PlusConverter.IsSt2094_40PrefixSei(sei1000, 0, sei1000.Length), "SEI 1000 passes detector");
            Assert(sei400.Length != sei1000.Length || !System.Linq.Enumerable.SequenceEqual(sei400, sei1000), "SEI 400 and 1000 differ");
        });

        Run("T5: HevcAccessUnitRewriter (hvc1 + Annex-B, EL strip, stale SEI replace, P5 passthrough, cache)", () =>
        {
            var opts = new DvTransformOptions { TargetPeakNits = 1000 };
            var rw = new HevcAccessUnitRewriter(opts);
            var stats = new DvStreamStats();

            byte[] vps = { 0x40, 0x01, 0x0C, 0x01 };
            byte[] staleRpu = DvRpuParser.BuildSyntheticRpuNal(62, 2900, 1400);
            byte[] staleSei = Hdr10PlusConverter.BuildPrefixSeiNal(
                Hdr10PlusConverter.ComputeMetadata(DvRpuParser.ParseNal(staleRpu, 0, staleRpu.Length, true)!, new DvTransformOptions { TargetPeakNits = 400 }), 1);
            byte[] idr = { 0x26, 0x01, 0xDE, 0xAD, 0xBE, 0xEF };
            byte[] el = { 0x7E, 0x01, 0x55, 0x66 };
            byte[] rpu = DvRpuParser.BuildSyntheticRpuNal(62, 3696, 1850, profile7: true, mel: false);

            // Build hvc1 AU: VPS + staleSei + IDR + EL + RPU
            using var ms = new MemoryStream();
            void Put(byte[] n) { HevcAccessUnitRewriter.WriteBeLength(ms, n.Length, 4); ms.Write(n, 0, n.Length); }
            Put(vps); Put(staleSei); Put(idr); Put(el); Put(rpu);
            byte[] au = ms.ToArray();

            byte[] out1 = rw.TransformLengthPrefixedAu(au, 0, au.Length, 4, stats);
            byte[] out2 = rw.TransformLengthPrefixedAu(au, 0, au.Length, 4, stats);
            Assert(System.Linq.Enumerable.SequenceEqual(out1, out2), "Cached second frame matches first byte-for-byte");
            Assert(stats.FramesCacheHit == 1, "Shot cache hit recorded");
            Assert(stats.ElNalsStripped == 2, "EL stripped on both frames");
            Assert(stats.DetectedProfile == DvProfileKind.Profile7FelBl, "FEL-BL detected");

            // Parse output NALs: must be [VPS, fresh ST2094-40 PREFIX_SEI, IDR] — ZERO UNSPEC62/63, ZERO duplicate ST2094-40!
            int p = 0;
            var outTypes = new List<int>();
            int stCount = 0;
            while (p + 4 <= out1.Length)
            {
                int l = HevcAccessUnitRewriter.ReadBeLength(out1, p, 4);
                p += 4;
                int nt = (out1[p] >> 1) & 0x3F;
                outTypes.Add(nt);
                if (Hdr10PlusConverter.IsSt2094_40PrefixSei(out1, p, l)) stCount++;
                p += l;
            }
            Assert(outTypes.Count == 3 && outTypes[0] == 32 && outTypes[1] == 39 && outTypes[2] == 19, $"Unexpected output NAL order: [{string.Join(",", outTypes)}]");
            Assert(stCount == 1, "Exactly one fresh ST 2094-40 SEI");

            // Annex-B check
            byte[] sc = { 0, 0, 0, 1 };
            using var ab = new MemoryStream();
            ab.Write(sc, 0, 4); ab.Write(idr, 0, idr.Length);
            ab.Write(sc, 0, 4); ab.Write(rpu, 0, rpu.Length);
            byte[] abOut = rw.TransformAnnexBAu(ab.ToArray(), 0, (int)ab.Length, stats);
            var abNals = HevcAccessUnitRewriter.SplitAnnexBNals(abOut, 0, abOut.Length);
            Assert(abNals.Count == 2 && abNals[0].Type == 39 && abNals[1].Type == 19, "Annex-B rewrite order [PREFIX_SEI, IDR]");

            // Profile 5 passthrough check
            byte[] p5Rpu = DvRpuParser.BuildSyntheticRpuNal(62, 3079, 1700, profile5: true);
            using var p5Ms = new MemoryStream();
            HevcAccessUnitRewriter.WriteBeLength(p5Ms, idr.Length, 4); p5Ms.Write(idr, 0, idr.Length);
            HevcAccessUnitRewriter.WriteBeLength(p5Ms, p5Rpu.Length, 4); p5Ms.Write(p5Rpu, 0, p5Rpu.Length);
            byte[] p5In = p5Ms.ToArray();
            byte[] p5Out = rw.TransformLengthPrefixedAu(p5In, 0, p5In.Length, 4, stats);
            Assert(System.Linq.Enumerable.SequenceEqual(p5In, p5Out), "Profile 5 AU passed through untouched in Module 1");
            Assert(stats.Profile5FramesSeen == 1, "Profile 5 frame counted");
        });

        Run("T6: Stage 2 & Module TOP 2 architectural seams (zero collision, 0 MMIO)", () =>
        {
            using var hook = new Stage2MuseVideoHookSkeleton();
            Assert(!hook.IsSupported && !hook.IsAttached, "Stage 2 skeleton passive in http-proxy mode");
            Assert(hook.TargetElement == "libOMX.SDP.DVDE.Decoder.so" && hook.TargetPad.Contains("VIDIOC_QBUF"), "Stage 2 hook targets libOMX.SDP.DVDE.Decoder.so VIDIOC_QBUF");
            Assert(Array.IndexOf(hook.ExcludedAudioBridgeTargets, "libmmfplayer.so") >= 0 && Array.IndexOf(hook.ExcludedAudioBridgeTargets, "mmpcmsink") >= 0, "vetro-audio-bridge libraries explicitly excluded");

            using var p5 = new PassiveP5PqEngineStub();
            Assert(!p5.IsActive && p5.MmioWriteCount == 0, "Module 2 P5 stub has 0 MMIO writes");
            var m = DeXvyccMatrixQ313.S90cHdrBt2020;
            Assert(m.YToR == 0x2000 && m.CrToR == 0x2985 && m.CbToG == unchecked((short)0xFB5E) && m.CrToG == unchecked((short)0xEFEA) && m.CbToB == 0x34F9 && m.UOffset == 0x200, "S90C live Q3.13 matrix constants match hardware");
        });

        await RunAsync("T7: End-to-end LocalHttpServer (health, MKV & MP4 probe, stream, HTTP Range 206, ?start= seek, idle auto-exit)", async () =>
        {
            // Find generated fixture clips from E:\tmp\dv_gate if available, or build a tiny valid MKV/MP4 via ffmpeg
            string workDir = Path.Combine(Path.GetTempPath(), "dv_bridge_tests_" + Process.GetCurrentProcess().Id);
            Directory.CreateDirectory(workDir);
            try
            {
                string dvMkv = Path.Combine(workDir, "sample_dv_p81.mkv");
                string dvMp4 = Path.Combine(workDir, "sample_dv_p81.mp4");
                BuildRealDvTestClips(dvMkv, dvMp4);

                using var server = new LocalHttpServer(new OnDemandServerOptions
                {
                    Host = "127.0.0.1",
                    Port = 0, // ephemeral free port
                    IdleTimeoutSec = 3,
                    TargetPeakNits = 1000
                });

                using var cts = new CancellationTokenSource();
                var runTask = server.RunAsync(cts.Token);

                // Wait for port bind
                for (int i = 0; i < 40 && server.BoundPort == 0; i++) await Task.Delay(25);
                Assert(server.BoundPort > 0, "Server bound ephemeral port");
                string baseUrl = $"http://127.0.0.1:{server.BoundPort}";

                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

                // 1. Health
                string healthJson = await http.GetStringAsync($"{baseUrl}/internal/health");
                Assert(healthJson.Contains("\"ok\":true") && healthJson.Contains("\"mmioWrites\":0"), "Health JSON OK");

                // 2. Probe MKV & MP4
                string pMkvJson = await http.GetStringAsync($"{baseUrl}/dv/probe?url={Uri.EscapeDataString(dvMkv)}");
                using (var doc = JsonDocument.Parse(pMkvJson))
                {
                    var r = doc.RootElement;
                    Assert(r.GetProperty("ok").GetBoolean(), "MKV probe ok");
                    Assert(r.GetProperty("container").GetString() == "mkv", "MKV container");
                    Assert(r.GetProperty("rpuFound").GetBoolean(), "MKV RPU found");
                    Assert(r.GetProperty("detectedDvProfile").GetString() == "dv-p8.1", $"MKV profile={r.GetProperty("detectedDvProfile").GetString()}");
                    Assert(r.GetProperty("audioTracks").GetArrayLength() >= 1, "MKV audio track detected");
                }

                string pMp4Json = await http.GetStringAsync($"{baseUrl}/dv/probe?url={Uri.EscapeDataString(dvMp4)}");
                using (var doc = JsonDocument.Parse(pMp4Json))
                {
                    var r = doc.RootElement;
                    Assert(r.GetProperty("ok").GetBoolean(), "MP4 probe ok");
                    Assert(r.GetProperty("container").GetString() == "mp4", "MP4 container");
                    Assert(r.GetProperty("rpuFound").GetBoolean(), "MP4 RPU found");
                    Assert(r.GetProperty("detectedDvProfile").GetString() == "dv-p8.1", $"MP4 profile={r.GetProperty("detectedDvProfile").GetString()}");
                }

                // 3. HTTP 206 Partial Content Range probe on MKV stream
                using (var rngReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/dv/stream.mkv?url={Uri.EscapeDataString(dvMkv)}&targetNits=1000"))
                {
                    rngReq.Headers.Range = new RangeHeaderValue(0, 4095);
                    using var rngResp = await http.SendAsync(rngReq);
                    Assert(rngResp.StatusCode == HttpStatusCode.PartialContent, $"Expected 206, got {rngResp.StatusCode}");
                    byte[] bytes = await rngResp.Content.ReadAsByteArrayAsync();
                    Assert(bytes.Length == 4096 && MkvRemuxer.IsMkvMagic(bytes, bytes.Length), "Range 206 starts with valid EBML magic");
                }

                // 4. Full stream MKV & MP4 + verify with ffprobe!
                string outMkv = Path.Combine(workDir, "out_hdr10p.mkv");
                string outMp4 = Path.Combine(workDir, "out_hdr10p.mp4");
                string outMkvSeek = Path.Combine(workDir, "out_hdr10p_seek.mkv");

                File.WriteAllBytes(outMkv, await http.GetByteArrayAsync($"{baseUrl}/dv/stream.mkv?url={Uri.EscapeDataString(dvMkv)}&targetNits=1000"));
                File.WriteAllBytes(outMp4, await http.GetByteArrayAsync($"{baseUrl}/dv/stream.mp4?url={Uri.EscapeDataString(dvMp4)}&targetNits=400"));
                File.WriteAllBytes(outMkvSeek, await http.GetByteArrayAsync($"{baseUrl}/dv/stream.mkv?url={Uri.EscapeDataString(dvMkv)}&targetNits=1000&start=2.0"));

                Assert(new FileInfo(outMkv).Length > 10000, "Output MKV non-empty");
                Assert(new FileInfo(outMp4).Length > 10000, "Output fMP4 non-empty");
                Assert(new FileInfo(outMkvSeek).Length > 1000 && new FileInfo(outMkvSeek).Length < new FileInfo(outMkv).Length, "Seeked MKV shorter than full MKV");

                // Verify BOTH MKV and fMP4 outputs with ffprobe: HDR10+ ST 2094-40 present AND audio stream intact!
                VerifyFfprobeHdr10Plus(outMkv, expectAudio: true, expectTargetNits: 1000);
                VerifyFfprobeHdr10Plus(outMp4, expectAudio: true, expectTargetNits: 400);

                // 5. Verify idle auto-exit (IdleTimeoutSec=3) completes cleanly without external cancel!
                var completed = await Task.WhenAny(runTask, Task.Delay(6000));
                Assert(completed == runTask, "Idle watchdog auto-exited server cleanly within 6s");
            }
            finally
            {
                try { Directory.Delete(workDir, recursive: true); } catch { }
            }
        });

        Run("T8: Mp4Remuxer GOP Range batching (<=16 ReadAt calls for 280+ samples) & mvex/mehd full duration in ffprobe", () =>
        {
            string workDir = Path.Combine(Path.GetTempPath(), "dv_bridge_t8_" + Process.GetCurrentProcess().Id);
            Directory.CreateDirectory(workDir);
            try
            {
                string dvMkv = Path.Combine(workDir, "t8.mkv");
                string dvMp4 = Path.Combine(workDir, "t8.mp4");
                string outFmp4 = Path.Combine(workDir, "t8_out.mp4");
                BuildRealDvTestClips(dvMkv, dvMp4);

                using var rawFs = File.OpenRead(dvMp4);
                using var counting = new CountingRangeSource(new StreamRangeSource(rawFs, leaveOpen: true));
                var opts = new DvTransformOptions { TargetPeakNits = 1000 };
                DvRemuxSummary sum;
                using (var outFs = File.Create(outFmp4))
                {
                    sum = Mp4Remuxer.RemuxToFmp4(counting, outFs, opts);
                }
                Assert(sum.Ok, "MP4 remux succeeded");
                Assert(sum.FramesInjectedHdr10Plus >= 90, $"Expected >=90 frames converted, got {sum.FramesInjectedHdr10Plus}");
                // 96 video + ~188 audio = ~284 samples; with GOP batching we must do <= 16 ReadAt calls (vs ~290 unbatched!)
                Assert(counting.ReadAtCalls <= 16, $"Expected <=16 batched ReadAt calls for ~284 samples, got {counting.ReadAtCalls}");

                // Verify binary mvex/mehd box exists in init segment
                byte[] fmp4Bytes = File.ReadAllBytes(outFmp4);
                Assert(ContainsAscii(fmp4Bytes, "mvex") && ContainsAscii(fmp4Bytes, "mehd"), "Output fMP4 init moov contains mvex/mehd");

                // Verify ffprobe reports FULL ~4.0s duration (not just first 1s fragment!)
                string fmtJson = RunProc("ffprobe", $"-v error -show_format -show_streams -of json \"{outFmp4}\"");
                using var doc = JsonDocument.Parse(fmtJson);
                double dur = double.Parse(doc.RootElement.GetProperty("format").GetProperty("duration").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
                Assert(dur >= 3.85 && dur <= 4.15, $"Expected full fMP4 duration ~4.0s from mvhd+mehd, got {dur:F3}s");
                Console.WriteLine($"       -> MP4 GOP batching: {counting.ReadAtCalls} ReadAt calls for {sum.FramesInjectedHdr10Plus}v+audio samples | ffprobe duration={dur:F3}s");
            }
            finally
            {
                try { Directory.Delete(workDir, recursive: true); } catch { }
            }
        });

        Run("T9: Module TOP 2 HEVC SPS VUI patcher (2/2/2 -> 9/16/9 full-range) + static HDR10 MDCV/CLL on Profile 5 MKV & MP4", () =>
        {
            string workDir = Path.Combine(Path.GetTempPath(), "dv_bridge_t9_" + Process.GetCurrentProcess().Id);
            Directory.CreateDirectory(workDir);
            try
            {
                string p5Mkv = Path.Combine(workDir, "p5.mkv");
                string p5Mp4 = Path.Combine(workDir, "p5.mp4");
                BuildRealProfile5TestClips(p5Mkv, p5Mp4);

                // 1. Passthrough mode (default) must NOT mutate VUI (remains unspecified/unknown)
                string passMkv = Path.Combine(workDir, "p5_pass.mkv");
                using (var src = new StreamRangeSource(File.OpenRead(p5Mkv), leaveOpen: false))
                using (var dst = File.Create(passMkv))
                {
                    var s = MkvRemuxer.Remux(src, dst, new DvTransformOptions { EnableProfile5VuiPatch = false });
                    Assert(s.Ok && s.Profile5FramesSeen >= 40, $"P5 passthrough saw {s.Profile5FramesSeen} frames");
                }
                VerifyFfprobeVui(passMkv, expectPatchedHdr10: false);

                // 2. Opt-in pq-bridge mode MUST patch SPS VUI -> BT.2020 / PQ (9/16/9) full-range + inject static MDCV/CLL on BOTH MKV and fMP4!
                string patchedMkv = Path.Combine(workDir, "p5_patched.mkv");
                string patchedMp4 = Path.Combine(workDir, "p5_patched.mp4");
                bool mkvDetectedP5 = false, mp4DetectedP5 = false;

                using (var src = new StreamRangeSource(File.OpenRead(p5Mkv), leaveOpen: false))
                using (var dst = File.Create(patchedMkv))
                {
                    var s = MkvRemuxer.Remux(src, dst, new DvTransformOptions { EnableProfile5VuiPatch = true },
                        onProfileDetected: (p, _) => { if (p == DvProfileKind.Profile5IptPqc2) mkvDetectedP5 = true; });
                    Assert(s.Ok && mkvDetectedP5, "MKV detected Profile 5 and invoked callback");
                }

                using (var src = new StreamRangeSource(File.OpenRead(p5Mp4), leaveOpen: false))
                using (var dst = File.Create(patchedMp4))
                {
                    var s = Mp4Remuxer.RemuxToFmp4(src, dst, new DvTransformOptions { EnableProfile5VuiPatch = true },
                        onProfileDetected: (p, _) => { if (p == DvProfileKind.Profile5IptPqc2) mp4DetectedP5 = true; });
                    Assert(s.Ok && mp4DetectedP5, "MP4 detected Profile 5 and invoked callback");
                }

                VerifyFfprobeVui(patchedMkv, expectPatchedHdr10: true);
                VerifyFfprobeVui(patchedMp4, expectPatchedHdr10: true);
                Console.WriteLine("       -> Profile 5 SPS VUI 2/2/2 -> bt2020/smpte2084/bt2020nc (pc) + static MDCV/CLL verified by ffprobe on MKV & fMP4");
            }
            finally
            {
                try { Directory.Delete(workDir, recursive: true); } catch { }
            }
        });

        Run("T10: Module TOP 2 Profile5ColorMath (DE_XVYCC Q3.13 + WCR_MAIN 17^3 LUT) accuracy & neutral invariance", () =>
        {
            var mat = Profile5ColorMath.ComputeDeXvyccMatrixQ313();
            uint[] lut = Profile5ColorMath.BuildWcrMain17x17x17Lut();

            // 1. Verify Q3.13 neutral gain and offsets
            Assert(mat.YToR == 0x2000 && mat.YToG == 0x2000 && mat.YToB == 0x2000, $"Neutral Y gain must be exact 0x2000: {mat.YToR:X4},{mat.YToG:X4},{mat.YToB:X4}");
            Assert(mat.YOffset == 0 && mat.UOffset == 0x200 && mat.VOffset == 0x200, "10-bit YUV offsets must be 0, 0x200, 0x200");
            Assert(lut.Length == Profile5ColorMath.WcrLutPaddedWords, $"Expected {Profile5ColorMath.WcrLutPaddedWords} words, got {lut.Length}");

            // 2. Verify live S90C 27-bit signed 3x9-bit delta packing (0x07FFFFFF == (-1,-1,-1))
            uint negOne = Profile5ColorMath.PackWcrDelta(-1, -1, -1);
            Assert(negOne == 0x07FFFFFFu, $"Pack(-1,-1,-1) expected 0x07FFFFFF, got 0x{negOne:X8}");
            var (ur, ug, ub) = Profile5ColorMath.UnpackWcrDelta(negOne);
            Assert(ur == -1 && ug == -1 && ub == -1, "Unpack(0x07FFFFFF) == (-1,-1,-1)");

            // 3. Neutral gray invariance across all 17 diagonal nodes and intermediate grays
            for (int k = 0; k < 17; k++)
                Assert(lut[k * 17 * 17 + k * 17 + k] == 0u, $"Diagonal gray LUT node {k} must be exact 0x00000000");

            double[] grays = { 0.0, 0.1, 0.25, 0.5, 0.75, 0.9, 1.0 };
            foreach (double g in grays)
            {
                var (iVal, pVal, tVal) = Profile5ColorMath.PqBt2020ToIptPqc2(g, g, g);
                var (rOut, gOut, bOut) = Profile5ColorMath.SimulateHardwarePipeline(iVal, pVal, tVal, mat, lut);
                double err = Math.Max(Math.Abs(rOut - g), Math.Max(Math.Abs(gOut - g), Math.Abs(bOut - g)));
                Assert(err < 1e-3, $"Neutral gray {g} drift too high: {err:F5}");
            }

            // 4. Chromatic BT.2020 PQ test vectors: compare broken BT.2020 decode vs Stage1+Stage2 HW pipeline
            (double R, double G, double B)[] vectors =
            {
                (0.75, 0.20, 0.15), // saturated red
                (0.20, 0.75, 0.20), // saturated green
                (0.15, 0.25, 0.75), // saturated blue
                (0.75, 0.70, 0.20), // yellow
                (0.20, 0.70, 0.72), // cyan
                (0.70, 0.22, 0.68), // magenta
                (0.62, 0.48, 0.39), // skin tone
                (0.50, 0.35, 0.25), // warm wood
                (0.32, 0.45, 0.60), // sky blue
                (0.82, 0.55, 0.25)  // HDR orange
            };

            double brokenErrSum = 0, hwErrSum = 0, hwErrMax = 0, filmErrMax = 0, dominantChErrMax = 0;
            for (int vi = 0; vi < vectors.Length; vi++)
            {
                var v = vectors[vi];
                var (iVal, pVal, tVal) = Profile5ColorMath.PqBt2020ToIptPqc2(v.R, v.G, v.B);
                // Broken decode: Samsung treating (I, P, T) as standard BT.2020 YCbCr via S90cHdrBt2020
                var (br, bg, bb) = Profile5ColorMath.SimulateHardwarePipeline(iVal, pVal, tVal, DeXvyccMatrixQ313.S90cHdrBt2020, null);
                double bErr = (Math.Abs(br - v.R) + Math.Abs(bg - v.G) + Math.Abs(bb - v.B)) / 3.0;
                brokenErrSum += bErr;

                var (hr, hg, hb) = Profile5ColorMath.SimulateHardwarePipeline(iVal, pVal, tVal, mat, lut);
                double hErr = (Math.Abs(hr - v.R) + Math.Abs(hg - v.G) + Math.Abs(hb - v.B)) / 3.0;
                hwErrSum += hErr;
                if (hErr > hwErrMax) hwErrMax = hErr;
                // Film/natural tones (indices 6..9: skin, wood, sky, HDR orange) must achieve reference accuracy (<0.01)
                if (vi >= 6 && hErr > filmErrMax) filmErrMax = hErr;
                // Dominant channel accuracy across ALL 10 vectors (including extreme 500,000:1 primaries)
                double domErr = v.R >= v.G && v.R >= v.B ? Math.Abs(hr - v.R)
                    : (v.G >= v.R && v.G >= v.B ? Math.Abs(hg - v.G) : Math.Abs(hb - v.B));
                if (domErr > dominantChErrMax) dominantChErrMax = domErr;
            }
            double brokenMean = brokenErrSum / vectors.Length;
            double hwMean = hwErrSum / vectors.Length;
            double reductionPct = (1.0 - hwMean / brokenMean) * 100.0;
            Assert(brokenMean > 0.25, $"Expected large broken BT.2020 error (>0.25), got {brokenMean:F4}");
            Assert(hwMean < 0.022 && reductionPct >= 92.0, $"HW DE_XVYCC+WCR_MAIN mean error too high: mean={hwMean:F4} ({reductionPct:F1}% reduction)");
            Assert(filmErrMax < 0.010, $"Natural film tones max error too high: {filmErrMax:F4}");
            Assert(dominantChErrMax < 0.005, $"Dominant luminance channel error too high: {dominantChErrMax:F4}");
            Console.WriteLine($"       -> IPTPQc2->PQ BT.2020 |dPQ|: broken={brokenMean:F4} -> HW Q3.13+17^3={hwMean:F4} ({reductionPct:F1}% reduction | filmMax={filmErrMax:F4} | domChMax={dominantChErrMax:F4})");
        });

        Run("T11: Module TOP 2 Profile5PqEngine (0 MMIO passthrough, pq-backup.bin, shadow slot, avocd watchdog, 1:1 restore & ExecStopPost)", () =>
        {
            string workDir = Path.Combine(Path.GetTempPath(), "dv_bridge_t11_" + Process.GetCurrentProcess().Id);
            Directory.CreateDirectory(workDir);
            string backupPath = Path.Combine(workDir, "pq-backup.bin");
            try
            {
                var mat = Profile5ColorMath.ComputeDeXvyccMatrixQ313();
                uint[] lut = Profile5ColorMath.BuildWcrMain17x17x17Lut();

                // A. Passive mode MUST perform 0 MMIO writes
                using (var passive = new PassiveP5PqEngineStub())
                {
                    Assert(!passive.TryActivateProfile5(mat, lut), "Passive stub refuses activation");
                    Assert(passive.MmioWriteCount == 0 && !passive.IsActive, "Passive mode strictly 0 MMIO writes");
                }

                // B. Active opt-in mode on InMemoryMockPqBackend with seeded original LUT pattern
                using var hw = new InMemoryMockPqBackend();
                uint origLutBase = hw.ReadVeReg(Profile5PqEngine.RegVeWcrLutifBase);
                var origLutPattern = new uint[Profile5ColorMath.WcrLutPaddedWords];
                for (int i = 0; i < origLutPattern.Length; i++) origLutPattern[i] = (uint)(0x00A50000 ^ (i * 2654435761u));
                hw.WriteDpMapWords(origLutBase, origLutPattern, origLutPattern.Length);
                uint[] origRegs = hw.SnapshotTargetRegs();

                using (var engine = new Profile5PqEngine(hw, backupPath))
                {
                    Assert(engine.TryActivateProfile5(mat, lut), "Opt-in P5 activation succeeded");
                    Assert(engine.IsActive && engine.MmioWriteCount > 0, "Engine active with tracked MMIO writes");
                    Assert(File.Exists(backupPath), "pq-backup.bin persisted before MMIO writes");

                    // Shadow slot must differ from origLutBase, and original LUT buffer must be 100% untouched!
                    uint activeBase = hw.ReadVeReg(Profile5PqEngine.RegVeWcrLutifBase);
                    Assert(activeBase != origLutBase, $"Double-buffered shadow slot 0x{activeBase:X8} != original 0x{origLutBase:X8}");
                    var checkOrigLut = new uint[origLutPattern.Length];
                    hw.ReadDpMapWords(origLutBase, checkOrigLut, checkOrigLut.Length);
                    Assert(System.Linq.Enumerable.SequenceEqual(origLutPattern, checkOrigLut), "Original LUT buffer untouched in RAM");

                    // Watchdog: simulate avocd picture-mode change overwriting DE_XVYCC[0] & VE_WCR_LUTIF_BASE
                    hw.WriteDeReg(Profile5PqEngine.RegDeXvyccBase, 0x1234);
                    hw.WriteVeReg(Profile5PqEngine.RegVeWcrLutifBase, origLutBase);
                    engine.CheckWatchdogTick();
                    Assert(engine.WatchdogReapplyCount == 1, $"Watchdog detected avocd overwrite and re-applied ({engine.WatchdogReapplyCount})");
                    Assert(hw.ReadVeReg(Profile5PqEngine.RegVeWcrLutifBase) == activeBase, "Watchdog restored shadow LUT base");

                    // Normal stop -> unconditional 1:1 restore
                    engine.RestoreDefault();
                    Assert(!engine.IsActive, "Engine inactive after RestoreDefault");
                    Assert(hw.MatchesTargetRegs(origRegs), "All 16 DE_XVYCC + VE_WCR regs restored 1:1 bit-exact");
                    Assert(!File.Exists(backupPath), "pq-backup.bin cleaned after successful restore");
                }

                // C. Crash recovery simulation (systemd ExecStopPost --restore-pq)
                using (var crashedEngine = new Profile5PqEngine(hw, backupPath))
                {
                    Assert(crashedEngine.TryActivateProfile5(mat, lut), "Re-activation before simulated crash");
                    Assert(File.Exists(backupPath), "pq-backup.bin exists during active stream");
                    // Intentionally do NOT call RestoreDefault() — simulate SIGKILL before Dispose by leaving regs mutated!
                    // Copy backupPath aside because using-Dispose would restore cleanly, then re-mutate HW and test standalone RestoreFromBackupFile.
                    byte[] savedBackupBytes = File.ReadAllBytes(backupPath);
                    crashedEngine.RestoreDefault();
                    // Re-dirty HW registers and drop backup file back to simulate SIGKILL crash state
                    hw.WriteDeReg(Profile5PqEngine.RegDeXvyccBase, 0xDEAD);
                    hw.WriteVeReg(Profile5PqEngine.RegVeWcrLutifBase, origLutBase + Profile5PqEngine.WcrSlotStrideBytes);
                    File.WriteAllBytes(backupPath, savedBackupBytes);
                }

                Assert(!hw.MatchesTargetRegs(origRegs), "Simulated crashed state has dirty HW regs");
                bool recovered = Profile5PqEngine.RestoreFromBackupFile(hw, backupPath, out int restoreWrites);
                Assert(recovered && restoreWrites > 0, $"ExecStopPost RestoreFromBackupFile succeeded ({restoreWrites} writes)");
                Assert(hw.MatchesTargetRegs(origRegs), "ExecStopPost restored all 16 regs 1:1 bit-exact");
                var afterLut = new uint[origLutPattern.Length];
                hw.ReadDpMapWords(origLutBase, afterLut, afterLut.Length);
                Assert(System.Linq.Enumerable.SequenceEqual(origLutPattern, afterLut), "ExecStopPost restored original 4920-word LUT 1:1 bit-exact");
                Assert(!File.Exists(backupPath), "ExecStopPost removed pq-backup.bin after restore");
            }
            finally
            {
                try { Directory.Delete(workDir, recursive: true); } catch { }
            }
        });

        Run("T12: Stage 2 ElfSymbolDiscovery + Thumb2VideoHookEmitter on real S90C ELF + audio-bridge refusal", () =>
        {
            // 1. Hard refusal for every library owned by vetro-audio-bridge
            foreach (string forbidden in new[] { "/usr/lib/libmmfplayer.so.0.0.0", "/usr/lib/gstreamer-1.0/libgstffmpeg.so", "/usr/lib/gstreamer-1.0/libgstmmpcmsink.so" })
            {
                var denied = ElfSymbolDiscovery.DiscoverFromBytes(new byte[128], forbidden);
                Assert(!denied.IsValid && denied.Error == "refused-audio-bridge-owned-library", $"Must refuse audio-bridge lib {forbidden}");
            }

            // 2. Semantic discovery & Thumb-2 emission on real S90C libOMX.SDP.DVDE.Decoder.so
            const string realS90cDvde = @"E:\tmp\dv_native_re\bins\libOMX.SDP.DVDE.Decoder.so";
            Assert(File.Exists(realS90cDvde), "Real S90C libOMX.SDP.DVDE.Decoder.so dump present");
            var plan = ElfSymbolDiscovery.DiscoverFromFile(realS90cDvde);
            Assert(plan.IsValid, $"ELF discovery failed: {plan.Error}");
            Assert(plan.HookCallsiteOffset == 0x2486u, $"Expected callsite 0x2486, got 0x{plan.HookCallsiteOffset:X}");
            Assert(plan.OriginalCallsiteBytes.Length == 4 && plan.OriginalCallsiteBytes[0] == 0xFE && plan.OriginalCallsiteBytes[1] == 0xF7 && plan.OriginalCallsiteBytes[2] == 0xC8 && plan.OriginalCallsiteBytes[3] == 0xED, "Original blx ioctl@PLT bytes match");
            Assert(plan.CodeCaveFileOffset == 0x6100u && plan.CodeCaveCapacity >= 3000u, $"Code cave 0x{plan.CodeCaveFileOffset:X} cap={plan.CodeCaveCapacity}");
            Assert(plan.ShmRwVaddr == 0x17800u && plan.ShmSize == 2048u, $"SHM 0x{plan.ShmRwVaddr:X} sz={plan.ShmSize}");
            Assert(plan.PltIoctl == 0x1018u && plan.PltMemcpy == 0x0FACu && plan.PltMalloc == 0x0FC4u && plan.PltFree == 0x10FCu && plan.PltPoll == 0x1000u, "Resolved PLT table exact");

            var emitted = Thumb2VideoHookEmitter.Emit(plan);
            Assert(emitted.CodeCaveBytes.Length > 400 && emitted.CodeCaveBytes.Length <= 2048, $"Thumb-2 payload size={emitted.CodeCaveBytes.Length}B");
            Assert(emitted.CallsitePatch4B.Length == 4 && emitted.CallsitePatch4B[0] == 0x03 && emitted.CallsitePatch4B[1] == 0xF0 && emitted.CallsitePatch4B[2] == 0x3B && emitted.CallsitePatch4B[3] == 0xFE, "4-byte BL #0x6100 callsite patch exact");
            Console.WriteLine($"       -> S90C libOMX.SDP.DVDE.Decoder.so: callsite=0x{plan.HookCallsiteOffset:X4} -> cave=0x{plan.CodeCaveFileOffset:X4} ({emitted.CodeCaveBytes.Length}B / {plan.CodeCaveCapacity}B) | shm=0x{plan.ShmRwVaddr:X5}");
        });

        Run("T13: Stage 2 MuseVideoHookEngine lifecycle (attach, 0 audio-bridge writes, P8.1 & P5 mailbox, 1:1 SHA-256 restore)", () =>
        {
            const string realS90cDvde = @"E:\tmp\dv_native_re\bins\libOMX.SDP.DVDE.Decoder.so";
            byte[] realElf = File.ReadAllBytes(realS90cDvde);
            using var mockMuse = new InMemoryMockMuseProcess(realElf, realS90cDvde);
            using var mockPqHw = new InMemoryMockPqBackend();
            uint[] origPqRegs = mockPqHw.SnapshotTargetRegs();
            using var pqEngine = new Profile5PqEngine(mockPqHw, backupFilePath: null);

            var tOpts = new DvTransformOptions { TargetPeakNits = 1000, StripDvRpuNal = true, StripProfile7ElNal = true, EnableProfile5VuiPatch = true };
            using var hook = new MuseVideoHookEngine(mockMuse, tOpts, pqEngine, realS90cDvde);

            // 1. Attach cleanly under SIGSTOP bracket
            Assert(hook.TryAttachOrVerify(out string msg) && hook.IsAttached, $"Attach failed: {msg}");
            Assert(mockMuse.SigStopBracketsExecuted == 1 && mockMuse.AudioLibWriteAttempts == 0, "1 SIGSTOP bracket, 0 audio-bridge writes");

            var plan = hook.ActivePlan!;
            uint shmAbs = InMemoryMockMuseProcess.MockLoadBase + plan.ShmRwVaddr;

            // 2. Simulate P8.1 RPU cache-miss mailbox request (ReqSeq = 1)
            byte[] rpuP81 = DvRpuParser.BuildSyntheticRpuNal(62, 3696, 1850);
            uint hashP81 = Thumb2VideoHookEmitter.ComputeFnv1a32(rpuP81, 0, rpuP81.Length);
            mockMuse.WriteMemory(mockMuse.Pid, shmAbs + DvHookShmLayout.OffReqRpuBuf, rpuP81, rpuP81.Length);
            byte[] reqMeta = new byte[16];
            MuseVideoHookEngine.WriteU32(reqMeta, 0, hashP81);
            MuseVideoHookEngine.WriteU32(reqMeta, 4, (uint)rpuP81.Length);
            MuseVideoHookEngine.WriteU32(reqMeta, 8, 0u);
            MuseVideoHookEngine.WriteU32(reqMeta, 12, 0u);
            mockMuse.WriteMemory(mockMuse.Pid, shmAbs + DvHookShmLayout.OffReqRpuHash, reqMeta, reqMeta.Length);
            byte[] seq1 = new byte[4]; MuseVideoHookEngine.WriteU32(seq1, 0, 1u);
            mockMuse.WriteMemory(mockMuse.Pid, shmAbs + DvHookShmLayout.OffReqSeq, seq1, 4);

            Assert(hook.ProcessMailboxTick(), "Mailbox processed P8.1 RPU request");
            byte[] respHdr = new byte[0x60];
            mockMuse.ReadMemory(mockMuse.Pid, shmAbs, respHdr, respHdr.Length);
            Assert(MuseVideoHookEngine.ReadU32(respHdr, DvHookShmLayout.OffRespSeq) == 1u, "RespSeq == 1");
            Assert(MuseVideoHookEngine.ReadU32(respHdr, DvHookShmLayout.OffCachedProfileKind) == (uint)DvProfileKind.Profile81, "Profile 8.1 detected");
            int seiLen = (int)MuseVideoHookEngine.ReadU32(respHdr, DvHookShmLayout.OffCachedSeiLen);
            Assert(seiLen > 40 && seiLen <= 128, $"Cached ST 2094-40 SEI len={seiLen}");
            byte[] seiBuf = new byte[seiLen];
            mockMuse.ReadMemory(mockMuse.Pid, shmAbs + DvHookShmLayout.OffCachedSeiBuf, seiBuf, seiLen);
            Assert(seiBuf[0] == 0 && seiBuf[1] == 0 && seiBuf[2] == 0 && seiBuf[3] == 1 && Hdr10PlusConverter.IsSt2094_40PrefixSei(seiBuf, 4, seiLen - 4), "Cached Annex-B ST 2094-40 PREFIX_SEI verified");

            // 3. Simulate Profile 5 RPU + undef SPS request (ReqSeq = 2) -> patches SPS VUI & activates DE_XVYCC + WCR_MAIN!
            byte[] rpuP5 = DvRpuParser.BuildSyntheticRpuNal(62, 3079, 1700, profile5: true);
            byte[] realUndefSps = { 0x42,0x01,0x01,0x02,0x20,0x00,0x00,0x03,0x00,0x90,0x00,0x00,0x03,0x00,0x00,0x03,0x00,0x3F,0xA0,0x05,0x02,0x01,0x69,0x36,0x59,0x59,0xA4,0x93,0x2B,0xC0,0x5A,0x80,0x00,0x00,0x03,0x02,0x00,0x00,0x03,0x00,0x02,0x00,0x00,0x03,0x00,0x30,0x10 };
            uint hashP5 = Thumb2VideoHookEmitter.ComputeFnv1a32(rpuP5, 0, rpuP5.Length);
            mockMuse.WriteMemory(mockMuse.Pid, shmAbs + DvHookShmLayout.OffReqRpuBuf, rpuP5, rpuP5.Length);
            mockMuse.WriteMemory(mockMuse.Pid, shmAbs + DvHookShmLayout.OffReqSpsBuf, realUndefSps, realUndefSps.Length);
            MuseVideoHookEngine.WriteU32(reqMeta, 0, hashP5);
            MuseVideoHookEngine.WriteU32(reqMeta, 4, (uint)rpuP5.Length);
            MuseVideoHookEngine.WriteU32(reqMeta, 8, (uint)realUndefSps.Length);
            MuseVideoHookEngine.WriteU32(reqMeta, 12, 0u);
            mockMuse.WriteMemory(mockMuse.Pid, shmAbs + DvHookShmLayout.OffReqRpuHash, reqMeta, reqMeta.Length);
            byte[] seq2 = new byte[4]; MuseVideoHookEngine.WriteU32(seq2, 0, 2u);
            mockMuse.WriteMemory(mockMuse.Pid, shmAbs + DvHookShmLayout.OffReqSeq, seq2, 4);

            Assert(hook.ProcessMailboxTick(), "Mailbox processed Profile 5 RPU + SPS request");
            mockMuse.ReadMemory(mockMuse.Pid, shmAbs, respHdr, respHdr.Length);
            Assert(MuseVideoHookEngine.ReadU32(respHdr, DvHookShmLayout.OffRespSeq) == 2u, "RespSeq == 2");
            Assert(MuseVideoHookEngine.ReadU32(respHdr, DvHookShmLayout.OffCachedProfileKind) == (uint)DvProfileKind.Profile5IptPqc2, "Profile 5 detected");
            uint patchedSpsLen = MuseVideoHookEngine.ReadU32(respHdr, DvHookShmLayout.OffCachedSpsLen);
            Assert(patchedSpsLen > 20, "Patched Profile 5 SPS written to SHM");
            Assert(pqEngine.IsActive && !mockPqHw.MatchesTargetRegs(origPqRegs), "Profile 5 PQ engine activated DE_XVYCC + shadow WCR_MAIN");

            // 3b. Simulate subsequent Profile 5 P-frame shot change (spsLen == 0, different RPU hash) -> MUST preserve CachedSpsLen!
            byte[] rpuP5Shot2 = DvRpuParser.BuildSyntheticRpuNal(80, 3200, 1900, profile5: true);
            uint hashP5Shot2 = Thumb2VideoHookEmitter.ComputeFnv1a32(rpuP5Shot2, 0, rpuP5Shot2.Length);
            mockMuse.WriteMemory(mockMuse.Pid, shmAbs + DvHookShmLayout.OffReqRpuBuf, rpuP5Shot2, rpuP5Shot2.Length);
            MuseVideoHookEngine.WriteU32(reqMeta, 0, hashP5Shot2);
            MuseVideoHookEngine.WriteU32(reqMeta, 4, (uint)rpuP5Shot2.Length);
            MuseVideoHookEngine.WriteU32(reqMeta, 8, 0u); // P-frame: no SPS in AU
            MuseVideoHookEngine.WriteU32(reqMeta, 12, 0u);
            mockMuse.WriteMemory(mockMuse.Pid, shmAbs + DvHookShmLayout.OffReqRpuHash, reqMeta, reqMeta.Length);
            byte[] seq3 = new byte[4]; MuseVideoHookEngine.WriteU32(seq3, 0, 3u);
            mockMuse.WriteMemory(mockMuse.Pid, shmAbs + DvHookShmLayout.OffReqSeq, seq3, 4);

            Assert(hook.ProcessMailboxTick(), "Mailbox processed Profile 5 P-frame shot change");
            mockMuse.ReadMemory(mockMuse.Pid, shmAbs, respHdr, respHdr.Length);
            Assert(MuseVideoHookEngine.ReadU32(respHdr, DvHookShmLayout.OffRespSeq) == 3u, "RespSeq == 3");
            Assert(MuseVideoHookEngine.ReadU32(respHdr, DvHookShmLayout.OffCachedSpsLen) == patchedSpsLen, "Patched Profile 5 SPS preserved across P-frame shot changes");

            // 4. VerifyStockRxp while patched MUST report modified, then RestoreToStock MUST restore 1:1 bit-exact!
            var whilePatched = hook.VerifyStockRxp();
            Assert(!whilePatched.Ok && !whilePatched.RxpStockMatch, "VerifyStockRxp detects active patch");

            Assert(hook.RestoreToStock(out string rMsg), $"RestoreToStock failed: {rMsg}");
            Assert(!hook.IsAttached && !pqEngine.IsActive, "Both Layer-0A hook and Profile 5 PQ restored");
            Assert(mockPqHw.MatchesTargetRegs(origPqRegs), "Profile 5 PQ registers restored 1:1 bit-exact");

            var afterRestore = hook.VerifyStockRxp();
            Assert(afterRestore.Ok && afterRestore.RxpStockMatch && afterRestore.CaveZeroed, $"VerifyStockRxp 1:1 mismatch: {afterRestore.Message}");
            Assert(mockMuse.AudioLibWriteAttempts == 0, "Zero writes into vetro-audio-bridge memory");
            Console.WriteLine($"       -> Stage 2 1:1 restore verified: r-xp SHA-256={afterRestore.MemRxpSha256.Substring(0, 16)}... (exact match) | caveZeroed=True | audioBridgeWrites=0");
        });

        Run("T14: Stage 2 OTA Fail-Closed Safety (refuses attach on mismatched callsite bytes)", () =>
        {
            const string realS90cDvde = @"E:\tmp\dv_native_re\bins\libOMX.SDP.DVDE.Decoder.so";
            byte[] realElf = File.ReadAllBytes(realS90cDvde);
            using var mockMuse = new InMemoryMockMuseProcess(realElf, realS90cDvde);
            // Corrupt 1 byte at live callsite 0x2486 in mock memory (simulates unknown OTA runtime mismatch)
            mockMuse.RxpPageMem[0x2486] ^= 0xFF;

            using var p5Stub = new PassiveP5PqEngineStub();
            using var hook = new MuseVideoHookEngine(mockMuse, new DvTransformOptions(), p5Stub, realS90cDvde);
            Assert(!hook.TryAttachOrVerify(out string msg), "OTA mismatch must fail closed");
            Assert(msg.Contains("ota-blocked"), $"Expected ota-blocked reason, got {msg}");
            Assert(mockMuse.SigStopBracketsExecuted == 0 && !hook.IsAttached, "Zero SIGSTOP / memory writes on OTA mismatch");
        });

        Console.WriteLine($"\nC# TEST SUMMARY: {_passed} passed, {_failed} failed");
        return _failed == 0 ? 0 : 1;
    }

    private sealed class CountingRangeSource : IRangeReadableSource
    {
        private readonly IRangeReadableSource _inner;
        public int ReadAtCalls { get; private set; }
        public CountingRangeSource(IRangeReadableSource inner) => _inner = inner;
        public long Length => _inner.Length;
        public bool SupportsRange => _inner.SupportsRange;
        public int ReadAt(long offset, byte[] buffer, int count)
        {
            ReadAtCalls++;
            return _inner.ReadAt(offset, buffer, count);
        }
        public Stream OpenStreamAt(long offset) => _inner.OpenStreamAt(offset);
        public void Dispose() => _inner.Dispose();
    }

    private static bool ContainsAscii(byte[] data, string ascii)
    {
        byte[] pat = System.Text.Encoding.ASCII.GetBytes(ascii);
        for (int i = 0; i <= data.Length - pat.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < pat.Length; j++)
                if (data[i + j] != pat[j]) { match = false; break; }
            if (match) return true;
        }
        return false;
    }

    private static void BuildRealProfile5TestClips(string outMkv, string outMp4)
    {
        string dir = Path.GetDirectoryName(outMkv)!;
        string rawHevc = Path.Combine(dir, "p5_base.h265");
        string dvHevc = Path.Combine(dir, "dv_p5.h265");
        string aacFile = Path.Combine(dir, "p5_audio.m4a");

        // Profile 5 streams have unspecified (2/2/2) VUI and no HDR10 SEI
        RunProc("ffmpeg", $"-y -v error -f lavfi -i testsrc2=size=640x360:rate=24:duration=2 -c:v libx265 -pix_fmt yuv420p10le -g 24 -keyint_min 24 -x265-params \"colorprim=undef:transfer=undef:colormatrix=undef:repeat-headers=1\" -crf 30 -f hevc \"{rawHevc}\"");
        RunProc("ffmpeg", $"-y -v error -f lavfi -i sine=frequency=440:sample_rate=48000:duration=2 -c:a aac -b:a 128k \"{aacFile}\"");

        byte[] raw = File.ReadAllBytes(rawHevc);
        var nals = HevcAccessUnitRewriter.SplitAnnexBNals(raw, 0, raw.Length);
        byte[] rpuP5 = DvRpuParser.BuildSyntheticRpuNal(62, 3079, 1700, profile5: true);

        using (var fs = File.Create(dvHevc))
        {
            byte[] sc = { 0, 0, 0, 1 };
            for (int i = 0; i < nals.Count; i++)
            {
                var n = nals[i];
                fs.Write(sc, 0, 4);
                fs.Write(raw, n.Start, n.Len);
                if (n.Type < 32)
                {
                    fs.Write(sc, 0, 4);
                    fs.Write(rpuP5, 0, rpuP5.Length);
                }
            }
        }

        RunProc("ffmpeg", $"-y -v error -fflags +genpts -r 24 -f hevc -i \"{dvHevc}\" -i \"{aacFile}\" -c copy -tag:v hvc1 -movflags +faststart \"{outMp4}\"");
        RunProc("ffmpeg", $"-y -v error -i \"{outMp4}\" -c copy \"{outMkv}\"");
    }

    private static void VerifyFfprobeVui(string mediaPath, bool expectPatchedHdr10)
    {
        string streamsOut = RunProc("ffprobe", $"-v error -select_streams v:0 -show_streams -of json \"{mediaPath}\"");
        using var sdoc = JsonDocument.Parse(streamsOut);
        var st = sdoc.RootElement.GetProperty("streams")[0];
        string prim = st.TryGetProperty("color_primaries", out var pEl) ? (pEl.GetString() ?? "") : "";
        string trc = st.TryGetProperty("color_transfer", out var tEl) ? (tEl.GetString() ?? "") : "";
        string spc = st.TryGetProperty("color_space", out var sEl) ? (sEl.GetString() ?? "") : "";
        string rng = st.TryGetProperty("color_range", out var rEl) ? (rEl.GetString() ?? "") : "";

        if (!expectPatchedHdr10)
        {
            Assert(prim != "bt2020" && trc != "smpte2084", $"Passthrough P5 must not patch VUI: got {prim}/{trc}/{spc}");
            return;
        }

        Assert(prim == "bt2020", $"Expected patched color_primaries=bt2020 in {Path.GetFileName(mediaPath)}, got '{prim}' (trc={trc}, spc={spc}, rng={rng}, spsErr={HevcSpsVuiPatcher.LastError})");
        Assert(trc == "smpte2084", $"Expected patched color_transfer=smpte2084 in {Path.GetFileName(mediaPath)}, got '{trc}'");
        Assert(spc == "bt2020nc", $"Expected patched color_space=bt2020nc in {Path.GetFileName(mediaPath)}, got '{spc}'");
        Assert(rng == "pc", $"Expected patched color_range=pc (full-range) in {Path.GetFileName(mediaPath)}, got '{rng}'");

        string frameOut = RunProc("ffprobe", $"-v error -select_streams v:0 -read_intervals %+#2 -show_frames -show_entries frame=side_data_list -of json \"{mediaPath}\"");
        using var fdoc = JsonDocument.Parse(frameOut);
        bool hasMdcv = false, hasCll = false;
        foreach (var fr in fdoc.RootElement.GetProperty("frames").EnumerateArray())
        {
            if (!fr.TryGetProperty("side_data_list", out var sdl)) continue;
            foreach (var sd in sdl.EnumerateArray())
            {
                string sdt = sd.TryGetProperty("side_data_type", out var sdtEl) ? (sdtEl.GetString() ?? "") : "";
                if (sdt.Contains("Mastering display", StringComparison.OrdinalIgnoreCase)) hasMdcv = true;
                if (sdt.Contains("Content light level", StringComparison.OrdinalIgnoreCase)) hasCll = true;
            }
        }
        Assert(hasMdcv && hasCll, $"Expected static HDR10 MDCV+CLL SEI on patched Profile 5 {Path.GetFileName(mediaPath)} (mdcv={hasMdcv}, cll={hasCll})");
    }

    private static void BuildRealDvTestClips(string outMkv, string outMp4)
    {
        // Generate a real 4-second 10-bit PQ HEVC + AAC audio clip with ffmpeg, then inject real binary DV P8.1 RPU NALUs (UNSPEC62) into every frame!
        string dir = Path.GetDirectoryName(outMkv)!;
        string rawHevc = Path.Combine(dir, "base.h265");
        string dvHevc = Path.Combine(dir, "dv_p81.h265");
        string aacFile = Path.Combine(dir, "audio.m4a");

        RunProc("ffmpeg", $"-y -v error -f lavfi -i testsrc2=size=640x360:rate=24:duration=4 -c:v libx265 -pix_fmt yuv420p10le -g 24 -keyint_min 24 -x265-params \"colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc:hdr10=1:master-display=G(13250,34500)B(7500,3000)R(34000,16000)WP(15635,16450)L(40000000,50):max-cll=4000,400:repeat-headers=1\" -crf 30 -f hevc \"{rawHevc}\"");
        RunProc("ffmpeg", $"-y -v error -f lavfi -i sine=frequency=440:sample_rate=48000:duration=4 -c:a aac -b:a 128k \"{aacFile}\"");

        // Inject real binary DV P8.1 RPU (UNSPEC62) before every frame: scene 1 = 4000 nits, scene 2 (frame>=48) = 150 nits
        byte[] raw = File.ReadAllBytes(rawHevc);
        var nals = HevcAccessUnitRewriter.SplitAnnexBNals(raw, 0, raw.Length);
        byte[] rpuBright = DvRpuParser.BuildSyntheticRpuNal(62, 3696, 1850, l2Trim: new DvTrimPass
        {
            TargetMaxPq = Hdr10PlusConverter.NitsToPq12(1000),
            TrimSlope = 2150, TrimOffset = 2048, TrimPower = 2000,
            TrimChromaWeight = 2048, TrimSatGain = 2048, MsWeight = 2048
        });
        byte[] rpuDark = DvRpuParser.BuildSyntheticRpuNal(62, 2220, 1150);

        using (var fs = File.Create(dvHevc))
        {
            byte[] sc = { 0, 0, 0, 1 };
            int vclFrame = 0;
            for (int i = 0; i < nals.Count; i++)
            {
                var n = nals[i];
                fs.Write(sc, 0, 4);
                fs.Write(raw, n.Start, n.Len);
                if (n.Type < 32)
                {
                    byte[] rpu = vclFrame < 48 ? rpuBright : rpuDark;
                    fs.Write(sc, 0, 4);
                    fs.Write(rpu, 0, rpu.Length);
                    vclFrame++;
                }
            }
        }

        // Mux raw HEVC + M4A into MP4 first (generates exact DTS/PTS/ctts), then lossless copy to MKV
        RunProc("ffmpeg", $"-y -v error -fflags +genpts -r 24 -f hevc -i \"{dvHevc}\" -i \"{aacFile}\" -c copy -tag:v hvc1 -movflags +faststart \"{outMp4}\"");
        RunProc("ffmpeg", $"-y -v error -i \"{outMp4}\" -c copy \"{outMkv}\"");
    }

    private static void VerifyFfprobeHdr10Plus(string mediaPath, bool expectAudio, int expectTargetNits)
    {
        string streamsOut = RunProc("ffprobe", $"-v error -show_streams -of json \"{mediaPath}\"");
        using (var sdoc = JsonDocument.Parse(streamsOut))
        {
            bool hasVideo = false, hasAudio = false;
            foreach (var st in sdoc.RootElement.GetProperty("streams").EnumerateArray())
            {
                string ct = st.GetProperty("codec_type").GetString() ?? "";
                if (ct == "video") hasVideo = true;
                if (ct == "audio") hasAudio = true;
            }
            Assert(hasVideo, $"ffprobe found video stream in {Path.GetFileName(mediaPath)}");
            if (expectAudio) Assert(hasAudio, $"ffprobe preserved audio stream in {Path.GetFileName(mediaPath)}");
        }

        string framesOut = RunProc("ffprobe", $"-v error -select_streams v:0 -show_frames -show_entries frame=side_data_list -of json \"{mediaPath}\"");
        using (var fdoc = JsonDocument.Parse(framesOut))
        {
            int hdr10pFrames = 0;
            int tmOnFrames = 0;
            int tmOffFrames = 0;
            int totalFrames = 0;
            foreach (var fr in fdoc.RootElement.GetProperty("frames").EnumerateArray())
            {
                totalFrames++;
                if (!fr.TryGetProperty("side_data_list", out var sdl)) continue;
                foreach (var sd in sdl.EnumerateArray())
                {
                    string sdt = sd.TryGetProperty("side_data_type", out var sdtEl) ? (sdtEl.GetString() ?? "") : "";
                    if (sdt.Contains("SMPTE2094-40", StringComparison.OrdinalIgnoreCase))
                    {
                        hdr10pFrames++;
                        if (sd.TryGetProperty("targeted_system_display_maximum_luminance", out var tEl))
                        {
                            Assert(tEl.GetString() == $"{expectTargetNits}/1", $"Expected target {expectTargetNits}/1, got {tEl.GetString()}");
                        }
                        if (sd.TryGetProperty("num_bezier_curve_anchors", out var anc) && anc.GetInt32() == 9)
                            tmOnFrames++;
                        else
                            tmOffFrames++;
                    }
                    Assert(!sdt.Contains("DOVI RPU", StringComparison.OrdinalIgnoreCase), $"Unstripped DOVI RPU leaked in {Path.GetFileName(mediaPath)}!");
                }
            }
            Assert(totalFrames >= 80, $"Expected >=80 frames in {Path.GetFileName(mediaPath)}, got {totalFrames}");
            Assert(hdr10pFrames == totalFrames, $"Expected ALL {totalFrames} frames to carry ST 2094-40 in {Path.GetFileName(mediaPath)}, got {hdr10pFrames}");
            Assert(tmOnFrames >= 40 && tmOffFrames >= 40, $"Expected dynamic scene transition (tmOn={tmOnFrames}, tmOff={tmOffFrames}) for target={expectTargetNits} in {Path.GetFileName(mediaPath)}");
        }
    }

    private static string RunProc(string exe, string args)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var p = Process.Start(psi) ?? throw new Exception("Failed to start " + exe);
        string stdout = p.StandardOutput.ReadToEnd();
        string stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0)
            throw new Exception($"{exe} exited {p.ExitCode}: {stderr}");
        return stdout;
    }
}

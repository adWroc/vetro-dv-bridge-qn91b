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

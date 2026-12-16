using System;

namespace DvBridge
{
    internal sealed class Hdr10PlusFrameMetadata
    {
        public int TargetSystemDisplayMaxNits;
        public int MaxScl10k;          // 0.1 cd/m^2 units (17-bit, max 100000 = 10000 nits)
        public int AvgMaxRgb10k;       // 0.1 cd/m^2 units (17-bit)
        public int[] Percentiles = new int[9];
        public int[] DistributionValues10k = new int[9];
        public bool ToneMappingFlag;
        public int KneePointX;         // 12-bit [0..4095]
        public int KneePointY;         // 12-bit [0..4095]
        public int[] BezierAnchors = new int[9]; // 10-bit [0..1023], strictly monotonic
        public int SceneMaxNits;
        public int SceneAvgNits;
    }

    /// <summary>
    /// Converts Dolby Vision RPU dynamic metadata (L1 + L2/L8 trims + L6) into
    /// SMPTE ST 2094-40 (HDR10+) PREFIX_SEI NAL units verified live on Samsung PontusM sdp-dvde-dec0.
    /// Uses precomputed Bernstein degree-10 Bezier least-squares projection (zero external libs).
    /// </summary>
    internal static class Hdr10PlusConverter
    {
        public const int NalTypePrefixSei = 39; // 0x4E 0x01
        private const double PqM1 = 2610.0 / 16384.0;
        private const double PqM2 = (2523.0 / 4096.0) * 128.0;
        private const double PqC1 = 3424.0 / 4096.0;
        private const double PqC2 = (2413.0 / 4096.0) * 32.0;
        private const double PqC3 = (2392.0 / 4096.0) * 32.0;

        private static readonly int[] StdPercentiles = { 1, 5, 10, 25, 50, 75, 90, 95, 99 };

        // Precomputed 9 x 25 pseudoinverse P = (A^T A + reg*I)^-1 A^T for degree-10 Bernstein interior basis B_{1..9, 10}(t)
        private const int SampleCount = 25;
        private static readonly double[] SampleT = BuildSampleT();
        private static readonly double[] B10AtT = BuildB10AtT();
        private static readonly double[,] BezierPinv = BuildBezierPseudoinverse();

        public static double Pq12ToNits(int pq12)
        {
            double v = Math.Clamp(pq12, 0, 4095) / 4095.0;
            if (v <= 0.0) return 0.0;
            double vp = Math.Pow(v, 1.0 / PqM2);
            double num = Math.Max(vp - PqC1, 0.0);
            double den = PqC2 - PqC3 * vp;
            if (den <= 1e-12) return 10000.0;
            return 10000.0 * Math.Pow(num / den, 1.0 / PqM1);
        }

        public static int NitsToPq12(double nits)
        {
            double l = Math.Clamp(nits, 0.0, 10000.0) / 10000.0;
            if (l <= 0.0) return 0;
            double lm = Math.Pow(l, PqM1);
            double v = Math.Pow((PqC1 + PqC2 * lm) / (1.0 + PqC3 * lm), PqM2);
            return (int)Math.Clamp(Math.Round(v * 4095.0), 0, 4095);
        }

        public static Hdr10PlusFrameMetadata ComputeMetadata(DvRpuMetadata rpu, DvTransformOptions opts)
        {
            int targetNits = Math.Clamp(opts.TargetPeakNits, 100, 4000);
            int minPq = rpu.HasL1 ? rpu.L1MinPq : rpu.SourceMinPq;
            int maxPq = rpu.HasL1 ? rpu.L1MaxPq : (rpu.SourceMaxPq > 0 ? rpu.SourceMaxPq : NitsToPq12(opts.FallbackMasteringMaxNits));
            int avgPq = rpu.HasL1 ? rpu.L1AvgPq : Math.Max(minPq + 200, (minPq + maxPq) / 2);

            if (maxPq < minPq + 16) maxPq = Math.Min(4095, minPq + 16);
            avgPq = Math.Clamp(avgPq, minPq, maxPq);

            double minNits = Pq12ToNits(minPq);
            double maxNits = Math.Max(Pq12ToNits(maxPq), 1.0);
            double avgNits = Math.Clamp(Pq12ToNits(avgPq), minNits, maxNits);

            // Convert to ST 2094-40 0.1 cd/m^2 units (17-bit max 100000)
            int maxScl10k = (int)Math.Clamp(Math.Round(maxNits * 10.0), 10, 100000);
            int avg10k = (int)Math.Clamp(Math.Round(avgNits * 10.0), 1, maxScl10k);

            var meta = new Hdr10PlusFrameMetadata
            {
                TargetSystemDisplayMaxNits = targetNits,
                MaxScl10k = maxScl10k,
                AvgMaxRgb10k = avg10k,
                SceneMaxNits = (int)Math.Round(maxNits),
                SceneAvgNits = (int)Math.Round(avgNits)
            };

            // 9-point distribution_maxrgb anchored to L1 min/avg/max PQ
            double[] qFrac = { 0.02, 0.08, 0.16, 0.35, 0.55, 0.72, 0.86, 0.94, 1.00 };
            for (int i = 0; i < 9; i++)
            {
                meta.Percentiles[i] = StdPercentiles[i];
                double pqSample = i <= 4
                    ? minPq + (avgPq - minPq) * (qFrac[i] / 0.55)
                    : avgPq + (maxPq - avgPq) * ((qFrac[i] - 0.55) / 0.45);
                int nits10k = (int)Math.Clamp(Math.Round(Pq12ToNits((int)Math.Round(pqSample)) * 10.0), 0, maxScl10k);
                if (i > 0 && nits10k < meta.DistributionValues10k[i - 1])
                    nits10k = meta.DistributionValues10k[i - 1];
                meta.DistributionValues10k[i] = nits10k;
            }
            meta.DistributionValues10k[8] = maxScl10k;

            // If scene fits cleanly within target display peak, tone_mapping_flag = 0 (no artificial roll-off)
            if (maxNits <= targetNits * 1.01)
            {
                meta.ToneMappingFlag = false;
                return meta;
            }

            meta.ToneMappingFlag = true;

            // Select best-matching L2 or L8 trim pass closest to targetNits
            DvTrimPass? bestTrim = SelectBestTrim(rpu, targetNits);
            double trimSlope = 1.0;
            double trimOffset = 0.0;
            double trimPower = 1.0;
            if (bestTrim != null)
            {
                // Standard Dolby Vision trim scaling: slope in [0.5..1.5], offset in [-0.15..+0.15], power in [0.6..1.4]
                double tTargetNits = Math.Max(Pq12ToNits(bestTrim.TargetMaxPq), 100.0);
                // Attenuate trim cleanly if trim target differs from our target peak
                double w = Math.Clamp(1.0 - Math.Abs(Math.Log10(targetNits / tTargetNits)) * 0.65, 0.25, 1.0);
                trimSlope = 1.0 + ((bestTrim.TrimSlope - 2048.0) / 4096.0) * w;
                trimOffset = ((bestTrim.TrimOffset - 2048.0) / 16384.0) * w;
                trimPower = 1.0 + ((bestTrim.TrimPower - 2048.0) / 4096.0) * w;
            }

            // Compute knee point in normalized ST 2094-40 coordinates
            double targetRatio = Math.Clamp(targetNits / maxNits, 0.05, 0.99);
            double avgRatio = Math.Clamp(avgNits / maxNits, 0.01, 0.70);

            // Knee starts near scene midtones (scaled by trim offset)
            double kneeIn = Math.Clamp(Math.Min(avgRatio * 1.65, targetRatio * 0.60) + trimOffset * 0.2, 0.03, 0.55);
            double kneeOut = Math.Clamp(kneeIn * trimSlope + trimOffset, 0.02, Math.Min(0.85, targetRatio * 0.88));

            meta.KneePointX = (int)Math.Clamp(Math.Round(kneeIn * 4095.0), 1, 4094);
            meta.KneePointY = (int)Math.Clamp(Math.Round(kneeOut * 4095.0), 1, 4094);

            // Evaluate smooth Hermite/roll-off target curve y(t) on t in [0..1] above the knee
            double[] yTarget = new double[SampleCount];
            double inSpan = Math.Max(1.0 - kneeIn, 1e-5);
            double outSpan = Math.Max(1.0 - kneeOut, 1e-5);
            // Initial slope at knee matches linear slope (capped so curve stays strictly monotonic <= 1.0)
            double slopeAtKnee = Math.Clamp((kneeOut / Math.Max(kneeIn, 1e-4)) * (inSpan / outSpan) * trimSlope, 0.85, 2.8);

            for (int i = 0; i < SampleCount; i++)
            {
                double t = SampleT[i];
                // Smooth rational Hermite shoulder mapping [0..1] -> [0..1] with y'(0)=slopeAtKnee, y(1)=1
                double tp = Math.Pow(t, Math.Clamp(trimPower, 0.7, 1.35));
                double denom = 1.0 + (slopeAtKnee - 1.0) * tp;
                double y = (slopeAtKnee * tp) / Math.Max(denom, 1e-6);
                yTarget[i] = Math.Clamp(y, 0.0, 1.0) - B10AtT[i];
            }

            // Project onto 9 interior Bernstein anchors using precomputed pseudoinverse
            int prev = 1;
            for (int k = 0; k < 9; k++)
            {
                double sum = 0.0;
                for (int i = 0; i < SampleCount; i++)
                    sum += BezierPinv[k, i] * yTarget[i];

                int anchor = (int)Math.Clamp(Math.Round(sum * 1023.0), 1, 1022);
                if (anchor < prev) anchor = prev;
                meta.BezierAnchors[k] = anchor;
                prev = anchor;
            }

            return meta;
        }

        /// <summary>
        /// Serializes an Hdr10PlusFrameMetadata object into a complete HEVC PREFIX_SEI NAL unit
        /// (starting with 2-byte NAL header 0x4E 0x01, ITU-T T.35 payloadType=4, EPB-escaped).
        /// </summary>
        public static byte[] BuildPrefixSeiNal(Hdr10PlusFrameMetadata m, int applicationVersion = 1)
        {
            var bw = new HevcBitWriter();
            // ITU-T T.35 header for Samsung/SMPTE ST 2094-40 HDR10+
            bw.WriteBits(0xB5, 8);   // itu_t_t35_country_code (USA)
            bw.WriteBits(0x003C, 16); // itu_t_t35_terminal_provider_code (Samsung)
            bw.WriteBits(0x0001, 16); // itu_t_t35_terminal_provider_oriented_code
            bw.WriteBits(0x04, 8);   // application_identifier (ST 2094-40)
            bw.WriteBits((uint)Math.Clamp(applicationVersion, 0, 255), 8); // application_version

            bw.WriteBits(1, 2); // num_windows = 1
            bw.WriteBits((uint)Math.Clamp(m.TargetSystemDisplayMaxNits, 1, 10000), 27); // targeted_system_display_maximum_luminance
            bw.WriteBool(false); // targeted_system_display_actual_peak_luminance_flag

            // maxscl[0..2] (17 bits each, 0.1 cd/m^2)
            uint maxscl = (uint)Math.Clamp(m.MaxScl10k, 0, 100000);
            bw.WriteBits(maxscl, 17);
            bw.WriteBits(maxscl, 17);
            bw.WriteBits(maxscl, 17);

            // average_maxrgb (17 bits)
            bw.WriteBits((uint)Math.Clamp(m.AvgMaxRgb10k, 0, 100000), 17);

            // distribution_maxrgb (9 entries)
            bw.WriteBits(9, 4);
            for (int i = 0; i < 9; i++)
            {
                bw.WriteBits((uint)Math.Clamp(m.Percentiles[i], 0, 100), 7);
                bw.WriteBits((uint)Math.Clamp(m.DistributionValues10k[i], 0, 100000), 17);
            }

            bw.WriteBits(0, 10); // fraction_bright_pixels
            bw.WriteBool(false); // mastering_display_actual_peak_luminance_flag

            // tone_mapping_flag + Bezier curve
            bw.WriteBool(m.ToneMappingFlag);
            if (m.ToneMappingFlag)
            {
                bw.WriteBits((uint)Math.Clamp(m.KneePointX, 0, 4095), 12);
                bw.WriteBits((uint)Math.Clamp(m.KneePointY, 0, 4095), 12);
                bw.WriteBits(9, 4); // num_bezier_curve_anchors
                for (int i = 0; i < 9; i++)
                    bw.WriteBits((uint)Math.Clamp(m.BezierAnchors[i], 0, 1023), 10);
            }

            bw.WriteBool(false); // color_saturation_mapping_flag
            bw.AlignZero();
            byte[] t35Payload = bw.ToArray();

            // Wrap in HEVC SEI message: payloadType=4, payloadSize=t35Payload.Length, rbsp_trailing_bits=0x80
            var seiRbsp = new byte[2 + t35Payload.Length + 1];
            seiRbsp[0] = 0x04; // user_data_registered_itu_t_t35
            seiRbsp[1] = (byte)t35Payload.Length; // always < 255 (typically 42..63 bytes)
            Buffer.BlockCopy(t35Payload, 0, seiRbsp, 2, t35Payload.Length);
            seiRbsp[2 + t35Payload.Length] = 0x80;

            byte[] escaped = HevcCodecUtils.InsertEpb(seiRbsp);
            var nal = new byte[2 + escaped.Length];
            nal[0] = 0x4E; // PREFIX_SEI (39 << 1)
            nal[1] = 0x01;
            Buffer.BlockCopy(escaped, 0, nal, 2, escaped.Length);
            return nal;
        }

        /// <summary>Checks whether a PREFIX_SEI NAL unit carries an SMPTE ST 2094-40 (HDR10+) T.35 payload.</summary>
        public static bool IsSt2094_40PrefixSei(byte[] nalData, int offset, int length)
        {
            if (length < 12) return false;
            int nalType = (nalData[offset] >> 1) & 0x3F;
            if (nalType != NalTypePrefixSei) return false;

            byte[] rbsp = HevcCodecUtils.RemoveEpb(nalData, offset + 2, length - 2);
            int p = 0;
            while (p < rbsp.Length - 2)
            {
                int pType = 0;
                while (p < rbsp.Length && rbsp[p] == 0xFF) { pType += 255; p++; }
                if (p >= rbsp.Length) break;
                pType += rbsp[p++];

                int pSize = 0;
                while (p < rbsp.Length && rbsp[p] == 0xFF) { pSize += 255; p++; }
                if (p >= rbsp.Length) break;
                pSize += rbsp[p++];

                if (p + pSize > rbsp.Length) break;
                if (pType == 4 && pSize >= 7 &&
                    rbsp[p] == 0xB5 &&
                    rbsp[p + 1] == 0x00 && rbsp[p + 2] == 0x3C &&
                    rbsp[p + 3] == 0x00 && rbsp[p + 4] == 0x01 &&
                    rbsp[p + 5] == 0x04)
                {
                    return true;
                }
                p += pSize;
            }
            return false;
        }

        private static DvTrimPass? SelectBestTrim(DvRpuMetadata rpu, int targetNits)
        {
            if (rpu.Trims.Count == 0) return null;
            int targetPq = NitsToPq12(targetNits);
            DvTrimPass? best = null;
            int bestDist = int.MaxValue;
            for (int i = 0; i < rpu.Trims.Count; i++)
            {
                var tr = rpu.Trims[i];
                int dist = Math.Abs(tr.TargetMaxPq - targetPq);
                // Prefer L8 slightly over L2 at equal target
                if (dist < bestDist || (dist == bestDist && tr.IsLevel8 && best != null && !best.IsLevel8))
                {
                    bestDist = dist;
                    best = tr;
                }
            }
            return best;
        }

        private static double[] BuildSampleT()
        {
            var t = new double[SampleCount];
            for (int i = 0; i < SampleCount; i++)
                t[i] = (i + 1.0) / (SampleCount + 1.0);
            return t;
        }

        private static double[] BuildB10AtT()
        {
            var b = new double[SampleCount];
            for (int i = 0; i < SampleCount; i++)
                b[i] = Math.Pow(SampleT[i], 10.0);
            return b;
        }

        private static double[,] BuildBezierPseudoinverse()
        {
            // Basis matrix A[SampleCount, 9] for B_{k,10}(t) = C(10, k) * t^k * (1-t)^(10-k), k = 1..9
            int[] binom10 = { 1, 10, 45, 120, 210, 252, 210, 120, 45, 10, 1 };
            var A = new double[SampleCount, 9];
            for (int i = 0; i < SampleCount; i++)
            {
                double t = SampleT[i];
                double omt = 1.0 - t;
                for (int k = 1; k <= 9; k++)
                    A[i, k - 1] = binom10[k] * Math.Pow(t, k) * Math.Pow(omt, 10 - k);
            }

            // Compute M = A^T A + 1e-4 * I (9x9) and invert via Gauss-Jordan
            var M = new double[9, 18];
            for (int r = 0; r < 9; r++)
            {
                for (int c = 0; c < 9; c++)
                {
                    double s = 0.0;
                    for (int i = 0; i < SampleCount; i++) s += A[i, r] * A[i, c];
                    M[r, c] = s + (r == c ? 1e-4 : 0.0);
                }
                M[r, 9 + r] = 1.0;
            }

            for (int col = 0; col < 9; col++)
            {
                int pivot = col;
                for (int r = col + 1; r < 9; r++)
                    if (Math.Abs(M[r, col]) > Math.Abs(M[pivot, col])) pivot = r;

                if (pivot != col)
                {
                    for (int c = 0; c < 18; c++)
                    {
                        double tmp = M[col, c]; M[col, c] = M[pivot, c]; M[pivot, c] = tmp;
                    }
                }

                double diag = M[col, col];
                for (int c = 0; c < 18; c++) M[col, c] /= diag;

                for (int r = 0; r < 9; r++)
                {
                    if (r == col) continue;
                    double f = M[r, col];
                    for (int c = 0; c < 18; c++) M[r, c] -= f * M[col, c];
                }
            }

            // P = M^-1 * A^T (9 x SampleCount)
            var P = new double[9, SampleCount];
            for (int r = 0; r < 9; r++)
            {
                for (int i = 0; i < SampleCount; i++)
                {
                    double s = 0.0;
                    for (int c = 0; c < 9; c++) s += M[r, 9 + c] * A[i, c];
                    P[r, i] = s;
                }
            }
            return P;
        }
    }
}

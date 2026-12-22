using System;

namespace DvBridge
{
    /// <summary>
    /// Exact Dolby Vision Profile 5 (IPTPQc2 -> PQ BT.2020) color science engine.
    /// Implements canonical Ebner &amp; Fairchild IPT (libplacebo pl_ipt_ipt2lms) +
    /// BT.2020 LMS with 4% crosstalk (pl_ipt_lms2rgb), decomposes into:
    ///   Stage 1: PontusM DE_XVYCC 3x3 signed Q3.13 linear matrix (exact neutral gray, headroom-matched)
    ///   Stage 2: PontusM WCR_MAIN 17x17x17 (4,913-entry) 27-bit signed 3x9-bit residual 3D LUT
    /// </summary>
    internal static class Profile5ColorMath
    {
        public const int WcrLutGridSize = 17;
        public const int WcrLutEntryCount = 17 * 17 * 17; // 4913
        public const int WcrLutPaddedWords = 4920;        // 0x4CE0 bytes (19,680 B)
        public const double S90cHdrHeadroomScale = 0.8799; // Verified live S90C DE_XVYCC HDR10 scale (0x2985 / (1.4746 * 8192))
        // Slight headroom factor on OLS PQ-domain chroma columns so extreme BT.2020 primaries stay inside [0,1]^3 before WCR_MAIN 17^3 LUT.
        public const double Stage1NoClipChromaGain = 0.88;

        // Canonical libplacebo / Ebner & Fairchild IPT -> LMS' (PQ domain) matrix
        // I = Y (full-range 0..1), P = Cb - 0.5, T = Cr - 0.5
        private static readonly double[,] DefaultIptToLms =
        {
            { 1.0,  0.0975689,  0.2052264 },
            { 1.0, -0.1138765,  0.1332172 },
            { 1.0,  0.0326151, -0.6768872 }
        };

        // Precomputed exact LMS (4% crosstalk HPE D65-normalized) -> linear BT.2020 RGB matrix
        private static readonly double[,] DefaultLmsToBt2020 = BuildLmsToBt2020Matrix();

        // Precomputed linear BT.2020 RGB -> LMS (for forward test-vector generation)
        private static readonly double[,] DefaultBt2020ToLms = Invert3x3(DefaultLmsToBt2020);

        // Precomputed LMS' -> IPT (for forward Profile 5 test-vector generation)
        private static readonly double[,] DefaultLmsToIpt = Invert3x3(DefaultIptToLms);

        /// <summary>
        /// Exact non-linear reference transform: Profile 5 IPTPQc2 (I in [0..1], P/T in [0..1] centered at 0.5)
        /// -> PQ-encoded BT.2020 RGB in [0..1].
        /// </summary>
        public static (double R, double G, double B) IptPqc2ToPqBt2020(
            double iVal, double pVal, double tVal,
            double[,]? customIptToLms = null,
            double[,]? customLmsToRgb = null)
        {
            var mIpt = customIptToLms ?? DefaultIptToLms;
            var mLms = customLmsToRgb ?? DefaultLmsToBt2020;

            double p = pVal - 0.5;
            double t = tVal - 0.5;

            double lp = mIpt[0, 0] * iVal + mIpt[0, 1] * p + mIpt[0, 2] * t;
            double mp = mIpt[1, 0] * iVal + mIpt[1, 1] * p + mIpt[1, 2] * t;
            double sp = mIpt[2, 0] * iVal + mIpt[2, 1] * p + mIpt[2, 2] * t;

            // PQ EOTF -> linear LMS (normalized [0..1] = 0..10000 nits)
            double l = PqToLinear(Math.Clamp(lp, 0.0, 1.0));
            double m = PqToLinear(Math.Clamp(mp, 0.0, 1.0));
            double s = PqToLinear(Math.Clamp(sp, 0.0, 1.0));

            // Linear LMS -> linear BT.2020 RGB
            double rLin = mLms[0, 0] * l + mLms[0, 1] * m + mLms[0, 2] * s;
            double gLin = mLms[1, 0] * l + mLms[1, 1] * m + mLms[1, 2] * s;
            double bLin = mLms[2, 0] * l + mLms[2, 1] * m + mLms[2, 2] * s;

            // Linear BT.2020 RGB -> PQ OETF
            return (
                LinearToPq(Math.Clamp(rLin, 0.0, 1.0)),
                LinearToPq(Math.Clamp(gLin, 0.0, 1.0)),
                LinearToPq(Math.Clamp(bLin, 0.0, 1.0))
            );
        }

        /// <summary>
        /// Forward encoder: PQ BT.2020 RGB [0..1] -> Dolby Vision Profile 5 IPTPQc2 (I in [0..1], P/T in [0..1]).
        /// Used for mathematical accuracy verification in offline tests.
        /// </summary>
        public static (double I, double P, double T) PqBt2020ToIptPqc2(double rPq, double gPq, double bPq)
        {
            double rLin = PqToLinear(Math.Clamp(rPq, 0.0, 1.0));
            double gLin = PqToLinear(Math.Clamp(gPq, 0.0, 1.0));
            double bLin = PqToLinear(Math.Clamp(bPq, 0.0, 1.0));

            double l = DefaultBt2020ToLms[0, 0] * rLin + DefaultBt2020ToLms[0, 1] * gLin + DefaultBt2020ToLms[0, 2] * bLin;
            double m = DefaultBt2020ToLms[1, 0] * rLin + DefaultBt2020ToLms[1, 1] * gLin + DefaultBt2020ToLms[1, 2] * bLin;
            double s = DefaultBt2020ToLms[2, 0] * rLin + DefaultBt2020ToLms[2, 1] * gLin + DefaultBt2020ToLms[2, 2] * bLin;

            double lp = LinearToPq(Math.Clamp(l, 0.0, 1.0));
            double mp = LinearToPq(Math.Clamp(m, 0.0, 1.0));
            double sp = LinearToPq(Math.Clamp(s, 0.0, 1.0));

            double iVal = DefaultLmsToIpt[0, 0] * lp + DefaultLmsToIpt[0, 1] * mp + DefaultLmsToIpt[0, 2] * sp;
            double pVal = DefaultLmsToIpt[1, 0] * lp + DefaultLmsToIpt[1, 1] * mp + DefaultLmsToIpt[1, 2] * sp + 0.5;
            double tVal = DefaultLmsToIpt[2, 0] * lp + DefaultLmsToIpt[2, 1] * mp + DefaultLmsToIpt[2, 2] * sp + 0.5;
            return (Math.Clamp(iVal, 0.0, 1.0), Math.Clamp(pVal, 0.0, 1.0), Math.Clamp(tVal, 0.0, 1.0));
        }

        /// <summary>
        /// Computes the optimal PontusM DE_XVYCC 3x3 signed Q3.13 matrix (1.0 = 0x2000 = 8192)
        /// for Stage 1 linear PQ-domain IPTPQc2 -> approximate PQ BT.2020 conversion.
        /// Neutral axis (P=T=0.5) maps with exact 1.0 gain (YToR=YToG=YToB=0x2000, zero gray tint).
        /// </summary>
        public static DeXvyccMatrixQ313 ComputeDeXvyccMatrixQ313(
            double chromaScale = S90cHdrHeadroomScale,
            double[,]? customIptToLms = null,
            double[,]? customLmsToRgb = null)
        {
            double[,] mApprox = ComputeLinearApproxMatrix(customIptToLms, customLmsToRgb);
            return new DeXvyccMatrixQ313(
                ToQ313(mApprox[0, 0]), ToQ313(mApprox[0, 1] * chromaScale), ToQ313(mApprox[0, 2] * chromaScale),
                ToQ313(mApprox[1, 0]), ToQ313(mApprox[1, 1] * chromaScale), ToQ313(mApprox[1, 2] * chromaScale),
                ToQ313(mApprox[2, 0]), ToQ313(mApprox[2, 1] * chromaScale), ToQ313(mApprox[2, 2] * chromaScale),
                yOff: 0, uOff: DeXvyccMatrixQ313.ChromaMidpoint10Bit, vOff: DeXvyccMatrixQ313.ChromaMidpoint10Bit
            );
        }

        /// <summary>
        /// Builds the 17x17x17 (4,913-entry, padded to 4,920 words = 0x4CE0 B) PontusM WCR_MAIN 3D LUT
        /// that corrects the non-linear PQ residual between Stage 1 (DE_XVYCC Q3.13) and exact IPTPQc2 -> PQ BT.2020.
        /// Entry encoding verified from live S90C hardware: 27-bit signed 3x9-bit deltas
        ///   entry = ((dR &amp; 0x1FF) &lt;&lt; 18) | ((dG &amp; 0x1FF) &lt;&lt; 9) | (dB &amp; 0x1FF)
        /// where 0x00000000 = identity (exact 0 delta on all neutral grays ri==gi==bi!).
        /// </summary>
        public static uint[] BuildWcrMain17x17x17Lut(
            double[,]? customIptToLms = null,
            double[,]? customLmsToRgb = null)
        {
            double[,] mApprox = ComputeLinearApproxMatrix(customIptToLms, customLmsToRgb);
            double[,] mApproxInv = Invert3x3(mApprox);

            var lut = new uint[WcrLutPaddedWords];
            int idx = 0;
            for (int ri = 0; ri < WcrLutGridSize; ri++)
            {
                double rA = ri / 16.0;
                for (int gi = 0; gi < WcrLutGridSize; gi++)
                {
                    double gA = gi / 16.0;
                    for (int bi = 0; bi < WcrLutGridSize; bi++)
                    {
                        double bA = bi / 16.0;
                        if (ri == gi && gi == bi)
                        {
                            // Exact neutral gray: zero residual delta!
                            lut[idx++] = 0u;
                            continue;
                        }

                        // Recover (I, P-0.5, T-0.5) corresponding to Stage 1 output (rA, gA, bA)
                        double iVal = mApproxInv[0, 0] * rA + mApproxInv[0, 1] * gA + mApproxInv[0, 2] * bA;
                        double pOff = mApproxInv[1, 0] * rA + mApproxInv[1, 1] * gA + mApproxInv[1, 2] * bA;
                        double tOff = mApproxInv[2, 0] * rA + mApproxInv[2, 1] * gA + mApproxInv[2, 2] * bA;

                        var (rEx, gEx, bEx) = IptPqc2ToPqBt2020(
                            Math.Clamp(iVal, 0.0, 1.0),
                            Math.Clamp(pOff + 0.5, 0.0, 1.0),
                            Math.Clamp(tOff + 0.5, 0.0, 1.0),
                            customIptToLms,
                            customLmsToRgb);

                        int dR = Math.Clamp((int)Math.Round((rEx - rA) * 511.0), -256, 255);
                        int dG = Math.Clamp((int)Math.Round((gEx - gA) * 511.0), -256, 255);
                        int dB = Math.Clamp((int)Math.Round((bEx - bA) * 511.0), -256, 255);

                        lut[idx++] = PackWcrDelta(dR, dG, dB);
                    }
                }
            }
            return lut;
        }

        /// <summary>Simulates the combined PontusM hardware pipeline (DE_XVYCC Q3.13 + tetrahedral WCR_MAIN 17^3 LUT) in software for offline verification.</summary>
        public static (double R, double G, double B) SimulateHardwarePipeline(
            double iVal, double pVal, double tVal,
            DeXvyccMatrixQ313 mat, uint[]? wcrLut,
            double chromaUnscale = 1.0 / S90cHdrHeadroomScale)
        {
            double p = (pVal - 0.5) * chromaUnscale;
            double t = (tVal - 0.5) * chromaUnscale;
            double r1 = Math.Clamp((mat.YToR * iVal + mat.CbToR * p + mat.CrToR * t) / 8192.0, 0.0, 1.0);
            double g1 = Math.Clamp((mat.YToG * iVal + mat.CbToG * p + mat.CrToG * t) / 8192.0, 0.0, 1.0);
            double b1 = Math.Clamp((mat.YToB * iVal + mat.CbToB * p + mat.CrToB * t) / 8192.0, 0.0, 1.0);

            if (wcrLut == null || wcrLut.Length < WcrLutEntryCount)
                return (r1, g1, b1);

            var (dR, dG, dB) = SampleTetrahedralWcrDelta(wcrLut, r1, g1, b1);
            return (
                Math.Clamp(r1 + dR / 511.0, 0.0, 1.0),
                Math.Clamp(g1 + dG / 511.0, 0.0, 1.0),
                Math.Clamp(b1 + dB / 511.0, 0.0, 1.0)
            );
        }

        public static uint PackWcrDelta(int dR, int dG, int dB)
        {
            uint r = (uint)(Math.Clamp(dR, -256, 255) & 0x1FF);
            uint g = (uint)(Math.Clamp(dG, -256, 255) & 0x1FF);
            uint b = (uint)(Math.Clamp(dB, -256, 255) & 0x1FF);
            return (r << 18) | (g << 9) | b;
        }

        public static (int dR, int dG, int dB) UnpackWcrDelta(uint word)
        {
            static int Sign9(uint v) => (v & 0x100u) != 0 ? (int)(v | 0xFFFFFE00u) : (int)v;
            return (Sign9((word >> 18) & 0x1FFu), Sign9((word >> 9) & 0x1FFu), Sign9(word & 0x1FFu));
        }

        /// <summary>
        /// Standard hardware 6-tetrahedra 3D LUT interpolation (matches TV PQ DSP WCR_MAIN):
        /// guarantees exact neutral-axis (R==G==B) invariance because every gray sample lies solely on
        /// the main diagonal edge connecting (k,k,k) and (k+1,k+1,k+1).
        /// </summary>
        private static (double dR, double dG, double dB) SampleTetrahedralWcrDelta(uint[] lut, double r, double g, double b)
        {
            double rf = r * 16.0, gf = g * 16.0, bf = b * 16.0;
            int r0 = Math.Clamp((int)Math.Floor(rf), 0, 15), r1 = r0 + 1;
            int g0 = Math.Clamp((int)Math.Floor(gf), 0, 15), g1 = g0 + 1;
            int b0 = Math.Clamp((int)Math.Floor(bf), 0, 15), b1 = b0 + 1;
            double wr = rf - r0, wg = gf - g0, wb = bf - b0;

            (double R, double G, double B) At(int ri, int gi, int bi)
            {
                var (dr, dg, db) = UnpackWcrDelta(lut[(ri * 17 + gi) * 17 + bi]);
                return (dr, dg, db);
            }

            var c000 = At(r0, g0, b0);
            var c111 = At(r1, g1, b1);

            double w0, w1, w2, w3;
            (double R, double G, double B) v1, v2;

            if (wr >= wg)
            {
                if (wg >= wb)      { w0 = 1 - wr; w1 = wr - wg; w2 = wg - wb; w3 = wb; v1 = At(r1, g0, b0); v2 = At(r1, g1, b0); }
                else if (wr >= wb) { w0 = 1 - wr; w1 = wr - wb; w2 = wb - wg; w3 = wg; v1 = At(r1, g0, b0); v2 = At(r1, g0, b1); }
                else               { w0 = 1 - wb; w1 = wb - wr; w2 = wr - wg; w3 = wg; v1 = At(r0, g0, b1); v2 = At(r1, g0, b1); }
            }
            else
            {
                if (wb > wg)       { w0 = 1 - wb; w1 = wb - wg; w2 = wg - wr; w3 = wr; v1 = At(r0, g0, b1); v2 = At(r0, g1, b1); }
                else if (wb > wr)  { w0 = 1 - wg; w1 = wg - wb; w2 = wb - wr; w3 = wr; v1 = At(r0, g1, b0); v2 = At(r0, g1, b1); }
                else               { w0 = 1 - wg; w1 = wg - wr; w2 = wr - wb; w3 = wb; v1 = At(r0, g1, b0); v2 = At(r1, g1, b0); }
            }

            return (
                w0 * c000.R + w1 * v1.R + w2 * v2.R + w3 * c111.R,
                w0 * c000.G + w1 * v1.G + w2 * v2.G + w3 * c111.G,
                w0 * c000.B + w1 * v1.B + w2 * v2.B + w3 * c111.B
            );
        }

        private static readonly double[,] DefaultPqStage1Matrix = FitPqStage1Matrix(DefaultIptToLms, DefaultLmsToBt2020);

        private static double[,] ComputeLinearApproxMatrix(double[,]? customIptToLms, double[,]? customLmsToRgb)
        {
            if (customIptToLms == null && customLmsToRgb == null)
                return DefaultPqStage1Matrix;
            return FitPqStage1Matrix(customIptToLms ?? DefaultIptToLms, customLmsToRgb ?? DefaultLmsToBt2020);
        }

        /// <summary>
        /// Fits the optimal PQ-domain 3x3 linear matrix M (with exact neutral axis M[:,0] = [1, 1, 1]^T -> 0x2000)
        /// by ordinary least squares over the full BT.2020 PQ gamut:
        ///   (R_pq - I, G_pq - I, B_pq - I) ~= M_chroma * (P - 0.5, T - 0.5).
        /// Minimizes the non-linear PQ residual handed to the 17x17x17 WCR_MAIN 3D LUT while preventing Stage 1 [0,1] clipping.
        /// </summary>
        private static double[,] FitPqStage1Matrix(double[,] mIptToLms, double[,] mLmsToRgb)
        {
            double[,] mRgbToLms = Invert3x3(mLmsToRgb);
            double[,] mLmsToIpt = Invert3x3(mIptToLms);

            double spp = 0, spt = 0, stt = 0;
            var sRp = new double[3];
            var sRt = new double[3];

            const int N = 9;
            for (int ri = 0; ri < N; ri++)
            {
                double rPq = ri / (double)(N - 1);
                double rLin = PqToLinear(rPq);
                for (int gi = 0; gi < N; gi++)
                {
                    double gPq = gi / (double)(N - 1);
                    double gLin = PqToLinear(gPq);
                    for (int bi = 0; bi < N; bi++)
                    {
                        double bPq = bi / (double)(N - 1);
                        double bLin = PqToLinear(bPq);

                        double l = mRgbToLms[0, 0] * rLin + mRgbToLms[0, 1] * gLin + mRgbToLms[0, 2] * bLin;
                        double m = mRgbToLms[1, 0] * rLin + mRgbToLms[1, 1] * gLin + mRgbToLms[1, 2] * bLin;
                        double s = mRgbToLms[2, 0] * rLin + mRgbToLms[2, 1] * gLin + mRgbToLms[2, 2] * bLin;

                        double lp = LinearToPq(Math.Clamp(l, 0.0, 1.0));
                        double mp = LinearToPq(Math.Clamp(m, 0.0, 1.0));
                        double sp = LinearToPq(Math.Clamp(s, 0.0, 1.0));

                        double iVal = mLmsToIpt[0, 0] * lp + mLmsToIpt[0, 1] * mp + mLmsToIpt[0, 2] * sp;
                        double pOff = mLmsToIpt[1, 0] * lp + mLmsToIpt[1, 1] * mp + mLmsToIpt[1, 2] * sp;
                        double tOff = mLmsToIpt[2, 0] * lp + mLmsToIpt[2, 1] * mp + mLmsToIpt[2, 2] * sp;

                        spp += pOff * pOff;
                        spt += pOff * tOff;
                        stt += tOff * tOff;

                        double d0 = rPq - iVal, d1 = gPq - iVal, d2 = bPq - iVal;
                        sRp[0] += d0 * pOff; sRt[0] += d0 * tOff;
                        sRp[1] += d1 * pOff; sRt[1] += d1 * tOff;
                        sRp[2] += d2 * pOff; sRt[2] += d2 * tOff;
                    }
                }
            }

            double det = spp * stt - spt * spt;
            var res = new double[3, 3];
            for (int c = 0; c < 3; c++)
            {
                res[c, 0] = 1.0; // Exact neutral axis -> YToR = YToG = YToB = 0x2000
                res[c, 1] = ((stt * sRp[c] - spt * sRt[c]) / det) * Stage1NoClipChromaGain;
                res[c, 2] = ((-spt * sRp[c] + spp * sRt[c]) / det) * Stage1NoClipChromaGain;
            }
            return res;
        }

        private static short ToQ313(double v)
        {
            int q = (int)Math.Round(v * DeXvyccMatrixQ313.OneQ313);
            return (short)Math.Clamp(q, short.MinValue, short.MaxValue);
        }

        private static double PqToLinear(double pq)
        {
            if (pq <= 0.0) return 0.0;
            const double m1 = 2610.0 / 16384.0;
            const double m2 = (2523.0 / 4096.0) * 128.0;
            const double c1 = 3424.0 / 4096.0;
            const double c2 = (2413.0 / 4096.0) * 32.0;
            const double c3 = (2392.0 / 4096.0) * 32.0;
            double vp = Math.Pow(pq, 1.0 / m2);
            double num = Math.Max(vp - c1, 0.0);
            double den = c2 - c3 * vp;
            return den <= 1e-12 ? 1.0 : Math.Pow(num / den, 1.0 / m1);
        }

        private static double LinearToPq(double lin)
        {
            if (lin <= 0.0) return 0.0;
            const double m1 = 2610.0 / 16384.0;
            const double m2 = (2523.0 / 4096.0) * 128.0;
            const double c1 = 3424.0 / 4096.0;
            const double c2 = (2413.0 / 4096.0) * 32.0;
            const double c3 = (2392.0 / 4096.0) * 32.0;
            double lm = Math.Pow(lin, m1);
            return Math.Pow((c1 + c2 * lm) / (1.0 + c3 * lm), m2);
        }

        private static double[,] BuildLmsToBt2020Matrix()
        {
            // ITU-R BT.2020 primaries + CIE D65 white -> RGB->XYZ
            double[,] rgb2xyz =
            {
                { 0.6369580483, 0.1446169036, 0.1688809752 },
                { 0.2627002120, 0.6779980715, 0.0593017165 },
                { 0.0000000000, 0.0280726930, 1.0609850577 }
            };
            // HPE XYZ->LMS (libplacebo colorspace.c)
            double[,] hpe =
            {
                {  0.40024, 0.70760, -0.08081 },
                { -0.22630, 1.16532,  0.04570 },
                {  0.00000, 0.00000,  0.91822 }
            };
            // 4% crosstalk (Dolby Vision IPTPQc2)
            double[,] xtalk =
            {
                { 0.92, 0.04, 0.04 },
                { 0.04, 0.92, 0.04 },
                { 0.04, 0.04, 0.92 }
            };

            var m = Mul3x3(Mul3x3(xtalk, hpe), rgb2xyz);
            // Normalize rows so D65 white (1,1,1) maps to exact LMS (1,1,1) -> zero grayscale tint!
            for (int r = 0; r < 3; r++)
            {
                double rowSum = m[r, 0] + m[r, 1] + m[r, 2];
                for (int c = 0; c < 3; c++) m[r, c] /= rowSum;
            }
            return Invert3x3(m);
        }

        private static double[,] Mul3x3(double[,] a, double[,] b)
        {
            var r = new double[3, 3];
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++)
                    r[i, j] = a[i, 0] * b[0, j] + a[i, 1] * b[1, j] + a[i, 2] * b[2, j];
            return r;
        }

        private static double[,] Invert3x3(double[,] m)
        {
            double a = m[0, 0], b = m[0, 1], c = m[0, 2];
            double d = m[1, 0], e = m[1, 1], f = m[1, 2];
            double g = m[2, 0], h = m[2, 1], i = m[2, 2];
            double det = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
            if (Math.Abs(det) < 1e-12) throw new InvalidOperationException("Singular 3x3 color matrix.");
            double inv = 1.0 / det;
            return new[,]
            {
                { (e * i - f * h) * inv, (c * h - b * i) * inv, (b * f - c * e) * inv },
                { (f * g - d * i) * inv, (a * i - c * g) * inv, (c * d - a * f) * inv },
                { (d * h - e * g) * inv, (b * g - a * h) * inv, (a * e - b * d) * inv }
            };
        }
    }
}

using System;
using System.Collections.Generic;

namespace DvBridge
{
    internal sealed class DvTrimPass
    {
        public int TargetMaxPq;
        public int TrimSlope;        // 12-bit centered at 2048
        public int TrimOffset;       // 12-bit centered at 2048
        public int TrimPower;        // 12-bit centered at 2048
        public int TrimChromaWeight; // 12-bit centered at 2048
        public int TrimSatGain;      // 12-bit centered at 2048
        public int MsWeight;         // 13-bit (4095 = unused, else 0..4095 centered at 2048)
        public bool IsLevel8;
    }

    internal sealed class DvRpuMetadata
    {
        public bool Valid;
        public bool CrcValid;
        public uint RpuType;
        public uint RpuFormat;
        public uint VdrRpuProfile;
        public bool BlVideoFullRange;
        public bool DisableResidual;
        public bool IsMelResidual;
        public bool HasDmMetadata;
        public bool UsesPreviousMapping;
        public uint DmCompression;
        public int DmBlockCount;
        public uint SignalFullRangeFlag;
        public uint SceneRefreshFlag;
        public uint SignalColorSpace;
        public uint SignalEotf;
        public int SourceMinPq;
        public int SourceMaxPq;

        // L1 dynamic scene luminance (12-bit PQ codes 0..4095)
        public bool HasL1;
        public int L1MinPq;
        public int L1MaxPq;
        public int L1AvgPq;

        // L2 / L8 creative trims
        public List<DvTrimPass> Trims = new List<DvTrimPass>(4);

        // L5 active area letterbox offsets
        public bool HasL5;
        public int L5Left, L5Right, L5Top, L5Bottom;

        // L6 static HDR10 mastering / MaxCLL / MaxFALL
        public bool HasL6;
        public int L6MaxDisplayMasteringNits;
        public int L6MinDisplayMasteringNits10k;
        public int L6MaxCll;
        public int L6MaxFall;

        public DvProfileKind ClassifyProfile(bool sawEnhancementLayerNal)
        {
            // Profile 5 uses IPTPQc2 full-range with disable_residual_flag=1 and signal_color_space=0 (or YCC->RGB IPT)
            if (VdrRpuProfile == 0 && DisableResidual && BlVideoFullRange)
                return DvProfileKind.Profile5IptPqc2;

            if (VdrRpuProfile == 1 || !DisableResidual || sawEnhancementLayerNal)
                return IsMelResidual ? DvProfileKind.Profile7Mel : DvProfileKind.Profile7FelBl;

            if (VdrRpuProfile == 0 && DisableResidual)
                return SignalEotf == 18 ? DvProfileKind.Profile84Hlg : DvProfileKind.Profile81;

            return DvProfileKind.Unknown;
        }

        /// <summary>Compact cache key so unchanged shots skip Bezier curve recomputation.</summary>
        public ulong ComputeSceneKey(int targetPeakNits, int appVersion)
        {
            unchecked
            {
                ulong h = 14695981039346656037UL;
                void Mix(int v) { h ^= (ulong)(uint)v; h *= 1099511628211UL; }
                Mix(targetPeakNits);
                Mix(appVersion);
                Mix(HasL1 ? 1 : 0);
                Mix(L1MinPq);
                Mix(L1MaxPq);
                Mix(L1AvgPq);
                Mix(HasL6 ? L6MaxDisplayMasteringNits : 0);
                Mix(Trims.Count);
                for (int i = 0; i < Trims.Count; i++)
                {
                    var t = Trims[i];
                    Mix(t.TargetMaxPq);
                    Mix(t.TrimSlope);
                    Mix(t.TrimOffset);
                    Mix(t.TrimPower);
                    Mix(t.MsWeight);
                }
                return h;
            }
        }
    }

    /// <summary>
    /// Production bit-exact Dolby Vision RPU (HEVC UNSPEC62) parser supporting
    /// Profile 8.1, Profile 7 MEL, Profile 7 FEL (Base Layer RPU extraction), and Profile 5 detection.
    /// </summary>
    internal static class DvRpuParser
    {
        public const int NalTypeDvRpu = 62; // UNSPEC62
        public const int NalTypeDvEl = 63;  // UNSPEC63 (Profile 7 Enhancement Layer)

        private static readonly int[] Level8TargetNits =
        {
            100, 100, 600, 1000, 2000, 4000, 10000, 48, 300, 500, 800, 1500, 3000
        };

        /// <summary>
        /// Parses an HEVC UNSPEC62 NAL unit (including its 2-byte HEVC NAL header 0x7C 0x01).
        /// </summary>
        public static DvRpuMetadata? ParseNal(byte[] nalData, int offset, int length, bool strictCrc = false)
        {
            if (length < 12) return null;
            int nalType = (nalData[offset] >> 1) & 0x3F;
            if (nalType != NalTypeDvRpu) return null;

            byte[] rbsp = HevcCodecUtils.RemoveEpb(nalData, offset + 2, length - 2);
            if (rbsp.Length < 10) return null;

            // Prefix byte is normally 0x19; tolerate raw RPU without 0x19 if rpu_type==2
            int payloadStart = rbsp[0] == 0x19 ? 1 : 0;

            // Strip trailing 0x00 padding and 0x80 RBSP stop byte
            int end = rbsp.Length;
            while (end > payloadStart && rbsp[end - 1] == 0x00) end--;
            if (end > payloadStart && rbsp[end - 1] == 0x80) end--;

            if (end - payloadStart < 6) return null;

            // Last 4 bytes before 0x80 are MPEG-2 CRC32
            int crcPos = end - 4;
            uint storedCrc =
                ((uint)rbsp[crcPos] << 24) |
                ((uint)rbsp[crcPos + 1] << 16) |
                ((uint)rbsp[crcPos + 2] << 8) |
                rbsp[crcPos + 3];
            uint computedCrc = HevcCodecUtils.ComputeCrc32Mpeg2(rbsp, payloadStart, crcPos - payloadStart);
            bool crcOk = storedCrc == computedCrc;
            if (!crcOk && strictCrc) return null;

            var meta = new DvRpuMetadata { CrcValid = crcOk };

            try
            {
                var br = new HevcBitReader(rbsp, payloadStart, crcPos - payloadStart);

                meta.RpuType = br.ReadBits(6);
                if (meta.RpuType != 2) return null;

                meta.RpuFormat = br.ReadBits(11);
                meta.VdrRpuProfile = br.ReadBits(4);
                uint vdrRpuLevel = br.ReadBits(4);
                _ = vdrRpuLevel;

                bool seqInfoPresent = br.ReadBool();
                uint coefDataType = 0;
                uint coefLog2Denom = 23;
                int blBitDepth = 10;
                int elBitDepth = 10;
                bool disableResidual = true;

                uint dmCompression = 0;

                if (seqInfoPresent)
                {
                    _ = br.ReadBool(); // chroma_resampling_explicit_filter_flag
                    coefDataType = br.ReadBits(2);
                    if (coefDataType == 0) coefLog2Denom = br.ReadUe();
                    _ = br.ReadBits(2); // vdr_rpu_normalized_idc
                    meta.BlVideoFullRange = br.ReadBool();

                    if ((meta.RpuFormat & 0x700u) == 0)
                    {
                        blBitDepth = (int)(br.ReadUe() & 0xFFu) + 8;
                        elBitDepth = (int)(br.ReadUe() & 0xFFu) + 8; // upper 8 bits carry ext_mapping_idc
                        _ = br.ReadUe(); // vdr_bit_depth_minus8
                        _ = br.ReadBool(); // spatial_resampling_filter_flag
                        dmCompression = br.ReadBits(3); // dm_compression / reserved_zero_3bits
                        _ = br.ReadBool(); // el_spatial_resampling_filter_flag
                        disableResidual = br.ReadBool();
                    }
                }
                meta.DmCompression = dmCompression;
                meta.DisableResidual = disableResidual;
                meta.IsMelResidual = disableResidual;

                bool dmPresent = br.ReadBool();
                meta.HasDmMetadata = dmPresent;
                bool usePrevRpu = br.ReadBool();
                meta.UsesPreviousMapping = usePrevRpu;
                if (dmCompression > 1 || (dmCompression != 0 && !dmPresent)) return null;

                int coefBits = coefDataType == 0 ? (int)Math.Min(coefLog2Denom, 32u) : 32;

                if (usePrevRpu)
                {
                    _ = br.ReadUe(); // prev_vdr_rpu_id
                }
                else
                {
                    // rpu_data_header mapping pivots + NLQ header + partition counts (matches FFmpeg dovi_rpudec.c)
                    _ = br.ReadUe(); // vdr_rpu_id
                    _ = br.ReadUe(); // mapping_color_space
                    _ = br.ReadUe(); // mapping_chroma_format_idc

                    int[] numPivots = new int[3];
                    for (int cmp = 0; cmp < 3; cmp++)
                    {
                        uint npm2 = br.ReadUe();
                        if (npm2 > 16) return null;
                        int np = (int)npm2 + 2;
                        numPivots[cmp] = np;
                        for (int p = 0; p < np; p++)
                            br.SkipBits(blBitDepth);
                    }

                    uint nlqMethod = 0;
                    if (!disableResidual)
                    {
                        nlqMethod = br.ReadBits(3);
                        br.SkipBits(blBitDepth);
                        br.SkipBits(blBitDepth);
                    }

                    _ = br.ReadUe(); // num_x_partitions_minus1
                    _ = br.ReadUe(); // num_y_partitions_minus1

                    // vdr_rpu_data_payload(): polynomial / MMR curves
                    for (int cmp = 0; cmp < 3; cmp++)
                    {
                        int pieces = numPivots[cmp] - 1;
                        for (int piece = 0; piece < pieces; piece++)
                        {
                            uint mappingIdc = br.ReadUe();
                            if (mappingIdc == 0)
                            {
                                uint polyOrderM1 = br.ReadUe();
                                if (polyOrderM1 > 4) return null;
                                bool linInterp = polyOrderM1 == 0 && br.ReadBool();
                                if (linInterp)
                                {
                                    if (coefDataType == 0) _ = br.ReadSe();
                                    br.SkipBits(coefBits);
                                    if (coefDataType == 0) _ = br.ReadSe();
                                    br.SkipBits(coefBits);
                                }
                                else
                                {
                                    int numTerms = (int)polyOrderM1 + 2;
                                    for (int k = 0; k < numTerms; k++)
                                    {
                                        if (coefDataType == 0) _ = br.ReadSe();
                                        br.SkipBits(coefBits);
                                    }
                                }
                            }
                            else if (mappingIdc == 1)
                            {
                                uint mmrOrderM1 = br.ReadBits(2);
                                if (coefDataType == 0) _ = br.ReadSe();
                                br.SkipBits(coefBits);
                                for (int i = 1; i <= (int)mmrOrderM1 + 1; i++)
                                {
                                    for (int j = 0; j < 7; j++)
                                    {
                                        if (coefDataType == 0) _ = br.ReadSe();
                                        br.SkipBits(coefBits);
                                    }
                                }
                            }
                            else
                            {
                                return null;
                            }
                        }
                    }

                    // rpu_data_nlq per-component params (Profile 7 MEL / FEL when disable_residual_flag == 0)
                    if (!disableResidual)
                    {
                        bool allZeroSlope = true;
                        for (int cmp = 0; cmp < 3; cmp++)
                        {
                            uint nlqOffset = br.ReadBits(elBitDepth);
                            uint vdrInMaxInt = coefDataType == 0 ? br.ReadUe() : 0;
                            uint vdrInMaxFrac = br.ReadBits(coefBits);
                            _ = nlqOffset;
                            _ = vdrInMaxInt;
                            _ = vdrInMaxFrac;

                            if (nlqMethod == 0) // NLQ_LINEAR_DZ
                            {
                                uint slopeInt = coefDataType == 0 ? br.ReadUe() : 0;
                                uint slopeFrac = br.ReadBits(coefBits);
                                if (slopeInt != 0 || slopeFrac != 0) allZeroSlope = false;

                                if (coefDataType == 0) _ = br.ReadUe();
                                br.SkipBits(coefBits); // threshold
                            }
                            else
                            {
                                allZeroSlope = false;
                            }
                        }
                        meta.IsMelResidual = allZeroSlope;
                    }
                }

                // vdr_dm_data
                if (dmPresent && br.BitsRemaining >= 16)
                {
                    _ = br.ReadUe(); // affected_dm_metadata_id
                    _ = br.ReadUe(); // current_dm_metadata_id
                    meta.SceneRefreshFlag = br.ReadUe();

                    if (dmCompression == 0)
                    {
                        // ycc_to_rgb (9*16 + 3*32 = 240 bits) + rgb_to_lms (9*16 = 144 bits)
                        br.SkipBits(9 * 16 + 3 * 32 + 9 * 16);

                        meta.SignalEotf = br.ReadBits(16);
                        br.SkipBits(16 + 16 + 32); // signal_eotf_param0..2
                        _ = br.ReadBits(5); // signal_bit_depth
                        meta.SignalColorSpace = br.ReadBits(2);
                        _ = br.ReadBits(2); // signal_chroma_format
                        meta.SignalFullRangeFlag = br.ReadBits(2);
                        meta.SourceMinPq = (int)br.ReadBits(12);
                        meta.SourceMaxPq = (int)br.ReadBits(12);
                        _ = br.ReadBits(10); // source_diagonal
                    }

                    // DM group count is Exp-Golomb-coded; alignment bits follow the count,
                    // not the preceding field. See FFmpeg dovi_rpudec.c parse_ext_blocks.
                    meta.DmBlockCount = ParseExtBlocks(ref br, meta, false);

                    // A second (CMv4.0) group begins with its own count at the current bit position.
                    // The reader excludes CRC/terminator; <= 8 trailing bits may be padding.
                    if (br.BitsRemaining > 8)
                    {
                        var optional = br;
                        var v4 = new DvRpuMetadata();
                        try
                        {
                            ParseExtBlocks(ref optional, v4, true);
                            meta.Trims.AddRange(v4.Trims);
                        }
                        catch { /* do not publish partial optional metadata */ }
                    }
                }

                meta.Valid = true;
                return meta;
            }
            catch
            {
                return null;
            }
        }

        private static int ParseExtBlocks(ref HevcBitReader br, DvRpuMetadata meta, bool v4)
        {
            if (br.BitsRemaining < 1) throw new InvalidOperationException("missing DM block count");
            uint numExt = br.ReadUe();
            if (numExt > 64) throw new InvalidOperationException("DM block count out of range");
            // Consume only alignment padding; reject a nonzero bit rather than guess.
            while ((br.BitPosition & 7) != 0)
                if (br.ReadBool()) throw new InvalidOperationException("DM block alignment not zero");
            ParseExtBlockList(ref br, meta, (int)numExt, v4);
            return (int)numExt;
        }

        private static void ParseExtBlockList(ref HevcBitReader br, DvRpuMetadata meta, int numExt, bool v4)
        {
            for (int i = 0; i < numExt; i++)
            {
                if (br.BitsRemaining < 9) throw new InvalidOperationException("truncated DM block header");
                uint extLenBytes = br.ReadUe();
                if (extLenBytes > 1024) throw new InvalidOperationException("DM block too large");
                uint extLevel = br.ReadBits(8);
                int payloadBits = (int)extLenBytes * 8;
                if (payloadBits > br.BitsRemaining) throw new InvalidOperationException("truncated DM block payload");

                int startBit = br.BitPosition;
                if (!v4 && extLevel == 1 && payloadBits == 40)
                {
                    meta.L1MinPq = (int)br.ReadBits(12);
                    meta.L1MaxPq = (int)br.ReadBits(12);
                    meta.L1AvgPq = (int)br.ReadBits(12);
                    if (meta.L1MinPq > meta.L1AvgPq || meta.L1AvgPq > meta.L1MaxPq)
                        throw new InvalidOperationException("invalid L1 PQ ordering");
                    meta.HasL1 = true;
                }
                else if (!v4 && extLevel == 2 && payloadBits >= 88)
                {
                    var trim = new DvTrimPass
                    {
                        TargetMaxPq = (int)br.ReadBits(12),
                        TrimSlope = (int)br.ReadBits(12),
                        TrimOffset = (int)br.ReadBits(12),
                        TrimPower = (int)br.ReadBits(12),
                        TrimChromaWeight = (int)br.ReadBits(12),
                        TrimSatGain = (int)br.ReadBits(12),
                        MsWeight = (int)br.ReadBits(13),
                        IsLevel8 = false
                    };
                    meta.Trims.Add(trim);
                }
                else if (!v4 && extLevel == 5 && payloadBits >= 56)
                {
                    meta.L5Left = (int)br.ReadBits(13);
                    meta.L5Right = (int)br.ReadBits(13);
                    meta.L5Top = (int)br.ReadBits(13);
                    meta.L5Bottom = (int)br.ReadBits(13);
                    meta.HasL5 = true;
                }
                else if (!v4 && extLevel == 6 && payloadBits >= 64)
                {
                    meta.L6MaxDisplayMasteringNits = (int)br.ReadBits(16);
                    meta.L6MinDisplayMasteringNits10k = (int)br.ReadBits(16);
                    meta.L6MaxCll = (int)br.ReadBits(16);
                    meta.L6MaxFall = (int)br.ReadBits(16);
                    meta.HasL6 = true;
                }
                else if (v4 && extLevel == 8 && payloadBits >= 80)
                {
                    int targetIdx = (int)br.ReadBits(8);
                    int targetNits = targetIdx >= 0 && targetIdx < Level8TargetNits.Length ? Level8TargetNits[targetIdx] : 1000;
                    var trim = new DvTrimPass
                    {
                        TargetMaxPq = Hdr10PlusConverter.NitsToPq12(targetNits),
                        TrimSlope = (int)br.ReadBits(12),
                        TrimOffset = (int)br.ReadBits(12),
                        TrimPower = (int)br.ReadBits(12),
                        TrimChromaWeight = (int)br.ReadBits(12),
                        TrimSatGain = (int)br.ReadBits(12),
                        MsWeight = (int)br.ReadBits(12),
                        IsLevel8 = true
                    };
                    meta.Trims.Add(trim);
                }

                int consumed = br.BitPosition - startBit;
                int remain = payloadBits - consumed;
                if (remain > 0) br.SkipBits(remain);
            }
        }

        /// <summary>
        /// Builds a valid binary Dolby Vision Profile 8.1 or Profile 7 MEL/FEL UNSPEC62 NAL unit
        /// (used for self-tests and unit tests).
        /// </summary>
        public static byte[] BuildSyntheticRpuNal(
            int l1MinPq,
            int l1MaxPq,
            int l1AvgPq,
            bool profile7 = false,
            bool mel = true,
            bool profile5 = false,
            DvTrimPass? l2Trim = null,
            int l6MaxMasterNits = 4000,
            int l6MaxCll = 4000,
            int l6MaxFall = 400)
        {
            var bw = new HevcBitWriter();
            bw.WriteBits(2, 6);    // rpu_type = 2
            bw.WriteBits(18, 11);  // rpu_format
            bw.WriteBits(profile7 ? 1u : 0u, 4); // vdr_rpu_profile
            bw.WriteBits(0, 4);    // vdr_rpu_level
            bw.WriteBool(true);    // vdr_seq_info_present_flag
            bw.WriteBool(false);   // chroma_resampling_explicit_filter_flag
            bw.WriteBits(0, 2);    // coefficient_data_type = fixed
            bw.WriteUe(23);        // coefficient_log2_denom = 23
            bw.WriteBits(2, 2);    // vdr_rpu_normalized_idc
            bw.WriteBool(profile5); // bl_video_full_range_flag
            bw.WriteUe(2);         // bl_bit_depth_minus8 (10-bit)
            bw.WriteUe(2);         // el_bit_depth_minus8 (10-bit)
            bw.WriteUe(4);         // vdr_bit_depth_minus8 (12-bit)
            bw.WriteBool(false);   // spatial_resampling_filter_flag
            bw.WriteBits(0, 3);    // reserved
            bw.WriteBool(false);   // el_spatial_resampling_filter_flag
            bw.WriteBool(!profile7); // disable_residual_flag (false for P7)

            bw.WriteBool(true);    // vdr_dm_metadata_present_flag
            bw.WriteBool(false);   // use_prev_vdr_rpu_flag

            // rpu_data_header mapping pivots + NLQ header + partition counts (matches FFmpeg dovi_rpudec.c)
            bw.WriteUe(0); // vdr_rpu_id
            bw.WriteUe(0); // mapping_color_space
            bw.WriteUe(0); // mapping_chroma_format_idc
            for (int cmp = 0; cmp < 3; cmp++)
            {
                bw.WriteUe(0); // num_pivots_minus2 = 0 -> 2 pivots
                bw.WriteBits(0, 10);
                bw.WriteBits(1023, 10);
            }
            if (profile7)
            {
                bw.WriteBits(0, 3); // NLQ_LINEAR_DZ
                bw.WriteBits(0, 10);
                bw.WriteBits(1023, 10);
            }
            bw.WriteUe(0); // num_x_partitions_minus1 = 0 -> 1 partition
            bw.WriteUe(0); // num_y_partitions_minus1 = 0 -> 1 partition

            // vdr_rpu_data_payload(): identity 1-piece polynomial for 3 components
            for (int cmp = 0; cmp < 3; cmp++)
            {
                bw.WriteUe(0); // polynomial
                bw.WriteUe(0); // order 1
                bw.WriteBool(false); // linear_interp_flag
                bw.WriteSe(0); bw.WriteBits(0, 23); // c0 = 0
                bw.WriteSe(1); bw.WriteBits(0, 23); // c1 = 1.0
            }

            // rpu_data_nlq per-component params when Profile 7
            if (profile7)
            {
                for (int cmp = 0; cmp < 3; cmp++)
                {
                    bw.WriteBits(0, 10); // nlq_offset
                    bw.WriteUe(1); bw.WriteBits(0, 23); // vdr_in_max (ue coef)
                    // MEL = 0 slope, FEL = non-zero slope (ue coef)
                    bw.WriteUe(mel ? 0u : 1u); bw.WriteBits(0, 23);
                    bw.WriteUe(0); bw.WriteBits(0, 23); // threshold (ue coef)
                }
            }

            // vdr_dm_data
            bw.WriteUe(0); // affected_dm_metadata_id
            bw.WriteUe(0); // current_dm_metadata_id
            bw.WriteUe(1); // scene_refresh_flag
            for (int i = 0; i < 9; i++) bw.WriteBits(0, 16);
            for (int i = 0; i < 3; i++) bw.WriteBits(0, 32);
            for (int i = 0; i < 9; i++) bw.WriteBits(0, 16);
            bw.WriteBits(65535, 16); // signal_eotf (PQ)
            bw.WriteBits(0, 16);
            bw.WriteBits(0, 16);
            bw.WriteBits(0, 32);
            bw.WriteBits(10, 5);
            bw.WriteBits(profile5 ? 0u : 1u, 2);
            bw.WriteBits(0, 2);
            bw.WriteBits(profile5 ? 1u : 0u, 2); // signal_full_range_flag
            bw.WriteBits(7, 12);    // source_min_pq (~0.005 nits)
            bw.WriteBits(3696, 12); // source_max_pq (~4000 nits)
            bw.WriteBits(42, 10);

            int extCount = 2 + (l2Trim != null ? 1 : 0); // L1 + L6 + optional L2
            bw.WriteUe((uint)extCount);
            bw.AlignZero(); // DM alignment after count, before first block

            // L1 (5 bytes = 40 bits)
            bw.WriteUe(5);
            bw.WriteBits(1, 8);
            bw.WriteBits((uint)Math.Clamp(l1MinPq, 0, 4095), 12);
            bw.WriteBits((uint)Math.Clamp(l1MaxPq, 0, 4095), 12);
            bw.WriteBits((uint)Math.Clamp(l1AvgPq, 0, 4095), 12);
            bw.WriteBits(0, 4);

            // Optional L2 (11 bytes = 88 bits)
            if (l2Trim != null)
            {
                bw.WriteUe(11);
                bw.WriteBits(2, 8);
                bw.WriteBits((uint)Math.Clamp(l2Trim.TargetMaxPq, 0, 4095), 12);
                bw.WriteBits((uint)Math.Clamp(l2Trim.TrimSlope, 0, 4095), 12);
                bw.WriteBits((uint)Math.Clamp(l2Trim.TrimOffset, 0, 4095), 12);
                bw.WriteBits((uint)Math.Clamp(l2Trim.TrimPower, 0, 4095), 12);
                bw.WriteBits((uint)Math.Clamp(l2Trim.TrimChromaWeight, 0, 4095), 12);
                bw.WriteBits((uint)Math.Clamp(l2Trim.TrimSatGain, 0, 4095), 12);
                bw.WriteBits((uint)Math.Clamp(l2Trim.MsWeight, 0, 8191), 13);
                bw.WriteBits(0, 3);
            }

            // L6 (8 bytes = 64 bits)
            bw.WriteUe(8);
            bw.WriteBits(6, 8);
            bw.WriteBits((uint)Math.Clamp(l6MaxMasterNits, 1, 65535), 16);
            bw.WriteBits(50, 16); // 0.005 nits
            bw.WriteBits((uint)Math.Clamp(l6MaxCll, 0, 65535), 16);
            bw.WriteBits((uint)Math.Clamp(l6MaxFall, 0, 65535), 16);

            bw.AlignZero();
            byte[] body = bw.ToArray();
            uint crc = HevcCodecUtils.ComputeCrc32Mpeg2(body, 0, body.Length);

            var rawRbsp = new byte[1 + body.Length + 4 + 1];
            rawRbsp[0] = 0x19;
            Buffer.BlockCopy(body, 0, rawRbsp, 1, body.Length);
            rawRbsp[1 + body.Length] = (byte)(crc >> 24);
            rawRbsp[2 + body.Length] = (byte)(crc >> 16);
            rawRbsp[3 + body.Length] = (byte)(crc >> 8);
            rawRbsp[4 + body.Length] = (byte)(crc & 0xFF);
            rawRbsp[5 + body.Length] = 0x80;

            byte[] escaped = HevcCodecUtils.InsertEpb(rawRbsp);
            var nal = new byte[2 + escaped.Length];
            nal[0] = 0x7C; // UNSPEC62 (62 << 1)
            nal[1] = 0x01;
            Buffer.BlockCopy(escaped, 0, nal, 2, escaped.Length);
            return nal;
        }
    }
}

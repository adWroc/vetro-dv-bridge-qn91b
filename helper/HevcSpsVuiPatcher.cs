using System;
using System.Collections.Generic;
using System.IO;

namespace DvBridge
{
    /// <summary>
    /// Zero-reencode HEVC SPS (NAL 33) VUI bitstream patcher for Dolby Vision Profile 5 (IPTPQc2).
    /// Rewrites or injects VUI colour description to:
    ///   video_full_range_flag = 1 (full-range 0..1023, prevents IPTPQc2 highlight/shadow clipping)
    ///   colour_primaries = 9 (BT.2020)
    ///   transfer_characteristics = 16 (SMPTE ST.2084 PQ)
    ///   matrix_coeffs = 9 (BT.2020 NCL)
    /// Also patches SPS NALUs embedded inside MKV CodecPrivate / MP4 hvcC boxes.
    /// </summary>
    internal static class HevcSpsVuiPatcher
    {
        public const int NalTypeSps = 33;

        public sealed class VuiSignalInfo
        {
            public bool HadVui;
            public bool FullRange;
            public int ColourPrimaries;
            public int TransferCharacteristics;
            public int MatrixCoeffs;
        }

        /// <summary>
        /// Patches an HEVC SPS NAL unit (including its 2-byte NAL header 0x42 0x01) so its VUI
        /// signals BT.2020 (9) / PQ (16) / BT.2020 NCL (9) with full_range=1.
        /// Returns original bytes untouched if parsing fails.
        /// </summary>
        public static string? LastError { get; private set; }

        public static byte[] PatchSpsNal(
            byte[] nalData, int offset, int length,
            out bool patched,
            int targetPrimaries = 9,
            int targetTransfer = 16,
            int targetMatrix = 9,
            bool targetFullRange = true)
        {
            patched = false;
            if (length < 12 || ((nalData[offset] >> 1) & 0x3F) != NalTypeSps)
                return Slice(nalData, offset, length);

            try
            {
                byte[] rbsp = HevcCodecUtils.RemoveEpb(nalData, offset + 2, length - 2);
                int rbspBitLen = FindRbspStopBitPos(rbsp);
                if (rbspBitLen < 32) return Slice(nalData, offset, length);

                var br = new HevcBitReader(rbsp, 0, rbsp.Length);
                var bw = new HevcBitWriter();

                void CopyBits(int n) => bw.WriteBits(br.ReadBits(n), n);
                bool CopyBool() { bool v = br.ReadBool(); bw.WriteBool(v); return v; }
                uint CopyUe() { uint v = br.ReadUe(); bw.WriteUe(v); return v; }

                // sps_video_parameter_set_id(4), sps_max_sub_layers_minus1(3), sps_temporal_id_nesting_flag(1)
                CopyBits(4);
                int maxSubLayersM1 = (int)br.ReadBits(3);
                bw.WriteBits((uint)maxSubLayersM1, 3);
                CopyBool();

                // profile_tier_level(1, maxSubLayersM1)
                CopyProfileTierLevel(ref br, bw, maxSubLayersM1);

                CopyUe(); // sps_seq_parameter_set_id
                uint chromaFormatIdc = CopyUe();
                if (chromaFormatIdc == 3) CopyBool(); // separate_colour_plane_flag
                CopyUe(); // pic_width_in_luma_samples
                CopyUe(); // pic_height_in_luma_samples
                if (CopyBool()) // conformance_window_flag
                {
                    CopyUe(); CopyUe(); CopyUe(); CopyUe();
                }
                CopyUe(); // bit_depth_luma_minus8
                CopyUe(); // bit_depth_chroma_minus8
                int log2MaxPocLsbM4 = (int)CopyUe();
                bool subLayerOrdering = CopyBool();
                for (int i = subLayerOrdering ? 0 : maxSubLayersM1; i <= maxSubLayersM1; i++)
                {
                    CopyUe(); CopyUe(); CopyUe();
                }
                CopyUe(); // log2_min_luma_coding_block_size_minus3
                CopyUe(); // log2_diff_max_min_luma_coding_block_size
                CopyUe(); // log2_min_luma_transform_block_size_minus2
                CopyUe(); // log2_diff_max_min_luma_transform_block_size
                CopyUe(); // max_transform_hierarchy_depth_inter
                CopyUe(); // max_transform_hierarchy_depth_intra

                if (CopyBool()) // scaling_list_enabled_flag
                {
                    if (CopyBool()) // sps_scaling_list_data_present_flag
                        CopyScalingListData(ref br, bw);
                }

                CopyBool(); // amp_enabled_flag
                CopyBool(); // sample_adaptive_offset_enabled_flag
                if (CopyBool()) // pcm_enabled_flag
                {
                    CopyBits(4); CopyBits(4);
                    CopyUe(); CopyUe();
                    CopyBool();
                }

                // short_term_ref_pic_sets
                int numStRps = (int)CopyUe();
                var stRpsSizes = new int[numStRps];
                for (int i = 0; i < numStRps; i++)
                    stRpsSizes[i] = CopyStRefPicSet(ref br, bw, i, numStRps, stRpsSizes);

                if (CopyBool()) // long_term_ref_pics_present_flag
                {
                    uint numLt = CopyUe();
                    for (uint i = 0; i < numLt; i++)
                    {
                        CopyBits(log2MaxPocLsbM4 + 4);
                        CopyBool();
                    }
                }

                CopyBool(); // sps_temporal_mvp_enabled_flag
                CopyBool(); // strong_intra_smoothing_enabled_flag

                bool origVuiPresent = br.ReadBool();
                bw.WriteBool(true); // force vui_parameters_present_flag = 1

                if (!origVuiPresent)
                {
                    // Inject minimal valid VUI carrying our BT.2020 / PQ / full-range signal info
                    bw.WriteBool(false); // aspect_ratio_info_present_flag
                    bw.WriteBool(false); // overscan_info_present_flag
                    bw.WriteBool(true);  // video_signal_type_present_flag
                    bw.WriteBits(5, 3);  // video_format = Unspecified
                    bw.WriteBool(targetFullRange);
                    bw.WriteBool(true);  // colour_description_present_flag
                    bw.WriteBits((uint)targetPrimaries, 8);
                    bw.WriteBits((uint)targetTransfer, 8);
                    bw.WriteBits((uint)targetMatrix, 8);
                    bw.WriteBool(false); // chroma_loc_info_present_flag
                    bw.WriteBool(false); // neutral_chroma_indication_flag
                    bw.WriteBool(false); // field_seq_flag
                    bw.WriteBool(false); // frame_field_info_present_flag
                    bw.WriteBool(false); // default_display_window_flag
                    bw.WriteBool(false); // vui_timing_info_present_flag
                    bw.WriteBool(false); // bitstream_restriction_flag
                }
                else
                {
                    // Preserve aspect_ratio + overscan, rewrite video_signal_type, copy all remaining bits verbatim!
                    if (CopyBool()) // aspect_ratio_info_present_flag
                    {
                        uint idc = br.ReadBits(8);
                        bw.WriteBits(idc, 8);
                        if (idc == 255) { CopyBits(16); CopyBits(16); }
                    }
                    if (CopyBool()) // overscan_info_present_flag
                        CopyBool();

                    bool origSigPresent = br.ReadBool();
                    uint origVideoFmt = 5;
                    if (origSigPresent)
                    {
                        origVideoFmt = br.ReadBits(3);
                        _ = br.ReadBool(); // orig full_range
                        if (br.ReadBool()) // orig colour_description_present_flag
                            br.SkipBits(24);
                    }

                    // Emit patched video_signal_type
                    bw.WriteBool(true);
                    bw.WriteBits(origVideoFmt, 3);
                    bw.WriteBool(targetFullRange);
                    bw.WriteBool(true);
                    bw.WriteBits((uint)targetPrimaries, 8);
                    bw.WriteBits((uint)targetTransfer, 8);
                    bw.WriteBits((uint)targetMatrix, 8);
                }

                // Copy all remaining bits (rest of VUI + sps_extension_present_flag + extensions) up to RBSP stop bit
                int remBits = rbspBitLen - br.BitPosition;
                while (remBits > 0)
                {
                    int take = Math.Min(remBits, 32);
                    CopyBits(take);
                    remBits -= take;
                }

                bw.WriteRbspTrailingBits();
                byte[] newRbsp = bw.ToArray();
                byte[] escaped = HevcCodecUtils.InsertEpb(newRbsp);
                var outNal = new byte[2 + escaped.Length];
                outNal[0] = nalData[offset];
                outNal[1] = nalData[offset + 1];
                Buffer.BlockCopy(escaped, 0, outNal, 2, escaped.Length);
                patched = true;
                return outNal;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                patched = false;
                return Slice(nalData, offset, length);
            }
        }

        /// <summary>
        /// Patches every SPS (NAL 33) embedded inside an ISO/IEC 14496-15 HEVCDecoderConfigurationRecord (hvcC).
        /// Works identically for MKV CodecPrivate and MP4 stsd/hvcC!
        /// </summary>
        public static byte[] PatchHvcC(byte[] hvcC, out bool anyPatched,
            int targetPrimaries = 9, int targetTransfer = 16, int targetMatrix = 9, bool targetFullRange = true)
        {
            anyPatched = false;
            if (hvcC == null || hvcC.Length < 23) return hvcC ?? Array.Empty<byte>();
            try
            {
                using var ms = new MemoryStream(hvcC.Length + 16);
                ms.Write(hvcC, 0, 23); // fixed 22-byte header + numOfArrays at index 22
                int numArrays = hvcC[22];
                int pos = 23;
                for (int a = 0; a < numArrays && pos + 3 <= hvcC.Length; a++)
                {
                    byte arrHdr = hvcC[pos++];
                    int nalType = arrHdr & 0x3F;
                    int numNalus = (hvcC[pos] << 8) | hvcC[pos + 1];
                    pos += 2;
                    ms.WriteByte(arrHdr);
                    ms.WriteByte((byte)(numNalus >> 8));
                    ms.WriteByte((byte)(numNalus & 0xFF));

                    for (int n = 0; n < numNalus && pos + 2 <= hvcC.Length; n++)
                    {
                        int nLen = (hvcC[pos] << 8) | hvcC[pos + 1];
                        pos += 2;
                        if (pos + nLen > hvcC.Length) return hvcC;
                        if (nalType == NalTypeSps)
                        {
                            byte[] pNal = PatchSpsNal(hvcC, pos, nLen, out bool p, targetPrimaries, targetTransfer, targetMatrix, targetFullRange);
                            if (p) anyPatched = true;
                            ms.WriteByte((byte)(pNal.Length >> 8));
                            ms.WriteByte((byte)(pNal.Length & 0xFF));
                            ms.Write(pNal, 0, pNal.Length);
                        }
                        else
                        {
                            ms.WriteByte((byte)(nLen >> 8));
                            ms.WriteByte((byte)(nLen & 0xFF));
                            ms.Write(hvcC, pos, nLen);
                        }
                        pos += nLen;
                    }
                }
                if (pos < hvcC.Length) ms.Write(hvcC, pos, hvcC.Length - pos);
                return anyPatched ? ms.ToArray() : hvcC;
            }
            catch
            {
                anyPatched = false;
                return hvcC;
            }
        }

        /// <summary>
        /// Builds a static HDR10 Mastering Display (1000-nit BT.2020) + Content Light Level (1000/400)
        /// PREFIX_SEI NAL unit so Samsung avocd cleanly enters HDR10 PQ BT.2020 MM mode on Profile 5 streams.
        /// </summary>
        public static byte[] BuildStaticHdr10MdcvCllSeiNal(int maxMasterNits = 1000, int maxCll = 1000, int maxFall = 400)
        {
            using var rbsp = new MemoryStream(48);
            // Payload 137: mastering_display_colour_volume (24 bytes)
            rbsp.WriteByte(137);
            rbsp.WriteByte(24);
            // BT.2020 primaries G(13250,34500), B(7500,3000), R(34000,16000), WP(15635,16450)
            WriteU16(rbsp, 8500); WriteU16(rbsp, 39850); // G (0.170, 0.797) * 50000
            WriteU16(rbsp, 6550); WriteU16(rbsp, 2300);  // B (0.131, 0.046) * 50000
            WriteU16(rbsp, 35400); WriteU16(rbsp, 14600); // R (0.708, 0.292) * 50000
            WriteU16(rbsp, 15635); WriteU16(rbsp, 16450); // D65 WP
            WriteU32(rbsp, (uint)(Math.Clamp(maxMasterNits, 100, 10000) * 10000));
            WriteU32(rbsp, 50); // 0.005 nits

            // Payload 144: content_light_level_info (4 bytes)
            rbsp.WriteByte(144);
            rbsp.WriteByte(4);
            WriteU16(rbsp, (ushort)Math.Clamp(maxCll, 1, 10000));
            WriteU16(rbsp, (ushort)Math.Clamp(maxFall, 1, 10000));
            rbsp.WriteByte(0x80);

            byte[] esc = HevcCodecUtils.InsertEpb(rbsp.ToArray());
            var nal = new byte[2 + esc.Length];
            nal[0] = 0x4E; // PREFIX_SEI (39 << 1)
            nal[1] = 0x01;
            Buffer.BlockCopy(esc, 0, nal, 2, esc.Length);
            return nal;
        }

        private static void CopyBitsRef(ref HevcBitReader br, HevcBitWriter bw, int n)
        {
            while (n > 0)
            {
                int take = Math.Min(n, 32);
                bw.WriteBits(br.ReadBits(take), take);
                n -= take;
            }
        }

        private static void CopyProfileTierLevel(ref HevcBitReader br, HevcBitWriter bw, int maxSubLayersM1)
        {
            CopyBitsRef(ref br, bw, 2 + 1 + 5 + 32 + 4 + 32 + 12 + 8); // 96 bits: general profile/compat/constraints/level

            var subProf = new bool[maxSubLayersM1];
            var subLvl = new bool[maxSubLayersM1];
            for (int i = 0; i < maxSubLayersM1; i++)
            {
                subProf[i] = br.ReadBool(); bw.WriteBool(subProf[i]);
                subLvl[i] = br.ReadBool(); bw.WriteBool(subLvl[i]);
            }
            if (maxSubLayersM1 > 0)
            {
                for (int i = maxSubLayersM1; i < 8; i++) CopyBitsRef(ref br, bw, 2);
            }
            for (int i = 0; i < maxSubLayersM1; i++)
            {
                if (subProf[i]) CopyBitsRef(ref br, bw, 2 + 1 + 5 + 32 + 4 + 32 + 12);
                if (subLvl[i]) CopyBitsRef(ref br, bw, 8);
            }
        }

        private static void CopyScalingListData(ref HevcBitReader br, HevcBitWriter bw)
        {
            for (int sizeId = 0; sizeId < 4; sizeId++)
            {
                int step = sizeId == 3 ? 3 : 1;
                for (int matId = 0; matId < 6; matId += step)
                {
                    bool pred = br.ReadBool(); bw.WriteBool(pred);
                    if (!pred)
                    {
                        bw.WriteUe(br.ReadUe());
                    }
                    else
                    {
                        int coefNum = Math.Min(64, 1 << (4 + (sizeId << 1)));
                        if (sizeId > 1) bw.WriteSe(br.ReadSe());
                        for (int i = 0; i < coefNum; i++) bw.WriteSe(br.ReadSe());
                    }
                }
            }
        }

        private static int CopyStRefPicSet(ref HevcBitReader br, HevcBitWriter bw, int stIdx, int numStRps, int[] sizes)
        {
            bool inter = stIdx != 0 && br.ReadBool();
            if (stIdx != 0) bw.WriteBool(inter);

            if (inter)
            {
                int deltaIdxM1 = 0;
                if (stIdx == numStRps) { deltaIdxM1 = (int)br.ReadUe(); bw.WriteUe((uint)deltaIdxM1); }
                bw.WriteBool(br.ReadBool()); // delta_rps_sign
                bw.WriteUe(br.ReadUe());     // abs_delta_rps_minus1
                int refIdx = stIdx - (deltaIdxM1 + 1);
                int refSize = sizes[refIdx];
                int curSize = 0;
                for (int j = 0; j <= refSize; j++)
                {
                    bool used = br.ReadBool(); bw.WriteBool(used);
                    bool useDelta = true;
                    if (!used) { useDelta = br.ReadBool(); bw.WriteBool(useDelta); }
                    if (used || useDelta) curSize++;
                }
                return curSize;
            }
            else
            {
                int numNeg = (int)br.ReadUe(); bw.WriteUe((uint)numNeg);
                int numPos = (int)br.ReadUe(); bw.WriteUe((uint)numPos);
                for (int i = 0; i < numNeg; i++) { bw.WriteUe(br.ReadUe()); bw.WriteBool(br.ReadBool()); }
                for (int i = 0; i < numPos; i++) { bw.WriteUe(br.ReadUe()); bw.WriteBool(br.ReadBool()); }
                return numNeg + numPos;
            }
        }

        private static int FindRbspStopBitPos(byte[] rbsp)
        {
            int endByte = rbsp.Length - 1;
            while (endByte >= 0 && rbsp[endByte] == 0x00) endByte--;
            if (endByte < 0) return 0;
            byte b = rbsp[endByte];
            int trailingZeros = 0;
            while (((b >> trailingZeros) & 1) == 0 && trailingZeros < 8) trailingZeros++;
            return endByte * 8 + (7 - trailingZeros);
        }

        private static void WriteU16(Stream s, ushort v) { s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)(v & 0xFF)); }
        private static void WriteU32(Stream s, uint v) { s.WriteByte((byte)(v >> 24)); s.WriteByte((byte)(v >> 16)); s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)(v & 0xFF)); }
        private static byte[] Slice(byte[] src, int off, int len) { var r = new byte[len]; Buffer.BlockCopy(src, off, r, 0, len); return r; }
    }
}

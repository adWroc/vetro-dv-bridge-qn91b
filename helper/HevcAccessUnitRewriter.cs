using System;
using System.Collections.Generic;
using System.IO;

namespace DvBridge
{
    /// <summary>
    /// Single-pass zero-reencode HEVC Access Unit rewriter supporting both
    /// length-prefixed (hvc1/hev1 in MKV &amp; MP4) and Annex-B (MPEG-TS / raw HEVC) framing.
    /// Extracts UNSPEC62 (DV RPU), converts to ST 2094-40 PREFIX_SEI with shot-level caching,
    /// strips UNSPEC62/UNSPEC63, and inserts PREFIX_SEI immediately before the first VCL slice NAL.
    /// </summary>
    internal sealed class HevcAccessUnitRewriter : IDvAccessUnitTransform
    {
        private readonly DvTransformOptions _opts;
        private ulong _lastSceneKey;
        private byte[]? _cachedSeiNal;
        private byte[]? _cachedP5MdcvSei;
        private int _cachedMaxNits;
        private int _cachedAvgNits;
        private bool _cachedTmActive;
        public DvRpuMetadata? LastParsedRpu { get; private set; }

        public HevcAccessUnitRewriter(DvTransformOptions opts)
        {
            _opts = opts ?? new DvTransformOptions();
        }

        public void ResetSceneCache()
        {
            _lastSceneKey = 0;
            _cachedSeiNal = null;
        }

        public byte[] TransformLengthPrefixedAu(byte[] au, int offset, int length, int nalLengthSize, DvStreamStats stats)
        {
            stats.FramesProcessed++;
            if (length < nalLengthSize + 2 || nalLengthSize < 1 || nalLengthSize > 4)
                return SliceCopy(au, offset, length);

            // Fast first pass: inspect NAL types and check whether rewrite is needed at all
            var nals = new List<(int Start, int Len, int Type)>(8);
            int pos = offset;
            int end = offset + length;
            int rpuIdx = -1;
            bool hasEl = false;
            bool hasExistingSt2094 = false;

            while (pos + nalLengthSize <= end)
            {
                int nalLen = ReadBeLength(au, pos, nalLengthSize);
                pos += nalLengthSize;
                if (nalLen <= 0 || pos + nalLen > end)
                {
                    // Malformed framing — return untouched original bytes safely
                    return SliceCopy(au, offset, length);
                }
                int nalType = (au[pos] >> 1) & 0x3F;
                if (nalType == DvRpuParser.NalTypeDvRpu) rpuIdx = nals.Count;
                else if (nalType == DvRpuParser.NalTypeDvEl) hasEl = true;
                else if (nalType == Hdr10PlusConverter.NalTypePrefixSei &&
                         Hdr10PlusConverter.IsSt2094_40PrefixSei(au, pos, nalLen))
                {
                    hasExistingSt2094 = true;
                }
                nals.Add((pos, nalLen, nalType));
                pos += nalLen;
            }

            if (rpuIdx < 0 && !(hasEl && _opts.StripProfile7ElNal))
            {
                // Zero-change fast path
                return SliceCopy(au, offset, length);
            }

            byte[]? injectedSei = null;
            bool isProfile5 = false;

            if (rpuIdx >= 0)
            {
                var rpuNal = nals[rpuIdx];
                var rpu = DvRpuParser.ParseNal(au, rpuNal.Start, rpuNal.Len, _opts.StrictRpuCrc);
                if (rpu != null)
                {
                    LastParsedRpu = rpu;
                    stats.FramesWithRpu++;
                    if (!rpu.CrcValid) stats.RpuCrcErrors++;

                    var prof = rpu.ClassifyProfile(hasEl);
                    if (prof != DvProfileKind.None) stats.DetectedProfile = prof;

                    if (prof == DvProfileKind.Profile5IptPqc2)
                    {
                        stats.Profile5FramesSeen++;
                        isProfile5 = true;
                        if (_opts.EnableProfile5VuiPatch)
                        {
                            _cachedP5MdcvSei ??= HevcSpsVuiPatcher.BuildStaticHdr10MdcvCllSeiNal(1000, 1000, 400);
                        }
                    }
                    else
                    {
                        injectedSei = GetOrBuildSei(rpu, stats);
                    }
                }
            }

            // Profile 5 passthrough when Module TOP 2 VUI patch is NOT opted in
            if (isProfile5 && !_opts.EnableProfile5VuiPatch)
                return SliceCopy(au, offset, length);

            // Assemble output AU in exact length-prefixed framing
            int estSize = length + (injectedSei != null ? injectedSei.Length + nalLengthSize : 64);
            using var ms = new MemoryStream(estSize);
            bool seiInserted = false;
            bool p5SeiInserted = false;

            for (int i = 0; i < nals.Count; i++)
            {
                var n = nals[i];
                if (n.Type == DvRpuParser.NalTypeDvRpu && _opts.StripDvRpuNal)
                    continue;
                if (n.Type == DvRpuParser.NalTypeDvEl && _opts.StripProfile7ElNal)
                {
                    stats.ElNalsStripped++;
                    continue;
                }
                if (injectedSei != null && hasExistingSt2094 && _opts.ReplaceExistingHdr10Plus &&
                    n.Type == Hdr10PlusConverter.NalTypePrefixSei &&
                    Hdr10PlusConverter.IsSt2094_40PrefixSei(au, n.Start, n.Len))
                {
                    continue;
                }

                // Module TOP 2: patch in-band SPS VUI (2/2/2 -> 9/16/9 full-range) for Profile 5 streams!
                if (isProfile5 && _opts.EnableProfile5VuiPatch && n.Type == HevcSpsVuiPatcher.NalTypeSps)
                {
                    byte[] patchedSps = HevcSpsVuiPatcher.PatchSpsNal(au, n.Start, n.Len, out _);
                    WriteBeLength(ms, patchedSps.Length, nalLengthSize);
                    ms.Write(patchedSps, 0, patchedSps.Length);
                    continue;
                }

                // Module TOP 2: inject static HDR10 MDCV+CLL PREFIX_SEI on Profile 5 IDR/CRA frames so avocd enters HDR10 PQ mode
                if (isProfile5 && _opts.EnableProfile5VuiPatch && !p5SeiInserted && _cachedP5MdcvSei != null &&
                    (n.Type == 19 || n.Type == 20 || n.Type == 21))
                {
                    WriteBeLength(ms, _cachedP5MdcvSei.Length, nalLengthSize);
                    ms.Write(_cachedP5MdcvSei, 0, _cachedP5MdcvSei.Length);
                    p5SeiInserted = true;
                }

                // Insert generated ST 2094-40 PREFIX_SEI immediately before the first VCL slice NAL (type < 32)
                if (!seiInserted && injectedSei != null && n.Type < 32)
                {
                    WriteBeLength(ms, injectedSei.Length, nalLengthSize);
                    ms.Write(injectedSei, 0, injectedSei.Length);
                    seiInserted = true;
                    stats.FramesInjectedHdr10Plus++;
                }

                WriteBeLength(ms, n.Len, nalLengthSize);
                ms.Write(au, n.Start, n.Len);
            }

            if (!seiInserted && injectedSei != null)
            {
                WriteBeLength(ms, injectedSei.Length, nalLengthSize);
                ms.Write(injectedSei, 0, injectedSei.Length);
                stats.FramesInjectedHdr10Plus++;
            }

            return ms.ToArray();
        }

        public byte[] TransformAnnexBAu(byte[] au, int offset, int length, DvStreamStats stats)
        {
            stats.FramesProcessed++;
            var nals = SplitAnnexBNals(au, offset, length);
            if (nals.Count == 0) return SliceCopy(au, offset, length);

            int rpuIdx = -1;
            bool hasEl = false;
            for (int i = 0; i < nals.Count; i++)
            {
                if (nals[i].Type == DvRpuParser.NalTypeDvRpu) rpuIdx = i;
                else if (nals[i].Type == DvRpuParser.NalTypeDvEl) hasEl = true;
            }

            if (rpuIdx < 0 && !(hasEl && _opts.StripProfile7ElNal))
                return SliceCopy(au, offset, length);

            byte[]? injectedSei = null;
            if (rpuIdx >= 0)
            {
                var rpuNal = nals[rpuIdx];
                var rpu = DvRpuParser.ParseNal(au, rpuNal.Start, rpuNal.Len, _opts.StrictRpuCrc);
                if (rpu != null)
                {
                    stats.FramesWithRpu++;
                    if (!rpu.CrcValid) stats.RpuCrcErrors++;
                    var prof = rpu.ClassifyProfile(hasEl);
                    if (prof != DvProfileKind.None) stats.DetectedProfile = prof;
                    if (prof == DvProfileKind.Profile5IptPqc2)
                    {
                        stats.Profile5FramesSeen++;
                        return SliceCopy(au, offset, length);
                    }
                    injectedSei = GetOrBuildSei(rpu, stats);
                }
            }

            using var ms = new MemoryStream(length + 80);
            bool seiInserted = false;
            byte[] sc4 = { 0x00, 0x00, 0x00, 0x01 };

            for (int i = 0; i < nals.Count; i++)
            {
                var n = nals[i];
                if (n.Type == DvRpuParser.NalTypeDvRpu && _opts.StripDvRpuNal) continue;
                if (n.Type == DvRpuParser.NalTypeDvEl && _opts.StripProfile7ElNal)
                {
                    stats.ElNalsStripped++;
                    continue;
                }
                if (injectedSei != null && _opts.ReplaceExistingHdr10Plus &&
                    n.Type == Hdr10PlusConverter.NalTypePrefixSei &&
                    Hdr10PlusConverter.IsSt2094_40PrefixSei(au, n.Start, n.Len))
                {
                    continue;
                }

                if (!seiInserted && injectedSei != null && n.Type < 32)
                {
                    ms.Write(sc4, 0, 4);
                    ms.Write(injectedSei, 0, injectedSei.Length);
                    seiInserted = true;
                    stats.FramesInjectedHdr10Plus++;
                }

                ms.Write(sc4, 0, 4);
                ms.Write(au, n.Start, n.Len);
            }

            if (!seiInserted && injectedSei != null)
            {
                ms.Write(sc4, 0, 4);
                ms.Write(injectedSei, 0, injectedSei.Length);
                stats.FramesInjectedHdr10Plus++;
            }

            return ms.ToArray();
        }

        private byte[] GetOrBuildSei(DvRpuMetadata rpu, DvStreamStats stats)
        {
            ulong key = rpu.ComputeSceneKey(_opts.TargetPeakNits, _opts.St2094ApplicationVersion);
            if (_cachedSeiNal != null && key == _lastSceneKey)
            {
                stats.FramesCacheHit++;
                stats.LastSceneMaxNits = _cachedMaxNits;
                stats.LastSceneAvgNits = _cachedAvgNits;
                stats.LastToneMappingActive = _cachedTmActive;
                return _cachedSeiNal;
            }

            var meta = Hdr10PlusConverter.ComputeMetadata(rpu, _opts);
            byte[] sei = Hdr10PlusConverter.BuildPrefixSeiNal(meta, _opts.St2094ApplicationVersion);

            _lastSceneKey = key;
            _cachedSeiNal = sei;
            _cachedMaxNits = meta.SceneMaxNits;
            _cachedAvgNits = meta.SceneAvgNits;
            _cachedTmActive = meta.ToneMappingFlag;

            stats.LastSceneMaxNits = _cachedMaxNits;
            stats.LastSceneAvgNits = _cachedAvgNits;
            stats.LastToneMappingActive = _cachedTmActive;
            return sei;
        }

        internal static List<(int Start, int Len, int Type)> SplitAnnexBNals(byte[] buf, int offset, int length)
        {
            var list = new List<(int, int, int)>(8);
            int end = offset + length;
            int i = offset;
            int nalStart = -1;

            while (i + 2 < end)
            {
                int scLen = 0;
                if (buf[i] == 0 && buf[i + 1] == 0)
                {
                    if (buf[i + 2] == 1) scLen = 3;
                    else if (i + 3 < end && buf[i + 2] == 0 && buf[i + 3] == 1) scLen = 4;
                }

                if (scLen > 0)
                {
                    if (nalStart >= 0 && i > nalStart)
                        list.Add((nalStart, i - nalStart, (buf[nalStart] >> 1) & 0x3F));
                    i += scLen;
                    nalStart = i;
                }
                else
                {
                    i++;
                }
            }

            if (nalStart >= 0 && end > nalStart)
                list.Add((nalStart, end - nalStart, (buf[nalStart] >> 1) & 0x3F));
            return list;
        }

        internal static int ReadBeLength(byte[] buf, int offset, int size)
        {
            int v = 0;
            for (int i = 0; i < size; i++) v = (v << 8) | buf[offset + i];
            return v;
        }

        internal static void WriteBeLength(Stream s, int len, int size)
        {
            for (int i = size - 1; i >= 0; i--)
                s.WriteByte((byte)((len >> (i * 8)) & 0xFF));
        }

        private static byte[] SliceCopy(byte[] src, int offset, int length)
        {
            if (offset == 0 && length == src.Length) return src;
            var copy = new byte[length];
            Buffer.BlockCopy(src, offset, copy, 0, length);
            return copy;
        }
    }
}

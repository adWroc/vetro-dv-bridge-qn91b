using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DvBridge
{
    /// <summary>
    /// Zero-reencode MP4/M4V/MOV -> streaming fMP4 (ISO BMFF) rewriter.
    /// - Locates moov at head or tail via IRangeReadableSource
    /// - Batches mdat reads per GOP fragment (coalescing interleaved video+audio spans -> ~1 HTTP Range/sec, ~5% ARMv7l CPU!)
    /// - Writes mvex/mehd + real mvhd/tkhd/mdhd duration so Samsung AVPlay reports exact movie length
    /// - Rewrites dvh1->hvc1 / dvhe->hev1, strips dvcC/dvvC/dvvE, optionally patches hvcC SPS VUI (2/2/2 -> 9/16/9) for Profile 5
    /// - Transforms HEVC samples via HevcAccessUnitRewriter and preserves all audio tracks bit-exact
    /// </summary>
    internal static class Mp4Remuxer
    {
        private const int MaxCoalesceGapBytes = 256 * 1024;
        private const int MaxCoalesceSpanBytes = 16 * 1024 * 1024;

        internal sealed class Mp4Track
        {
            public uint TrackId;
            public string HandlerType = "";
            public uint Timescale = 1000;
            public ulong Duration;
            public string SampleFourCc = "";
            public byte[] RawStsdEntry = Array.Empty<byte>();
            public byte[] CleanedStsdEntry = Array.Empty<byte>();
            public byte[] CleanedStsdEntryP5Vui = Array.Empty<byte>();
            public int NalLengthSize = 4;
            public ushort Width;
            public ushort Height;
            public bool HasDvBox;
            public int DvProfile = -1;
            public int DvBlCompatId = -1;

            public List<(uint Count, uint Delta)> Stts = new List<(uint, uint)>();
            public List<(uint Count, int Offset)> Ctts = new List<(uint, int)>();
            public List<(uint FirstChunk, uint SamplesPerChunk)> Stsc = new List<(uint, uint)>();
            public uint FixedSampleSize;
            public uint[] SampleSizes = Array.Empty<uint>();
            public ulong[] ChunkOffsets = Array.Empty<ulong>();
            public HashSet<int>? SyncSamples;
        }

        internal sealed class SampleInfo
        {
            public long Offset;
            public uint Size;
            public uint Duration;
            public int CtsOffset;
            public long Dts;
            public bool IsSync;
        }

        private readonly struct ByteSpan
        {
            public readonly long Start;
            public readonly byte[] Data;
            public ByteSpan(long start, byte[] data) { Start = start; Data = data; }
        }

        public static bool IsMp4Magic(byte[] head, int len)
        {
            if (len < 12) return false;
            string box = Encoding.ASCII.GetString(head, 4, 4);
            return box == "ftyp" || box == "moov" || box == "mdat" || box == "free" || box == "wide";
        }

        public static DvProbeResult Probe(IRangeReadableSource source, DvTransformOptions? opts = null)
        {
            opts ??= new DvTransformOptions();
            try
            {
                byte[] moov = LocateAndReadMoov(source);
                var tracks = ParseMoovTracks(moov, out ulong movieDurationMs);
                Mp4Track? vid = SelectHevcTrack(tracks);

                var audioCodecs = new List<string>();
                double durSec = movieDurationMs / 1000.0;
                foreach (var t in tracks)
                {
                    if (t.HandlerType == "soun") audioCodecs.Add($"#{t.TrackId}:{t.SampleFourCc}");
                    if (t.Timescale > 0)
                    {
                        double d = (double)t.Duration / t.Timescale;
                        if (d > durSec) durSec = d;
                    }
                }

                var res = new DvProbeResult
                {
                    Ok = true,
                    Container = "mp4",
                    DurationSec = Math.Round(durSec, 2),
                    SupportsSeek = source.SupportsRange,
                    VideoCodec = vid?.SampleFourCc,
                    VideoWidth = vid?.Width ?? 0,
                    VideoHeight = vid?.Height ?? 0,
                    VideoTrackNumber = (int)(vid?.TrackId ?? 0),
                    NalLengthSize = vid?.NalLengthSize ?? 4,
                    HasDvConfigBox = vid?.HasDvBox ?? false,
                    DvConfigProfile = vid?.DvProfile ?? -1,
                    DvBlCompatId = vid?.DvBlCompatId ?? -1,
                    AudioTracks = audioCodecs.ToArray()
                };

                if (vid != null)
                {
                    var samples = BuildSampleTable(vid);
                    int checkCount = Math.Min(samples.Count, 8);
                    // Batch read first few samples in a single Range call
                    var spans = BatchReadSamples(source, samples, 0, checkCount);
                    for (int i = 0; i < checkCount; i++)
                    {
                        var s = samples[i];
                        if (s.Size == 0 || s.Size > 8 * 1024 * 1024) continue;
                        byte[] buf = SliceFromSpans(spans, s.Offset, (int)s.Size);
                        if (buf.Length < vid.NalLengthSize + 2) continue;

                        int p = 0;
                        bool sawEl = false;
                        DvRpuMetadata? rpu = null;
                        while (p + vid.NalLengthSize <= buf.Length)
                        {
                            int nLen = HevcAccessUnitRewriter.ReadBeLength(buf, p, vid.NalLengthSize);
                            p += vid.NalLengthSize;
                            if (nLen <= 0 || p + nLen > buf.Length) break;
                            int nt = (buf[p] >> 1) & 0x3F;
                            if (nt == DvRpuParser.NalTypeDvEl) sawEl = true;
                            else if (nt == DvRpuParser.NalTypeDvRpu)
                                rpu = DvRpuParser.ParseNal(buf, p, nLen, opts.StrictRpuCrc);
                            p += nLen;
                        }
                        if (sawEl) res.EnhancementLayerFound = true;
                        if (rpu != null)
                        {
                            res.RpuFound = true;
                            res.DetectedDvProfile = MkvRemuxer.FormatProfile(rpu.ClassifyProfile(sawEl));
                            var st = Hdr10PlusConverter.ComputeMetadata(rpu, opts);
                            res.FirstSceneMaxNits = st.SceneMaxNits;
                            res.FirstSceneAvgNits = st.SceneAvgNits;
                            res.TrimCount = rpu.Trims.Count;
                            break;
                        }
                    }
                }

                return res;
            }
            catch (Exception ex)
            {
                return new DvProbeResult { Ok = false, Container = "mp4", Error = ex.Message };
            }
        }

        public static DvRemuxSummary RemuxToFmp4(
            IRangeReadableSource source,
            Stream output,
            DvTransformOptions opts,
            double startSec = 0.0,
            long maxOutputBytes = 0,
            Action<DvProfileKind, DvRpuMetadata?>? onProfileDetected = null)
        {
            var stats = new DvStreamStats();
            long audioSamplesPassed = 0;
            long writtenBytes = 0;

            try
            {
                byte[] moov = LocateAndReadMoov(source);
                var tracks = ParseMoovTracks(moov, out ulong movieDurationMs);
                Mp4Track? vid = SelectHevcTrack(tracks);
                if (vid == null)
                    throw new InvalidDataException("No HEVC (hvc1/hev1/dvh1/dvhe) video track found in MP4.");

                var activeTracks = new List<Mp4Track> { vid };
                foreach (var t in tracks)
                {
                    if (t.HandlerType == "soun" && t.CleanedStsdEntry.Length > 0)
                        activeTracks.Add(t);
                }

                var vidSamples = BuildSampleTable(vid);
                if (vidSamples.Count == 0)
                    throw new InvalidDataException("HEVC track has zero samples.");

                int vidStartIdx = 0;
                if (startSec > 0.01)
                {
                    long targetDts = (long)(startSec * vid.Timescale);
                    for (int i = 0; i < vidSamples.Count; i++)
                    {
                        if (vidSamples[i].IsSync && vidSamples[i].Dts <= targetDts)
                            vidStartIdx = i;
                        else if (vidSamples[i].Dts > targetDts)
                            break;
                    }
                }

                // Compute remaining duration in milliseconds for mvhd + tkhd + mvex/mehd!
                ulong fullDurMs = movieDurationMs;
                if (vid.Timescale > 0 && vid.Duration > 0)
                {
                    ulong vidDurMs = (ulong)Math.Round(vid.Duration * 1000.0 / vid.Timescale);
                    if (vidDurMs > fullDurMs) fullDurMs = vidDurMs;
                }
                if (fullDurMs == 0 && vidSamples.Count > 0 && vid.Timescale > 0)
                {
                    var last = vidSamples[vidSamples.Count - 1];
                    fullDurMs = (ulong)Math.Round((last.Dts + last.Duration) * 1000.0 / vid.Timescale);
                }
                double actualStartSec = (double)vidSamples[vidStartIdx].Dts / Math.Max(1u, vid.Timescale);
                ulong remDurMs = fullDurMs > (ulong)(actualStartSec * 1000.0)
                    ? fullDurMs - (ulong)(actualStartSec * 1000.0)
                    : fullDurMs;

                // Determine if Profile 5 VUI patch should apply to hvcC (from dvcC profile==5 or first frame RPU)
                bool isProfile5 = vid.DvProfile == 5;
                if (!isProfile5 && opts.EnableProfile5VuiPatch)
                {
                    var firstSpan = BatchReadSamples(source, vidSamples, vidStartIdx, 1);
                    byte[] f0 = SliceFromSpans(firstSpan, vidSamples[vidStartIdx].Offset, (int)vidSamples[vidStartIdx].Size);
                    var rpu0 = ExtractFirstRpuFromAu(f0, vid.NalLengthSize, out bool el0);
                    if (rpu0 != null && rpu0.ClassifyProfile(el0) == DvProfileKind.Profile5IptPqc2)
                    {
                        isProfile5 = true;
                        onProfileDetected?.Invoke(DvProfileKind.Profile5IptPqc2, rpu0);
                    }
                }
                else if (isProfile5 && opts.EnableProfile5VuiPatch)
                {
                    onProfileDetected?.Invoke(DvProfileKind.Profile5IptPqc2, null);
                }

                bool patchP5Vui = isProfile5 && opts.EnableProfile5VuiPatch;
                var rewriter = new HevcAccessUnitRewriter(opts);

                void WriteOut(byte[] b)
                {
                    output.Write(b, 0, b.Length);
                    writtenBytes += b.Length;
                }

                // 1. Write ftyp + fragmented moov WITH real duration + mvex/mehd!
                WriteOut(BuildFtyp());
                WriteOut(BuildInitMoov(activeTracks, remDurMs, patchP5Vui));

                // 2. Build aligned audio sample tables
                var audioTables = new List<(Mp4Track Track, List<SampleInfo> Samples, int Cursor)>();
                for (int tIdx = 1; tIdx < activeTracks.Count; tIdx++)
                {
                    var at = activeTracks[tIdx];
                    var aSamps = BuildSampleTable(at);
                    int aStart = 0;
                    if (actualStartSec > 0.0)
                    {
                        long targetAudDts = (long)(actualStartSec * at.Timescale);
                        while (aStart < aSamps.Count && aSamps[aStart].Dts < targetAudDts) aStart++;
                    }
                    audioTables.Add((at, aSamps, aStart));
                }

                // 3. Emit ~1-second GOP moof+mdat fragments with COALESCED GOP-level batch reads!
                uint seqNum = 1;
                int vIdx = vidStartIdx;
                bool profileNotified = isProfile5;

                while (vIdx < vidSamples.Count)
                {
                    if (maxOutputBytes > 0 && writtenBytes >= maxOutputBytes) break;

                    int vBatchStart = vIdx;
                    long batchStartDts = vidSamples[vBatchStart].Dts;
                    long minDurTicks = vid.Timescale; // ~1s GOP
                    vIdx++;
                    while (vIdx < vidSamples.Count)
                    {
                        long elapsed = vidSamples[vIdx].Dts - batchStartDts;
                        if (elapsed >= minDurTicks && vidSamples[vIdx].IsSync) break;
                        if (vIdx - vBatchStart >= 120) break;
                        vIdx++;
                    }

                    double fragEndSec = vIdx < vidSamples.Count
                        ? (double)vidSamples[vIdx].Dts / Math.Max(1u, vid.Timescale)
                        : double.MaxValue;

                    // Pre-calculate aligned audio batch ranges so we coalesce video + audio reads into ONE HTTP Range call!
                    var audioBatches = new List<(int TrackIdx, int Start, int End)>(audioTables.Count);
                    var allBatchSamples = new List<SampleInfo>((vIdx - vBatchStart) + 64);
                    for (int i = vBatchStart; i < vIdx; i++) allBatchSamples.Add(vidSamples[i]);

                    for (int ai = 0; ai < audioTables.Count; ai++)
                    {
                        var (aTrack, aSamps, aCur) = audioTables[ai];
                        if (aCur >= aSamps.Count) continue;
                        long endDts = fragEndSec == double.MaxValue
                            ? long.MaxValue
                            : (long)(fragEndSec * aTrack.Timescale);
                        int aBatchStart = aCur;
                        while (aCur < aSamps.Count && aSamps[aCur].Dts < endDts) aCur++;
                        audioTables[ai] = (aTrack, aSamps, aCur);
                        if (aCur > aBatchStart)
                        {
                            audioBatches.Add((ai, aBatchStart, aCur));
                            for (int j = aBatchStart; j < aCur; j++) allBatchSamples.Add(aSamps[j]);
                        }
                    }

                    // ONE coalesced batch read for the ENTIRE ~1-second GOP (video + all audio tracks)!
                    var spans = BatchReadArbitrarySamples(source, allBatchSamples);

                    // Rewrite video samples in this GOP
                    int vCount = vIdx - vBatchStart;
                    var vPayloads = new List<byte[]>(vCount);
                    var vMetas = new List<(uint Dur, int Cts, bool Sync)>(vCount);
                    for (int i = vBatchStart; i < vIdx; i++)
                    {
                        var s = vidSamples[i];
                        byte[] raw = SliceFromSpans(spans, s.Offset, (int)s.Size);
                        byte[] rw = rewriter.TransformLengthPrefixedAu(raw, 0, raw.Length, vid.NalLengthSize, stats);
                        if (!profileNotified && stats.DetectedProfile != DvProfileKind.None)
                        {
                            profileNotified = true;
                            onProfileDetected?.Invoke(stats.DetectedProfile, rewriter.LastParsedRpu);
                        }
                        vPayloads.Add(rw);
                        vMetas.Add((s.Duration, s.CtsOffset, s.IsSync));
                    }

                    long fragBaseDts = vidSamples[vBatchStart].Dts - vidSamples[vidStartIdx].Dts;
                    WriteOut(BuildTrackFragment(seqNum++, vid.TrackId, (ulong)Math.Max(0, fragBaseDts), vPayloads, vMetas, isVideo: true));

                    // Emit aligned audio fragments directly from already-fetched GOP memory spans (0 extra HTTP calls!)
                    for (int bi = 0; bi < audioBatches.Count; bi++)
                    {
                        var (ai, aStart, aEnd) = audioBatches[bi];
                        var (aTrack, aSamps, _) = audioTables[ai];
                        var aPayloads = new List<byte[]>(aEnd - aStart);
                        var aMetas = new List<(uint Dur, int Cts, bool Sync)>(aEnd - aStart);
                        for (int j = aStart; j < aEnd; j++)
                        {
                            var asamp = aSamps[j];
                            aPayloads.Add(SliceFromSpans(spans, asamp.Offset, (int)asamp.Size));
                            aMetas.Add((asamp.Duration, 0, true));
                            audioSamplesPassed++;
                        }
                        long aBaseDts = aSamps[aStart].Dts - (long)(actualStartSec * aTrack.Timescale);
                        WriteOut(BuildTrackFragment(seqNum++, aTrack.TrackId, (ulong)Math.Max(0, aBaseDts), aPayloads, aMetas, isVideo: false));
                    }
                }

                output.Flush();

                return new DvRemuxSummary
                {
                    Ok = true,
                    Container = "fmp4",
                    DetectedDvProfile = MkvRemuxer.FormatProfile(stats.DetectedProfile),
                    FramesProcessed = stats.FramesProcessed,
                    FramesWithRpu = stats.FramesWithRpu,
                    FramesInjectedHdr10Plus = stats.FramesInjectedHdr10Plus,
                    FramesCacheHit = stats.FramesCacheHit,
                    ElNalsStripped = stats.ElNalsStripped,
                    Profile5FramesSeen = stats.Profile5FramesSeen,
                    RpuCrcErrors = stats.RpuCrcErrors,
                    AudioAndOtherBlocksPassed = audioSamplesPassed,
                    OutputBytes = writtenBytes,
                    TargetPeakNits = opts.TargetPeakNits
                };
            }
            catch (Exception ex)
            {
                return new DvRemuxSummary
                {
                    Ok = false,
                    Container = "fmp4",
                    TargetPeakNits = opts.TargetPeakNits,
                    OutputBytes = writtenBytes,
                    Error = ex.Message
                };
            }
        }

        private static List<ByteSpan> BatchReadSamples(IRangeReadableSource source, List<SampleInfo> samples, int start, int count)
        {
            var sub = new List<SampleInfo>(count);
            for (int i = start; i < start + count && i < samples.Count; i++) sub.Add(samples[i]);
            return BatchReadArbitrarySamples(source, sub);
        }

        /// <summary>
        /// Coalesces sample byte ranges sorted by file offset into minimal contiguous ReadAt() calls
        /// (merges gaps &lt;= 256 KB up to 16 MB span -> ~1 HTTP Range request per 1-second GOP!).
        /// </summary>
        private static List<ByteSpan> BatchReadArbitrarySamples(IRangeReadableSource source, List<SampleInfo> samples)
        {
            var result = new List<ByteSpan>(4);
            if (samples.Count == 0) return result;

            var sorted = new List<(long Start, long End)>(samples.Count);
            for (int i = 0; i < samples.Count; i++)
            {
                if (samples[i].Size > 0)
                    sorted.Add((samples[i].Offset, samples[i].Offset + samples[i].Size));
            }
            if (sorted.Count == 0) return result;
            sorted.Sort((a, b) => a.Start.CompareTo(b.Start));

            long curStart = sorted[0].Start;
            long curEnd = sorted[0].End;
            for (int i = 1; i < sorted.Count; i++)
            {
                long s = sorted[i].Start;
                long e = sorted[i].End;
                long mergedEnd = Math.Max(curEnd, e);
                if (s - curEnd <= MaxCoalesceGapBytes && (mergedEnd - curStart) <= MaxCoalesceSpanBytes)
                {
                    curEnd = mergedEnd;
                }
                else
                {
                    ReadOneSpan(source, curStart, curEnd, result);
                    curStart = s;
                    curEnd = e;
                }
            }
            ReadOneSpan(source, curStart, curEnd, result);
            return result;
        }

        private static void ReadOneSpan(IRangeReadableSource source, long start, long end, List<ByteSpan> spans)
        {
            int len = (int)Math.Max(0, end - start);
            if (len <= 0) return;
            byte[] buf = new byte[len];
            int got = source.ReadAt(start, buf, len);
            if (got < len)
            {
                var sh = new byte[got];
                Buffer.BlockCopy(buf, 0, sh, 0, got);
                buf = sh;
            }
            spans.Add(new ByteSpan(start, buf));
        }

        private static byte[] SliceFromSpans(List<ByteSpan> spans, long offset, int size)
        {
            if (size <= 0) return Array.Empty<byte>();
            for (int i = 0; i < spans.Count; i++)
            {
                var sp = spans[i];
                if (offset >= sp.Start && offset < sp.Start + sp.Data.Length)
                {
                    int rel = (int)(offset - sp.Start);
                    int avail = Math.Min(size, sp.Data.Length - rel);
                    var outBuf = new byte[avail];
                    Buffer.BlockCopy(sp.Data, rel, outBuf, 0, avail);
                    return outBuf;
                }
            }
            return Array.Empty<byte>();
        }

        private static DvRpuMetadata? ExtractFirstRpuFromAu(byte[] au, int nalLengthSize, out bool sawEl)
        {
            sawEl = false;
            int p = 0;
            DvRpuMetadata? found = null;
            while (p + nalLengthSize <= au.Length)
            {
                int l = HevcAccessUnitRewriter.ReadBeLength(au, p, nalLengthSize);
                p += nalLengthSize;
                if (l <= 0 || p + l > au.Length) break;
                int nt = (au[p] >> 1) & 0x3F;
                if (nt == DvRpuParser.NalTypeDvEl) sawEl = true;
                else if (nt == DvRpuParser.NalTypeDvRpu) found = DvRpuParser.ParseNal(au, p, l, false);
                p += l;
            }
            return found;
        }

        private static byte[] LocateAndReadMoov(IRangeReadableSource source)
        {
            long pos = 0;
            byte[] hdr = new byte[16];
            for (int iter = 0; iter < 64; iter++)
            {
                int n = source.ReadAt(pos, hdr, 16);
                if (n < 8) break;
                uint sz32 = ReadU32(hdr, 0);
                string fourCc = Encoding.ASCII.GetString(hdr, 4, 4);
                long boxSize = sz32;
                int hdrLen = 8;
                if (sz32 == 1)
                {
                    if (n < 16) break;
                    boxSize = (long)ReadU64(hdr, 8);
                    hdrLen = 16;
                }
                else if (sz32 == 0)
                {
                    if (source.Length <= pos) break;
                    boxSize = source.Length - pos;
                }
                if (boxSize < hdrLen) break;

                if (fourCc == "moov")
                {
                    int payloadLen = (int)Math.Min(boxSize - hdrLen, 32 * 1024 * 1024);
                    byte[] moov = new byte[payloadLen];
                    int got = source.ReadAt(pos + hdrLen, moov, payloadLen);
                    if (got < payloadLen)
                    {
                        var sh = new byte[got];
                        Buffer.BlockCopy(moov, 0, sh, 0, got);
                        return sh;
                    }
                    return moov;
                }
                pos += boxSize;
                if (source.Length >= 0 && pos >= source.Length) break;
            }
            throw new InvalidDataException("MP4 moov box not found.");
        }

        private static List<Mp4Track> ParseMoovTracks(byte[] moov, out ulong movieDurationMs)
        {
            movieDurationMs = 0;
            var list = new List<Mp4Track>();
            int pos = 0;
            while (TryReadBox(moov, ref pos, moov.Length, out string fourCc, out int pStart, out int pLen))
            {
                if (fourCc == "mvhd" && pLen >= 20)
                {
                    byte ver = moov[pStart];
                    if (ver == 1 && pLen >= 32)
                    {
                        uint ts = ReadU32(moov, pStart + 20);
                        ulong dur = ReadU64(moov, pStart + 24);
                        if (ts > 0 && dur > 0) movieDurationMs = (ulong)Math.Round(dur * 1000.0 / ts);
                    }
                    else
                    {
                        uint ts = ReadU32(moov, pStart + 12);
                        uint dur = ReadU32(moov, pStart + 16);
                        if (ts > 0 && dur > 0) movieDurationMs = (ulong)Math.Round(dur * 1000.0 / ts);
                    }
                }
                else if (fourCc == "trak")
                {
                    var tr = ParseTrak(moov, pStart, pStart + pLen);
                    if (tr != null) list.Add(tr);
                }
            }
            return list;
        }

        private static Mp4Track? ParseTrak(byte[] buf, int start, int end)
        {
            var tr = new Mp4Track();
            int pos = start;
            while (TryReadBox(buf, ref pos, end, out string cc, out int ps, out int pl))
            {
                if (cc == "tkhd" && pl >= 24)
                {
                    byte ver = buf[ps];
                    tr.TrackId = ver == 1 ? ReadU32(buf, ps + 20) : ReadU32(buf, ps + 12);
                }
                else if (cc == "mdia")
                {
                    ParseMdia(buf, ps, ps + pl, tr);
                }
            }
            return tr.TrackId > 0 ? tr : null;
        }

        private static void ParseMdia(byte[] buf, int start, int end, Mp4Track tr)
        {
            int pos = start;
            while (TryReadBox(buf, ref pos, end, out string cc, out int ps, out int pl))
            {
                if (cc == "mdhd" && pl >= 24)
                {
                    byte ver = buf[ps];
                    if (ver == 1 && pl >= 32)
                    {
                        tr.Timescale = ReadU32(buf, ps + 20);
                        tr.Duration = ReadU64(buf, ps + 24);
                    }
                    else
                    {
                        tr.Timescale = ReadU32(buf, ps + 12);
                        tr.Duration = ReadU32(buf, ps + 16);
                    }
                }
                else if (cc == "hdlr" && pl >= 12)
                {
                    tr.HandlerType = Encoding.ASCII.GetString(buf, ps + 8, 4);
                }
                else if (cc == "minf")
                {
                    ParseMinf(buf, ps, ps + pl, tr);
                }
            }
        }

        private static void ParseMinf(byte[] buf, int start, int end, Mp4Track tr)
        {
            int pos = start;
            while (TryReadBox(buf, ref pos, end, out string cc, out int ps, out int pl))
            {
                if (cc == "stbl") ParseStbl(buf, ps, ps + pl, tr);
            }
        }

        private static void ParseStbl(byte[] buf, int start, int end, Mp4Track tr)
        {
            int pos = start;
            while (TryReadBox(buf, ref pos, end, out string cc, out int ps, out int pl))
            {
                if (cc == "stsd" && pl >= 16)
                {
                    int entryPos = ps + 8;
                    if (TryReadBox(buf, ref entryPos, ps + pl, out string sampleCc, out int es, out int el))
                    {
                        tr.SampleFourCc = sampleCc;
                        int entryRawStart = ps + 8;
                        int entryRawLen = entryPos - entryRawStart;
                        tr.RawStsdEntry = new byte[entryRawLen];
                        Buffer.BlockCopy(buf, entryRawStart, tr.RawStsdEntry, 0, entryRawLen);

                        if (tr.HandlerType == "vide" && el >= 78)
                        {
                            tr.Width = ReadU16(buf, es + 24);
                            tr.Height = ReadU16(buf, es + 26);
                            tr.CleanedStsdEntry = CleanVideoStsdEntry(sampleCc, buf, es, el, tr, patchP5Vui: false);
                            tr.CleanedStsdEntryP5Vui = CleanVideoStsdEntry(sampleCc, buf, es, el, tr, patchP5Vui: true);
                        }
                        else
                        {
                            tr.CleanedStsdEntry = tr.RawStsdEntry;
                            tr.CleanedStsdEntryP5Vui = tr.RawStsdEntry;
                        }
                    }
                }
                else if (cc == "stts" && pl >= 8)
                {
                    uint count = ReadU32(buf, ps + 4);
                    for (int i = 0; i < count && ps + 8 + i * 8 + 8 <= ps + pl; i++)
                        tr.Stts.Add((ReadU32(buf, ps + 8 + i * 8), ReadU32(buf, ps + 12 + i * 8)));
                }
                else if (cc == "ctts" && pl >= 8)
                {
                    uint count = ReadU32(buf, ps + 4);
                    for (int i = 0; i < count && ps + 8 + i * 8 + 8 <= ps + pl; i++)
                        tr.Ctts.Add((ReadU32(buf, ps + 8 + i * 8), unchecked((int)ReadU32(buf, ps + 12 + i * 8))));
                }
                else if (cc == "stsc" && pl >= 8)
                {
                    uint count = ReadU32(buf, ps + 4);
                    for (int i = 0; i < count && ps + 8 + i * 12 + 12 <= ps + pl; i++)
                        tr.Stsc.Add((ReadU32(buf, ps + 8 + i * 12), ReadU32(buf, ps + 12 + i * 12)));
                }
                else if (cc == "stsz" && pl >= 12)
                {
                    tr.FixedSampleSize = ReadU32(buf, ps + 4);
                    uint count = ReadU32(buf, ps + 8);
                    tr.SampleSizes = new uint[count];
                    if (tr.FixedSampleSize == 0)
                    {
                        for (int i = 0; i < count && ps + 12 + i * 4 + 4 <= ps + pl; i++)
                            tr.SampleSizes[i] = ReadU32(buf, ps + 12 + i * 4);
                    }
                    else
                    {
                        for (int i = 0; i < count; i++) tr.SampleSizes[i] = tr.FixedSampleSize;
                    }
                }
                else if (cc == "stco" && pl >= 8)
                {
                    uint count = ReadU32(buf, ps + 4);
                    tr.ChunkOffsets = new ulong[count];
                    for (int i = 0; i < count && ps + 8 + i * 4 + 4 <= ps + pl; i++)
                        tr.ChunkOffsets[i] = ReadU32(buf, ps + 8 + i * 4);
                }
                else if (cc == "co64" && pl >= 8)
                {
                    uint count = ReadU32(buf, ps + 4);
                    tr.ChunkOffsets = new ulong[count];
                    for (int i = 0; i < count && ps + 8 + i * 8 + 8 <= ps + pl; i++)
                        tr.ChunkOffsets[i] = ReadU64(buf, ps + 8 + i * 8);
                }
                else if (cc == "stss" && pl >= 8)
                {
                    uint count = ReadU32(buf, ps + 4);
                    tr.SyncSamples = new HashSet<int>();
                    for (int i = 0; i < count && ps + 8 + i * 4 + 4 <= ps + pl; i++)
                        tr.SyncSamples.Add((int)ReadU32(buf, ps + 8 + i * 4) - 1);
                }
            }
        }

        private static byte[] CleanVideoStsdEntry(string sampleCc, byte[] buf, int payloadStart, int payloadLen, Mp4Track tr, bool patchP5Vui)
        {
            string outCc = sampleCc switch
            {
                "dvh1" => "hvc1",
                "dvhe" => "hev1",
                _ => sampleCc
            };

            const int visualFixedLen = 78;
            using var body = new MemoryStream(payloadLen + 32);
            body.Write(buf, payloadStart, Math.Min(visualFixedLen, payloadLen));

            int pos = payloadStart + visualFixedLen;
            int end = payloadStart + payloadLen;
            bool sawColr = false;
            while (TryReadBox(buf, ref pos, end, out string childCc, out int cs, out int cl))
            {
                if (childCc == "dvcC" || childCc == "dvvC" || childCc == "dvvE")
                {
                    tr.HasDvBox = true;
                    if (cl >= 5)
                    {
                        tr.DvProfile = (buf[cs + 2] >> 1) & 0x7F;
                        tr.DvBlCompatId = (buf[cs + 4] >> 4) & 0x0F;
                    }
                    continue;
                }
                if (childCc == "hvcC" && cl >= 22)
                {
                    tr.NalLengthSize = (buf[cs + 21] & 0x03) + 1;
                    if (patchP5Vui)
                    {
                        byte[] rawHvcC = new byte[cl];
                        Buffer.BlockCopy(buf, cs, rawHvcC, 0, cl);
                        byte[] patched = HevcSpsVuiPatcher.PatchHvcC(rawHvcC, out _);
                        WriteBox(body, "hvcC", patched);
                        continue;
                    }
                }
                if (childCc == "colr" && patchP5Vui)
                {
                    // Replace unspecified/P5 colr with nclx BT.2020 (9) / PQ (16) / BT.2020nc (9) full-range!
                    WriteNclxColrBox(body);
                    sawColr = true;
                    continue;
                }
                WriteBox(body, childCc, buf, cs, cl);
            }
            if (patchP5Vui && !sawColr)
                WriteNclxColrBox(body);

            return WrapBox(outCc, body.ToArray());
        }

        private static void WriteNclxColrBox(Stream s)
        {
            using var colr = new MemoryStream(12);
            WriteAscii(colr, "nclx");
            WriteU16(colr, 9);  // colour_primaries = BT.2020
            WriteU16(colr, 16); // transfer_characteristics = ST.2084 PQ
            WriteU16(colr, 9);  // matrix_coeffs = BT.2020 NCL
            colr.WriteByte(0x80); // full_range_flag = 1
            WriteBox(s, "colr", colr.ToArray());
        }

        private static Mp4Track? SelectHevcTrack(List<Mp4Track> tracks)
        {
            foreach (var t in tracks)
            {
                if (t.HandlerType == "vide" &&
                    (t.SampleFourCc == "hvc1" || t.SampleFourCc == "hev1" || t.SampleFourCc == "dvh1" || t.SampleFourCc == "dvhe"))
                    return t;
            }
            return null;
        }

        private static List<SampleInfo> BuildSampleTable(Mp4Track tr)
        {
            int count = tr.SampleSizes.Length;
            var list = new List<SampleInfo>(count);
            if (count == 0 || tr.ChunkOffsets.Length == 0 || tr.Stsc.Count == 0) return list;

            uint[] durs = new uint[count];
            int idx = 0;
            foreach (var (c, d) in tr.Stts)
                for (uint i = 0; i < c && idx < count; i++) durs[idx++] = d;

            int[] cts = new int[count];
            idx = 0;
            foreach (var (c, o) in tr.Ctts)
                for (uint i = 0; i < c && idx < count; i++) cts[idx++] = o;

            int sIdx = 0;
            long dts = 0;
            int chunkCount = tr.ChunkOffsets.Length;
            for (int cIdx = 0; cIdx < chunkCount && sIdx < count; cIdx++)
            {
                uint oneBasedChunk = (uint)(cIdx + 1);
                uint spc = tr.Stsc[0].SamplesPerChunk;
                for (int k = tr.Stsc.Count - 1; k >= 0; k--)
                {
                    if (tr.Stsc[k].FirstChunk <= oneBasedChunk) { spc = tr.Stsc[k].SamplesPerChunk; break; }
                }

                long off = (long)tr.ChunkOffsets[cIdx];
                for (uint s = 0; s < spc && sIdx < count; s++)
                {
                    uint sz = tr.SampleSizes[sIdx];
                    uint dur = durs[sIdx];
                    list.Add(new SampleInfo
                    {
                        Offset = off,
                        Size = sz,
                        Duration = dur,
                        CtsOffset = cts[sIdx],
                        Dts = dts,
                        IsSync = tr.SyncSamples == null || tr.SyncSamples.Contains(sIdx)
                    });
                    off += sz;
                    dts += dur;
                    sIdx++;
                }
            }
            return list;
        }

        private static byte[] BuildFtyp()
        {
            using var ms = new MemoryStream(32);
            WriteAscii(ms, "isom");
            WriteU32(ms, 0x00000200);
            WriteAscii(ms, "isom");
            WriteAscii(ms, "iso6");
            WriteAscii(ms, "mp41");
            return WrapBox("ftyp", ms.ToArray());
        }

        private static byte[] BuildInitMoov(List<Mp4Track> tracks, ulong totalDurationMs, bool patchP5Vui)
        {
            using var moov = new MemoryStream(1024);

            // mvhd (version 1, 64-bit duration in timescale=1000 so AVPlay sees full movie duration!)
            using (var mvhd = new MemoryStream(112))
            {
                WriteU32(mvhd, 0x01000000); // version=1, flags=0
                WriteU64(mvhd, 0);          // creation_time
                WriteU64(mvhd, 0);          // modification_time
                WriteU32(mvhd, 1000);       // timescale (ms)
                WriteU64(mvhd, totalDurationMs); // full duration!
                WriteU32(mvhd, 0x00010000); // rate 1.0
                WriteU16(mvhd, 0x0100);     // volume 1.0
                mvhd.Write(new byte[10], 0, 10);
                WriteU32(mvhd, 0x00010000); WriteU32(mvhd, 0); WriteU32(mvhd, 0);
                WriteU32(mvhd, 0); WriteU32(mvhd, 0x00010000); WriteU32(mvhd, 0);
                WriteU32(mvhd, 0); WriteU32(mvhd, 0); WriteU32(mvhd, 0x40000000);
                mvhd.Write(new byte[24], 0, 24);
                uint maxId = 0;
                foreach (var t in tracks) if (t.TrackId > maxId) maxId = t.TrackId;
                WriteU32(mvhd, maxId + 1);
                WriteBox(moov, "mvhd", mvhd.ToArray());
            }

            foreach (var t in tracks)
                WriteBox(moov, "trak", BuildEmptyTrak(t, totalDurationMs, patchP5Vui));

            // mvex with mehd (MovieExtendsHeaderBox, ISO 14496-12 §8.8.2) + trex per track!
            using (var mvex = new MemoryStream(24 + tracks.Count * 32))
            {
                if (totalDurationMs > 0)
                {
                    using var mehd = new MemoryStream(12);
                    WriteU32(mehd, 0x01000000); // version=1 (64-bit fragment_duration)
                    WriteU64(mehd, totalDurationMs);
                    WriteBox(mvex, "mehd", mehd.ToArray());
                }
                foreach (var t in tracks)
                {
                    using var trex = new MemoryStream(24);
                    WriteU32(trex, 0);
                    WriteU32(trex, t.TrackId);
                    WriteU32(trex, 1);
                    WriteU32(trex, 0);
                    WriteU32(trex, 0);
                    WriteU32(trex, 0);
                    WriteBox(mvex, "trex", trex.ToArray());
                }
                WriteBox(moov, "mvex", mvex.ToArray());
            }

            return WrapBox("moov", moov.ToArray());
        }

        private static byte[] BuildEmptyTrak(Mp4Track t, ulong movieDurationMs, bool patchP5Vui)
        {
            using var trak = new MemoryStream(512);
            bool isVid = t.HandlerType == "vide";

            // tkhd (version 1, 64-bit duration in mvhd timescale=1000)
            using (var tkhd = new MemoryStream(96))
            {
                WriteU32(tkhd, 0x01000003); // version=1, enabled | in_movie
                WriteU64(tkhd, 0); WriteU64(tkhd, 0);
                WriteU32(tkhd, t.TrackId);
                WriteU32(tkhd, 0);
                WriteU64(tkhd, movieDurationMs);
                tkhd.Write(new byte[8], 0, 8);
                WriteU16(tkhd, 0); WriteU16(tkhd, 0);
                WriteU16(tkhd, isVid ? (ushort)0 : (ushort)0x0100);
                WriteU16(tkhd, 0);
                WriteU32(tkhd, 0x00010000); WriteU32(tkhd, 0); WriteU32(tkhd, 0);
                WriteU32(tkhd, 0); WriteU32(tkhd, 0x00010000); WriteU32(tkhd, 0);
                WriteU32(tkhd, 0); WriteU32(tkhd, 0); WriteU32(tkhd, 0x40000000);
                WriteU32(tkhd, (uint)t.Width << 16);
                WriteU32(tkhd, (uint)t.Height << 16);
                WriteBox(trak, "tkhd", tkhd.ToArray());
            }

            using (var mdia = new MemoryStream(400))
            {
                uint ts = t.Timescale > 0 ? t.Timescale : 90000;
                ulong trackDur = t.Duration > 0 ? t.Duration : (ulong)Math.Round(movieDurationMs * (ts / 1000.0));
                using (var mdhd = new MemoryStream(36))
                {
                    WriteU32(mdhd, 0x01000000); // version=1
                    WriteU64(mdhd, 0); WriteU64(mdhd, 0);
                    WriteU32(mdhd, ts);
                    WriteU64(mdhd, trackDur);
                    WriteU16(mdhd, 0x55C4);
                    WriteU16(mdhd, 0);
                    WriteBox(mdia, "mdhd", mdhd.ToArray());
                }
                using (var hdlr = new MemoryStream(32))
                {
                    WriteU32(hdlr, 0); WriteU32(hdlr, 0);
                    WriteAscii(hdlr, isVid ? "vide" : "soun");
                    hdlr.Write(new byte[12], 0, 12);
                    WriteAscii(hdlr, isVid ? "VideoHandler\0" : "SoundHandler\0");
                    WriteBox(mdia, "hdlr", hdlr.ToArray());
                }
                using (var minf = new MemoryStream(300))
                {
                    if (isVid) WriteBox(minf, "vmhd", new byte[] { 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0 });
                    else WriteBox(minf, "smhd", new byte[] { 0, 0, 0, 0, 0, 0, 0, 0 });

                    using (var dref = new MemoryStream(20))
                    {
                        WriteU32(dref, 0); WriteU32(dref, 1);
                        WriteBox(dref, "url ", new byte[] { 0, 0, 0, 1 });
                        WriteBox(minf, "dinf", WrapBox("dref", dref.ToArray()));
                    }

                    byte[] stsdEntry = (isVid && patchP5Vui && t.CleanedStsdEntryP5Vui.Length > 0)
                        ? t.CleanedStsdEntryP5Vui
                        : t.CleanedStsdEntry;

                    using (var stbl = new MemoryStream(256))
                    {
                        using (var stsd = new MemoryStream(stsdEntry.Length + 8))
                        {
                            WriteU32(stsd, 0); WriteU32(stsd, 1);
                            stsd.Write(stsdEntry, 0, stsdEntry.Length);
                            WriteBox(stbl, "stsd", stsd.ToArray());
                        }
                        WriteBox(stbl, "stts", new byte[8]);
                        WriteBox(stbl, "stsc", new byte[8]);
                        WriteBox(stbl, "stsz", new byte[12]);
                        WriteBox(stbl, "stco", new byte[8]);
                        WriteBox(minf, "stbl", stbl.ToArray());
                    }
                    WriteBox(mdia, "minf", minf.ToArray());
                }
                WriteBox(trak, "mdia", mdia.ToArray());
            }
            return trak.ToArray();
        }

        private static byte[] BuildTrackFragment(
            uint seqNumber, uint trackId, ulong baseDecodeTime,
            List<byte[]> payloads, List<(uint Dur, int Cts, bool Sync)> metas, bool isVideo)
        {
            int count = payloads.Count;
            int mdatPayloadBytes = 0;
            for (int i = 0; i < count; i++) mdatPayloadBytes += payloads[i].Length;

            byte[] BuildMoof(int dataOffset)
            {
                using var moof = new MemoryStream(64 + count * 16);
                using (var mfhd = new MemoryStream(8))
                {
                    WriteU32(mfhd, 0);
                    WriteU32(mfhd, seqNumber);
                    WriteBox(moof, "mfhd", mfhd.ToArray());
                }
                using (var traf = new MemoryStream(48 + count * 16))
                {
                    using (var tfhd = new MemoryStream(12))
                    {
                        WriteU32(tfhd, 0x00020000);
                        WriteU32(tfhd, trackId);
                        WriteBox(traf, "tfhd", tfhd.ToArray());
                    }
                    using (var tfdt = new MemoryStream(12))
                    {
                        WriteU32(tfdt, 0x01000000);
                        WriteU64(tfdt, baseDecodeTime);
                        WriteBox(traf, "tfdt", tfdt.ToArray());
                    }
                    using (var trun = new MemoryStream(16 + count * 16))
                    {
                        uint flags = isVideo ? 0x01000F01u : 0x00000301u;
                        WriteU32(trun, flags);
                        WriteU32(trun, (uint)count);
                        WriteU32(trun, unchecked((uint)dataOffset));
                        for (int i = 0; i < count; i++)
                        {
                            WriteU32(trun, metas[i].Dur);
                            WriteU32(trun, (uint)payloads[i].Length);
                            if (isVideo)
                            {
                                uint sFlags = metas[i].Sync ? 0x02000000u : 0x01010000u;
                                WriteU32(trun, sFlags);
                                WriteU32(trun, unchecked((uint)metas[i].Cts));
                            }
                        }
                        WriteBox(traf, "trun", trun.ToArray());
                    }
                    WriteBox(moof, "traf", traf.ToArray());
                }
                return WrapBox("moof", moof.ToArray());
            }

            byte[] probeMoof = BuildMoof(0);
            byte[] finalMoof = BuildMoof(probeMoof.Length + 8);

            var outBuf = new byte[finalMoof.Length + 8 + mdatPayloadBytes];
            Buffer.BlockCopy(finalMoof, 0, outBuf, 0, finalMoof.Length);
            int p = finalMoof.Length;
            uint mdatSz = (uint)(8 + mdatPayloadBytes);
            outBuf[p] = (byte)(mdatSz >> 24);
            outBuf[p + 1] = (byte)(mdatSz >> 16);
            outBuf[p + 2] = (byte)(mdatSz >> 8);
            outBuf[p + 3] = (byte)(mdatSz & 0xFF);
            outBuf[p + 4] = (byte)'m'; outBuf[p + 5] = (byte)'d'; outBuf[p + 6] = (byte)'a'; outBuf[p + 7] = (byte)'t';
            p += 8;
            for (int i = 0; i < count; i++)
            {
                Buffer.BlockCopy(payloads[i], 0, outBuf, p, payloads[i].Length);
                p += payloads[i].Length;
            }
            return outBuf;
        }

        private static bool TryReadBox(byte[] buf, ref int pos, int end, out string fourCc, out int payloadStart, out int payloadLen)
        {
            fourCc = ""; payloadStart = 0; payloadLen = 0;
            if (pos + 8 > end) return false;
            uint sz32 = ReadU32(buf, pos);
            fourCc = Encoding.ASCII.GetString(buf, pos + 4, 4);
            long sz = sz32;
            int hdr = 8;
            if (sz32 == 1)
            {
                if (pos + 16 > end) return false;
                sz = (long)ReadU64(buf, pos + 8);
                hdr = 16;
            }
            else if (sz32 == 0)
            {
                sz = end - pos;
            }
            if (sz < hdr || pos + sz > end) return false;
            payloadStart = pos + hdr;
            payloadLen = (int)(sz - hdr);
            pos += (int)sz;
            return true;
        }

        private static ushort ReadU16(byte[] b, int o) => (ushort)((b[o] << 8) | b[o + 1]);
        private static uint ReadU32(byte[] b, int o) => ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
        private static ulong ReadU64(byte[] b, int o) => ((ulong)ReadU32(b, o) << 32) | ReadU32(b, o + 4);

        private static void WriteU16(Stream s, ushort v) { s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)(v & 0xFF)); }
        private static void WriteU32(Stream s, uint v) { s.WriteByte((byte)(v >> 24)); s.WriteByte((byte)(v >> 16)); s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)(v & 0xFF)); }
        private static void WriteU64(Stream s, ulong v) { WriteU32(s, (uint)(v >> 32)); WriteU32(s, (uint)(v & 0xFFFFFFFF)); }
        private static void WriteAscii(Stream s, string str) { byte[] b = Encoding.ASCII.GetBytes(str); s.Write(b, 0, b.Length); }

        private static void WriteBox(Stream s, string fourCc, byte[] payload) => WriteBox(s, fourCc, payload, 0, payload.Length);
        private static void WriteBox(Stream s, string fourCc, byte[] payload, int off, int len)
        {
            WriteU32(s, (uint)(8 + len));
            WriteAscii(s, fourCc);
            if (len > 0) s.Write(payload, off, len);
        }
        private static byte[] WrapBox(string fourCc, byte[] payload)
        {
            using var ms = new MemoryStream(8 + payload.Length);
            WriteBox(ms, fourCc, payload);
            return ms.ToArray();
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DvBridge
{
    internal sealed class DvProbeResult
    {
        public bool Ok { get; set; }
        public string Container { get; set; } = "unknown";
        public double DurationSec { get; set; }
        public bool SupportsSeek { get; set; }
        public string? VideoCodec { get; set; }
        public int VideoWidth { get; set; }
        public int VideoHeight { get; set; }
        public int VideoTrackNumber { get; set; }
        public int NalLengthSize { get; set; } = 4;
        public bool HasDvConfigBox { get; set; }
        public int DvConfigProfile { get; set; } = -1;
        public int DvBlCompatId { get; set; } = -1;
        public string DetectedDvProfile { get; set; } = "none";
        public bool RpuFound { get; set; }
        public bool EnhancementLayerFound { get; set; }
        public int FirstSceneMaxNits { get; set; }
        public int FirstSceneAvgNits { get; set; }
        public int TrimCount { get; set; }
        public string[] AudioTracks { get; set; } = Array.Empty<string>();
        public string? Error { get; set; }
    }

    internal sealed class DvRemuxSummary
    {
        public bool Ok { get; set; }
        public string Container { get; set; } = "";
        public string DetectedDvProfile { get; set; } = "none";
        public long FramesProcessed { get; set; }
        public long FramesWithRpu { get; set; }
        public long FramesInjectedHdr10Plus { get; set; }
        public long FramesCacheHit { get; set; }
        public long ElNalsStripped { get; set; }
        public long Profile5FramesSeen { get; set; }
        public long RpuCrcErrors { get; set; }
        public long AudioAndOtherBlocksPassed { get; set; }
        public long OutputBytes { get; set; }
        public int TargetPeakNits { get; set; }
        public string? Error { get; set; }
    }

    /// <summary>
    /// Zero-reencode streaming Matroska (MKV/WebM) EBML rewriter.
    /// Preserves all audio (TrueHD/DTS-HD MA/E-AC-3/Opus/AAC) and subtitle tracks bit-exact,
    /// strips Dolby Vision BlockAdditionMapping (dvcC/dvvC) from the HEVC TrackEntry,
    /// rewrites HEVC video blocks via HevcAccessUnitRewriter (UNSPEC62/63 -> ST 2094-40 PREFIX_SEI),
    /// and supports O(1) keyframe seeking via Cues (?start=sec).
    /// </summary>
    internal static class MkvRemuxer
    {
        // EBML element IDs (raw VINT-encoded IDs)
        private const ulong IdEbml = 0x1A45DFA3;
        private const ulong IdSegment = 0x18538067;
        private const ulong IdSeekHead = 0x114D9B74;
        private const ulong IdSeek = 0x4DBB;
        private const ulong IdSeekId = 0x53AB;
        private const ulong IdSeekPosition = 0x53AC;
        private const ulong IdInfo = 0x1549A966;
        private const ulong IdTimestampScale = 0x2AD7B1;
        private const ulong IdDuration = 0x4489;
        private const ulong IdTracks = 0x1654AE6B;
        private const ulong IdTrackEntry = 0xAE;
        private const ulong IdTrackNumber = 0xD7;
        private const ulong IdTrackType = 0x83;
        private const ulong IdCodecId = 0x86;
        private const ulong IdCodecPrivate = 0x63A2;
        private const ulong IdVideo = 0xE0;
        private const ulong IdColour = 0x55B0;
        private const ulong IdColourMatrix = 0x55B1;
        private const ulong IdColourRange = 0x55B9;
        private const ulong IdColourTransfer = 0x55BA;
        private const ulong IdColourPrimaries = 0x55BB;
        private const ulong IdPixelWidth = 0xB0;
        private const ulong IdPixelHeight = 0xBA;
        private const ulong IdBlockAdditionMapping = 0x41E4;
        private const ulong IdBlockAddIdType = 0x41E7;
        private const ulong IdBlockAddIdExtraData = 0x41ED;
        private const ulong IdCluster = 0x1F43B675;
        private const ulong IdClusterTimestamp = 0xE7;
        private const ulong IdClusterPosition = 0xA7;
        private const ulong IdClusterPrevSize = 0xAB;
        private const ulong IdSimpleBlock = 0xA3;
        private const ulong IdBlockGroup = 0xA0;
        private const ulong IdBlock = 0xA1;
        private const ulong IdBlockAdditions = 0x75A1;
        private const ulong IdCues = 0x1C53BB6B;
        private const ulong IdCuePoint = 0xBB;
        private const ulong IdCueTime = 0xB3;
        private const ulong IdCueTrackPositions = 0xB7;
        private const ulong IdCueTrack = 0xF7;
        private const ulong IdCueClusterPosition = 0xF1;
        private const ulong IdVoid = 0xEC;

        private const ulong BlockAddTypeDvcC = 0x64766343; // 'dvcC'
        private const ulong BlockAddTypeDvvC = 0x64767643; // 'dvvC'
        private const ulong BlockAddTypeDvvE = 0x64767645; // 'dvvE'

        internal sealed class MkvHeaderInfo
        {
            public byte[] EbmlElement = Array.Empty<byte>();
            public long SegmentDataStart;
            public long SegmentDataEnd; // -1 if unknown
            public byte[]? InfoElement;
            public byte[]? TracksElementRaw;
            public byte[]? TracksElementClean;
            public byte[]? TracksElementP5Vui;
            public ulong TimestampScaleNs = 1_000_000;
            public double DurationSec;
            public int HevcTrackNumber = -1;
            public int NalLengthSize = 4;
            public int VideoWidth;
            public int VideoHeight;
            public bool HasDvConfig;
            public int DvProfile = -1;
            public int DvBlCompatId = -1;
            public List<string> AudioCodecs = new List<string>();
            public long FirstClusterOffset = -1;
            public long CuesOffset = -1; // absolute file offset
            public List<(long TimeMs, long AbsClusterOffset)> CuePoints = new List<(long, long)>();
        }

        public static bool IsMkvMagic(byte[] head, int len)
        {
            return len >= 4 && head[0] == 0x1A && head[1] == 0x45 && head[2] == 0xDF && head[3] == 0xA3;
        }

        public static DvProbeResult Probe(IRangeReadableSource source, DvTransformOptions? opts = null)
        {
            opts ??= new DvTransformOptions();
            try
            {
                var hdr = ParseHeader(source);
                var result = new DvProbeResult
                {
                    Ok = true,
                    Container = "mkv",
                    DurationSec = Math.Round(hdr.DurationSec, 2),
                    SupportsSeek = source.SupportsRange && (hdr.CuePoints.Count > 0 || hdr.FirstClusterOffset >= 0),
                    VideoCodec = hdr.HevcTrackNumber > 0 ? "V_MPEGH/ISO/HEVC" : null,
                    VideoWidth = hdr.VideoWidth,
                    VideoHeight = hdr.VideoHeight,
                    VideoTrackNumber = hdr.HevcTrackNumber,
                    NalLengthSize = hdr.NalLengthSize,
                    HasDvConfigBox = hdr.HasDvConfig,
                    DvConfigProfile = hdr.DvProfile,
                    DvBlCompatId = hdr.DvBlCompatId,
                    AudioTracks = hdr.AudioCodecs.ToArray()
                };

                if (hdr.HevcTrackNumber > 0 && hdr.FirstClusterOffset >= 0)
                {
                    InspectFirstVideoFrames(source, hdr, result, opts);
                }

                return result;
            }
            catch (Exception ex)
            {
                return new DvProbeResult { Ok = false, Container = "mkv", Error = ex.Message };
            }
        }

        public static DvRemuxSummary Remux(
            IRangeReadableSource source,
            Stream output,
            DvTransformOptions opts,
            double startSec = 0.0,
            long maxOutputBytes = 0,
            Action<DvProfileKind, DvRpuMetadata?>? onProfileDetected = null)
        {
            var stats = new DvStreamStats();
            long nonVideoBlocks = 0;
            long writtenBytes = 0;

            try
            {
                var hdr = ParseHeader(source);
                if (hdr.HevcTrackNumber < 0)
                    throw new InvalidDataException("No HEVC (V_MPEGH/ISO/HEVC) video track found in MKV.");
                if (hdr.FirstClusterOffset < 0)
                    throw new InvalidDataException("No Matroska Cluster found in MKV.");

                bool isProfile5 = hdr.DvProfile == 5;
                if (!isProfile5 && opts.EnableProfile5VuiPatch)
                {
                    var quickProbe = new DvProbeResult();
                    InspectFirstVideoFrames(source, hdr, quickProbe, opts);
                    if (quickProbe.DetectedDvProfile == "dv-p5-iptpqc2")
                        isProfile5 = true;
                }
                if (isProfile5 && opts.EnableProfile5VuiPatch)
                    onProfileDetected?.Invoke(DvProfileKind.Profile5IptPqc2, null);

                var rewriter = new HevcAccessUnitRewriter(opts);

                void WriteOut(byte[] data, int off, int len)
                {
                    output.Write(data, off, len);
                    writtenBytes += len;
                }

                // 1. Write EBML header verbatim
                WriteOut(hdr.EbmlElement, 0, hdr.EbmlElement.Length);

                // 2. Write Segment header with unknown size (streaming-friendly for HTTP & AVPlay)
                byte[] segHdr = { 0x18, 0x53, 0x80, 0x67, 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF };
                WriteOut(segHdr, 0, segHdr.Length);

                // 3. Write Info + cleaned Tracks (with dvcC/dvvC stripped, and SPS VUI 9/16/9 patched if Profile 5 opted-in!)
                if (hdr.InfoElement != null) WriteOut(hdr.InfoElement, 0, hdr.InfoElement.Length);
                byte[] tracksOut = (isProfile5 && opts.EnableProfile5VuiPatch && hdr.TracksElementP5Vui != null)
                    ? hdr.TracksElementP5Vui
                    : (hdr.TracksElementClean ?? hdr.TracksElementRaw ?? Array.Empty<byte>());
                if (tracksOut.Length > 0) WriteOut(tracksOut, 0, tracksOut.Length);

                // 4. Determine start Cluster offset (O(1) via Cues if startSec > 0)
                long clusterOffset = hdr.FirstClusterOffset;
                if (startSec > 0.01 && hdr.CuePoints.Count > 0)
                {
                    long targetMs = (long)(startSec * 1000.0);
                    long bestOff = hdr.FirstClusterOffset;
                    for (int i = 0; i < hdr.CuePoints.Count; i++)
                    {
                        if (hdr.CuePoints[i].TimeMs <= targetMs)
                            bestOff = hdr.CuePoints[i].AbsClusterOffset;
                        else
                            break;
                    }
                    if (bestOff >= hdr.SegmentDataStart) clusterOffset = bestOff;
                }

                // 5. Stream Cluster by Cluster from clusterOffset
                using var stream = source.OpenStreamAt(clusterOffset);
                var br = new BufferedStreamReader(stream);

                while (!br.IsEof)
                {
                    if (maxOutputBytes > 0 && writtenBytes >= maxOutputBytes) break;

                    if (!TryReadElementHeader(br, out ulong elemId, out long elemSize, out bool unknownSize))
                        break;

                    if (elemId == IdCluster)
                    {
                        byte[]? clusterPayload = unknownSize ? null : br.ReadExactBytes((int)elemSize);
                        if (unknownSize)
                        {
                            // Rare unknown-size cluster: stream children until next top-level element
                            RewriteUnknownSizeCluster(br, hdr, rewriter, stats, ref nonVideoBlocks, output, ref writtenBytes, maxOutputBytes);
                        }
                        else if (clusterPayload != null)
                        {
                            byte[] rewritten = RewriteClusterBuffer(clusterPayload, hdr, rewriter, stats, ref nonVideoBlocks);
                            byte[] idBytes = EncodeElementId(IdCluster);
                            byte[] szBytes = EncodeVintSize(rewritten.Length);
                            WriteOut(idBytes, 0, idBytes.Length);
                            WriteOut(szBytes, 0, szBytes.Length);
                            WriteOut(rewritten, 0, rewritten.Length);
                        }
                    }
                    else if (elemId == IdCues || elemId == IdSeekHead || elemId == IdVoid)
                    {
                        if (unknownSize) break;
                        br.SkipBytes(elemSize);
                    }
                    else
                    {
                        // Pass through Attachments / Chapters / Tags untouched if small
                        if (unknownSize) break;
                        if (elemSize > 0 && elemSize <= 4 * 1024 * 1024)
                        {
                            byte[]? raw = br.ReadExactBytes((int)elemSize);
                            if (raw != null)
                            {
                                byte[] idBytes = EncodeElementId(elemId);
                                byte[] szBytes = EncodeVintSize(raw.Length);
                                WriteOut(idBytes, 0, idBytes.Length);
                                WriteOut(szBytes, 0, szBytes.Length);
                                WriteOut(raw, 0, raw.Length);
                            }
                        }
                        else
                        {
                            br.SkipBytes(elemSize);
                        }
                    }
                }

                output.Flush();

                return new DvRemuxSummary
                {
                    Ok = true,
                    Container = "mkv",
                    DetectedDvProfile = FormatProfile(stats.DetectedProfile),
                    FramesProcessed = stats.FramesProcessed,
                    FramesWithRpu = stats.FramesWithRpu,
                    FramesInjectedHdr10Plus = stats.FramesInjectedHdr10Plus,
                    FramesCacheHit = stats.FramesCacheHit,
                    ElNalsStripped = stats.ElNalsStripped,
                    Profile5FramesSeen = stats.Profile5FramesSeen,
                    RpuCrcErrors = stats.RpuCrcErrors,
                    AudioAndOtherBlocksPassed = nonVideoBlocks,
                    OutputBytes = writtenBytes,
                    TargetPeakNits = opts.TargetPeakNits
                };
            }
            catch (Exception ex)
            {
                return new DvRemuxSummary
                {
                    Ok = false,
                    Container = "mkv",
                    TargetPeakNits = opts.TargetPeakNits,
                    OutputBytes = writtenBytes,
                    Error = ex.Message
                };
            }
        }

        private static byte[] RewriteClusterBuffer(
            byte[] payload,
            MkvHeaderInfo hdr,
            HevcAccessUnitRewriter rewriter,
            DvStreamStats stats,
            ref long nonVideoBlocks)
        {
            using var ms = new MemoryStream(payload.Length + 512);
            int pos = 0;
            int end = payload.Length;

            while (pos < end)
            {
                int elemStart = pos;
                if (!ReadVintId(payload, ref pos, end, out ulong cid)) break;
                if (!ReadVintSize(payload, ref pos, end, out long csz, out bool unk)) break;
                if (unk || pos + csz > end) break;
                int dataStart = pos;
                int dataLen = (int)csz;
                pos += dataLen;

                if (cid == IdClusterPosition || cid == IdClusterPrevSize)
                {
                    // Byte offsets change slightly after SEI injection — omit stale offsets
                    continue;
                }
                else if (cid == IdSimpleBlock)
                {
                    byte[]? rewrittenBlock = TryRewriteBlockPayload(payload, dataStart, dataLen, hdr, rewriter, stats, ref nonVideoBlocks);
                    if (rewrittenBlock == null)
                    {
                        ms.Write(payload, elemStart, pos - elemStart);
                    }
                    else
                    {
                        WriteElement(ms, IdSimpleBlock, rewrittenBlock);
                    }
                }
                else if (cid == IdBlockGroup)
                {
                    byte[] rewrittenBg = RewriteBlockGroup(payload, dataStart, dataLen, hdr, rewriter, stats, ref nonVideoBlocks);
                    WriteElement(ms, IdBlockGroup, rewrittenBg);
                }
                else
                {
                    ms.Write(payload, elemStart, pos - elemStart);
                }
            }

            return ms.ToArray();
        }

        private static void RewriteUnknownSizeCluster(
            BufferedStreamReader br,
            MkvHeaderInfo hdr,
            HevcAccessUnitRewriter rewriter,
            DvStreamStats stats,
            ref long nonVideoBlocks,
            Stream output,
            ref long writtenBytes,
            long maxOutputBytes)
        {
            byte[] clusterHdr = { 0x1F, 0x43, 0xB6, 0x75, 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF };
            output.Write(clusterHdr, 0, clusterHdr.Length);
            writtenBytes += clusterHdr.Length;

            while (!br.IsEof)
            {
                if (maxOutputBytes > 0 && writtenBytes >= maxOutputBytes) break;
                // Peek next element ID; stop if it's another top-level Segment child (Cluster/Cues/SeekHead)
                if (!br.TryPeekByte(out byte b0)) break;
                if (b0 == 0x1F || b0 == 0x1C || b0 == 0x11 || b0 == 0x12 || b0 == 0x19)
                    break;

                if (!TryReadElementHeader(br, out ulong cid, out long csz, out bool unk) || unk)
                    break;

                byte[]? data = br.ReadExactBytes((int)csz);
                if (data == null) break;

                if (cid == IdClusterPosition || cid == IdClusterPrevSize) continue;
                if (cid == IdSimpleBlock)
                {
                    byte[]? rw = TryRewriteBlockPayload(data, 0, data.Length, hdr, rewriter, stats, ref nonVideoBlocks);
                    byte[] toWrite = rw ?? data;
                    WriteElemToStream(output, IdSimpleBlock, toWrite, ref writtenBytes);
                }
                else if (cid == IdBlockGroup)
                {
                    byte[] rw = RewriteBlockGroup(data, 0, data.Length, hdr, rewriter, stats, ref nonVideoBlocks);
                    WriteElemToStream(output, IdBlockGroup, rw, ref writtenBytes);
                }
                else
                {
                    WriteElemToStream(output, cid, data, ref writtenBytes);
                }
            }
        }

        private static byte[] RewriteBlockGroup(
            byte[] buf, int offset, int length,
            MkvHeaderInfo hdr, HevcAccessUnitRewriter rewriter,
            DvStreamStats stats, ref long nonVideoBlocks)
        {
            using var ms = new MemoryStream(length + 96);
            int pos = offset;
            int end = offset + length;
            bool isHevcTrack = false;

            // First pass to check if BlockGroup belongs to HEVC track
            int scan = offset;
            while (scan < end)
            {
                if (!ReadVintId(buf, ref scan, end, out ulong sid)) break;
                if (!ReadVintSize(buf, ref scan, end, out long ssz, out bool unk) || unk || scan + ssz > end) break;
                if (sid == IdBlock && ssz >= 4)
                {
                    int tp = scan;
                    if (ReadVintValue(buf, ref tp, scan + (int)ssz, out ulong tnum) && (int)tnum == hdr.HevcTrackNumber)
                        isHevcTrack = true;
                }
                scan += (int)ssz;
            }

            while (pos < end)
            {
                int start = pos;
                if (!ReadVintId(buf, ref pos, end, out ulong cid)) break;
                if (!ReadVintSize(buf, ref pos, end, out long csz, out bool unk) || unk || pos + csz > end) break;
                int dStart = pos;
                int dLen = (int)csz;
                pos += dLen;

                if (cid == IdBlock)
                {
                    byte[]? rw = TryRewriteBlockPayload(buf, dStart, dLen, hdr, rewriter, stats, ref nonVideoBlocks);
                    if (rw == null) ms.Write(buf, start, pos - start);
                    else WriteElement(ms, IdBlock, rw);
                }
                else if (cid == IdBlockAdditions && isHevcTrack)
                {
                    // Strip DV BlockAdditions on the HEVC track (if any)
                    continue;
                }
                else
                {
                    ms.Write(buf, start, pos - start);
                }
            }
            return ms.ToArray();
        }

        private static byte[]? TryRewriteBlockPayload(
            byte[] buf, int offset, int length,
            MkvHeaderInfo hdr, HevcAccessUnitRewriter rewriter,
            DvStreamStats stats, ref long nonVideoBlocks)
        {
            int p = offset;
            int end = offset + length;
            if (!ReadVintValue(buf, ref p, end, out ulong trackNum)) return null;
            if (p + 3 > end) return null; // 2-byte timecode + 1-byte flags

            if ((int)trackNum != hdr.HevcTrackNumber)
            {
                nonVideoBlocks++;
                return null;
            }

            byte flags = buf[p + 2];
            int lacing = (flags >> 1) & 0x03;
            if (lacing != 0)
            {
                // Laced video blocks are non-standard for HEVC — pass through safely
                return null;
            }

            int blockHdrLen = (p + 3) - offset;
            int frameStart = offset + blockHdrLen;
            int frameLen = length - blockHdrLen;
            if (frameLen <= hdr.NalLengthSize) return null;

            byte[] rewrittenAu = rewriter.TransformLengthPrefixedAu(buf, frameStart, frameLen, hdr.NalLengthSize, stats);

            // Check if output is byte-identical to avoid redundant rebuild
            if (rewrittenAu.Length == frameLen && BytesEqual(buf, frameStart, rewrittenAu, 0, frameLen))
                return null;

            var outBlock = new byte[blockHdrLen + rewrittenAu.Length];
            Buffer.BlockCopy(buf, offset, outBlock, 0, blockHdrLen);
            Buffer.BlockCopy(rewrittenAu, 0, outBlock, blockHdrLen, rewrittenAu.Length);
            return outBlock;
        }

        internal static MkvHeaderInfo ParseHeader(IRangeReadableSource source)
        {
            var hdr = new MkvHeaderInfo();
            // Read initial 512 KB chunk for EBML + Segment + SeekHead + Info + Tracks
            int probeLen = source.Length > 0 ? (int)Math.Min(512 * 1024, source.Length) : 256 * 1024;
            byte[] buf = new byte[probeLen];
            int got = source.ReadAt(0, buf, probeLen);
            if (!IsMkvMagic(buf, got))
                throw new InvalidDataException("Not a valid Matroska/EBML stream.");

            int pos = 0;
            if (!ReadVintId(buf, ref pos, got, out ulong ebmlId) || ebmlId != IdEbml)
                throw new InvalidDataException("Missing EBML header.");
            if (!ReadVintSize(buf, ref pos, got, out long ebmlSz, out bool ebmlUnk) || ebmlUnk || pos + ebmlSz > got)
                throw new InvalidDataException("Invalid EBML header size.");

            int ebmlEnd = pos + (int)ebmlSz;
            hdr.EbmlElement = new byte[ebmlEnd];
            Buffer.BlockCopy(buf, 0, hdr.EbmlElement, 0, ebmlEnd);
            pos = ebmlEnd;

            // Locate Segment
            if (!ReadVintId(buf, ref pos, got, out ulong segId) || segId != IdSegment)
                throw new InvalidDataException("Missing Matroska Segment element.");
            if (!ReadVintSize(buf, ref pos, got, out long segSz, out bool segUnk))
                throw new InvalidDataException("Invalid Segment size.");

            hdr.SegmentDataStart = pos;
            hdr.SegmentDataEnd = segUnk ? -1 : pos + segSz;

            long infoSeekRel = -1, tracksSeekRel = -1, cuesSeekRel = -1;

            // Scan top-level Segment children inside initial buffer
            while (pos < got)
            {
                int elemStart = pos;
                if (!ReadVintId(buf, ref pos, got, out ulong cid)) break;
                if (!ReadVintSize(buf, ref pos, got, out long csz, out bool unk)) break;

                if (cid == IdCluster)
                {
                    hdr.FirstClusterOffset = elemStart;
                    break;
                }
                if (unk || pos + csz > got)
                {
                    // Element extends past initial 512 KB (e.g. huge attachments) — use SeekHead if available
                    if (hdr.FirstClusterOffset < 0 && pos < got)
                        pos += (int)Math.Min(csz, got - pos);
                    break;
                }

                int dataStart = pos;
                int dataLen = (int)csz;
                int elemTotal = (pos - elemStart) + dataLen;
                pos += dataLen;

                if (cid == IdSeekHead)
                {
                    ParseSeekHead(buf, dataStart, dataLen, ref infoSeekRel, ref tracksSeekRel, ref cuesSeekRel);
                }
                else if (cid == IdInfo)
                {
                    hdr.InfoElement = Slice(buf, elemStart, elemTotal);
                    ParseInfo(buf, dataStart, dataLen, hdr);
                }
                else if (cid == IdTracks)
                {
                    hdr.TracksElementRaw = Slice(buf, elemStart, elemTotal);
                    ParseAndCleanTracks(buf, dataStart, dataLen, hdr);
                }
                else if (cid == IdCues)
                {
                    ParseCues(buf, dataStart, dataLen, hdr);
                }
            }

            // If Cues are at the tail (standard MKV layout!), fetch via SeekHead offset in O(1)
            if (hdr.CuePoints.Count == 0 && cuesSeekRel >= 0 && source.SupportsRange)
            {
                long absCues = hdr.SegmentDataStart + cuesSeekRel;
                if (source.Length < 0 || absCues < source.Length - 8)
                {
                    byte[] cHead = new byte[16];
                    int cn = source.ReadAt(absCues, cHead, cHead.Length);
                    int cp = 0;
                    if (ReadVintId(cHead, ref cp, cn, out ulong cid2) && cid2 == IdCues &&
                        ReadVintSize(cHead, ref cp, cn, out long csz2, out bool unk2) && !unk2 && csz2 > 0 && csz2 <= 8 * 1024 * 1024)
                    {
                        byte[] cuesBuf = new byte[(int)csz2];
                        int gotCues = source.ReadAt(absCues + cp, cuesBuf, cuesBuf.Length);
                        ParseCues(cuesBuf, 0, gotCues, hdr);
                        hdr.CuesOffset = absCues;
                    }
                }
            }

            // If Info or Tracks were placed at the tail via SeekHead, fetch them in O(1)
            if (hdr.TracksElementRaw == null && tracksSeekRel >= 0 && source.SupportsRange)
            {
                long absT = hdr.SegmentDataStart + tracksSeekRel;
                byte[] tHead = new byte[16];
                int tn = source.ReadAt(absT, tHead, tHead.Length);
                int tp = 0;
                if (ReadVintId(tHead, ref tp, tn, out ulong tid2) && tid2 == IdTracks &&
                    ReadVintSize(tHead, ref tp, tn, out long tsz2, out bool unk2) && !unk2 && tsz2 > 0 && tsz2 <= 2 * 1024 * 1024)
                {
                    byte[] tRaw = new byte[tp + (int)tsz2];
                    int gotT = source.ReadAt(absT, tRaw, tRaw.Length);
                    hdr.TracksElementRaw = Slice(tRaw, 0, gotT);
                    ParseAndCleanTracks(tRaw, tp, gotT - tp, hdr);
                }
            }

            return hdr;
        }

        private static void InspectFirstVideoFrames(IRangeReadableSource source, MkvHeaderInfo hdr, DvProbeResult result, DvTransformOptions opts)
        {
            int peekSize = source.Length > 0 ? (int)Math.Min(512 * 1024, source.Length - hdr.FirstClusterOffset) : 256 * 1024;
            if (peekSize <= 16) return;
            byte[] buf = new byte[peekSize];
            int got = source.ReadAt(hdr.FirstClusterOffset, buf, peekSize);
            int pos = 0;
            if (!ReadVintId(buf, ref pos, got, out ulong cid) || cid != IdCluster) return;
            if (!ReadVintSize(buf, ref pos, got, out long csz, out bool unk)) return;
            int cEnd = unk ? got : Math.Min(got, pos + (int)csz);

            int inspected = 0;
            while (pos < cEnd && inspected < 8)
            {
                if (!ReadVintId(buf, ref pos, cEnd, out ulong bid)) break;
                if (!ReadVintSize(buf, ref pos, cEnd, out long bsz, out bool bunk) || bunk || pos + bsz > cEnd) break;
                int bStart = pos;
                int bLen = (int)bsz;
                pos += bLen;

                int frameOff = -1, frameLen = 0;
                if (bid == IdSimpleBlock)
                {
                    int p = bStart;
                    if (ReadVintValue(buf, ref p, bStart + bLen, out ulong tn) && (int)tn == hdr.HevcTrackNumber && p + 3 < bStart + bLen)
                    {
                        frameOff = p + 3;
                        frameLen = (bStart + bLen) - frameOff;
                    }
                }
                else if (bid == IdBlockGroup)
                {
                    int gp = bStart, gEnd = bStart + bLen;
                    while (gp < gEnd)
                    {
                        if (!ReadVintId(buf, ref gp, gEnd, out ulong gid)) break;
                        if (!ReadVintSize(buf, ref gp, gEnd, out long gsz, out bool gunk) || gunk || gp + gsz > gEnd) break;
                        if (gid == IdBlock)
                        {
                            int p = gp;
                            if (ReadVintValue(buf, ref p, gp + (int)gsz, out ulong tn) && (int)tn == hdr.HevcTrackNumber && p + 3 < gp + (int)gsz)
                            {
                                frameOff = p + 3;
                                frameLen = (gp + (int)gsz) - frameOff;
                            }
                        }
                        gp += (int)gsz;
                    }
                }

                if (frameOff >= 0 && frameLen > hdr.NalLengthSize)
                {
                    inspected++;
                    int np = frameOff, nEnd = frameOff + frameLen;
                    bool sawEl = false;
                    DvRpuMetadata? rpu = null;
                    while (np + hdr.NalLengthSize <= nEnd)
                    {
                        int nLen = HevcAccessUnitRewriter.ReadBeLength(buf, np, hdr.NalLengthSize);
                        np += hdr.NalLengthSize;
                        if (nLen <= 0 || np + nLen > nEnd) break;
                        int nt = (buf[np] >> 1) & 0x3F;
                        if (nt == DvRpuParser.NalTypeDvEl) sawEl = true;
                        else if (nt == DvRpuParser.NalTypeDvRpu)
                            rpu = DvRpuParser.ParseNal(buf, np, nLen, opts.StrictRpuCrc);
                        np += nLen;
                    }
                    if (sawEl) result.EnhancementLayerFound = true;
                    if (rpu != null)
                    {
                        result.RpuFound = true;
                        result.DetectedDvProfile = FormatProfile(rpu.ClassifyProfile(sawEl));
                        var stMeta = Hdr10PlusConverter.ComputeMetadata(rpu, opts);
                        result.FirstSceneMaxNits = stMeta.SceneMaxNits;
                        result.FirstSceneAvgNits = stMeta.SceneAvgNits;
                        result.TrimCount = rpu.Trims.Count;
                        break;
                    }
                }
            }
        }

        private static void ParseSeekHead(byte[] buf, int offset, int length, ref long infoRel, ref long tracksRel, ref long cuesRel)
        {
            int pos = offset, end = offset + length;
            while (pos < end)
            {
                if (!ReadVintId(buf, ref pos, end, out ulong cid)) break;
                if (!ReadVintSize(buf, ref pos, end, out long csz, out bool unk) || unk || pos + csz > end) break;
                int sStart = pos, sEnd = pos + (int)csz;
                pos = sEnd;
                if (cid != IdSeek) continue;

                ulong targetId = 0;
                long targetPos = -1;
                int sp = sStart;
                while (sp < sEnd)
                {
                    if (!ReadVintId(buf, ref sp, sEnd, out ulong fid)) break;
                    if (!ReadVintSize(buf, ref sp, sEnd, out long fsz, out bool funk) || funk || sp + fsz > sEnd) break;
                    if (fid == IdSeekId) targetId = ReadBigEndianUInt(buf, sp, (int)fsz);
                    else if (fid == IdSeekPosition) targetPos = (long)ReadBigEndianUInt(buf, sp, (int)fsz);
                    sp += (int)fsz;
                }
                if (targetPos >= 0)
                {
                    if (targetId == IdInfo && infoRel < 0) infoRel = targetPos;
                    else if (targetId == IdTracks && tracksRel < 0) tracksRel = targetPos;
                    else if (targetId == IdCues && cuesRel < 0) cuesRel = targetPos;
                }
            }
        }

        private static void ParseInfo(byte[] buf, int offset, int length, MkvHeaderInfo hdr)
        {
            int pos = offset, end = offset + length;
            double rawDur = 0;
            while (pos < end)
            {
                if (!ReadVintId(buf, ref pos, end, out ulong cid)) break;
                if (!ReadVintSize(buf, ref pos, end, out long csz, out bool unk) || unk || pos + csz > end) break;
                if (cid == IdTimestampScale) hdr.TimestampScaleNs = ReadBigEndianUInt(buf, pos, (int)csz);
                else if (cid == IdDuration) rawDur = ReadBigEndianFloat(buf, pos, (int)csz);
                pos += (int)csz;
            }
            if (rawDur > 0 && hdr.TimestampScaleNs > 0)
                hdr.DurationSec = rawDur * (hdr.TimestampScaleNs / 1_000_000_000.0);
        }

        private static void ParseAndCleanTracks(byte[] buf, int offset, int length, MkvHeaderInfo hdr)
        {
            using var cleanTracksMs = new MemoryStream(length);
            using var p5TracksMs = new MemoryStream(length + 64);
            int pos = offset, end = offset + length;

            while (pos < end)
            {
                int entryElemStart = pos;
                if (!ReadVintId(buf, ref pos, end, out ulong cid)) break;
                if (!ReadVintSize(buf, ref pos, end, out long csz, out bool unk) || unk || pos + csz > end) break;
                int tStart = pos, tEnd = pos + (int)csz;
                pos = tEnd;

                if (cid != IdTrackEntry)
                {
                    cleanTracksMs.Write(buf, entryElemStart, pos - entryElemStart);
                    p5TracksMs.Write(buf, entryElemStart, pos - entryElemStart);
                    continue;
                }

                int trackNum = -1, trackType = -1;
                string codecId = "";
                byte[]? codecPrivate = null;
                int width = 0, height = 0;
                bool strippedDvMapping = false;
                bool p5CodecPrivPatched = false;

                using var cleanEntryMs = new MemoryStream(tEnd - tStart);
                using var p5EntryMs = new MemoryStream(tEnd - tStart + 32);
                int tp = tStart;
                while (tp < tEnd)
                {
                    int fElemStart = tp;
                    if (!ReadVintId(buf, ref tp, tEnd, out ulong fid)) break;
                    if (!ReadVintSize(buf, ref tp, tEnd, out long fsz, out bool funk) || funk || tp + fsz > tEnd) break;
                    int fdStart = tp, fdLen = (int)fsz;
                    tp += fdLen;

                    if (fid == IdTrackNumber) trackNum = (int)ReadBigEndianUInt(buf, fdStart, fdLen);
                    else if (fid == IdTrackType) trackType = (int)ReadBigEndianUInt(buf, fdStart, fdLen);
                    else if (fid == IdCodecId) codecId = Encoding.ASCII.GetString(buf, fdStart, fdLen).TrimEnd('\0');
                    else if (fid == IdCodecPrivate)
                    {
                        codecPrivate = Slice(buf, fdStart, fdLen);
                        cleanEntryMs.Write(buf, fElemStart, tp - fElemStart);
                        byte[] patchedHvcC = HevcSpsVuiPatcher.PatchHvcC(codecPrivate, out bool p);
                        if (p)
                        {
                            p5CodecPrivPatched = true;
                            WriteElement(p5EntryMs, IdCodecPrivate, patchedHvcC);
                        }
                        else
                        {
                            p5EntryMs.Write(buf, fElemStart, tp - fElemStart);
                        }
                        continue;
                    }
                    else if (fid == IdVideo)
                    {
                        ParseVideoBox(buf, fdStart, fdLen, out width, out height);
                        cleanEntryMs.Write(buf, fElemStart, tp - fElemStart);
                        byte[] patchedVideo = BuildPatchedP5VideoElement(buf, fdStart, fdLen);
                        WriteElement(p5EntryMs, IdVideo, patchedVideo);
                        p5CodecPrivPatched = true;
                        continue;
                    }
                    else if (fid == IdBlockAdditionMapping)
                    {
                        if (InspectBlockAdditionMapping(buf, fdStart, fdLen, hdr))
                        {
                            strippedDvMapping = true;
                            continue;
                        }
                    }

                    cleanEntryMs.Write(buf, fElemStart, tp - fElemStart);
                    p5EntryMs.Write(buf, fElemStart, tp - fElemStart);
                }

                if (trackType == 1 && string.Equals(codecId, "V_MPEGH/ISO/HEVC", StringComparison.OrdinalIgnoreCase) && hdr.HevcTrackNumber < 0)
                {
                    hdr.HevcTrackNumber = trackNum;
                    hdr.VideoWidth = width;
                    hdr.VideoHeight = height;
                    if (codecPrivate != null && codecPrivate.Length >= 22)
                        hdr.NalLengthSize = (codecPrivate[21] & 0x03) + 1;
                }
                else if (trackType == 2 && !string.IsNullOrEmpty(codecId))
                {
                    hdr.AudioCodecs.Add($"#{trackNum}:{codecId}");
                }

                if (strippedDvMapping)
                    WriteElement(cleanTracksMs, IdTrackEntry, cleanEntryMs.ToArray());
                else
                    cleanTracksMs.Write(buf, entryElemStart, pos - entryElemStart);

                if (strippedDvMapping || p5CodecPrivPatched)
                    WriteElement(p5TracksMs, IdTrackEntry, p5EntryMs.ToArray());
                else
                    p5TracksMs.Write(buf, entryElemStart, pos - entryElemStart);
            }

            using var wrapped = new MemoryStream((int)cleanTracksMs.Length + 12);
            WriteElement(wrapped, IdTracks, cleanTracksMs.ToArray());
            hdr.TracksElementClean = wrapped.ToArray();

            using var wrappedP5 = new MemoryStream((int)p5TracksMs.Length + 12);
            WriteElement(wrappedP5, IdTracks, p5TracksMs.ToArray());
            hdr.TracksElementP5Vui = wrappedP5.ToArray();
        }

        private static bool InspectBlockAdditionMapping(byte[] buf, int offset, int length, MkvHeaderInfo hdr)
        {
            int pos = offset, end = offset + length;
            bool isDv = false;
            byte[]? extra = null;
            while (pos < end)
            {
                if (!ReadVintId(buf, ref pos, end, out ulong cid)) break;
                if (!ReadVintSize(buf, ref pos, end, out long csz, out bool unk) || unk || pos + csz > end) break;
                if (cid == IdBlockAddIdType)
                {
                    ulong t = ReadBigEndianUInt(buf, pos, (int)csz);
                    if (t == BlockAddTypeDvcC || t == BlockAddTypeDvvC || t == BlockAddTypeDvvE)
                        isDv = true;
                }
                else if (cid == IdBlockAddIdExtraData)
                {
                    extra = Slice(buf, pos, (int)csz);
                }
                pos += (int)csz;
            }
            if (isDv)
            {
                hdr.HasDvConfig = true;
                if (extra != null && extra.Length >= 5)
                {
                    // DOVIDecoderConfigurationRecord (ISO/IEC 14496-15 / Dolby):
                    // byte 2..3: (dv_profile:7, dv_level:6, rpu_present:1, el_present:1, bl_present:1), byte 4: bl_signal_compat_id:4
                    hdr.DvProfile = (extra[2] >> 1) & 0x7F;
                    hdr.DvBlCompatId = (extra[4] >> 4) & 0x0F;
                }
            }
            return isDv;
        }

        private static byte[] BuildPatchedP5VideoElement(byte[] buf, int offset, int length)
        {
            using var ms = new MemoryStream(length + 32);
            int pos = offset, end = offset + length;
            while (pos < end)
            {
                int childStart = pos;
                if (!ReadVintId(buf, ref pos, end, out ulong cid)) break;
                if (!ReadVintSize(buf, ref pos, end, out long csz, out bool unk) || unk || pos + csz > end) break;
                pos += (int)csz;
                if (cid == IdColour) continue; // replace stale 2/2/2 or gbr/tv Colour box
                ms.Write(buf, childStart, pos - childStart);
            }
            // Append clean Matroska Colour element: BT.2020 primaries (9), PQ transfer (16), BT.2020 NCL matrix (9), Full Range (2)
            using var col = new MemoryStream(24);
            WriteElement(col, IdColourMatrix, new byte[] { 9 });
            WriteElement(col, IdColourRange, new byte[] { 2 });
            WriteElement(col, IdColourTransfer, new byte[] { 16 });
            WriteElement(col, IdColourPrimaries, new byte[] { 9 });
            WriteElement(ms, IdColour, col.ToArray());
            return ms.ToArray();
        }

        private static void ParseVideoBox(byte[] buf, int offset, int length, out int w, out int h)
        {
            w = 0; h = 0;
            int pos = offset, end = offset + length;
            while (pos < end)
            {
                if (!ReadVintId(buf, ref pos, end, out ulong cid)) break;
                if (!ReadVintSize(buf, ref pos, end, out long csz, out bool unk) || unk || pos + csz > end) break;
                if (cid == IdPixelWidth) w = (int)ReadBigEndianUInt(buf, pos, (int)csz);
                else if (cid == IdPixelHeight) h = (int)ReadBigEndianUInt(buf, pos, (int)csz);
                pos += (int)csz;
            }
        }

        private static void ParseCues(byte[] buf, int offset, int length, MkvHeaderInfo hdr)
        {
            int pos = offset, end = offset + length;
            while (pos < end)
            {
                if (!ReadVintId(buf, ref pos, end, out ulong cid)) break;
                if (!ReadVintSize(buf, ref pos, end, out long csz, out bool unk) || unk || pos + csz > end) break;
                int pStart = pos, pEnd = pos + (int)csz;
                pos = pEnd;
                if (cid != IdCuePoint) continue;

                ulong cueTime = 0;
                long clusterRel = -1;
                int cueTrack = -1;
                int cp = pStart;
                while (cp < pEnd)
                {
                    if (!ReadVintId(buf, ref cp, pEnd, out ulong fid)) break;
                    if (!ReadVintSize(buf, ref cp, pEnd, out long fsz, out bool funk) || funk || cp + fsz > pEnd) break;
                    if (fid == IdCueTime) cueTime = ReadBigEndianUInt(buf, cp, (int)fsz);
                    else if (fid == IdCueTrackPositions)
                    {
                        int tp = cp, tEnd = cp + (int)fsz;
                        while (tp < tEnd)
                        {
                            if (!ReadVintId(buf, ref tp, tEnd, out ulong tid)) break;
                            if (!ReadVintSize(buf, ref tp, tEnd, out long tsz, out bool tunk) || tunk || tp + tsz > tEnd) break;
                            if (tid == IdCueTrack) cueTrack = (int)ReadBigEndianUInt(buf, tp, (int)tsz);
                            else if (tid == IdCueClusterPosition) clusterRel = (long)ReadBigEndianUInt(buf, tp, (int)tsz);
                            tp += (int)tsz;
                        }
                    }
                    cp += (int)fsz;
                }

                if (clusterRel >= 0 && (hdr.HevcTrackNumber < 0 || cueTrack < 0 || cueTrack == hdr.HevcTrackNumber))
                {
                    long timeMs = (long)(cueTime * (hdr.TimestampScaleNs / 1_000_000.0));
                    hdr.CuePoints.Add((timeMs, hdr.SegmentDataStart + clusterRel));
                }
            }
        }

        internal static string FormatProfile(DvProfileKind kind) => kind switch
        {
            DvProfileKind.Profile81 => "dv-p8.1",
            DvProfileKind.Profile7Mel => "dv-p7-mel",
            DvProfileKind.Profile7FelBl => "dv-p7-fel-bl",
            DvProfileKind.Profile5IptPqc2 => "dv-p5-iptpqc2",
            DvProfileKind.Profile84Hlg => "dv-p8.4-hlg",
            DvProfileKind.None => "none",
            _ => "unknown"
        };

        // --- EBML VINT primitives ---
        private static bool ReadVintId(byte[] buf, ref int pos, int end, out ulong id)
        {
            id = 0;
            if (pos >= end) return false;
            byte first = buf[pos];
            if (first == 0) return false;
            int len = 1;
            byte mask = 0x80;
            while ((first & mask) == 0 && len < 4) { mask >>= 1; len++; }
            if (pos + len > end) return false;
            for (int i = 0; i < len; i++) id = (id << 8) | buf[pos + i];
            pos += len;
            return true;
        }

        private static bool ReadVintSize(byte[] buf, ref int pos, int end, out long size, out bool unknown)
        {
            size = 0; unknown = false;
            if (pos >= end) return false;
            byte first = buf[pos];
            if (first == 0) return false;
            int len = 1;
            byte mask = 0x80;
            while ((first & mask) == 0 && len < 8) { mask >>= 1; len++; }
            if (pos + len > end) return false;
            ulong val = (ulong)(first & (mask - 1));
            ulong allOnes = (ulong)(mask - 1);
            for (int i = 1; i < len; i++)
            {
                val = (val << 8) | buf[pos + i];
                allOnes = (allOnes << 8) | 0xFF;
            }
            pos += len;
            unknown = val == allOnes;
            size = (long)val;
            return true;
        }

        private static bool ReadVintValue(byte[] buf, ref int pos, int end, out ulong val)
        {
            val = 0;
            if (!ReadVintSize(buf, ref pos, end, out long sz, out _)) return false;
            val = (ulong)sz;
            return true;
        }

        private static bool TryReadElementHeader(BufferedStreamReader br, out ulong id, out long size, out bool unknown)
        {
            id = 0; size = 0; unknown = false;
            if (!br.TryReadByte(out byte f0) || f0 == 0) return false;
            int idLen = 1; byte mask = 0x80;
            while ((f0 & mask) == 0 && idLen < 4) { mask >>= 1; idLen++; }
            id = f0;
            for (int i = 1; i < idLen; i++)
            {
                if (!br.TryReadByte(out byte b)) return false;
                id = (id << 8) | b;
            }

            if (!br.TryReadByte(out byte s0) || s0 == 0) return false;
            int szLen = 1; byte smask = 0x80;
            while ((s0 & smask) == 0 && szLen < 8) { smask >>= 1; szLen++; }
            ulong val = (ulong)(s0 & (smask - 1));
            ulong allOnes = (ulong)(smask - 1);
            for (int i = 1; i < szLen; i++)
            {
                if (!br.TryReadByte(out byte b)) return false;
                val = (val << 8) | b;
                allOnes = (allOnes << 8) | 0xFF;
            }
            unknown = val == allOnes;
            size = (long)val;
            return true;
        }

        private static byte[] EncodeElementId(ulong id)
        {
            if (id <= 0xFF) return new[] { (byte)id };
            if (id <= 0xFFFF) return new[] { (byte)(id >> 8), (byte)id };
            if (id <= 0xFFFFFF) return new[] { (byte)(id >> 16), (byte)(id >> 8), (byte)id };
            return new[] { (byte)(id >> 24), (byte)(id >> 16), (byte)(id >> 8), (byte)id };
        }

        private static byte[] EncodeVintSize(long size)
        {
            if (size < 0x7F) return new[] { (byte)(0x80 | size) };
            if (size < 0x3FFF) return new[] { (byte)(0x40 | (size >> 8)), (byte)(size & 0xFF) };
            if (size < 0x1FFFFF) return new[] { (byte)(0x20 | (size >> 16)), (byte)((size >> 8) & 0xFF), (byte)(size & 0xFF) };
            if (size < 0x0FFFFFFF) return new[] { (byte)(0x10 | (size >> 24)), (byte)((size >> 16) & 0xFF), (byte)((size >> 8) & 0xFF), (byte)(size & 0xFF) };
            return new[]
            {
                (byte)(0x01),
                (byte)((size >> 48) & 0xFF), (byte)((size >> 40) & 0xFF), (byte)((size >> 32) & 0xFF),
                (byte)((size >> 24) & 0xFF), (byte)((size >> 16) & 0xFF), (byte)((size >> 8) & 0xFF), (byte)(size & 0xFF)
            };
        }

        private static void WriteElement(Stream s, ulong id, byte[] payload)
        {
            byte[] idb = EncodeElementId(id);
            byte[] szb = EncodeVintSize(payload.Length);
            s.Write(idb, 0, idb.Length);
            s.Write(szb, 0, szb.Length);
            s.Write(payload, 0, payload.Length);
        }

        private static void WriteElemToStream(Stream s, ulong id, byte[] payload, ref long counter)
        {
            byte[] idb = EncodeElementId(id);
            byte[] szb = EncodeVintSize(payload.Length);
            s.Write(idb, 0, idb.Length);
            s.Write(szb, 0, szb.Length);
            s.Write(payload, 0, payload.Length);
            counter += idb.Length + szb.Length + payload.Length;
        }

        private static ulong ReadBigEndianUInt(byte[] buf, int off, int len)
        {
            ulong v = 0;
            for (int i = 0; i < len; i++) v = (v << 8) | buf[off + i];
            return v;
        }

        private static double ReadBigEndianFloat(byte[] buf, int off, int len)
        {
            if (len == 4)
            {
                byte[] tmp = { buf[off + 3], buf[off + 2], buf[off + 1], buf[off] };
                return BitConverter.ToSingle(tmp, 0);
            }
            if (len == 8)
            {
                byte[] tmp =
                {
                    buf[off + 7], buf[off + 6], buf[off + 5], buf[off + 4],
                    buf[off + 3], buf[off + 2], buf[off + 1], buf[off]
                };
                return BitConverter.ToDouble(tmp, 0);
            }
            return 0;
        }

        private static byte[] Slice(byte[] src, int off, int len)
        {
            var res = new byte[len];
            Buffer.BlockCopy(src, off, res, 0, len);
            return res;
        }

        private static bool BytesEqual(byte[] a, int ao, byte[] b, int bo, int len)
        {
            for (int i = 0; i < len; i++)
                if (a[ao + i] != b[bo + i]) return false;
            return true;
        }

        private sealed class BufferedStreamReader
        {
            private readonly Stream _stream;
            private readonly byte[] _buf = new byte[65536];
            private int _pos;
            private int _len;
            public bool IsEof { get; private set; }

            public BufferedStreamReader(Stream stream) => _stream = stream;

            private bool Refill()
            {
                if (_pos < _len) return true;
                _pos = 0;
                _len = _stream.Read(_buf, 0, _buf.Length);
                if (_len <= 0) { IsEof = true; return false; }
                return true;
            }

            public bool TryPeekByte(out byte b)
            {
                if (!Refill()) { b = 0; return false; }
                b = _buf[_pos];
                return true;
            }

            public bool TryReadByte(out byte b)
            {
                if (!Refill()) { b = 0; return false; }
                b = _buf[_pos++];
                return true;
            }

            public byte[]? ReadExactBytes(int count)
            {
                var res = new byte[count];
                int got = 0;
                while (got < count)
                {
                    if (!Refill()) return null;
                    int take = Math.Min(count - got, _len - _pos);
                    Buffer.BlockCopy(_buf, _pos, res, got, take);
                    _pos += take;
                    got += take;
                }
                return res;
            }

            public void SkipBytes(long count)
            {
                long rem = count;
                while (rem > 0)
                {
                    if (!Refill()) return;
                    int take = (int)Math.Min(rem, _len - _pos);
                    _pos += take;
                    rem -= take;
                }
            }
        }
    }
}

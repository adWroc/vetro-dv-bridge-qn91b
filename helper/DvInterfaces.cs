using System;

namespace DvBridge
{
    internal enum DvProfileKind
    {
        None = 0,
        Profile81 = 1,
        Profile7Mel = 2,
        Profile7FelBl = 3,
        Profile5IptPqc2 = 4,
        Profile84Hlg = 5,
        Unknown = 99
    }

    internal enum DvTransportMode
    {
        HttpRemuxProxy = 0,
        Layer0AMuseVideoHook = 1
    }

    internal sealed class DvTransformOptions
    {
        /// <summary>Target peak luminance in nits for ST 2094-40 Bezier calibration.</summary>
        public int TargetPeakNits { get; set; } = 1700;

        /// <summary>Strip DV RPU NAL (UNSPEC62) after generating ST 2094-40 PREFIX_SEI.</summary>
        public bool StripDvRpuNal { get; set; } = true;

        /// <summary>Strip DV Profile 7 Enhancement Layer NAL (UNSPEC63) for clean Base Layer playback.</summary>
        public bool StripProfile7ElNal { get; set; } = true;

        /// <summary>Strip any pre-existing ST 2094-40 PREFIX_SEI when injecting a fresh RPU-derived one.</summary>
        public bool ReplaceExistingHdr10Plus { get; set; } = true;

        /// <summary>Application version written into ST 2094-40 header.</summary>
        public int St2094ApplicationVersion { get; set; } = 1;

        /// <summary>Fallback max mastering display luminance (nits) if L6 is absent.</summary>
        public int FallbackMasteringMaxNits { get; set; } = 1000;

        /// <summary>Verify MPEG-2 CRC32 on RPU NALUs (soft-warn on mismatch unless strict).</summary>
        public bool StrictRpuCrc { get; set; } = false;

        /// <summary>Inherited offline SPS/VUI transform option; disabled by all QN91B helper entry points.</summary>
        public bool EnableProfile5VuiPatch { get; set; } = false;
    }

    internal sealed class DvStreamStats
    {
        public long FramesProcessed;
        public long FramesWithRpu;
        public long FramesInjectedHdr10Plus;
        public long FramesCacheHit;
        public long RpuCrcErrors;
        public long ElNalsStripped;
        public long Profile5FramesSeen;
        public DvProfileKind DetectedProfile = DvProfileKind.None;
        public int LastSceneMaxNits;
        public int LastSceneAvgNits;
        public bool LastToneMappingActive;
    }

    /// <summary>
    /// Core Module TOP 1 interface: transforms a single HEVC Access Unit (length-prefixed or Annex-B)
    /// by extracting DV RPU (UNSPEC62) -> injecting SMPTE ST 2094-40 PREFIX_SEI (NAL 39) -> stripping UNSPEC62/63.
    /// Shared cleanly between Stage 1 (HTTP Remux Proxy) and future Stage 2 (Layer-0A muse-server GstPadProbe).
    /// </summary>
    internal interface IDvAccessUnitTransform
    {
        byte[] TransformLengthPrefixedAu(byte[] au, int offset, int length, int nalLengthSize, DvStreamStats stats);
        byte[] TransformAnnexBAu(byte[] au, int offset, int length, DvStreamStats stats);
        void ResetSceneCache();
    }
}

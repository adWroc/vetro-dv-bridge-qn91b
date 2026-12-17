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
        /// <summary>Target peak luminance in nits for ST 2094-40 Bezier calibration (400 / 600 / 1000 / 1300).</summary>
        public int TargetPeakNits { get; set; } = 1000;

        /// <summary>Strip DV RPU NAL (UNSPEC62) after generating ST 2094-40 PREFIX_SEI.</summary>
        public bool StripDvRpuNal { get; set; } = true;

        /// <summary>Strip DV Profile 7 Enhancement Layer NAL (UNSPEC63) for clean Base Layer playback.</summary>
        public bool StripProfile7ElNal { get; set; } = true;

        /// <summary>Strip any pre-existing ST 2094-40 PREFIX_SEI when injecting a fresh RPU-derived one.</summary>
        public bool ReplaceExistingHdr10Plus { get; set; } = true;

        /// <summary>Application version written into ST 2094-40 header (1 verified on PontusM sdp-dvde-dec0).</summary>
        public int St2094ApplicationVersion { get; set; } = 1;

        /// <summary>Fallback max mastering display luminance (nits) if L6 is absent.</summary>
        public int FallbackMasteringMaxNits { get; set; } = 1000;

        /// <summary>Verify MPEG-2 CRC32 on RPU NALUs (soft-warn on mismatch unless strict).</summary>
        public bool StrictRpuCrc { get; set; } = false;

        /// <summary>Module TOP 2 opt-in: patch Profile 5 SPS VUI (2/2/2 -> 9/16/9 full-range) + static HDR10 MDCV/CLL SEI.</summary>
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

    /// <summary>
    /// Stage 2 architecture contract: System-wide Layer-0A Video Hook in muse-server.
    /// Targets ONLY /prd/usr/lib/openmax/libOMX.SDP.DVDE.Decoder.so.1.1.0 (VIDIOC_QBUF callsite),
    /// strictly separated from vetro-audio-bridge (which owns libmmfplayer.so, libgstffmpeg.so, libgstmmpcmsink.so).
    /// </summary>
    internal interface IDvMuseVideoHook : IDisposable
    {
        bool IsSupported { get; }
        bool IsAttached { get; }
        string TargetElement { get; }
        string TargetPad { get; }
        string ExpectedStreamFormat { get; }
        string[] ExcludedAudioBridgeTargets { get; }
        string Status { get; }
    }

    internal sealed class Stage2MuseVideoHookSkeleton : IDvMuseVideoHook
    {
        public bool IsSupported => false; // Passive in http-proxy mode (zero muse-server patches)
        public bool IsAttached => false;
        public string TargetElement => "libOMX.SDP.DVDE.Decoder.so";
        public string TargetPad => "SDP_DvdeDec_InputBufferProcess:VIDIOC_QBUF";
        public string ExpectedStreamFormat => "byte-stream+hvc1";
        public string[] ExcludedAudioBridgeTargets => new[] { "libmmfplayer.so", "libgstffmpeg.so", "libgstmmpcmsink.so", "mmpcmsink" };
        public string Status => "stage2-standby-http-proxy-mode";
        public void Dispose() { }
    }

    /// <summary>
    /// Module TOP 2 architecture seam: Hardware PQ matrix (DE_XVYCC Q3.13) + 17x17x17 3D LUT (WCR_MAIN)
    /// engine for Dolby Vision Profile 5 (IPTPQc2 + reshaping) on PontusM.
    /// Validated read-only on S90C (Q3.13 1.0=0x2000, offsets=0x200, WCR_MAIN @ 0x8560E800 in dp-map,
    /// zero per-frame overwrite by avocd). Strictly passive stub in Module TOP 1 (ZERO MMIO writes).
    /// </summary>
    internal readonly struct DeXvyccMatrixQ313
    {
        public const int OneQ313 = 0x2000; // 8192 = +1.0 in signed 16-bit Q3.13
        public const int ChromaMidpoint10Bit = 0x0200; // 512

        public readonly short YToR, CbToR, CrToR;
        public readonly short YToG, CbToG, CrToG;
        public readonly short YToB, CbToB, CrToB;
        public readonly ushort YOffset, UOffset, VOffset;

        public DeXvyccMatrixQ313(
            short yToR, short cbToR, short crToR,
            short yToG, short cbToG, short crToG,
            short yToB, short cbToB, short crToB,
            ushort yOff = 0, ushort uOff = ChromaMidpoint10Bit, ushort vOff = ChromaMidpoint10Bit)
        {
            YToR = yToR; CbToR = cbToR; CrToR = crToR;
            YToG = yToG; CbToG = cbToG; CrToG = crToG;
            YToB = yToB; CbToB = cbToB; CrToB = crToB;
            YOffset = yOff; UOffset = uOff; VOffset = vOff;
        }

        /// <summary>Verified live S90C HDR10 MM BT.2020 NCL * 0.8799 matrix.</summary>
        public static DeXvyccMatrixQ313 S90cHdrBt2020 => new DeXvyccMatrixQ313(
            0x2000, 0x0000, 0x2985,
            0x2000, unchecked((short)0xFB5E), unchecked((short)0xEFEA),
            0x2000, 0x34F9, 0x0000,
            0, ChromaMidpoint10Bit, ChromaMidpoint10Bit);
    }

    internal interface IP5PqCorrectionEngine : IDisposable
    {
        bool IsActive { get; }
        string Status { get; }
        int MmioWriteCount { get; }
        bool TryActivateProfile5(DeXvyccMatrixQ313 matrix, uint[]? wcrLut4913);
        bool CheckWatchdogTick();
        void RestoreDefault();
    }

    internal sealed class PassiveP5PqEngineStub : IP5PqCorrectionEngine
    {
        public bool IsActive => false;
        public string Status => "module2-p5-ready-passive";
        public int MmioWriteCount => 0;
        public bool TryActivateProfile5(DeXvyccMatrixQ313 matrix, uint[]? wcrLut4913) => false;
        public bool CheckWatchdogTick() => false;
        public void RestoreDefault() { }
        public void Dispose() { }
    }
}

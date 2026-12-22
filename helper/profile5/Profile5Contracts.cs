using System;

namespace DvBridge
{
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

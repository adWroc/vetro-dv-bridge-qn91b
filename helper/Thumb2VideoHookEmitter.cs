using System;
using System.Collections.Generic;

namespace DvBridge
{
    /// <summary>
    /// Shared memory layout (2048 B = 0x800) placed inside libOMX.SDP.DVDE.Decoder.so rw-p tail slack
    /// (vaddr 0x17800..0x17FFF on S90C, leaving >1.6 KB untouched cushion past .bss).
    /// Accessed lock-free by both in-process Thumb-2 DvHookEntry and C# MuseVideoHookEngine via /proc/<pid>/mem.
    /// </summary>
    internal static class DvHookShmLayout
    {
        public const uint Magic = 0x56445648u; // "HVDV"
        public const uint Version = 1u;
        public const int TotalBytes = 0x800;

        public const int OffMagic = 0x000;
        public const int OffVersion = 0x004;
        public const int OffEnabled = 0x008;
        public const int OffFlags = 0x00C;
        public const int OffInUse = 0x010;
        public const int OffFramesSeen = 0x014;
        public const int OffFramesDvRewritten = 0x018;
        public const int OffFramesCacheHit = 0x01C;
        public const int OffFramesIpcMiss = 0x020;
        public const int OffFramesTimeout = 0x024;
        public const int OffOutBufPtr = 0x028;
        public const int OffOutBufCap = 0x02C;
        public const int OffReqSeq = 0x030;
        public const int OffRespSeq = 0x034;
        public const int OffReqRpuHash = 0x038;
        public const int OffReqRpuLen = 0x03C;
        public const int OffReqSpsLen = 0x040;
        public const int OffReqHasEl = 0x044;
        public const int OffCachedRpuHash = 0x048;
        public const int OffCachedRpuLen = 0x04C;
        public const int OffCachedSeiLen = 0x050;
        public const int OffCachedSpsLen = 0x054;
        public const int OffCachedProfileKind = 0x058;
        public const int OffLastDvActivity = 0x05C;

        public const int OffCachedSeiBuf = 0x060; // 128 B (includes 4-byte 00 00 00 01 start code)
        public const int MaxCachedSeiBytes = 128;

        public const int OffCachedSpsBuf = 0x0E0; // 256 B (includes 4-byte 00 00 00 01 start code)
        public const int MaxCachedSpsBytes = 256;

        public const int OffReqSpsBuf = 0x1E0;    // 256 B (raw SPS NAL without start code)
        public const int MaxReqSpsBytes = 256;

        public const int OffReqRpuBuf = 0x2E0;    // 1024 B (raw UNSPEC62 NAL without start code)
        public const int MaxReqRpuBytes = 1024;

        // Lightweight read-only diagnostic tail (0x6E0..0x710, inside 2048 B SHM)
        public const int OffDiagFirstLen = 0x6E0;
        public const int OffDiagNalMaskLo = 0x6E4;
        public const int OffDiagNalMaskHi = 0x6E8;
        public const int OffDiagFirstScLen = 0x6EC;
        public const int OffDiagFirstBytes = 0x6F0; // 32 bytes sample of frame #1

        public const uint FlagStripDvRpu = 1u << 0;
        public const uint FlagStripProfile7El = 1u << 1;
        public const uint FlagEnableProfile5Vui = 1u << 2;
    }

    internal sealed class EmittedVideoHookPayload
    {
        public byte[] CallsitePatch4B { get; set; } = Array.Empty<byte>();
        public byte[] CodeCaveBytes { get; set; } = Array.Empty<byte>();
        public uint CodeCaveVaddr { get; set; }
        public uint ShmRwVaddr { get; set; }
        public uint HookCallsiteOffset { get; set; }
        public uint FindStartCodeOffset { get; set; }
    }

    /// <summary>
    /// Deterministic, label-resolved ARMv7l Thumb-2 code emitter for Stage 2 Layer-0A
    /// video hook inside libOMX.SDP.DVDE.Decoder.so.1.1.0 r-xp zero tail cave.
    /// Zero hardcoded binary blobs — every instruction is assembled cleanly with verified
    /// Thumb-2 encodings, PIC-relative SHM addressing, EABI 8-byte stack alignment,
    /// fail-open 50 ms poll() mailbox, and strict 1:1 restoration support.
    /// </summary>
    internal sealed class Thumb2VideoHookEmitter
    {
        private readonly uint _baseVaddr;
        private readonly List<byte> _code = new List<byte>(1024);
        private readonly Dictionary<string, uint> _labels = new Dictionary<string, uint>();
        private readonly List<Fixup> _fixups = new List<Fixup>();

        private enum FixupKind { BranchW, CondBranchW, Bl, LdrLitPc }
        private readonly struct Fixup
        {
            public readonly int Offset;
            public readonly string Label;
            public readonly FixupKind Kind;
            public readonly int Cond;
            public Fixup(int offset, string label, FixupKind kind, int cond = 0)
            {
                Offset = offset; Label = label; Kind = kind; Cond = cond;
            }
        }

        private Thumb2VideoHookEmitter(uint baseVaddr) => _baseVaddr = baseVaddr;
        private uint CurPc => _baseVaddr + (uint)_code.Count;

        public static EmittedVideoHookPayload Emit(DvdeElfPlan plan)
        {
            if (plan == null || !plan.IsValid)
                throw new InvalidOperationException("Cannot emit Thumb-2 video hook for invalid ELF plan.");

            var a = new Thumb2VideoHookEmitter(plan.CodeCaveFileOffset);
            a.EmitDvHookEntry(plan);
            uint findStartCodeOff = a.CurPc;
            a.EmitFindNextStartCode();
            a.EmitLiteralPool(plan);
            a.ApplyFixups();

            byte[] codeBytes = a._code.ToArray();
            if (codeBytes.Length > plan.CodeCaveCapacity)
                throw new InvalidOperationException($"Emitted Thumb-2 video hook ({codeBytes.Length} B) exceeds r-xp cave ({plan.CodeCaveCapacity} B).");

            byte[] callsitePatch = EncodeThumbBl(plan.HookCallsiteOffset, plan.CodeCaveFileOffset);

            return new EmittedVideoHookPayload
            {
                CallsitePatch4B = callsitePatch,
                CodeCaveBytes = codeBytes,
                CodeCaveVaddr = plan.CodeCaveFileOffset,
                ShmRwVaddr = plan.ShmRwVaddr,
                HookCallsiteOffset = plan.HookCallsiteOffset,
                FindStartCodeOffset = findStartCodeOff
            };
        }

        private void EmitDvHookEntry(DvdeElfPlan plan)
        {
            // Local stack frame layout (56 bytes = 0x38; keeps 8-byte alignment after 12-reg push = 48 B -> 104 B!)
            const int LocRpuPtr = 0x00;
            const int LocRpuLen = 0x04;
            const int LocSpsPtr = 0x08;
            const int LocSpsLen = 0x0C;
            const int LocHasEl = 0x10;
            const int LocHasIdr = 0x14;
            const int LocOrigPtr = 0x18;
            const int LocOrigLen = 0x1C;
            const int LocOutPos = 0x20;
            const int LocSeiIns = 0x24;
            const int LocV4l2Buf = 0x28;
            const int LocRpuHash = 0x2C;
            const int LocIsHvcc = 0x30;
            // Saved incoming args right above local frame:
            const int SaveR0 = 0x38;
            const int SaveR1 = 0x3C;
            const int SaveR2 = 0x40;

            Label("DvHookEntry");
            // Save r0-r7, r9-r11, lr (12 regs = 48 B; r8 = DvdeContext* untouched!)
            EmitPushW(0x4EFF); // r0..r7, r9, r10, r11, lr (bit 8 = r8 omitted because callee-saved & untouched)
            EmitSubSp(0x38);

            // Compute r4 = &DvHookShm (PIC-relative!)
            EmitLdrLitPc(4, "lit_shm_delta");
            Label("pic_shm_anchor");
            EmitAddRegPc(4); // r4 += (pic_shm_anchor + 4) == ShmRwVaddr!

            // Guard 1: SHM enabled?
            EmitLdrImmW(3, 4, DvHookShmLayout.OffEnabled);
            EmitCmpImm(3, 0);
            EmitBCondW(0 /* EQ */, "CallOrigIoctl");

            // Guard 2: codec_id == 9 (OMX_VIDEO_CodingHEVC) or 0x7f000008 (Samsung HEVC)?
            EmitLdrImmW(3, 8, 0x2C);
            EmitCmpImm(3, 9);
            EmitBCondW(0 /* EQ */, "CodecOk");
            EmitMovw(1, 0x0008);
            EmitMovt(1, 0x7F00);
            EmitCmpReg(3, 1);
            EmitBCondW(1 /* NE */, "CallOrigIoctl");

            Label("CodecOk");
            // Load v4l2_buf* (r2), origPtr = [r2 + 0x34], origLen = [r2 + 0x38]
            EmitStrSp(2, LocV4l2Buf);
            EmitLdrImmW(5, 2, 0x34); // r5 = origPtr
            EmitLdrImmW(6, 2, 0x38); // r6 = origLen
            EmitCmpImm(5, 0);
            EmitBCondW(0 /* EQ */, "CallOrigIoctl");
            EmitCmpImm(6, 16);
            EmitBCondW(3 /* CC / LO */, "CallOrigIoctl");
            EmitMovw(1, 0x0000);
            EmitMovt(1, 0x0040); // 4 MB sanity cap
            EmitCmpReg(6, 1);
            EmitBCondW(8 /* HI */, "CallOrigIoctl");

            // Guard 3: atomic lock SHM.InUse (fail-open if another decoder instance is mid-rewrite)
            EmitAddImmW(1, 4, DvHookShmLayout.OffInUse);
            EmitMovsImm(0, 1);
            EmitLdrex(3, 1);
            EmitCmpImm(3, 0);
            EmitBCondW(1 /* NE */, "CallOrigIoctl");
            EmitStrex(3, 0, 1);
            EmitCmpImm(3, 0);
            EmitBCondW(1 /* NE */, "CallOrigIoctl");
            EmitDmbIsh();

            // Increment FramesSeen
            EmitLdrImmW(3, 4, DvHookShmLayout.OffFramesSeen);
            EmitAddsImm(3, 1);
            EmitStrImmW(3, 4, DvHookShmLayout.OffFramesSeen);

            // On frame #1, snapshot origLen & first 16 bytes into SHM diag tail (0x6E0..0x700)
            EmitCmpImm(3, 1);
            EmitBCondW(1 /* NE */, "SkipDiagSnap");
            EmitStrImmW(6, 4, DvHookShmLayout.OffDiagFirstLen);
            EmitAddImmW(0, 4, DvHookShmLayout.OffDiagFirstBytes);
            EmitMovReg(1, 5);
            EmitMovsImm(2, 16);
            EmitBlxAbs(plan.PltMemcpy);
            Label("SkipDiagSnap");

            // Initialize local vars & r6 = origEnd = origPtr + origLen
            EmitStrSp(5, LocOrigPtr);
            EmitStrSp(6, LocOrigLen);
            EmitAddReg(6, 5); // r6 = origEnd
            EmitMovsImm(0, 0);
            EmitStrSp(0, LocRpuPtr);
            EmitStrSp(0, LocRpuLen);
            EmitStrSp(0, LocSpsPtr);
            EmitStrSp(0, LocSpsLen);
            EmitStrSp(0, LocHasEl);
            EmitStrSp(0, LocHasIdr);
            EmitStrSp(0, LocOutPos);
            EmitStrSp(0, LocSeiIns);
            EmitStrSp(0, LocIsHvcc);
            EmitLdrImmW(7, 4, DvHookShmLayout.OffFlags); // r7 = flags

            // === Format Auto-Detection: Annex-B (00 00 01 / 00 00 00 01) vs HVCC (4-byte BE length) ===
            EmitLdrImmW(0, 5, 0);
            EmitRev(0, 0);
            EmitCmpImm(0, 1);
            EmitBCondW(0 /* EQ */, "Pass1AnnexB");
            EmitLsrsImm(1, 0, 8);
            EmitCmpImm(1, 1);
            EmitBCondW(0 /* EQ */, "Pass1AnnexB");
            EmitCmpImm(0, 2);
            EmitBCondW(3 /* LO */, "Pass1AnnexB");
            EmitAddImmW(1, 5, 4);
            EmitAddReg(1, 0);
            EmitCmpReg(1, 5);
            EmitBCondW(3 /* LO */, "Pass1AnnexB"); // overflow guard
            EmitCmpReg(1, 6);
            EmitBCondW(8 /* HI */, "Pass1AnnexB");

            // HVCC 4-byte BE length-prefixed mode!
            EmitMovsImm(0, 1);
            EmitStrSp(0, LocIsHvcc);
            EmitMovw(0, 0x0004);
            EmitMovt(0, 0x8000); // 0x80000004 = HVCC 4-byte length-prefixed indicator
            EmitStrImmW(0, 4, DvHookShmLayout.OffDiagFirstScLen);
            EmitMovReg(10, 5); // r10 = curHvccPos = origPtr

            Label("Pass1HvccLoop");
            EmitAddImmW(9, 10, 4); // r9 = nalStart = curPos + 4
            EmitCmpReg(9, 6);
            EmitBCondW(2 /* CS / HS */, "Pass1Done");
            EmitLdrImmW(2, 10, 0); // r2 = raw LE u32 length
            EmitRev(2, 2);         // r2 = BE nalLen
            EmitCmpImm(2, 2);
            EmitBCondW(3 /* LO */, "Pass1Done");
            EmitAddReg3(10, 9, 2); // r10 = nextPos = nalStart + nalLen
            EmitCmpReg(10, 9);
            EmitBCondW(3 /* LO */, "Pass1Done"); // wrap guard
            EmitCmpReg(10, 6);
            EmitBCondW(8 /* HI */, "Pass1Done");
            EmitMovsImm(11, 0);
            EmitCmpReg(10, 6);
            EmitBCondW(2 /* CS / HS */, "Pass1InspectNal");
            EmitMovsImm(11, 1);
            EmitBW("Pass1InspectNal");

            // === PASS 1 (Annex-B): Fast start-code NAL scanner ===
            Label("Pass1AnnexB");
            EmitMovReg(9, 5);
            EmitMovReg(0, 9);
            EmitMovReg(1, 6);
            EmitBl("FindNextStartCode"); // -> r0 = scPos, r1 = scLen
            EmitStrImmW(1, 4, DvHookShmLayout.OffDiagFirstScLen);
            EmitCmpImm(1, 0);
            EmitBCondW(0 /* EQ */, "ReleaseAndCallIoctl");

            Label("Pass1Loop");
            // r9 = nalStart = scPos + scLen
            EmitAddReg3(9, 0, 1);
            EmitCmpReg(9, 6);
            EmitBCondW(2 /* CS / HS */, "Pass1Done");

            // Find next start code starting from nalStart -> r0 = nextScPos, r1 = nextScLen
            EmitMovReg(0, 9);
            EmitMovReg(1, 6);
            EmitBl("FindNextStartCode");
            // Save (nextScPos, nextScLen) in (r10, r11)
            EmitMovReg(10, 0);
            EmitMovReg(11, 1);

            // nalLen = r10 - r9; nalType = (byte[r9] >> 1) & 0x3F
            EmitSubReg3(2, 10, 9);
            EmitCmpImm(2, 2);
            EmitBCondW(3 /* LO */, "Pass1Next");

            Label("Pass1InspectNal");
            EmitLdrbImmW(3, 9, 0);
            EmitLsrsImm(3, 3, 1);
            EmitAndImmW(3, 3, 0x3F);

            // Record NAL type bit in OffDiagNalMaskLo (0..31) or OffDiagNalMaskHi (32..63)
            EmitMovsImm(0, 1);
            EmitCmpImm(3, 32);
            EmitBCondW(2 /* CS / HS */, "DiagHiBit");
            EmitLslRegW(0, 0, 3);
            EmitLdrImmW(1, 4, DvHookShmLayout.OffDiagNalMaskLo);
            EmitOrrRegW(1, 1, 0);
            EmitStrImmW(1, 4, DvHookShmLayout.OffDiagNalMaskLo);
            EmitBW("DiagMaskDone");
            Label("DiagHiBit");
            EmitSubImmW(1, 3, 32);
            EmitLslRegW(0, 0, 1);
            EmitLdrImmW(1, 4, DvHookShmLayout.OffDiagNalMaskHi);
            EmitOrrRegW(1, 1, 0);
            EmitStrImmW(1, 4, DvHookShmLayout.OffDiagNalMaskHi);
            Label("DiagMaskDone");

            // Check NAL 62 (UNSPEC62 DV RPU)
            EmitCmpImm(3, 62);
            EmitBCondW(1 /* NE */, "P1ChkEl");
            EmitStrSp(9, LocRpuPtr);
            EmitStrSp(2, LocRpuLen);
            EmitBW("Pass1Next");

            Label("P1ChkEl");
            EmitCmpImm(3, 63);
            EmitBCondW(1 /* NE */, "P1ChkSps");
            EmitMovsImm(0, 1);
            EmitStrSp(0, LocHasEl);
            EmitBW("Pass1Next");

            Label("P1ChkSps");
            EmitCmpImm(3, 33);
            EmitBCondW(1 /* NE */, "P1ChkIdr");
            EmitStrSp(9, LocSpsPtr);
            EmitStrSp(2, LocSpsLen);
            EmitBW("Pass1Next");

            Label("P1ChkIdr");
            // IDR_W_RADL(19), IDR_N_LP(20), CRA_NUT(21)
            EmitCmpImm(3, 19);
            EmitBCondW(3 /* LO */, "Pass1Next");
            EmitCmpImm(3, 21);
            EmitBCondW(8 /* HI */, "Pass1Next");
            EmitMovsImm(0, 1);
            EmitStrSp(0, LocHasIdr);

            Label("Pass1Next");
            EmitCmpImm(11, 0);
            EmitBCondW(0 /* EQ */, "Pass1Done");
            EmitLdrSp(0, LocIsHvcc);
            EmitCmpImm(0, 0);
            EmitBCondW(1 /* NE */, "Pass1HvccLoop");
            EmitMovReg(0, 10);
            EmitMovReg(1, 11);
            EmitBW("Pass1Loop");

            Label("Pass1Done");
            // Fast-path exit for normal non-DV HEVC (SDR / HDR10 / HDR10+): 0 IPC, 0 alloc!
            EmitLdrSp(0, LocRpuLen);
            EmitCmpImm(0, 0);
            EmitBCondW(1 /* NE */, "HasRpu");
            EmitLdrSp(1, LocHasEl);
            EmitCmpImm(1, 0);
            EmitBCondW(0 /* EQ */, "ReleaseAndCallIoctl");
            EmitTstImmW(7, DvHookShmLayout.FlagStripProfile7El);
            EmitBCondW(0 /* EQ */, "ReleaseAndCallIoctl");
            EmitBW("PrepareRewrite");

            // === RPU FNV-1a Hash + 0-IPC Cache Check + Lock-Free Mailbox Miss ===
            Label("HasRpu");
            EmitMovw(1, DvHookShmLayout.MaxReqRpuBytes);
            EmitCmpReg(0, 1);
            EmitBCondW(8 /* HI */, "ReleaseAndCallIoctl"); // oversized RPU -> fail-open

            // Compute FNV-1a 32-bit hash over rpuPtr[0..rpuLen]
            EmitLdrSp(1, LocRpuPtr); // r1 = p
            EmitAddReg3(2, 1, 0);    // r2 = end
            EmitLdrLitPc(3, "lit_fnv_offset"); // r3 = 0x811c9dc5
            EmitLdrLitPc(10, "lit_fnv_prime"); // r10 = 0x01000193

            Label("FnvLoop");
            EmitCmpReg(1, 2);
            EmitBCondW(2 /* HS */, "FnvDone");
            EmitLdrbPostInc(11, 1, 1);
            EmitEorRegW(3, 3, 11);
            EmitMulW(3, 3, 10);
            EmitBW("FnvLoop");

            Label("FnvDone");
            EmitStrSp(3, LocRpuHash);

            // Check shot cache hit: CachedRpuHash == r3 && CachedRpuLen == r0
            EmitLdrImmW(1, 4, DvHookShmLayout.OffCachedRpuHash);
            EmitCmpReg(1, 3);
            EmitBCondW(1 /* NE */, "CacheMiss");
            EmitLdrImmW(1, 4, DvHookShmLayout.OffCachedRpuLen);
            EmitCmpReg(1, 0);
            EmitBCondW(1 /* NE */, "CacheMiss");

            // If Profile 5 IDR carries an SPS and CachedSpsLen is still 0 (e.g. earlier non-IDR cached same RPU),
            // trigger a single CacheMiss so C# patches and caches the 9/16/9 SPS VUI!
            EmitTstImmW(7, DvHookShmLayout.FlagEnableProfile5Vui);
            EmitBCondW(0 /* EQ */, "CacheHitOk");
            EmitLdrSp(1, LocSpsLen);
            EmitCmpImm(1, 0);
            EmitBCondW(0 /* EQ */, "CacheHitOk");
            EmitLdrImmW(1, 4, DvHookShmLayout.OffCachedProfileKind);
            EmitCmpImm(1, (int)DvProfileKind.Profile5IptPqc2);
            EmitBCondW(1 /* NE */, "CacheHitOk");
            EmitLdrImmW(1, 4, DvHookShmLayout.OffCachedSpsLen);
            EmitCmpImm(1, 0);
            EmitBCondW(0 /* EQ */, "CacheMiss");

            Label("CacheHitOk");
            // Cache Hit! (0 IPC, ~5 us)
            EmitLdrImmW(1, 4, DvHookShmLayout.OffFramesCacheHit);
            EmitAddsImm(1, 1);
            EmitStrImmW(1, 4, DvHookShmLayout.OffFramesCacheHit);
            EmitBW("PrepareRewrite");

            // Cache Miss: publish RPU (+ optional SPS) into SHM mailbox and wait up to 50 ms
            Label("CacheMiss");
            EmitLdrImmW(1, 4, DvHookShmLayout.OffFramesIpcMiss);
            EmitAddsImm(1, 1);
            EmitStrImmW(1, 4, DvHookShmLayout.OffFramesIpcMiss);

            // SDP_OSAL_Memcpy(r4 + OffReqRpuBuf, rpuPtr, rpuLen)
            EmitAddImmW(0, 4, DvHookShmLayout.OffReqRpuBuf);
            EmitLdrSp(1, LocRpuPtr);
            EmitLdrSp(2, LocRpuLen);
            EmitBlxAbs(plan.PltMemcpy);

            // Optional SPS copy for Profile 5 VUI patching
            EmitLdrSp(2, LocSpsLen);
            EmitCmpImm(2, 0);
            EmitBCondW(0 /* EQ */, "SkipSpsCopy");
            EmitMovw(1, DvHookShmLayout.MaxReqSpsBytes);
            EmitCmpReg(2, 1);
            EmitBCondW(8 /* HI */, "SkipSpsCopy");
            EmitAddImmW(0, 4, DvHookShmLayout.OffReqSpsBuf);
            EmitLdrSp(1, LocSpsPtr);
            EmitBlxAbs(plan.PltMemcpy);
            EmitLdrSp(2, LocSpsLen);
            EmitStrImmW(2, 4, DvHookShmLayout.OffReqSpsLen);
            EmitBW("PublishReq");

            Label("SkipSpsCopy");
            EmitMovsImm(0, 0);
            EmitStrImmW(0, 4, DvHookShmLayout.OffReqSpsLen);

            Label("PublishReq");
            EmitLdrSp(0, LocRpuHash);
            EmitStrImmW(0, 4, DvHookShmLayout.OffReqRpuHash);
            EmitLdrSp(0, LocRpuLen);
            EmitStrImmW(0, 4, DvHookShmLayout.OffReqRpuLen);
            EmitLdrSp(0, LocHasEl);
            EmitStrImmW(0, 4, DvHookShmLayout.OffReqHasEl);
            EmitDmbIsh();

            // Increment ReqSeq -> r9 = targetSeq
            EmitLdrImmW(9, 4, DvHookShmLayout.OffReqSeq);
            EmitAddImmW(9, 9, 1);
            EmitStrImmW(9, 4, DvHookShmLayout.OffReqSeq);

            // Wait loop: up to 50 x 1 ms via poll(NULL, 0, 1) -> zero busy-spin!
            EmitMovsImm(10, 50);
            Label("WaitRespLoop");
            EmitDmbIsh();
            EmitLdrImmW(0, 4, DvHookShmLayout.OffRespSeq);
            EmitCmpReg(0, 9);
            EmitBCondW(0 /* EQ */, "PrepareRewrite");
            EmitCmpImm(10, 0);
            EmitBCondW(0 /* EQ */, "IpcTimeout");
            EmitSubImmW(10, 10, 1);
            EmitMovsImm(0, 0);
            EmitMovsImm(1, 0);
            EmitMovsImm(2, 1);
            EmitBlxAbs(plan.PltPoll);
            EmitBW("WaitRespLoop");

            Label("IpcTimeout");
            EmitLdrImmW(0, 4, DvHookShmLayout.OffFramesTimeout);
            EmitAddsImm(0, 1);
            EmitStrImmW(0, 4, DvHookShmLayout.OffFramesTimeout);
            EmitBW("ReleaseAndCallIoctl"); // Fail-open!

            // === PASS 2: Assemble clean Annex-B frame into reusable OutBufPtr ===
            Label("PrepareRewrite");
            // If Profile 5 (CachedProfileKind == 4) and FlagEnableProfile5Vui == 0 -> passthrough!
            EmitLdrImmW(0, 4, DvHookShmLayout.OffCachedProfileKind);
            EmitCmpImm(0, (int)DvProfileKind.Profile5IptPqc2);
            EmitBCondW(1 /* NE */, "EnsureOutBuf");
            EmitTstImmW(7, DvHookShmLayout.FlagEnableProfile5Vui);
            EmitBCondW(0 /* EQ */, "ReleaseAndCallIoctl");

            Label("EnsureOutBuf");
            // needCap = origLen + 512
            EmitLdrSp(0, LocOrigLen);
            EmitAddImmW(0, 0, 512);
            EmitLdrImmW(1, 4, DvHookShmLayout.OffOutBufPtr);
            EmitLdrImmW(2, 4, DvHookShmLayout.OffOutBufCap);
            EmitCmpImm(1, 0);
            EmitBCondW(0 /* EQ */, "AllocOutBuf");
            EmitCmpReg(2, 0);
            EmitBCondW(2 /* HS */, "OutBufReady");

            // Free old OutBufPtr before growing
            EmitMovReg(0, 1);
            EmitBlxAbs(plan.PltFree);
            EmitMovsImm(0, 0);
            EmitStrImmW(0, 4, DvHookShmLayout.OffOutBufPtr);
            EmitStrImmW(0, 4, DvHookShmLayout.OffOutBufCap);

            Label("AllocOutBuf");
            EmitLdrSp(9, LocOrigLen);
            EmitAddImmW(9, 9, 0x0F00); // +3840 B growth headroom (fits 12-bit ADDW imm12)
            EmitMovw(1, 0x0000);
            EmitMovt(1, 0x0008); // min 512 KB to avoid repeated reallocs
            EmitCmpReg(9, 1);
            EmitBCondW(2 /* HS */, "DoMalloc");
            EmitMovReg(9, 1);

            Label("DoMalloc");
            EmitMovReg(0, 9);
            EmitBlxAbs(plan.PltMalloc);
            EmitCmpImm(0, 0);
            EmitBCondW(0 /* EQ */, "ReleaseAndCallIoctl"); // OOM fail-open
            EmitStrImmW(0, 4, DvHookShmLayout.OffOutBufPtr);
            EmitStrImmW(9, 4, DvHookShmLayout.OffOutBufCap);

            Label("OutBufReady");
            // Re-scan NALs (HVCC or Annex-B) and copy transformed frame into OutBufPtr
            EmitLdrSp(0, LocIsHvcc);
            EmitCmpImm(0, 0);
            EmitBCondW(0 /* EQ */, "Pass2AnnexBInit");
            EmitMovReg(10, 5); // r10 = curHvccPos = origPtr

            Label("Pass2HvccLoop");
            EmitMovReg(9, 10); // r9 = nalBlockStart (includes 4-byte BE length prefix)
            EmitAddImmW(0, 9, 4); // r0 = nalStart
            EmitCmpReg(0, 6);
            EmitBCondW(2 /* CS / HS */, "Pass2Done");
            EmitLdrImmW(2, 9, 0);
            EmitRev(2, 2); // r2 = nalLen
            EmitCmpImm(2, 2);
            EmitBCondW(3 /* LO */, "Pass2Done");
            EmitAddReg3(10, 0, 2); // r10 = nextPos
            EmitCmpReg(10, 0);
            EmitBCondW(3 /* LO */, "Pass2Done"); // wrap guard
            EmitCmpReg(10, 6);
            EmitBCondW(8 /* HI */, "Pass2Done");
            EmitLdrbImmW(3, 0, 0);
            EmitLsrsImm(3, 3, 1);
            EmitAndImmW(3, 3, 0x3F);
            EmitMovsImm(11, 0);
            EmitCmpReg(10, 6);
            EmitBCondW(2 /* CS / HS */, "Pass2Dispatch");
            EmitMovsImm(11, 1);
            EmitBW("Pass2Dispatch");

            Label("Pass2AnnexBInit");
            EmitMovReg(0, 5);
            EmitMovReg(1, 6);
            EmitBl("FindNextStartCode"); // -> r0 = scPos, r1 = scLen
            EmitCmpImm(1, 0);
            EmitBCondW(0 /* EQ */, "ReleaseAndCallIoctl");

            Label("Pass2Loop");
            // Preserve scPos in r9, scLen in r11 -> find next start code from scPos + scLen
            EmitMovReg(9, 0);
            EmitAddReg3(0, 0, 1); // nalStart
            EmitCmpReg(0, 6);
            EmitBCondW(2 /* HS */, "Pass2Done");

            // Save nalStart on r11 temporarily, read nalType into r3 before FindNextStartCode
            EmitLdrbImmW(3, 0, 0);
            EmitLsrsImm(3, 3, 1);
            EmitAndImmW(3, 3, 0x3F);
            EmitStrSp(3, LocRpuHash); // reuse LocRpuHash slot as curNalType!

            EmitMovReg(1, 6);
            EmitBl("FindNextStartCode"); // r0 = nextScPos, r1 = nextScLen
            EmitMovReg(10, 0);           // r10 = nextScPos
            EmitMovReg(11, 1);           // r11 = nextScLen

            // r3 = curNalType
            EmitLdrSp(3, LocRpuHash);

            Label("Pass2Dispatch");

            // 1. Strip UNSPEC62?
            EmitCmpImm(3, 62);
            EmitBCondW(1 /* NE */, "P2ChkEl");
            EmitTstImmW(7, DvHookShmLayout.FlagStripDvRpu);
            EmitBCondW(1 /* NE */, "Pass2Next");

            Label("P2ChkEl");
            // 2. Strip UNSPEC63?
            EmitCmpImm(3, 63);
            EmitBCondW(1 /* NE */, "P2ChkSps");
            EmitTstImmW(7, DvHookShmLayout.FlagStripProfile7El);
            EmitBCondW(1 /* NE */, "Pass2Next");

            Label("P2ChkSps");
            // 3. Replace Profile 5 SPS (NAL 33) with patched 9/16/9 SPS?
            EmitCmpImm(3, 33);
            EmitBCondW(1 /* NE */, "P2ChkVcl");
            EmitLdrImmW(0, 4, DvHookShmLayout.OffCachedProfileKind);
            EmitCmpImm(0, (int)DvProfileKind.Profile5IptPqc2);
            EmitBCondW(1 /* NE */, "P2CopyOrigNal");
            EmitLdrImmW(2, 4, DvHookShmLayout.OffCachedSpsLen);
            EmitCmpImm(2, 0);
            EmitBCondW(0 /* EQ */, "P2CopyOrigNal");
            // Append CachedSpsBuf[0..CachedSpsLen] (convert 4B start-code -> BE length if HVCC!)
            EmitLdrImmW(0, 4, DvHookShmLayout.OffOutBufPtr);
            EmitLdrSp(1, LocOutPos);
            EmitAddReg(0, 1);
            EmitAddImmW(1, 4, DvHookShmLayout.OffCachedSpsBuf);
            EmitBlxAbs(plan.PltMemcpy);
            EmitLdrSp(0, LocIsHvcc);
            EmitCmpImm(0, 0);
            EmitBCondW(0 /* EQ */, "P2SpsAdvance");
            EmitLdrImmW(0, 4, DvHookShmLayout.OffOutBufPtr);
            EmitLdrSp(1, LocOutPos);
            EmitAddReg(0, 1);
            EmitLdrImmW(2, 4, DvHookShmLayout.OffCachedSpsLen);
            EmitSubImmW(2, 2, 4);
            EmitRev(2, 2);
            EmitStrImmW(2, 0, 0);
            Label("P2SpsAdvance");
            EmitLdrSp(1, LocOutPos);
            EmitLdrImmW(2, 4, DvHookShmLayout.OffCachedSpsLen);
            EmitAddReg(1, 2);
            EmitStrSp(1, LocOutPos);
            EmitBW("Pass2Next");

            Label("P2ChkVcl");
            // 4. Before first VCL (nalType < 32), inject CachedSeiBuf (ST 2094-40 or P5 MDCV+CLL on IDR/CRA)
            EmitCmpImm(3, 32);
            EmitBCondW(2 /* HS */, "P2CopyOrigNal");
            EmitLdrSp(0, LocSeiIns);
            EmitCmpImm(0, 0);
            EmitBCondW(1 /* NE */, "P2CopyOrigNal");
            EmitLdrImmW(2, 4, DvHookShmLayout.OffCachedSeiLen);
            EmitCmpImm(2, 0);
            EmitBCondW(0 /* EQ */, "P2CopyOrigNal");
            // For Profile 5, inject static MDCV+CLL only on IDR/CRA
            EmitLdrImmW(0, 4, DvHookShmLayout.OffCachedProfileKind);
            EmitCmpImm(0, (int)DvProfileKind.Profile5IptPqc2);
            EmitBCondW(1 /* NE */, "P2DoInjectSei");
            EmitLdrSp(0, LocHasIdr);
            EmitCmpImm(0, 0);
            EmitBCondW(0 /* EQ */, "P2CopyOrigNal");

            Label("P2DoInjectSei");
            EmitLdrImmW(0, 4, DvHookShmLayout.OffOutBufPtr);
            EmitLdrSp(1, LocOutPos);
            EmitAddReg(0, 1);
            EmitAddImmW(1, 4, DvHookShmLayout.OffCachedSeiBuf);
            EmitBlxAbs(plan.PltMemcpy);
            EmitLdrSp(0, LocIsHvcc);
            EmitCmpImm(0, 0);
            EmitBCondW(0 /* EQ */, "P2SeiAdvance");
            EmitLdrImmW(0, 4, DvHookShmLayout.OffOutBufPtr);
            EmitLdrSp(1, LocOutPos);
            EmitAddReg(0, 1);
            EmitLdrImmW(2, 4, DvHookShmLayout.OffCachedSeiLen);
            EmitSubImmW(2, 2, 4);
            EmitRev(2, 2);
            EmitStrImmW(2, 0, 0);
            Label("P2SeiAdvance");
            EmitLdrSp(1, LocOutPos);
            EmitLdrImmW(2, 4, DvHookShmLayout.OffCachedSeiLen);
            EmitAddReg(1, 2);
            EmitStrSp(1, LocOutPos);
            EmitMovsImm(0, 1);
            EmitStrSp(0, LocSeiIns);

            Label("P2CopyOrigNal");
            // Copy [r9 .. r10] (original start-code + NAL payload) to OutBufPtr + outPos
            EmitSubReg3(2, 10, 9); // chunkLen
            EmitCmpImm(2, 0);
            EmitBCondW(0 /* EQ */, "Pass2Next");
            EmitLdrImmW(0, 4, DvHookShmLayout.OffOutBufPtr);
            EmitLdrSp(1, LocOutPos);
            EmitAddReg(0, 1);
            EmitMovReg(1, 9);
            EmitBlxAbs(plan.PltMemcpy);
            EmitLdrSp(1, LocOutPos);
            EmitSubReg3(2, 10, 9);
            EmitAddReg(1, 2);
            EmitStrSp(1, LocOutPos);

            Label("Pass2Next");
            EmitCmpImm(11, 0);
            EmitBCondW(0 /* EQ */, "Pass2Done");
            EmitLdrSp(0, LocIsHvcc);
            EmitCmpImm(0, 0);
            EmitBCondW(1 /* NE */, "Pass2HvccLoop");
            EmitMovReg(0, 10);
            EmitMovReg(1, 11);
            EmitBW("Pass2Loop");

            Label("Pass2Done");
            EmitLdrSp(3, LocOutPos);
            EmitCmpImm(3, 8);
            EmitBCondW(3 /* LO */, "ReleaseAndCallIoctl");

            // Update telemetry counters
            EmitLdrImmW(0, 4, DvHookShmLayout.OffFramesDvRewritten);
            EmitAddsImm(0, 1);
            EmitStrImmW(0, 4, DvHookShmLayout.OffFramesDvRewritten);
            EmitStrImmW(0, 4, DvHookShmLayout.OffLastDvActivity);

            // Swap v4l2_buf.m.userptr & length -> invoke synchronous ioctl(VIDIOC_QBUF) -> restore v4l2_buf!
            EmitLdrSp(2, LocV4l2Buf);
            EmitLdrImmW(0, 4, DvHookShmLayout.OffOutBufPtr);
            EmitStrImmW(0, 2, 0x34); // m.userptr = OutBufPtr
            EmitStrImmW(3, 2, 0x38); // length = outPos

            EmitLdrSp(0, SaveR0);
            EmitLdrSp(1, SaveR1);
            EmitBlxAbs(plan.PltIoctl);
            EmitStrSp(0, SaveR0); // save return code

            // Restore original v4l2_buf fields
            EmitLdrSp(2, LocV4l2Buf);
            EmitLdrSp(0, LocOrigPtr);
            EmitLdrSp(1, LocOrigLen);
            EmitStrImmW(0, 2, 0x34);
            EmitStrImmW(1, 2, 0x38);

            // Release SHM.InUse lock and return ioctl result!
            EmitDmbIsh();
            EmitMovsImm(3, 0);
            EmitStrImmW(3, 4, DvHookShmLayout.OffInUse);
            EmitAddSp(0x38);
            EmitPopW(0x8EFF); // pop r0..r7, r9..r11, pc

            // === Fail-open / non-DV exit paths ===
            Label("ReleaseAndCallIoctl");
            EmitDmbIsh();
            EmitMovsImm(3, 0);
            EmitStrImmW(3, 4, DvHookShmLayout.OffInUse);

            Label("CallOrigIoctl");
            EmitLdrSp(0, SaveR0);
            EmitLdrSp(1, SaveR1);
            EmitLdrSp(2, SaveR2);
            EmitBlxAbs(plan.PltIoctl);
            EmitStrSp(0, SaveR0);
            EmitAddSp(0x38);
            EmitPopW(0x8EFF); // pop r0..r7, r9..r11, pc
        }

        /// <summary>
        /// Leaf helper: FindNextStartCode(r0 = cur, r1 = end) -> (r0 = scPos, r1 = scLen (3 or 4, or 0 if none)).
        /// Clobbers only r0..r3, preserves r4..r11 and lr.
        /// </summary>
        private void EmitFindNextStartCode()
        {
            Label("FindNextStartCode");
            // r2 = p = cur; r3 = limit = end - 3
            EmitMovReg(2, 0);
            EmitSubImmW(3, 1, 3);
            EmitCmpReg(2, 3);
            EmitBCondW(8 /* HI */, "FnscNone");

            Label("FnscLoop");
            EmitCmpReg(2, 3);
            EmitBCondW(8 /* HI */, "FnscNone");
            EmitLdrbImmW(1, 2, 0);
            EmitCmpImm(1, 0);
            EmitBCondW(1 /* NE */, "FnscStep");
            EmitLdrbImmW(1, 2, 1);
            EmitCmpImm(1, 0);
            EmitBCondW(1 /* NE */, "FnscStep");
            EmitLdrbImmW(1, 2, 2);
            EmitCmpImm(1, 1);
            EmitBCondW(0 /* EQ */, "FnscFound");

            Label("FnscStep");
            EmitAddsImm(2, 1);
            EmitBW("FnscLoop");

            Label("FnscFound");
            // If p > cur && *(p - 1) == 0 -> 4-byte start code (p - 1, 4), else 3-byte (p, 3)
            EmitCmpReg(2, 0);
            EmitBCondW(9 /* LS */, "Fnsc3");
            EmitSubImmW(1, 2, 1);
            EmitLdrbImmW(3, 1, 0);
            EmitCmpImm(3, 0);
            EmitBCondW(1 /* NE */, "Fnsc3");
            EmitMovReg(0, 1);
            EmitMovsImm(1, 4);
            EmitBxLr();

            Label("Fnsc3");
            EmitMovReg(0, 2);
            EmitMovsImm(1, 3);
            EmitBxLr();

            Label("FnscNone");
            // Return (end = limit + 3, 0)
            EmitAddImmW(0, 3, 3);
            EmitMovsImm(1, 0);
            EmitBxLr();
        }

        private void EmitLiteralPool(DvdeElfPlan plan)
        {
            while ((_code.Count & 3) != 0) EmitU16(0xBF00); // nop align 4
            uint picAnchorPc = _labels["pic_shm_anchor"] + 4u;
            uint shmDelta = plan.ShmRwVaddr - picAnchorPc;

            Label("lit_shm_delta"); EmitU32(shmDelta);
            Label("lit_fnv_offset"); EmitU32(0x811C9DC5u);
            Label("lit_fnv_prime"); EmitU32(0x01000193u);
        }

        // ==================== Thumb-2 Instruction Encoders ====================

        private void Label(string name) => _labels[name] = CurPc;

        private void EmitU16(ushort v) { _code.Add((byte)(v & 0xFF)); _code.Add((byte)(v >> 8)); }
        private void EmitU32(uint v)
        {
            _code.Add((byte)(v & 0xFF)); _code.Add((byte)((v >> 8) & 0xFF));
            _code.Add((byte)((v >> 16) & 0xFF)); _code.Add((byte)((v >> 24) & 0xFF));
        }
        private void EmitW(ushort hw1, ushort hw2) { EmitU16(hw1); EmitU16(hw2); }

        private void EmitPushW(ushort regMask) => EmitW(0xE92D, regMask);
        private void EmitPopW(ushort regMask) => EmitW(0xE8BD, regMask);
        private void EmitSubSp(int immBytes) => EmitU16((ushort)(0xB080 | ((immBytes >> 2) & 0x7F)));
        private void EmitAddSp(int immBytes) => EmitU16((ushort)(0xB000 | ((immBytes >> 2) & 0x7F)));
        private void EmitBxLr() => EmitU16(0x4770);
        private void EmitDmbIsh() => EmitW(0xF3BF, 0x8F5B); // dmb ish

        private void EmitMovsImm(int rd, int imm8)
        {
            if (rd < 8) EmitU16((ushort)(0x2000 | (rd << 8) | (imm8 & 0xFF)));
            else EmitW(0xF04F, (ushort)((rd << 8) | (imm8 & 0xFF))); // mov.w rd, #imm8
        }

        private void EmitMovReg(int rd, int rm)
        {
            // T1 MOV (register): 01000110 D Rm(4) Rd(3)
            EmitU16((ushort)(0x4600 | ((rd & 8) << 4) | ((rm & 0xF) << 3) | (rd & 7)));
        }

        private void EmitAddRegPc(int rd)
        {
            // T2 ADD rd, pc (rm=15): 01000100 D 1111 Rd(3)
            EmitU16((ushort)(0x4478 | ((rd & 8) << 4) | (rd & 7)));
        }

        private void EmitAddReg(int rd, int rm)
        {
            // T2 ADD rd, rm: 01000100 D Rm(4) Rd(3)
            EmitU16((ushort)(0x4400 | ((rd & 8) << 4) | ((rm & 0xF) << 3) | (rd & 7)));
        }

        private void EmitAddReg3(int rd, int rn, int rm)
        {
            // T3 ADD.W rd, rn, rm: 11101011 0000 Rn | 0 000 Rd 00 00 Rm
            EmitW((ushort)(0xEB00 | (rn & 0xF)), (ushort)((rd << 8) | (rm & 0xF)));
        }

        private void EmitSubReg3(int rd, int rn, int rm)
        {
            // T2 SUB.W rd, rn, rm: 11101011 1010 Rn | 0 000 Rd 00 00 Rm
            EmitW((ushort)(0xEBA0 | (rn & 0xF)), (ushort)((rd << 8) | (rm & 0xF)));
        }

        private void EmitAddsImm(int rd, int imm8) => EmitU16((ushort)(0x3000 | ((rd & 7) << 8) | (imm8 & 0xFF)));

        private void EmitAddImmW(int rd, int rn, int imm12)
        {
            if (imm12 < 0 || imm12 > 4095) throw new ArgumentOutOfRangeException(nameof(imm12));
            // T4 ADDW rd, rn, #imm12 (0..4095)
            int i = (imm12 >> 11) & 1;
            int imm3 = (imm12 >> 8) & 7;
            int imm8 = imm12 & 0xFF;
            EmitW((ushort)(0xF200 | (i << 10) | (rn & 0xF)), (ushort)((imm3 << 12) | ((rd & 0xF) << 8) | imm8));
        }

        private void EmitSubImmW(int rd, int rn, int imm12)
        {
            if (imm12 < 0 || imm12 > 4095) throw new ArgumentOutOfRangeException(nameof(imm12));
            // T4 SUBW rd, rn, #imm12 (0..4095)
            int i = (imm12 >> 11) & 1;
            int imm3 = (imm12 >> 8) & 7;
            int imm8 = imm12 & 0xFF;
            EmitW((ushort)(0xF2A0 | (i << 10) | (rn & 0xF)), (ushort)((imm3 << 12) | ((rd & 0xF) << 8) | imm8));
        }

        private void EmitMovw(int rd, ushort imm16)
        {
            int imm4 = (imm16 >> 12) & 0xF;
            int i = (imm16 >> 11) & 1;
            int imm3 = (imm16 >> 8) & 7;
            int imm8 = imm16 & 0xFF;
            EmitW((ushort)(0xF240 | (i << 10) | imm4), (ushort)((imm3 << 12) | ((rd & 0xF) << 8) | imm8));
        }

        private void EmitMovt(int rd, ushort imm16)
        {
            int imm4 = (imm16 >> 12) & 0xF;
            int i = (imm16 >> 11) & 1;
            int imm3 = (imm16 >> 8) & 7;
            int imm8 = imm16 & 0xFF;
            EmitW((ushort)(0xF2C0 | (i << 10) | imm4), (ushort)((imm3 << 12) | ((rd & 0xF) << 8) | imm8));
        }

        private void EmitCmpImm(int rn, int imm8)
        {
            if (rn < 8) EmitU16((ushort)(0x2800 | (rn << 8) | (imm8 & 0xFF)));
            else EmitW((ushort)(0xF1B0 | (rn & 0xF)), (ushort)(0x0F00 | (imm8 & 0xFF)));
        }

        private void EmitCmpReg(int rn, int rm)
        {
            if (rn < 8 && rm < 8) EmitU16((ushort)(0x4280 | (rm << 3) | rn));
            else EmitU16((ushort)(0x4500 | ((rn & 8) << 4) | ((rm & 0xF) << 3) | (rn & 7)));
        }

        private void EmitTstImmW(int rn, uint imm8) => EmitW((ushort)(0xF010 | (rn & 0xF)), (ushort)(0x0F00u | (imm8 & 0xFFu)));
        private void EmitAndImmW(int rd, int rn, uint imm8) => EmitW((ushort)(0xF000 | (rn & 0xF)), (ushort)(((uint)(rd & 0xF) << 8) | (imm8 & 0xFFu)));
        private void EmitLsrsImm(int rd, int rm, int shift) => EmitU16((ushort)(0x0800 | ((shift & 0x1F) << 6) | ((rm & 7) << 3) | (rd & 7)));
        private void EmitRev(int rd, int rm) => EmitU16((ushort)(0xBA00 | ((rm & 7) << 3) | (rd & 7)));
        private void EmitEorRegW(int rd, int rn, int rm) => EmitW((ushort)(0xEA80 | (rn & 0xF)), (ushort)(((rd & 0xF) << 8) | (rm & 0xF)));
        private void EmitOrrRegW(int rd, int rn, int rm) => EmitW((ushort)(0xEA40 | (rn & 0xF)), (ushort)(((rd & 0xF) << 8) | (rm & 0xF)));
        private void EmitLslRegW(int rd, int rn, int rm) => EmitW((ushort)(0xFA00 | (rn & 0xF)), (ushort)(0xF000 | ((rd & 0xF) << 8) | (rm & 0xF)));
        private void EmitMulW(int rd, int rn, int rm) => EmitW((ushort)(0xFB00 | (rn & 0xF)), (ushort)(0xF000 | ((rd & 0xF) << 8) | (rm & 0xF)));

        private void EmitLdrImmW(int rt, int rn, int imm12) => EmitW((ushort)(0xF8D0 | (rn & 0xF)), (ushort)(((rt & 0xF) << 12) | (imm12 & 0xFFF)));
        private void EmitStrImmW(int rt, int rn, int imm12) => EmitW((ushort)(0xF8C0 | (rn & 0xF)), (ushort)(((rt & 0xF) << 12) | (imm12 & 0xFFF)));
        private void EmitLdrbImmW(int rt, int rn, int imm12) => EmitW((ushort)(0xF890 | (rn & 0xF)), (ushort)(((rt & 0xF) << 12) | (imm12 & 0xFFF)));
        private void EmitLdrbPostInc(int rt, int rn, int imm8) => EmitW((ushort)(0xF810 | (rn & 0xF)), (ushort)(((rt & 0xF) << 12) | 0x0B00 | (imm8 & 0xFF)));

        private void EmitLdrSp(int rt, int off) => EmitLdrImmW(rt, 13, off);
        private void EmitStrSp(int rt, int off) => EmitStrImmW(rt, 13, off);

        private void EmitLdrex(int rt, int rn) => EmitW((ushort)(0xE850 | (rn & 0xF)), (ushort)(((rt & 0xF) << 12) | 0x0F00));
        private void EmitStrex(int rd, int rt, int rn) => EmitW((ushort)(0xE840 | (rn & 0xF)), (ushort)(((rt & 0xF) << 12) | ((rd & 0xF) << 8)));

        private void EmitLdrLitPc(int rt, string label)
        {
            _fixups.Add(new Fixup(_code.Count, label, FixupKind.LdrLitPc, rt));
            EmitW(0xF8DF, (ushort)((rt & 0xF) << 12)); // placeholder ldr.w rt, [pc, #imm12]
        }

        private void EmitBW(string label)
        {
            _fixups.Add(new Fixup(_code.Count, label, FixupKind.BranchW));
            EmitW(0xF000, 0x9000);
        }

        private void EmitBCondW(int cond, string label)
        {
            _fixups.Add(new Fixup(_code.Count, label, FixupKind.CondBranchW, cond));
            EmitW((ushort)(0xF000 | ((cond & 0xF) << 6)), 0x8000);
        }

        private void EmitBl(string label)
        {
            _fixups.Add(new Fixup(_code.Count, label, FixupKind.Bl));
            EmitW(0xF000, 0xD000);
        }

        private void EmitBlxAbs(uint targetArmVaddr)
        {
            byte[] b = EncodeThumbBlx(CurPc, targetArmVaddr);
            for (int i = 0; i < 4; i++) _code.Add(b[i]);
        }

        private void ApplyFixups()
        {
            foreach (var fx in _fixups)
            {
                uint srcPc = _baseVaddr + (uint)fx.Offset;
                uint dst = _labels[fx.Label];
                byte[] patched;

                if (fx.Kind == FixupKind.BranchW)
                {
                    patched = EncodeThumbBW(srcPc, dst);
                }
                else if (fx.Kind == FixupKind.CondBranchW)
                {
                    patched = EncodeThumbBCondW(srcPc, dst, fx.Cond);
                }
                else if (fx.Kind == FixupKind.Bl)
                {
                    patched = EncodeThumbBl(srcPc, dst);
                }
                else // LdrLitPc
                {
                    uint alignedPc = (srcPc + 4u) & ~3u;
                    int delta = (int)(dst - alignedPc);
                    if (delta < 0 || delta > 4095)
                        throw new InvalidOperationException($"LdrLitPc out of range for {fx.Label}: delta={delta}");
                    ushort hw1 = 0xF8DF; // U=1 (add)
                    ushort hw2 = (ushort)(((fx.Cond & 0xF) << 12) | (delta & 0xFFF));
                    patched = new[] { (byte)(hw1 & 0xFF), (byte)(hw1 >> 8), (byte)(hw2 & 0xFF), (byte)(hw2 >> 8) };
                }

                for (int i = 0; i < 4; i++) _code[fx.Offset + i] = patched[i];
            }
        }

        public static byte[] EncodeThumbBl(uint pc, uint targetThumb)
        {
            int delta = (int)targetThumb - (int)(pc + 4u);
            if ((delta & 1) != 0 || delta < -(1 << 24) || delta >= (1 << 24))
                throw new ArgumentOutOfRangeException(nameof(targetThumb), $"Thumb BL delta out of range: {delta}");
            int s = (delta >> 24) & 1;
            int i1 = (delta >> 23) & 1;
            int i2 = (delta >> 22) & 1;
            int j1 = (~(i1 ^ s)) & 1;
            int j2 = (~(i2 ^ s)) & 1;
            int imm10 = (delta >> 12) & 0x3FF;
            int imm11 = (delta >> 1) & 0x7FF;
            ushort hw1 = (ushort)(0xF000 | (s << 10) | imm10);
            ushort hw2 = (ushort)(0xD000 | (j1 << 13) | (j2 << 11) | imm11);
            return new[] { (byte)(hw1 & 0xFF), (byte)(hw1 >> 8), (byte)(hw2 & 0xFF), (byte)(hw2 >> 8) };
        }

        public static byte[] EncodeThumbBlx(uint pc, uint targetArm)
        {
            uint alignPc = (pc + 4u) & ~3u;
            int delta = (int)targetArm - (int)alignPc;
            if ((delta & 3) != 0 || delta < -(1 << 24) || delta >= (1 << 24))
                throw new ArgumentOutOfRangeException(nameof(targetArm), $"Thumb BLX delta out of range: {delta}");
            int s = (delta >> 24) & 1;
            int i1 = (delta >> 23) & 1;
            int i2 = (delta >> 22) & 1;
            int j1 = (~(i1 ^ s)) & 1;
            int j2 = (~(i2 ^ s)) & 1;
            int imm10H = (delta >> 12) & 0x3FF;
            int imm10L = (delta >> 2) & 0x3FF;
            ushort hw1 = (ushort)(0xF000 | (s << 10) | imm10H);
            ushort hw2 = (ushort)(0xC000 | (j1 << 13) | (j2 << 11) | (imm10L << 1));
            return new[] { (byte)(hw1 & 0xFF), (byte)(hw1 >> 8), (byte)(hw2 & 0xFF), (byte)(hw2 >> 8) };
        }

        public static byte[] EncodeThumbBW(uint pc, uint targetThumb)
        {
            int delta = (int)targetThumb - (int)(pc + 4u);
            if ((delta & 1) != 0 || delta < -(1 << 24) || delta >= (1 << 24))
                throw new ArgumentOutOfRangeException(nameof(targetThumb), $"Thumb B.W delta out of range: {delta}");
            int s = (delta >> 24) & 1;
            int i1 = (delta >> 23) & 1;
            int i2 = (delta >> 22) & 1;
            int j1 = (~(i1 ^ s)) & 1;
            int j2 = (~(i2 ^ s)) & 1;
            int imm10 = (delta >> 12) & 0x3FF;
            int imm11 = (delta >> 1) & 0x7FF;
            ushort hw1 = (ushort)(0xF000 | (s << 10) | imm10);
            ushort hw2 = (ushort)(0x9000 | (j1 << 13) | (j2 << 11) | imm11);
            return new[] { (byte)(hw1 & 0xFF), (byte)(hw1 >> 8), (byte)(hw2 & 0xFF), (byte)(hw2 >> 8) };
        }

        public static byte[] EncodeThumbBCondW(uint pc, uint targetThumb, int cond)
        {
            int delta = (int)targetThumb - (int)(pc + 4u);
            if ((delta & 1) != 0 || delta < -(1 << 20) || delta >= (1 << 20))
                throw new ArgumentOutOfRangeException(nameof(targetThumb), $"Thumb B<cond>.W delta out of range: {delta}");
            int s = (delta >> 20) & 1;
            int j2 = (delta >> 19) & 1;
            int j1 = (delta >> 18) & 1;
            int imm6 = (delta >> 12) & 0x3F;
            int imm11 = (delta >> 1) & 0x7FF;
            ushort hw1 = (ushort)(0xF000 | (s << 10) | ((cond & 0xF) << 6) | imm6);
            ushort hw2 = (ushort)(0x8000 | (j1 << 13) | (j2 << 11) | imm11);
            return new[] { (byte)(hw1 & 0xFF), (byte)(hw1 >> 8), (byte)(hw2 & 0xFF), (byte)(hw2 >> 8) };
        }

        public static uint ComputeFnv1a32(byte[] data, int offset, int length)
        {
            uint h = 0x811C9DC5u;
            int end = offset + length;
            for (int i = offset; i < end; i++)
            {
                h ^= data[i];
                h *= 0x01000193u;
            }
            return h;
        }
    }
}

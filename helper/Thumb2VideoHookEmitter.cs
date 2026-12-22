using System;
using System.Collections.Generic;

namespace DvBridge
{
    /// <summary>
    /// Emitted ARM Thumb-2 hook payload and descriptor for the QN91B decoder.
    /// Runtime storage is allocated privately; no decoder library writable segment is used.
    /// </summary>
    internal sealed class EmittedVideoHookPayload
    {
        public byte[] CallsitePatch4B { get; set; } = Array.Empty<byte>();
        public byte[] DqCallsitePatch4B { get; set; } = Array.Empty<byte>();
        public byte[] CodeCaveBytes { get; set; } = Array.Empty<byte>();
        public uint CodeCaveVaddr { get; set; }
        public uint ShmRwVaddr { get; set; }
        public uint HookCallsiteOffset { get; set; }
        public uint FindStartCodeOffset { get; set; }
    }

    /// <summary>
    /// Deterministic, label-resolved ARMv7l Thumb-2 code emitter for Stage 2 Layer-0A
    /// video hook targeting the verified QN91B decoder callsite.
    /// Emits the bootstrap and wrapper around the compiled native conversion code.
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

        public static EmittedVideoHookPayload EmitQn91bAnonymousObserver(DvdeElfPlan plan, uint loadBase, uint hint)
        {
            if (!plan.IsValid || plan.HookCallsiteOffset != 0x2626u ||
                plan.CodeCaveFileOffset != 0x6170u || hint == 0 ||
                plan.PltIoctl != 0x1048u || plan.PltPoll == 0 || plan.PltMalloc == 0 || plan.PltFree == 0)
                throw new InvalidOperationException("QN91B observer plan mismatch");
            uint codeOffset=plan.CodeCaveFileOffset+Qn91bObserver.ObserverSlotOffset;
            var a = new Thumb2VideoHookEmitter(codeOffset);
            a.EmitPushW(0x4EFF); // r0-r7, r9-r11, lr; r8 not modified; 48 B / 8-byte aligned
            a.EmitMovsImm(5,0); // preserved across ioctl: capture sequence
            a.EmitMovsImm(6,0); // committed post-record offset, zero if no native copy
            a.EmitLdrLitPc(4, "lit_shm_delta");
            a.Label("pic_shm_anchor");
            a.EmitAddRegPc(4);
            a.EmitLdrImmW(3, 4, Qn91bObserver.OffEnabled);
            a.EmitCmpImm(3, 0);
            a.EmitBCondW(0, "Original");
            // Fail-open, nonblocking exclusive writer guard for a coherent snapshot.
            a.EmitAddImmW(1, 4, Qn91bObserver.OffLock);
            a.EmitMovsImm(0, 1);
            a.EmitLdrex(3, 1);
            a.EmitCmpImm(3, 0);
            a.EmitBCondW(1, "Original");
            a.EmitStrex(3, 0, 1);
            a.EmitCmpImm(3, 0);
            a.EmitBCondW(1, "Original");
            a.EmitDmbIsh();
            // Recheck the enable gate after acquiring the lock: a detached call
            // that was already entering this slot must remain pass-through.
            a.EmitLdrImmW(3,4,Qn91bObserver.OffEnabled);
            a.EmitCmpImm(3,0);
            a.EmitBCondW(0,"Release");
            a.EmitMovsImm(3, 0);
            a.EmitStrImmW(3, 4, Qn91bObserver.OffPointer);
            a.EmitStrImmW(3, 4, Qn91bObserver.OffCommit);
            a.EmitLdrImmW(3, 4, Qn91bObserver.OffCount);
            a.EmitAddsImm(3, 1);
            a.EmitStrImmW(3, 4, Qn91bObserver.OffCount);
            a.EmitMovReg(3, 8);
            a.EmitCmpImm(3, 0);
            a.EmitBCondW(0, "Release");
            a.EmitLdrImmW(3, 8, 0x2c);
            a.EmitStrImmW(3, 4, Qn91bObserver.OffCodec);
            a.EmitCmpImm(2, 0);
            a.EmitBCondW(0, "Release");
            // v4l2_buffer is stack-local at this callsite. Observe fields. Optional native preflight reads guarded USERPTR before ioctl.
            int[] fieldOffsets = { 0x00, 0x04, 0x08, 0x30, 0x38 };
            int[] destOffsets = { Qn91bObserver.OffIndex, Qn91bObserver.OffType, Qn91bObserver.OffBytesUsed,
                Qn91bObserver.OffMemory, Qn91bObserver.OffLength };
            for (int i = 0; i < fieldOffsets.Length; i++)
            {
                a.EmitLdrImmW(3, 2, fieldOffsets[i]);
                a.EmitStrImmW(3, 4, destOffsets[i]);
            }
            a.EmitLdrImmW(3, 2, 0x34);
            a.EmitStrImmW(3, 4, Qn91bObserver.OffPointer);
            a.EmitCmpImm(3, 0);
            a.EmitBCondW(0, "PtrAbsent");
            a.EmitMovsImm(3, 1);
            a.EmitBW("PtrSaved");
            a.Label("PtrAbsent"); a.EmitMovsImm(3, 0);
            a.Label("PtrSaved"); a.EmitStrImmW(3, 4, Qn91bObserver.OffPtrPresent);
            a.EmitLdrImmW(3, 4, Qn91bObserver.OffCount);
            a.EmitStrImmW(3, 4, Qn91bObserver.OffCommit);
            a.EmitLdrSp(3,48+0x18);a.EmitStrImmW(3,4,Qn91bObserver.TArg);
            a.EmitLdrImmW(3,4,Qn91bObserver.OffMode);
            a.EmitCmpImm(3,1);a.EmitBCondW(1,"Release"); // explicit mode only
            int[] checkOffsets={Qn91bObserver.OffCodec,Qn91bObserver.OffType,Qn91bObserver.OffMemory,Qn91bObserver.OffBytesUsed};
            int[] expected={9,2,2,0};
            for(int i=0;i<checkOffsets.Length;i++)
            {
                a.EmitLdrImmW(3,4,checkOffsets[i]);
                a.EmitCmpImm(3,expected[i]);a.EmitBCondW(1,"Release");
            }
            a.EmitLdrImmW(5,4,Qn91bObserver.OffCount);
            a.EmitMovReg(0,4);
            a.EmitLdrSp(3,0);a.EmitStrImmW(3,4,Qn91bObserver.TFd);a.EmitLdrSp(1,8);a.EmitMovReg(2,13);a.EmitAddImmW(2,2,48);
            uint pollAbs=checked(loadBase+plan.PltPoll);
            a.EmitMovw(3,(ushort)pollAbs);a.EmitMovt(3,(ushort)(pollAbs>>16));
            // AAPCS stack arguments 5 and 6: upstream SDP_OSAL allocator imports.
            // r2 already points to the original caller stack; preserve 8-byte SP alignment.
            a.EmitSubSp(8);
            uint mallocAbs=checked(loadBase+plan.PltMalloc),freeAbs=checked(loadBase+plan.PltFree);
            a.EmitMovw(7,(ushort)mallocAbs);a.EmitMovt(7,(ushort)(mallocAbs>>16));a.EmitStrSp(7,0);
            a.EmitMovw(7,(ushort)freeAbs);a.EmitMovt(7,(ushort)(freeAbs>>16));a.EmitStrSp(7,4);
            a.EmitBl("native_entry");
            a.EmitAddSp(8);
            a.EmitMovReg(6,0); // native return indicator
            a.Label("Release");
            // Keep the committed output protected until ioctl and restoration finish.
            a.EmitCmpImm(6,2);a.EmitBCondW(0,"Original");
            a.EmitDmbIsh();
            a.EmitMovsImm(3, 0);
            a.EmitStrImmW(3, 4, Qn91bObserver.OffLock);
            a.Label("Original");
            // Restore original ioctl arguments, perform original call exactly once.
            for (int i = 0; i < 4; i++) a.EmitLdrSp(i, i * 4);
            a.EmitBlxAbs(plan.PltIoctl);
            a.EmitStrSp(0, 0);
            {
                // Publish success OR failure from the actual original ioctl, once.
                a.EmitCmpImm(6,0);a.EmitBCondW(0,"Return");
                a.EmitStrImmW(0,4,Qn91bObserver.TReturn);
                a.EmitLdrSp(2,8);a.EmitLdrImmW(3,2,0x38);a.EmitStrImmW(3,4,Qn91bObserver.TRetLen);
                a.EmitLdrImmW(3,2,8);a.EmitStrImmW(3,4,Qn91bObserver.TRetUsed);
                // Native return 2: restore the verified original caller pointer
                // and length; the continuous variant releases its guard only afterwards.
                a.EmitLdrSp(3,48+0x20);a.EmitStrImmW(3,2,0x34);
                a.EmitLdrSp(3,48+0x1c);a.EmitStrImmW(3,2,0x38);
                a.EmitLdrImmW(1,2,0x38);a.EmitCmpReg(1,3);a.EmitBCondW(1,"PilotPublishReturn");
                a.EmitLdrSp(3,48+0x20);a.EmitLdrImmW(1,2,0x34);a.EmitCmpReg(1,3);a.EmitBCondW(1,"PilotPublishReturn");
                a.EmitMovsImm(3,1);a.EmitStrImmW(3,4,Qn91bObserver.TRestored);
                a.Label("PilotPublishReturn");
                a.EmitDmbIsh();a.EmitStrImmW(5,4,Qn91bObserver.TReturnSeq);
                a.EmitDmbIsh();a.EmitMovsImm(3,0);a.EmitStrImmW(3,4,Qn91bObserver.OffLock);
            }
            a.Label("Return");
            a.EmitPopW(0x8EFF);
            while ((a._code.Count & 3) != 0) a.EmitU16(0xBF00);
            a.Label("lit_shm_delta");
            a.EmitU32(unchecked(hint - loadBase - (a._labels["pic_shm_anchor"] + 4u)));
            a.Label("native_entry");
            a._code.AddRange(Qn91bObserver.NativeContinuousCode());
            a.ApplyFixups();
            byte[] code = a._code.ToArray();
            if (code.Length > plan.CodeCaveCapacity-Qn91bObserver.ObserverSlotOffset) throw new InvalidOperationException("observer exceeds cave");
            return new EmittedVideoHookPayload
            {
                CallsitePatch4B = EncodeThumbBl(plan.HookCallsiteOffset, codeOffset),
                DqCallsitePatch4B=Array.Empty<byte>(),
                CodeCaveBytes = code, CodeCaveVaddr = codeOffset,
                ShmRwVaddr = unchecked(hint-loadBase), HookCallsiteOffset = plan.HookCallsiteOffset
            };
        }

        // Bootstrap reserves the existing ABI 20 private RW storage using an ordinary mmap hint,
        // never MAP_FIXED. An alternate result is immediately unmapped, and no
        // existing mappings are read or written. Only the exact returned hint receives our marker.
        public static EmittedVideoHookPayload EmitQn91bAnonymousBootstrap(DvdeElfPlan plan,uint hint,uint cookie)
        {
            if(!plan.IsValid||plan.HookCallsiteOffset!=0x2626u||plan.CodeCaveFileOffset!=0x6170u||
               plan.PltIoctl!=0x1048u||plan.PltMmap64==0||plan.PltMunmap==0||hint==0||(hint&0xFFFu)!=0||cookie==0)
                throw new InvalidOperationException("QN91B allocation plan mismatch");
            var a=new Thumb2VideoHookEmitter(plan.CodeCaveFileOffset);
            a.EmitPushW(0x4EFF);a.EmitSubSp(16);
            a.EmitMovw(0,0xFFFF);a.EmitMovt(0,0xFFFF);a.EmitStrSp(0,0); // fd=-1
            a.EmitMovsImm(0,0);a.EmitStrSp(0,4);a.EmitStrSp(0,8);a.EmitStrSp(0,12); // off64=0
            a.EmitMovw(0,(ushort)hint);a.EmitMovt(0,(ushort)(hint>>16));
            a.EmitMovw(1,(ushort)(Qn91bObserver.StorageSize&0xffff));a.EmitMovt(1,(ushort)(Qn91bObserver.StorageSize>>16));a.EmitMovsImm(2,3);a.EmitMovsImm(3,0x22); // MAP_PRIVATE|MAP_ANONYMOUS, no FIXED
            a.EmitBlxAbs(plan.PltMmap64);
            a.EmitMovReg(4,0);
            a.EmitMovw(3,0xFFFF);a.EmitMovt(3,0xFFFF);a.EmitCmpReg(4,3);
            a.EmitBCondW(0,"Original");
            a.EmitMovw(3,(ushort)hint);a.EmitMovt(3,(ushort)(hint>>16));a.EmitCmpReg(4,3);
            a.EmitBCondW(1,"UnmapAlternate");
            // New page returned at the exact hint by mmap. It is zero-initialized.
            // Publish identifying fields before magic. No existing page was dereferenced.
            a.EmitMovsImm(3,(int)Qn91bObserver.Version);a.EmitStrImmW(3,4,4);
            a.EmitMovw(3,(ushort)cookie);a.EmitMovt(3,(ushort)(cookie>>16));a.EmitStrImmW(3,4,Qn91bObserver.OffCookie);
            a.EmitMovsImm(3,1);a.EmitStrImmW(3,4,Qn91bObserver.OffCount);
            a.EmitStrImmW(3,4,Qn91bObserver.OffCommit);
            a.EmitDmbIsh();
            a.EmitMovw(3,(ushort)(Qn91bObserver.Magic&0xFFFF));a.EmitMovt(3,(ushort)(Qn91bObserver.Magic>>16));
            a.EmitStrImmW(3,4,0);a.EmitDmbIsh();a.EmitBW("Original");
            a.Label("UnmapAlternate");
            a.EmitMovReg(0,4);a.EmitMovw(1,(ushort)(Qn91bObserver.StorageSize&0xffff));a.EmitMovt(1,(ushort)(Qn91bObserver.StorageSize>>16));a.EmitBlxAbs(plan.PltMunmap);
            a.Label("Original");
            for(int i=0;i<4;i++)a.EmitLdrSp(i,16+i*4);
            a.EmitBlxAbs(plan.PltIoctl);a.EmitStrSp(0,16);a.EmitAddSp(16);a.EmitPopW(0x8EFF);
            a.ApplyFixups();
            byte[] code=a._code.ToArray();
            if(code.Length>Qn91bObserver.ObserverSlotOffset)throw new InvalidOperationException("bootstrap slot overflow");
            return new EmittedVideoHookPayload{CallsitePatch4B=EncodeThumbBl(plan.HookCallsiteOffset,plan.CodeCaveFileOffset),
                CodeCaveBytes=code,CodeCaveVaddr=plan.CodeCaveFileOffset,ShmRwVaddr=0,HookCallsiteOffset=plan.HookCallsiteOffset};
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

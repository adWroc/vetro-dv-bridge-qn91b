using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DvBridge
{
    /// <summary>
    /// Semantic ELF discovery result for Samsung Tizen 9 ARMv7l libOMX.SDP.DVDE.Decoder.so.1.1.0.
    /// Zero hardcoded brittle offsets — all PLT addresses, caves, and VIDIOC_QBUF callsite are
    /// discovered dynamically from ELF headers, .rel.plt/.dynsym, and instruction pattern matching (OTA-safe).
    /// Completely disjoint from vetro-audio-bridge targets (libmmfplayer, libgstffmpeg, libgstmmpcmsink).
    /// </summary>
    internal sealed class DvdeElfPlan
    {
        public string LibraryPath { get; set; } = "";
        public string DiskFileSha256 { get; set; } = "";
        public string RxpPrefixSha256 { get; set; } = "";
        public int RxpFileOffset { get; set; }
        public int RxpFileSize { get; set; }
        public uint RxpVaddr { get; set; }
        public uint RwVaddr { get; set; }
        public uint RwMemSize { get; set; }

        // Verified zero-xref caves inside loaded pages
        public uint CodeCaveFileOffset { get; set; }
        public uint CodeCaveCapacity { get; set; }
        public uint ShmRwVaddr { get; set; }
        public uint ShmSize { get; set; }

        // Discovered VIDIOC_QBUF blx ioctl@PLT callsite inside SDP_DvdeDec_InputBufferProcess
        public uint HookCallsiteOffset { get; set; }
        public byte[] OriginalCallsiteBytes { get; set; } = Array.Empty<byte>();
        public uint InputBufferProcessStart { get; set; }
        public uint InputBufferProcessSize { get; set; }

        // Resolved PLT stub offsets (vaddr relative to load base)
        public uint PltIoctl { get; set; }
        public uint PltMemcpy { get; set; }
        public uint PltMalloc { get; set; }
        public uint PltFree { get; set; }
        public uint PltPoll { get; set; }

        public bool IsValid { get; set; }
        public string? Error { get; set; }
    }

    internal static class ElfSymbolDiscovery
    {
        public const string DefaultDvdeLibPath = "/prd/usr/lib/openmax/libOMX.SDP.DVDE.Decoder.so.1.1.0";
        public const string DvdeLibMatchPrefix = "libOMX.SDP.DVDE.Decoder.so";
        public const uint RequiredCodeCaveBytes = 1024;
        public const uint ShmRegionBytes = 2048; // 0x800 bytes

        // Forbidden libraries owned by vetro-audio-bridge — Stage 2 MUST NEVER touch any of these!
        public static readonly string[] AudioBridgeExclusiveLibs =
        {
            "libmmfplayer.so",
            "libgstffmpeg.so",
            "libgstmmpcmsink.so"
        };

        public static bool IsAudioBridgeOwnedLib(string pathOrName)
        {
            if (string.IsNullOrEmpty(pathOrName)) return false;
            string name = Path.GetFileName(pathOrName);
            for (int i = 0; i < AudioBridgeExclusiveLibs.Length; i++)
            {
                if (name.StartsWith(AudioBridgeExclusiveLibs[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public static DvdeElfPlan DiscoverFromFile(string path)
        {
            if (IsAudioBridgeOwnedLib(path))
                return new DvdeElfPlan { LibraryPath = path, IsValid = false, Error = "refused-audio-bridge-owned-library" };
            if (!File.Exists(path))
                return new DvdeElfPlan { LibraryPath = path, IsValid = false, Error = "library-not-found" };

            byte[] raw = File.ReadAllBytes(path);
            return DiscoverFromBytes(raw, path);
        }

        public static DvdeElfPlan DiscoverFromBytes(byte[] raw, string labelPath)
        {
            var plan = new DvdeElfPlan { LibraryPath = labelPath };
            if (IsAudioBridgeOwnedLib(labelPath))
            {
                plan.Error = "refused-audio-bridge-owned-library";
                return plan;
            }

            if (raw.Length < 64 || raw[0] != 0x7F || raw[1] != (byte)'E' || raw[2] != (byte)'L' || raw[3] != (byte)'F')
            {
                plan.Error = "invalid-elf-magic";
                return plan;
            }
            if (raw[4] != 1 || raw[5] != 1) // ELF32, little-endian (ARMv7l)
            {
                plan.Error = "unsupported-elf-class-or-endian";
                return plan;
            }
            ushort eMachine = ReadU16(raw, 18);
            if (eMachine != 40) // EM_ARM
            {
                plan.Error = $"unsupported-elf-machine-{eMachine}";
                return plan;
            }

            plan.DiskFileSha256 = Sha256Hex(raw, 0, raw.Length);

            uint phOff = ReadU32(raw, 28);
            ushort phEntSize = ReadU16(raw, 42);
            ushort phNum = ReadU16(raw, 44);
            uint shOff = ReadU32(raw, 32);
            ushort shEntSize = ReadU16(raw, 46);
            ushort shNum = ReadU16(raw, 48);
            ushort shStrNdx = ReadU16(raw, 50);

            // 1. Parse PT_LOAD segments (find r-xp and rw-p)
            uint rxpOff = 0, rxpFsz = 0, rxpVa = 0;
            uint rwOff = 0, rwVa = 0, rwMsz = 0;
            bool foundRxp = false, foundRw = false;

            for (int i = 0; i < phNum; i++)
            {
                int o = (int)(phOff + i * phEntSize);
                if (o + 32 > raw.Length) break;
                uint pType = ReadU32(raw, o);
                if (pType != 1) continue; // PT_LOAD
                uint pOff = ReadU32(raw, o + 4);
                uint pVa = ReadU32(raw, o + 8);
                uint pFsz = ReadU32(raw, o + 16);
                uint pMsz = ReadU32(raw, o + 20);
                uint pFlags = ReadU32(raw, o + 24);

                if ((pFlags & 5) == 5 && !foundRxp) // PF_R | PF_X
                {
                    rxpOff = pOff; rxpVa = pVa; rxpFsz = pFsz; foundRxp = true;
                }
                else if ((pFlags & 6) == 6 && !foundRw) // PF_R | PF_W
                {
                    rwOff = pOff; rwVa = pVa; rwMsz = pMsz; foundRw = true;
                }
            }

            if (!foundRxp || !foundRw || rxpOff + rxpFsz > raw.Length)
            {
                plan.Error = "missing-pt-load-segments";
                return plan;
            }

            plan.RxpFileOffset = (int)rxpOff;
            plan.RxpFileSize = (int)rxpFsz;
            plan.RxpVaddr = rxpVa;
            plan.RwVaddr = rwVa;
            plan.RwMemSize = rwMsz;
            plan.RxpPrefixSha256 = Sha256Hex(raw, (int)rxpOff, (int)rxpFsz);

            // Compute verified zero-byte r-xp tail cave BEFORE PT_LOAD[2] file offset & page boundary
            uint rxpEnd = rxpOff + rxpFsz;
            uint rxpPageEnd = (rxpEnd + 0xFFFu) & ~0xFFFu;
            uint caveLimit = rwOff > rxpEnd ? Math.Min(rxpPageEnd, rwOff) : rxpPageEnd;
            uint caveStart = (rxpEnd + 0xFu) & ~0xFu; // 16-byte aligned
            if (caveStart < 0x6100 && caveLimit >= 0x6100 + RequiredCodeCaveBytes)
                caveStart = 0x6100; // clean canonical alignment when room allows

            if (caveLimit <= caveStart || (caveLimit - caveStart) < RequiredCodeCaveBytes)
            {
                plan.Error = $"insufficient-rxp-cave ({caveLimit - caveStart}B < {RequiredCodeCaveBytes}B)";
                return plan;
            }

            // Fail-closed check: every byte in the chosen code cave on disk must be 0x00!
            for (uint c = caveStart; c < caveLimit && c < raw.Length; c++)
            {
                if (raw[c] != 0)
                {
                    plan.Error = $"non-zero-byte-in-rxp-cave-at-0x{c:X}";
                    return plan;
                }
            }
            plan.CodeCaveFileOffset = caveStart;
            plan.CodeCaveCapacity = caveLimit - caveStart;

            // Compute rw-p tail SHM slot at the TOP of the last rw-p page (keeps maximal cushion past .bss!)
            uint rwEnd = rwVa + rwMsz;
            uint rwPageEnd = (rwEnd + 0xFFFu) & ~0xFFFu;
            uint shmAddr = rwPageEnd - ShmRegionBytes;
            if (shmAddr < ((rwEnd + 0x3Fu) & ~0x3Fu))
            {
                plan.Error = $"insufficient-rw-tail-slack ({rwPageEnd - rwEnd}B < {ShmRegionBytes}B)";
                return plan;
            }
            plan.ShmRwVaddr = shmAddr;
            plan.ShmSize = ShmRegionBytes;

            // 2. Parse ELF section headers (.shstrtab, .dynsym, .dynstr, .rel.plt, .plt)
            if (shOff == 0 || shNum == 0 || shStrNdx >= shNum)
            {
                plan.Error = "missing-section-headers";
                return plan;
            }

            uint shStrOff = ReadU32(raw, (int)(shOff + shStrNdx * shEntSize + 16));
            uint shStrSz = ReadU32(raw, (int)(shOff + shStrNdx * shEntSize + 20));

            uint dynsymOff = 0, dynsymSz = 0, dynsymEnt = 16;
            uint dynstrOff = 0, dynstrSz = 0;
            uint relpltOff = 0, relpltSz = 0, relpltEnt = 8;
            uint pltAddr = 0, pltSz = 0;

            for (int i = 0; i < shNum; i++)
            {
                int o = (int)(shOff + i * shEntSize);
                if (o + 40 > raw.Length) break;
                uint nameIdx = ReadU32(raw, o);
                string sname = ReadCString(raw, (int)(shStrOff + nameIdx), (int)(shStrOff + shStrSz));
                uint sAddr = ReadU32(raw, o + 12);
                uint sOff = ReadU32(raw, o + 16);
                uint sSz = ReadU32(raw, o + 20);
                uint sEnt = ReadU32(raw, o + 36);

                if (sname == ".dynsym") { dynsymOff = sOff; dynsymSz = sSz; dynsymEnt = sEnt > 0 ? sEnt : 16; }
                else if (sname == ".dynstr") { dynstrOff = sOff; dynstrSz = sSz; }
                else if (sname == ".rel.plt") { relpltOff = sOff; relpltSz = sSz; relpltEnt = sEnt > 0 ? sEnt : 8; }
                else if (sname == ".plt") { pltAddr = sAddr; pltSz = sSz; }
            }

            if (dynsymOff == 0 || dynstrOff == 0 || relpltOff == 0 || pltAddr == 0)
            {
                plan.Error = "missing-dynamic-plt-sections";
                return plan;
            }

            // 3. Locate SDP_DvdeDec_InputBufferProcess symbol in .dynsym
            int symCount = (int)(dynsymSz / dynsymEnt);
            var symNames = new string[symCount];
            for (int i = 0; i < symCount; i++)
            {
                int o = (int)(dynsymOff + i * dynsymEnt);
                if (o + 16 > raw.Length) break;
                uint stName = ReadU32(raw, o);
                uint stVal = ReadU32(raw, o + 4);
                uint stSz = ReadU32(raw, o + 8);
                string name = ReadCString(raw, (int)(dynstrOff + stName), (int)(dynstrOff + dynstrSz));
                symNames[i] = name;

                if (name == "SDP_DvdeDec_InputBufferProcess" && stVal != 0 && stSz >= 128)
                {
                    plan.InputBufferProcessStart = stVal & ~1u; // clear Thumb bit
                    plan.InputBufferProcessSize = stSz;
                }
            }

            if (plan.InputBufferProcessStart == 0)
            {
                plan.Error = "symbol-SDP_DvdeDec_InputBufferProcess-not-found";
                return plan;
            }

            // 4. Resolve exact ARM PLT stub addresses from .rel.plt (PLT0 = 20 B, PLT[i] = pltAddr + 20 + i*12)
            int relCount = (int)(relpltSz / relpltEnt);
            for (int i = 0; i < relCount; i++)
            {
                int o = (int)(relpltOff + i * relpltEnt);
                if (o + 8 > raw.Length) break;
                uint rInfo = ReadU32(raw, o + 4);
                uint symIdx = rInfo >> 8;
                if (symIdx >= symNames.Length) continue;
                uint stubAddr = pltAddr + 20u + (uint)(i * 12);
                if (stubAddr >= pltAddr + pltSz) continue;

                switch (symNames[symIdx])
                {
                    case "ioctl": plan.PltIoctl = stubAddr; break;
                    case "SDP_OSAL_Memcpy": plan.PltMemcpy = stubAddr; break;
                    case "SDP_OSAL_Malloc": plan.PltMalloc = stubAddr; break;
                    case "SDP_OSAL_Free": plan.PltFree = stubAddr; break;
                    case "poll": plan.PltPoll = stubAddr; break;
                }
            }

            if (plan.PltIoctl == 0 || plan.PltMemcpy == 0 || plan.PltMalloc == 0 || plan.PltFree == 0 || plan.PltPoll == 0)
            {
                plan.Error = $"missing-required-plt-imports (ioctl={plan.PltIoctl:X},memcpy={plan.PltMemcpy:X},malloc={plan.PltMalloc:X},free={plan.PltFree:X},poll={plan.PltPoll:X})";
                return plan;
            }

            // 5. Semantic scan inside SDP_DvdeDec_InputBufferProcess for:
            //    movw r1, #0x560f (45 f2 0f 61) ; movt r1, #0xc044 (cc f2 44 01) -> VIDIOC_QBUF
            //    followed within <= 24 bytes by blx ioctl@PLT!
            uint fnStart = plan.InputBufferProcessStart;
            uint fnEnd = Math.Min((uint)raw.Length - 8, fnStart + plan.InputBufferProcessSize);
            uint foundCallsite = 0;

            for (uint pc = fnStart; pc + 8 <= fnEnd; pc += 2)
            {
                // Match Thumb-2 movw r1, #0x560f + movt r1, #0xc044
                if (raw[pc] == 0x45 && raw[pc + 1] == 0xF2 && raw[pc + 2] == 0x0F && raw[pc + 3] == 0x61 &&
                    raw[pc + 4] == 0xCC && raw[pc + 5] == 0xF2 && raw[pc + 6] == 0x44 && raw[pc + 7] == 0x01)
                {
                    uint winEnd = Math.Min(fnEnd, pc + 32);
                    for (uint q = pc + 8; q + 4 <= winEnd; q += 2)
                    {
                        if (TryDecodeThumbBlxTarget(raw, q, out uint target) && target == plan.PltIoctl)
                        {
                            foundCallsite = q;
                            break;
                        }
                    }
                    if (foundCallsite != 0) break;
                }
            }

            if (foundCallsite == 0)
            {
                plan.Error = "vidioc-qbuf-ioctl-callsite-not-found";
                return plan;
            }

            plan.HookCallsiteOffset = foundCallsite;
            plan.OriginalCallsiteBytes = new byte[] { raw[foundCallsite], raw[foundCallsite + 1], raw[foundCallsite + 2], raw[foundCallsite + 3] };
            plan.IsValid = true;
            return plan;
        }

        /// <summary>Decodes a 32-bit Thumb-2 BLX(label) instruction (target is ARM-aligned, bit 12==0, bit 14==1).</summary>
        internal static bool TryDecodeThumbBlxTarget(byte[] buf, uint pc, out uint target)
        {
            target = 0;
            if (pc + 4 > buf.Length) return false;
            ushort hw1 = ReadU16(buf, (int)pc);
            ushort hw2 = ReadU16(buf, (int)pc + 2);
            // BLX(imm): hw1 = 11110 S imm10, hw2 = 11 J1 0 J2 imm10H 0
            if ((hw1 & 0xF800) != 0xF000) return false;
            if ((hw2 & 0xD001) != 0xC000) return false;

            int s = (hw1 >> 10) & 1;
            int j1 = (hw2 >> 13) & 1;
            int j2 = (hw2 >> 11) & 1;
            int i1 = ~(j1 ^ s) & 1;
            int i2 = ~(j2 ^ s) & 1;
            int imm10H = hw1 & 0x3FF;
            int imm10L = (hw2 >> 1) & 0x3FF;
            int imm25 = (s << 24) | (i1 << 23) | (i2 << 22) | (imm10H << 12) | (imm10L << 2);
            if (s != 0) imm25 |= unchecked((int)0xFE000000);

            uint alignPc = (pc + 4u) & ~3u;
            target = (uint)((int)alignPc + imm25);
            return true;
        }

        internal static string Sha256Hex(byte[] data, int offset, int count)
        {
            using var sha = SHA256.Create();
            byte[] h = sha.ComputeHash(data, offset, count);
            var sb = new StringBuilder(h.Length * 2);
            for (int i = 0; i < h.Length; i++) sb.Append(h[i].ToString("x2"));
            return sb.ToString();
        }

        private static ushort ReadU16(byte[] b, int o) => (ushort)(b[o] | (b[o + 1] << 8));
        private static uint ReadU32(byte[] b, int o) => (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));

        private static string ReadCString(byte[] b, int start, int limit)
        {
            if (start < 0 || start >= b.Length) return "";
            int end = start;
            int max = Math.Min(limit, b.Length);
            while (end < max && b[end] != 0) end++;
            return Encoding.ASCII.GetString(b, start, end - start);
        }
    }
}

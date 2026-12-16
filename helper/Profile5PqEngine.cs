using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace DvBridge
{
    /// <summary>
    /// Low-level PontusM DE / VE / dp-map memory access seam.
    /// Implemented by LinuxDriCard2PqBackend on S90C and InMemoryMockPqBackend in offline tests.
    /// </summary>
    internal interface IPqHardwareBackend : IDisposable
    {
        uint DpMapPhysBase { get; }
        uint DpMapSize { get; }
        bool Open();
        uint ReadDeReg(uint offset);
        void WriteDeReg(uint offset, uint value);
        uint ReadVeReg(uint offset);
        void WriteVeReg(uint offset, uint value);
        void ReadDpMapWords(uint physAddr, uint[] dst, int count);
        void WriteDpMapWords(uint physAddr, uint[] src, int count);
    }

    /// <summary>
    /// Snapshot of original PontusM DE_XVYCC + VE_WCR_MAIN hardware state for 100% lossless 1:1 restore
    /// (both in-RAM and persisted to /tmp/vetro-dv-bridge/pq-backup.bin for systemd ExecStopPost recovery).
    /// </summary>
    internal sealed class PqOriginalBackup
    {
        private const uint Magic = 0x51505644u; // "DVPQ"
        private const uint Version = 1;

        public uint[] DeXvyccRegs = new uint[12]; // 0x19AC..0x19D8 (stride 4)
        public uint VeWcrOn;
        public uint VeWcrSel;
        public uint VeWcrLutifOn;
        public uint VeWcrLutifBase;
        public uint[] OriginalWcrLut = new uint[Profile5ColorMath.WcrLutPaddedWords];

        public byte[] Serialize()
        {
            using var ms = new MemoryStream(64 + OriginalWcrLut.Length * 4);
            using var bw = new BinaryWriter(ms);
            bw.Write(Magic);
            bw.Write(Version);
            for (int i = 0; i < 12; i++) bw.Write(DeXvyccRegs[i]);
            bw.Write(VeWcrOn);
            bw.Write(VeWcrSel);
            bw.Write(VeWcrLutifOn);
            bw.Write(VeWcrLutifBase);
            bw.Write(OriginalWcrLut.Length);
            for (int i = 0; i < OriginalWcrLut.Length; i++) bw.Write(OriginalWcrLut[i]);
            bw.Flush();
            byte[] payload = ms.ToArray();
            uint crc = HevcCodecUtils.ComputeCrc32Mpeg2(payload, 0, payload.Length);
            var full = new byte[payload.Length + 4];
            Buffer.BlockCopy(payload, 0, full, 0, payload.Length);
            full[payload.Length] = (byte)(crc & 0xFF);
            full[payload.Length + 1] = (byte)((crc >> 8) & 0xFF);
            full[payload.Length + 2] = (byte)((crc >> 16) & 0xFF);
            full[payload.Length + 3] = (byte)((crc >> 24) & 0xFF);
            return full;
        }

        public static PqOriginalBackup? Deserialize(byte[] data)
        {
            if (data == null || data.Length < 80) return null;
            int bodyLen = data.Length - 4;
            uint storedCrc = BitConverter.ToUInt32(data, bodyLen);
            uint calcCrc = HevcCodecUtils.ComputeCrc32Mpeg2(data, 0, bodyLen);
            if (storedCrc != calcCrc) return null;

            using var ms = new MemoryStream(data, 0, bodyLen);
            using var br = new BinaryReader(ms);
            if (br.ReadUInt32() != Magic || br.ReadUInt32() != Version) return null;
            var b = new PqOriginalBackup();
            for (int i = 0; i < 12; i++) b.DeXvyccRegs[i] = br.ReadUInt32();
            b.VeWcrOn = br.ReadUInt32();
            b.VeWcrSel = br.ReadUInt32();
            b.VeWcrLutifOn = br.ReadUInt32();
            b.VeWcrLutifBase = br.ReadUInt32();
            int len = br.ReadInt32();
            if (len <= 0 || len > 16384) return null;
            b.OriginalWcrLut = new uint[len];
            for (int i = 0; i < len; i++) b.OriginalWcrLut[i] = br.ReadUInt32();
            return b;
        }
    }

    /// <summary>
    /// Module TOP 2 production hardware PQ controller for Dolby Vision Profile 5 (IPTPQc2).
    /// - Strictly opt-in (NEVER instantiated or opened unless profile5Mode == "pq-bridge")
    /// - Full 1:1 original snapshot saved in RAM + tmpfs pq-backup.bin BEFORE first register write
    /// - Double-buffered WCR_MAIN 17x17x17 swap inside whitelisted dp-map (never clobbers original LUT buffer)
    /// - Watchdog detects avocd picture-mode transitions and cleanly re-applies while P5 stream is active
    /// - Unconditional 1:1 restore on stream end, Dispose(), or standalone --restore-pq ExecStopPost!
    /// </summary>
    internal sealed class Profile5PqEngine : IP5PqCorrectionEngine
    {
        // Verified live S90C PontusM DE & VE register offsets
        public const uint RegDeXvyccBase = 0x19AC;    // 12 consecutive 32-bit regs (0x7019AC..0x7019D8)
        public const uint RegVeWcrOn = 0x1D00;        // 0x761D00
        public const uint RegVeWcrSel = 0x1D0C;       // 0x761D0C
        public const uint RegVeWcrLutifOn = 0x21000;  // 0x781000 (VE base 0x760000 + 0x21000)
        public const uint RegVeWcrLutifBase = 0x21024;// 0x781024
        public const uint WcrSlotStrideBytes = 0x4CE0; // 19,680 B (4,920 words, 16-byte aligned)

        private readonly IPqHardwareBackend _backend;
        private readonly string? _backupFilePath;
        private readonly object _lock = new object();

        private PqOriginalBackup? _backup;
        private DeXvyccMatrixQ313 _appliedMatrix;
        private uint[]? _appliedLut;
        private uint _shadowBaseAddr;
        private bool _active;
        private int _mmioWrites;
        private int _watchdogReapplyCount;

        public Profile5PqEngine(IPqHardwareBackend backend, string? backupFilePath = null)
        {
            _backend = backend;
            _backupFilePath = backupFilePath;
        }

        public bool IsActive { get { lock (_lock) return _active; } }
        public int MmioWriteCount { get { lock (_lock) return _mmioWrites; } }
        public int WatchdogReapplyCount { get { lock (_lock) return _watchdogReapplyCount; } }
        public string Status
        {
            get
            {
                lock (_lock)
                    return _active ? $"module2-p5-active (shadow=0x{_shadowBaseAddr:X8}, reapplied={_watchdogReapplyCount})" : "module2-p5-standby";
            }
        }

        public bool TryActivateProfile5(DeXvyccMatrixQ313 matrix, uint[]? wcrLut4913)
        {
            lock (_lock)
            {
                if (!_backend.Open()) return false;

                // 1. Capture full 1:1 original hardware state BEFORE touching any register
                if (_backup == null)
                {
                    var snap = CaptureCurrentState();
                    if (!ValidateDpMapAddress(snap.VeWcrLutifBase, WcrSlotStrideBytes))
                        return false;

                    _backup = snap;
                    PersistBackupFile(snap);
                }

                // 2. Select double-buffered shadow slot inside whitelisted dp-map (never clobber original LUT!)
                uint origBase = _backup.VeWcrLutifBase;
                uint candNext = origBase + WcrSlotStrideBytes;
                uint candPrev = origBase >= WcrSlotStrideBytes ? origBase - WcrSlotStrideBytes : 0;
                if (ValidateDpMapAddress(candNext, WcrSlotStrideBytes))
                    _shadowBaseAddr = candNext;
                else if (ValidateDpMapAddress(candPrev, WcrSlotStrideBytes))
                    _shadowBaseAddr = candPrev;
                else
                    return false;

                _appliedMatrix = matrix;
                _appliedLut = wcrLut4913;

                // 3. Write 17x17x17 LUT to shadow slot FIRST, then flip VE_WCR_LUTIF_BASE atomically, then update DE_XVYCC!
                ApplyHardwareLocked();
                _active = true;
                return true;
            }
        }

        /// <summary>
        /// Called periodically (e.g. every 1s) during active Profile 5 playback.
        /// If avocd overwrote any DE_XVYCC register or VE_WCR_LUTIF_BASE (e.g. picture-mode transition),
        /// re-applies our Profile 5 matrix + shadow LUT while keeping the pre-session _backup 100% immutable
        /// so RestoreDefault() / ExecStopPost ALWAYS restores the untouched original hardware state 1:1.
        /// </summary>
        public bool CheckWatchdogTick()
        {
            lock (_lock)
            {
                if (!_active || _backup == null) return false;
                uint[] expected = PackDeXvycc(_appliedMatrix);
                bool drifted = _backend.ReadVeReg(RegVeWcrLutifBase) != _shadowBaseAddr;
                if (!drifted)
                {
                    for (int i = 0; i < 12; i++)
                    {
                        if (_backend.ReadDeReg(RegDeXvyccBase + (uint)(i * 4)) != expected[i])
                        {
                            drifted = true;
                            break;
                        }
                    }
                }

                if (drifted)
                {
                    ApplyHardwareLocked();
                    _watchdogReapplyCount++;
                    return true;
                }
                return false;
            }
        }

        public void RestoreDefault()
        {
            lock (_lock)
            {
                if (_backup == null) return;
                RestoreBackupToHardware(_backend, _backup, ref _mmioWrites);
                _active = false;
                _backup = null;
                DeleteBackupFile();
            }
        }

        /// <summary>
        /// Standalone unconditional 1:1 restore from tmpfs pq-backup.bin (invoked by systemd ExecStopPost).
        /// </summary>
        public static bool RestoreFromBackupFile(IPqHardwareBackend backend, string backupFilePath, out int writes)
        {
            writes = 0;
            if (string.IsNullOrWhiteSpace(backupFilePath) || !File.Exists(backupFilePath))
                return true; // nothing to restore (Module TOP 2 was never activated)

            byte[] raw = File.ReadAllBytes(backupFilePath);
            var backup = PqOriginalBackup.Deserialize(raw);
            if (backup == null) return false;

            if (!backend.Open()) return false;
            RestoreBackupToHardware(backend, backup, ref writes);
            try { File.Delete(backupFilePath); } catch { }
            return true;
        }

        private PqOriginalBackup CaptureCurrentState()
        {
            var snap = new PqOriginalBackup
            {
                VeWcrOn = _backend.ReadVeReg(RegVeWcrOn),
                VeWcrSel = _backend.ReadVeReg(RegVeWcrSel),
                VeWcrLutifOn = _backend.ReadVeReg(RegVeWcrLutifOn),
                VeWcrLutifBase = _backend.ReadVeReg(RegVeWcrLutifBase)
            };
            for (int i = 0; i < 12; i++)
                snap.DeXvyccRegs[i] = _backend.ReadDeReg(RegDeXvyccBase + (uint)(i * 4));
            if (ValidateDpMapAddress(snap.VeWcrLutifBase, WcrSlotStrideBytes))
                _backend.ReadDpMapWords(snap.VeWcrLutifBase, snap.OriginalWcrLut, snap.OriginalWcrLut.Length);
            return snap;
        }

        private void ApplyHardwareLocked()
        {
            if (_appliedLut != null && _appliedLut.Length >= Profile5ColorMath.WcrLutEntryCount)
            {
                int words = Math.Min(_appliedLut.Length, Profile5ColorMath.WcrLutPaddedWords);
                _backend.WriteDpMapWords(_shadowBaseAddr, _appliedLut, words);
                _backend.WriteVeReg(RegVeWcrLutifBase, _shadowBaseAddr);
                _backend.WriteVeReg(RegVeWcrLutifOn, 1u);
                _backend.WriteVeReg(RegVeWcrOn, 1u);
                _mmioWrites += 3;
            }

            uint[] regs = PackDeXvycc(_appliedMatrix);
            for (int i = 0; i < 12; i++)
            {
                _backend.WriteDeReg(RegDeXvyccBase + (uint)(i * 4), regs[i]);
                _mmioWrites++;
            }
        }

        private static void RestoreBackupToHardware(IPqHardwareBackend backend, PqOriginalBackup b, ref int writes)
        {
            // Restore original LUT buffer + base pointer + WCR enable flags first, then DE_XVYCC 1:1
            if (b.VeWcrLutifBase >= backend.DpMapPhysBase &&
                (ulong)b.VeWcrLutifBase + WcrSlotStrideBytes <= (ulong)backend.DpMapPhysBase + backend.DpMapSize)
            {
                backend.WriteDpMapWords(b.VeWcrLutifBase, b.OriginalWcrLut, b.OriginalWcrLut.Length);
            }
            backend.WriteVeReg(RegVeWcrLutifBase, b.VeWcrLutifBase);
            backend.WriteVeReg(RegVeWcrLutifOn, b.VeWcrLutifOn);
            backend.WriteVeReg(RegVeWcrSel, b.VeWcrSel);
            backend.WriteVeReg(RegVeWcrOn, b.VeWcrOn);
            writes += 4;

            for (int i = 0; i < 12; i++)
            {
                backend.WriteDeReg(RegDeXvyccBase + (uint)(i * 4), b.DeXvyccRegs[i]);
                writes++;
            }
        }

        private bool ValidateDpMapAddress(uint physAddr, uint byteLen)
        {
            if (physAddr == 0 || (physAddr & 0xFu) != 0) return false;
            ulong start = physAddr;
            ulong end = start + byteLen;
            ulong mapStart = _backend.DpMapPhysBase;
            ulong mapEnd = mapStart + _backend.DpMapSize;
            return start >= mapStart && end <= mapEnd;
        }

        private void PersistBackupFile(PqOriginalBackup snap)
        {
            if (string.IsNullOrWhiteSpace(_backupFilePath)) return;
            try
            {
                string tmp = _backupFilePath + ".tmp";
                File.WriteAllBytes(tmp, snap.Serialize());
                File.Move(tmp, _backupFilePath, overwrite: true);
            }
            catch { }
        }

        private void DeleteBackupFile()
        {
            if (string.IsNullOrWhiteSpace(_backupFilePath)) return;
            try { if (File.Exists(_backupFilePath)) File.Delete(_backupFilePath); } catch { }
        }

        private static uint[] PackDeXvycc(DeXvyccMatrixQ313 m) => new uint[]
        {
            (ushort)m.YToR, (ushort)m.CbToR, (ushort)m.CrToR, m.YOffset,
            (ushort)m.YToG, (ushort)m.CbToG, (ushort)m.CrToG, m.UOffset,
            (ushort)m.YToB, (ushort)m.CbToB, (ushort)m.CrToB, m.VOffset
        };

        public void Dispose()
        {
            RestoreDefault();
            _backend.Dispose();
        }
    }

    /// <summary>
    /// Live Samsung Tizen 9 / PontusM /dev/dri/card2 mmap64 backend (dynamically reads DT phys addresses).
    /// Only opened when Module TOP 2 is explicitly opted-in or during --restore-pq!
    /// </summary>
    internal sealed unsafe class LinuxDriCard2PqBackend : IPqHardwareBackend
    {
        private const int O_RDWR = 0x2;
        private const int O_SYNC = 0x101000;
        private const int PROT_READ = 1;
        private const int PROT_WRITE = 2;
        private const int MAP_SHARED = 1;

        [DllImport("libc", SetLastError = true)] private static extern int open(string path, int flags);
        [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
        [DllImport("libc", SetLastError = true)] private static extern IntPtr mmap64(IntPtr addr, UIntPtr length, int prot, int flags, int fd, long offset);
        [DllImport("libc", SetLastError = true)] private static extern int munmap(IntPtr addr, UIntPtr length);

        private int _fd = -1;
        private IntPtr _deMap, _veMap, _dpMap;
        private uint _dePhys = 0x00700000, _deSize = 0x58000;
        private uint _vePhys = 0x00760000, _veSize = 0x28000;
        private uint _dpPhys = 0x84A00000, _dpSize = 0xE00000;

        public uint DpMapPhysBase => _dpPhys;
        public uint DpMapSize => _dpSize;

        public bool Open()
        {
            if (_fd >= 0) return true;
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return false;

            DiscoverDeviceTreeAddresses();
            _fd = open("/dev/dri/card2", O_RDWR | O_SYNC);
            if (_fd < 0) return false;

            _deMap = mmap64(IntPtr.Zero, (UIntPtr)_deSize, PROT_READ | PROT_WRITE, MAP_SHARED, _fd, _dePhys);
            _veMap = mmap64(IntPtr.Zero, (UIntPtr)_veSize, PROT_READ | PROT_WRITE, MAP_SHARED, _fd, _vePhys);
            _dpMap = mmap64(IntPtr.Zero, (UIntPtr)_dpSize, PROT_READ | PROT_WRITE, MAP_SHARED, _fd, _dpPhys);

            if (IsMapFail(_deMap) || IsMapFail(_veMap) || IsMapFail(_dpMap))
            {
                Dispose();
                return false;
            }
            return true;
        }

        public uint ReadDeReg(uint offset) => Volatile.Read(ref *(uint*)((byte*)_deMap + offset));
        public void WriteDeReg(uint offset, uint value) => Volatile.Write(ref *(uint*)((byte*)_deMap + offset), value);
        public uint ReadVeReg(uint offset) => Volatile.Read(ref *(uint*)((byte*)_veMap + offset));
        public void WriteVeReg(uint offset, uint value) => Volatile.Write(ref *(uint*)((byte*)_veMap + offset), value);

        public void ReadDpMapWords(uint physAddr, uint[] dst, int count)
        {
            uint off = physAddr - _dpPhys;
            uint* src = (uint*)((byte*)_dpMap + off);
            for (int i = 0; i < count; i++) dst[i] = Volatile.Read(ref src[i]);
        }

        public void WriteDpMapWords(uint physAddr, uint[] src, int count)
        {
            uint off = physAddr - _dpPhys;
            uint* dst = (uint*)((byte*)_dpMap + off);
            for (int i = 0; i < count; i++) Volatile.Write(ref dst[i], src[i]);
        }

        private void DiscoverDeviceTreeAddresses()
        {
            try
            {
                string regPath = "/proc/device-tree/soc/sdp_dp@00c00000/reg";
                if (File.Exists(regPath))
                {
                    byte[] b = File.ReadAllBytes(regPath);
                    if (b.Length >= 48)
                    {
                        // sdp_dp[4] = DE, sdp_dp[5] = VE (big-endian 32-bit addr/size pairs)
                        _dePhys = ReadBe32(b, 32); _deSize = ReadBe32(b, 36);
                        _vePhys = ReadBe32(b, 40); _veSize = ReadBe32(b, 44);
                    }
                }
            }
            catch { }
        }

        private static uint ReadBe32(byte[] b, int o) => ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
        private static bool IsMapFail(IntPtr p) => p == IntPtr.Zero || p.ToInt64() == -1;

        public void Dispose()
        {
            if (!IsMapFail(_deMap)) { munmap(_deMap, (UIntPtr)_deSize); _deMap = IntPtr.Zero; }
            if (!IsMapFail(_veMap)) { munmap(_veMap, (UIntPtr)_veSize); _veMap = IntPtr.Zero; }
            if (!IsMapFail(_dpMap)) { munmap(_dpMap, (UIntPtr)_dpSize); _dpMap = IntPtr.Zero; }
            if (_fd >= 0) { close(_fd); _fd = -1; }
        }
    }

    /// <summary>In-memory mock backend for 100% deterministic offline testing of backup/swap/watchdog/restore.</summary>
    internal sealed class InMemoryMockPqBackend : IPqHardwareBackend
    {
        public uint DpMapPhysBase => 0x84A00000;
        public uint DpMapSize => 0xE00000;
        public readonly uint[] DeRegs = new uint[0x58000 / 4];
        public readonly uint[] VeRegs = new uint[0x28000 / 4];
        public readonly uint[] DpMapWords = new uint[0xE00000 / 4];
        public bool Opened { get; private set; }

        public InMemoryMockPqBackend()
        {
            // Seed with verified live S90C HDR10 MM values from Run 8!
            var hdr = DeXvyccMatrixQ313.S90cHdrBt2020;
            uint[] init =
            {
                (ushort)hdr.YToR, (ushort)hdr.CbToR, (ushort)hdr.CrToR, hdr.YOffset,
                (ushort)hdr.YToG, (ushort)hdr.CbToG, (ushort)hdr.CrToG, hdr.UOffset,
                (ushort)hdr.YToB, (ushort)hdr.CbToB, (ushort)hdr.CrToB, hdr.VOffset
            };
            for (int i = 0; i < 12; i++) DeRegs[(Profile5PqEngine.RegDeXvyccBase >> 2) + i] = init[i];
            VeRegs[Profile5PqEngine.RegVeWcrOn >> 2] = 1;
            VeRegs[Profile5PqEngine.RegVeWcrSel >> 2] = 1;
            VeRegs[Profile5PqEngine.RegVeWcrLutifOn >> 2] = 1;
            VeRegs[Profile5PqEngine.RegVeWcrLutifBase >> 2] = 0x8560E800;
        }

        public bool Open() { Opened = true; return true; }
        public uint ReadDeReg(uint offset) => DeRegs[offset >> 2];
        public void WriteDeReg(uint offset, uint value) => DeRegs[offset >> 2] = value;
        public uint ReadVeReg(uint offset) => VeRegs[offset >> 2];
        public void WriteVeReg(uint offset, uint value) => VeRegs[offset >> 2] = value;

        public void ReadDpMapWords(uint physAddr, uint[] dst, int count)
        {
            int idx = (int)((physAddr - DpMapPhysBase) >> 2);
            Array.Copy(DpMapWords, idx, dst, 0, count);
        }

        public void WriteDpMapWords(uint physAddr, uint[] src, int count)
        {
            int idx = (int)((physAddr - DpMapPhysBase) >> 2);
            Array.Copy(src, 0, DpMapWords, idx, count);
        }

        public uint[] SnapshotTargetRegs()
        {
            var snap = new uint[16];
            for (int i = 0; i < 12; i++) snap[i] = ReadDeReg(Profile5PqEngine.RegDeXvyccBase + (uint)(i * 4));
            snap[12] = ReadVeReg(Profile5PqEngine.RegVeWcrOn);
            snap[13] = ReadVeReg(Profile5PqEngine.RegVeWcrSel);
            snap[14] = ReadVeReg(Profile5PqEngine.RegVeWcrLutifOn);
            snap[15] = ReadVeReg(Profile5PqEngine.RegVeWcrLutifBase);
            return snap;
        }

        public bool MatchesTargetRegs(uint[] expected)
        {
            uint[] cur = SnapshotTargetRegs();
            if (expected.Length != cur.Length) return false;
            for (int i = 0; i < cur.Length; i++)
                if (cur[i] != expected[i]) return false;
            return true;
        }

        public void Dispose() { }
    }
}

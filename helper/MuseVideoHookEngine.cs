using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace DvBridge
{
    internal sealed class MuseMapEntry
    {
        public uint Start;
        public uint End;
        public uint FileOffset;
        public bool IsRead;
        public bool IsWrite;
        public bool IsExec;
        public string Path = "";
    }

    internal sealed class MuseHookVerifyResult
    {
        public bool Ok { get; set; }
        public int MusePid { get; set; }
        public bool LibraryMapped { get; set; }
        public string LibraryPath { get; set; } = "";
        public bool RxpStockMatch { get; set; }
        public bool CaveZeroed { get; set; }
        public string DiskRxpSha256 { get; set; } = "";
        public string MemRxpSha256 { get; set; } = "";
        public string Message { get; set; } = "";
    }

    internal sealed class MuseHookTelemetry
    {
        public bool Attached { get; set; }
        public int MusePid { get; set; }
        public uint LoadBase { get; set; }
        public uint FramesSeen { get; set; }
        public uint FramesDvRewritten { get; set; }
        public uint FramesCacheHit { get; set; }
        public uint FramesIpcMiss { get; set; }
        public uint FramesTimeout { get; set; }
        public uint DiagFirstLen { get; set; }
        public uint DiagFirstScLen { get; set; }
        public string DiagNalMaskHex { get; set; } = "";
        public string DiagFirst16Hex { get; set; } = "";
        public string LastProfile { get; set; } = "none";
        public string Status { get; set; } = "standby";
    }

    /// <summary>
    /// Abstraction over target muse-server process memory so Stage 2 Layer-0A can be
    /// verified deterministically offline on Windows using real S90C ELF binaries!
    /// </summary>
    internal interface IMuseProcessMemory : IDisposable
    {
        int FindMuseServerPid();
        List<MuseMapEntry> ReadProcMaps(int pid);
        bool ReadMemory(int pid, uint addr, byte[] buffer, int count);
        bool WriteMemory(int pid, uint addr, byte[] buffer, int count);
        bool RunUnderSigStopBracket(int pid, Func<bool> action);
    }

    /// <summary>
    /// Stage 2 System-Wide Layer-0A Video Hook Engine for Samsung Tizen 9 muse-server.
    /// - Targets ONLY /prd/usr/lib/openmax/libOMX.SDP.DVDE.Decoder.so.1.1.0 (0% collision with vetro-audio-bridge)
    /// - Single 4-byte atomic callsite patch (VIDIOC_QBUF blx ioctl@PLT -> Thumb-2 cave)
    /// - Lock-free 2048 B SHM mailbox in rw-p tail slack -> reuses 100% verified C# DvRpuParser,
    ///   Hdr10PlusConverter, HevcSpsVuiPatcher, and opt-in Profile5PqEngine!
    /// - Coordinates SIGSTOP all-threads bracket via shared /tmp/vetro-muse-mem.lock
    /// - Unconditional 1:1 stock restoration + SHA-256 r-xp verification!
    /// </summary>
    internal sealed class MuseVideoHookEngine : IDvMuseVideoHook
    {
        private readonly IMuseProcessMemory _proc;
        private readonly DvTransformOptions _opts;
        private readonly IP5PqCorrectionEngine _p5Engine;
        private readonly string _dvdeLibPath;
        private readonly object _lock = new object();

        private DvdeElfPlan? _plan;
        private EmittedVideoHookPayload? _payload;
        private int _attachedPid;
        private uint _attachedLoadBase;
        private uint _lastHandledSeq;
        private uint _lastObservedActivity;
        private uint _lastObservedFramesSeen;
        private long _lastFrameSeenTicks;
        private long _lastP5FrameTicks;
        private long _p5ActivatedAtTicks;
        private int _lastCachedP5SpsLen;
        private bool _p5ActivatedByHook;
        private string _lastProfile = "none";
        private string _status = "stage2-standby";
        private readonly Lazy<(DeXvyccMatrixQ313 Mat, uint[] Lut)> _p5Tables = new Lazy<(DeXvyccMatrixQ313, uint[])>(() =>
            (Profile5ColorMath.ComputeDeXvyccMatrixQ313(), Profile5ColorMath.BuildWcrMain17x17x17Lut()));

        public bool IsSupported => true;
        public bool IsAttached { get { lock (_lock) return _attachedPid > 0 && _attachedLoadBase != 0; } }
        public string TargetElement => "libOMX.SDP.DVDE.Decoder.so";
        public string TargetPad => "SDP_DvdeDec_InputBufferProcess:VIDIOC_QBUF";
        public string ExpectedStreamFormat => "byte-stream+hvc1";
        public string[] ExcludedAudioBridgeTargets => ElfSymbolDiscovery.AudioBridgeExclusiveLibs;
        public string Status { get { lock (_lock) return _status; } }
        public DvdeElfPlan? ActivePlan { get { lock (_lock) return _plan; } }
        public EmittedVideoHookPayload? ActivePayload { get { lock (_lock) return _payload; } }

        public MuseVideoHookEngine(
            IMuseProcessMemory proc,
            DvTransformOptions opts,
            IP5PqCorrectionEngine p5Engine,
            string? dvdeLibPath = null)
        {
            _proc = proc;
            _opts = opts;
            _p5Engine = p5Engine;
            _dvdeLibPath = string.IsNullOrWhiteSpace(dvdeLibPath) ? ElfSymbolDiscovery.DefaultDvdeLibPath : dvdeLibPath!;
        }

        private static bool _jitWarmedUp;

        private static void WarmupJitOnce()
        {
            if (_jitWarmedUp) return;
            _jitWarmedUp = true;
            try
            {
                // Pre-JIT hot-path RPU parser, ST 2094-40 Bezier encoder & P5 MDCV/CLL builder
                // BEFORE flipping SHM.Enabled=1 so frame #0 (IDR) responds in < 2 ms (0 timeouts!).
                var fakeRpu = new DvRpuMetadata
                {
                    RpuType = 2,
                    RpuFormat = 18,
                    HasL1 = true,
                    L1MinPq = 62,
                    L1MaxPq = 3079,
                    L1AvgPq = 1400,
                    SourceMinPq = 62,
                    SourceMaxPq = 3079
                };
                var opts = new DvTransformOptions();
                var meta = Hdr10PlusConverter.ComputeMetadata(fakeRpu, opts);
                _ = Hdr10PlusConverter.BuildPrefixSeiNal(meta, 1);
                _ = HevcSpsVuiPatcher.BuildStaticHdr10MdcvCllSeiNal(1000, 1000, 400);
                // Also JIT DvRpuParser.ParseNal on a minimal valid-header slice (graceful null on short input)
                byte[] tiny = new byte[16];
                tiny[0] = 0x7C; tiny[1] = 0x01; tiny[2] = 0x19;
                _ = DvRpuParser.ParseNal(tiny, 0, tiny.Length, strictCrc: false);
            }
            catch { }
        }

        /// <summary>
        /// Ensures the 4-byte VIDIOC_QBUF hook + Thumb-2 cave + SHM mailbox are cleanly attached
        /// to muse-server's mapped libOMX.SDP.DVDE.Decoder.so.1.1.0. Fail-closed on OTA mismatch.
        /// </summary>
        public bool TryAttachOrVerify(out string message)
        {
            WarmupJitOnce();
            if (_opts.EnableProfile5VuiPatch) _ = _p5Tables.Value;
            lock (_lock)
            {
                int pid = _proc.FindMuseServerPid();
                if (pid <= 0)
                {
                    ResetAttachedStateLocked("waiting-muse-server");
                    message = "muse-server-not-running";
                    return false;
                }

                var maps = _proc.ReadProcMaps(pid);
                MuseMapEntry? rxp = FindDvdeRxpMap(maps);
                if (rxp == null)
                {
                    // Normal on cold boot until first video playback triggers dlopen(libOMX.SDP.DVDE.Decoder.so)
                    ResetAttachedStateLocked("waiting-dvde-dlopen");
                    message = "dvde-not-mapped-yet";
                    return false;
                }

                // Hard safety invariant: NEVER patch any library owned by vetro-audio-bridge!
                if (ElfSymbolDiscovery.IsAudioBridgeOwnedLib(rxp.Path))
                {
                    _status = "blocked-audio-bridge-collision";
                    message = "refused-audio-bridge-owned-library";
                    return false;
                }

                string libFile = File.Exists(rxp.Path) ? rxp.Path : _dvdeLibPath;
                if (_plan == null || !string.Equals(_plan.LibraryPath, libFile, StringComparison.Ordinal))
                {
                    _plan = ElfSymbolDiscovery.DiscoverFromFile(libFile);
                    if (!_plan.IsValid)
                    {
                        _status = "ota-blocked:" + (_plan.Error ?? "unknown");
                        message = _status;
                        return false;
                    }
                    _payload = Thumb2VideoHookEmitter.Emit(_plan);
                }

                uint loadBase = rxp.Start - (uint)_plan.RxpFileOffset;
                if (_attachedPid == pid && _attachedLoadBase == loadBase)
                {
                    // Already attached to this exact mapping — verify callsite is still our 4-byte BL
                    byte[] cur = new byte[4];
                    if (_proc.ReadMemory(pid, loadBase + _plan.HookCallsiteOffset, cur, 4) &&
                        BytesEqual(cur, _payload!.CallsitePatch4B))
                    {
                        message = "already-attached";
                        return true;
                    }
                }

                // Verify rw-p page covers ShmRwVaddr + ShmSize before writing a single byte!
                uint shmAbs = loadBase + _plan.ShmRwVaddr;
                bool rwCovered = false;
                for (int i = 0; i < maps.Count; i++)
                {
                    var m = maps[i];
                    if (m.IsWrite && m.Start <= shmAbs && shmAbs + _plan.ShmSize <= m.End)
                    {
                        rwCovered = true;
                        break;
                    }
                }
                if (!rwCovered)
                {
                    _status = "ota-blocked:rw-shm-unmapped";
                    message = _status;
                    return false;
                }

                // Verify live callsite matches expected original 4 bytes (or already our patch) -> OTA fail-closed!
                byte[] liveCall = new byte[4];
                if (!_proc.ReadMemory(pid, loadBase + _plan.HookCallsiteOffset, liveCall, 4))
                {
                    _status = "err-read-callsite";
                    message = _status;
                    return false;
                }
                bool isOrig = BytesEqual(liveCall, _plan.OriginalCallsiteBytes);
                bool isOurs = BytesEqual(liveCall, _payload!.CallsitePatch4B);
                if (!isOrig && !isOurs)
                {
                    _status = "ota-blocked:callsite-bytes-mismatch";
                    message = _status;
                    return false;
                }

                // Prepare clean initialized 2048 B SHM header
                byte[] shmInit = new byte[DvHookShmLayout.TotalBytes];
                WriteU32(shmInit, DvHookShmLayout.OffMagic, DvHookShmLayout.Magic);
                WriteU32(shmInit, DvHookShmLayout.OffVersion, DvHookShmLayout.Version);
                WriteU32(shmInit, DvHookShmLayout.OffEnabled, 1u);
                WriteU32(shmInit, DvHookShmLayout.OffFlags, BuildFlags());

                // Atomic patch under all-threads SIGSTOP bracket (coordinated via /tmp/vetro-muse-mem.lock)
                bool ok = _proc.RunUnderSigStopBracket(pid, () =>
                {
                    if (!_proc.WriteMemory(pid, shmAbs, shmInit, shmInit.Length)) return false;
                    if (!_proc.WriteMemory(pid, loadBase + _plan.CodeCaveFileOffset, _payload.CodeCaveBytes, _payload.CodeCaveBytes.Length)) return false;
                    if (!_proc.WriteMemory(pid, loadBase + _plan.HookCallsiteOffset, _payload.CallsitePatch4B, 4)) return false;
                    return true;
                });

                if (!ok)
                {
                    _status = "err-sigstop-write-failed";
                    message = _status;
                    return false;
                }

                _attachedPid = pid;
                _attachedLoadBase = loadBase;
                _lastHandledSeq = 0;
                _lastObservedActivity = 0;
                _lastObservedFramesSeen = 0;
                _lastFrameSeenTicks = 0;
                _lastCachedP5SpsLen = 0;
                _status = $"stage2-attached (pid={pid}, base=0x{loadBase:X8}, callsite=0x{_plan.HookCallsiteOffset:X4}, cave={_payload.CodeCaveBytes.Length}B)";
                message = "attached";
                return true;
            }
        }

        /// <summary>
        /// Polls the lock-free SHM mailbox in muse-server; if a new RPU cache-miss arrived,
        /// runs our verified C# DvRpuParser + Hdr10PlusConverter / HevcSpsVuiPatcher + opt-in Profile5PqEngine
        /// and publishes the ready Annex-B SEI (+ optional patched SPS) back into SHM.
        /// Returns true if a request was processed on this tick.
        /// </summary>
        public bool ProcessMailboxTick()
        {
            int pid;
            uint shmAbs;
            lock (_lock)
            {
                if (_attachedPid <= 0 || _attachedLoadBase == 0 || _plan == null)
                    return false;
                pid = _attachedPid;
                shmAbs = _attachedLoadBase + _plan.ShmRwVaddr;
            }

            // Read first 96 bytes (0x00..0x60) of SHM header in one pread64 syscall
            byte[] hdr = new byte[0x60];
            if (!_proc.ReadMemory(pid, shmAbs, hdr, hdr.Length))
            {
                // muse-server exited or unmapped library
                lock (_lock) ResetAttachedStateLocked("muse-detached");
                return false;
            }

            uint magic = ReadU32(hdr, DvHookShmLayout.OffMagic);
            if (magic != DvHookShmLayout.Magic)
            {
                lock (_lock) ResetAttachedStateLocked("shm-reset");
                return false;
            }

            // Track active HEVC playback (FramesSeen > 0) for 1 ms responsive polling
            uint fSeen = ReadU32(hdr, DvHookShmLayout.OffFramesSeen);
            if (fSeen != _lastObservedFramesSeen)
            {
                _lastObservedFramesSeen = fSeen;
                if (fSeen > 0)
                    Interlocked.Exchange(ref _lastFrameSeenTicks, DateTime.UtcNow.Ticks);
            }

            // Auto-restore Profile 5 PQ if playback stopped/paused for >3.0s
            uint act = ReadU32(hdr, DvHookShmLayout.OffLastDvActivity);
            if (act != _lastObservedActivity)
            {
                _lastObservedActivity = act;
                if (_p5ActivatedByHook)
                    Interlocked.Exchange(ref _lastP5FrameTicks, DateTime.UtcNow.Ticks);
            }
            else if (_p5ActivatedByHook)
            {
                double idleSec = (DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastP5FrameTicks)) / (double)TimeSpan.TicksPerSecond;
                if (idleSec >= 3.0)
                {
                    _p5Engine.RestoreDefault();
                    _p5ActivatedByHook = false;
                }
            }

            uint reqSeq = ReadU32(hdr, DvHookShmLayout.OffReqSeq);
            uint respSeq = ReadU32(hdr, DvHookShmLayout.OffRespSeq);
            if (reqSeq == respSeq || reqSeq == _lastHandledSeq)
                return false;

            uint reqHash = ReadU32(hdr, DvHookShmLayout.OffReqRpuHash);
            int rpuLen = (int)ReadU32(hdr, DvHookShmLayout.OffReqRpuLen);
            int spsLen = (int)ReadU32(hdr, DvHookShmLayout.OffReqSpsLen);
            bool hasEl = ReadU32(hdr, DvHookShmLayout.OffReqHasEl) != 0;

            byte[] seiWithSc = Array.Empty<byte>();
            byte[] spsWithSc = Array.Empty<byte>();
            DvProfileKind prof = DvProfileKind.Unknown;

            if (rpuLen >= 12 && rpuLen <= DvHookShmLayout.MaxReqRpuBytes)
            {
                byte[] rpuBuf = new byte[rpuLen];
                if (_proc.ReadMemory(pid, shmAbs + DvHookShmLayout.OffReqRpuBuf, rpuBuf, rpuLen))
                {
                    var rpu = DvRpuParser.ParseNal(rpuBuf, 0, rpuLen, _opts.StrictRpuCrc);
                    if (rpu != null)
                    {
                        prof = rpu.ClassifyProfile(hasEl);
                        _lastProfile = MkvRemuxer.FormatProfile(prof);

                        if (prof == DvProfileKind.Profile5IptPqc2)
                        {
                            if (_opts.EnableProfile5VuiPatch)
                            {
                                byte[] mdcv = HevcSpsVuiPatcher.BuildStaticHdr10MdcvCllSeiNal(1000, 1000, 400);
                                seiWithSc = PrependStartCode4(mdcv);

                                if (spsLen >= 12 && spsLen <= DvHookShmLayout.MaxReqSpsBytes)
                                {
                                    byte[] origSps = new byte[spsLen];
                                    if (_proc.ReadMemory(pid, shmAbs + DvHookShmLayout.OffReqSpsBuf, origSps, spsLen))
                                    {
                                        byte[] patchedSps = HevcSpsVuiPatcher.PatchSpsNal(origSps, 0, spsLen, out bool pOk);
                                        if (pOk && patchedSps.Length + 4 <= DvHookShmLayout.MaxCachedSpsBytes)
                                            spsWithSc = PrependStartCode4(patchedSps);
                                    }
                                }

                                // Activate opt-in Profile 5 PQ bridge (DE_XVYCC Q3.13 + WCR_MAIN 17^3)
                                if (!_p5ActivatedByHook)
                                {
                                    var (mat, lut) = _p5Tables.Value;
                                    if (_p5Engine.TryActivateProfile5(mat, lut))
                                    {
                                        _p5ActivatedByHook = true;
                                        long nowT = DateTime.UtcNow.Ticks;
                                        Interlocked.Exchange(ref _lastP5FrameTicks, nowT);
                                        Interlocked.Exchange(ref _p5ActivatedAtTicks, nowT);
                                    }
                                }
                            }
                        }
                        else if (prof == DvProfileKind.Profile81 || prof == DvProfileKind.Profile7Mel || prof == DvProfileKind.Profile7FelBl)
                        {
                            _lastCachedP5SpsLen = 0;
                            if (_p5ActivatedByHook)
                            {
                                _p5Engine.RestoreDefault();
                                _p5ActivatedByHook = false;
                            }
                            var meta = Hdr10PlusConverter.ComputeMetadata(rpu, _opts);
                            byte[] seiNal = Hdr10PlusConverter.BuildPrefixSeiNal(meta, _opts.St2094ApplicationVersion);
                            if (seiNal.Length + 4 <= DvHookShmLayout.MaxCachedSeiBytes)
                                seiWithSc = PrependStartCode4(seiNal);
                        }
                        else
                        {
                            _lastCachedP5SpsLen = 0;
                        }
                    }
                }
            }

            // Write cached payload buffers FIRST, then metadata fields, and finally RespSeq = reqSeq!
            // Preserve the last patched Profile 5 SPS across non-IDR shot changes so subsequent IDRs stay 9/16/9!
            if (seiWithSc.Length > 0)
                _proc.WriteMemory(pid, shmAbs + DvHookShmLayout.OffCachedSeiBuf, seiWithSc, seiWithSc.Length);
            int effectiveSpsLen = spsWithSc.Length;
            if (spsWithSc.Length > 0)
            {
                _proc.WriteMemory(pid, shmAbs + DvHookShmLayout.OffCachedSpsBuf, spsWithSc, spsWithSc.Length);
                if (prof == DvProfileKind.Profile5IptPqc2)
                    _lastCachedP5SpsLen = spsWithSc.Length;
            }
            else if (prof == DvProfileKind.Profile5IptPqc2 && _opts.EnableProfile5VuiPatch && _lastCachedP5SpsLen > 0)
            {
                effectiveSpsLen = _lastCachedP5SpsLen;
            }

            byte[] metaBlock = new byte[20];
            WriteU32(metaBlock, 0, reqHash);
            WriteU32(metaBlock, 4, (uint)rpuLen);
            WriteU32(metaBlock, 8, (uint)seiWithSc.Length);
            WriteU32(metaBlock, 12, (uint)effectiveSpsLen);
            WriteU32(metaBlock, 16, (uint)prof);
            _proc.WriteMemory(pid, shmAbs + DvHookShmLayout.OffCachedRpuHash, metaBlock, metaBlock.Length);

            byte[] respBytes = new byte[4];
            WriteU32(respBytes, 0, reqSeq);
            _proc.WriteMemory(pid, shmAbs + DvHookShmLayout.OffRespSeq, respBytes, 4);
            _lastHandledSeq = reqSeq;
            return true;
        }

        public MuseHookTelemetry ReadTelemetry()
        {
            var t = new MuseHookTelemetry();
            int pid;
            uint shmAbs, loadBase;
            lock (_lock)
            {
                t.Attached = _attachedPid > 0 && _attachedLoadBase != 0;
                t.MusePid = _attachedPid;
                t.LoadBase = _attachedLoadBase;
                t.LastProfile = _lastProfile;
                t.Status = _status;
                if (!t.Attached || _plan == null) return t;
                pid = _attachedPid;
                loadBase = _attachedLoadBase;
                shmAbs = loadBase + _plan.ShmRwVaddr;
            }
            byte[] hdr = new byte[0x60];
            if (_proc.ReadMemory(pid, shmAbs, hdr, hdr.Length) && ReadU32(hdr, DvHookShmLayout.OffMagic) == DvHookShmLayout.Magic)
            {
                t.FramesSeen = ReadU32(hdr, DvHookShmLayout.OffFramesSeen);
                t.FramesDvRewritten = ReadU32(hdr, DvHookShmLayout.OffFramesDvRewritten);
                t.FramesCacheHit = ReadU32(hdr, DvHookShmLayout.OffFramesCacheHit);
                t.FramesIpcMiss = ReadU32(hdr, DvHookShmLayout.OffFramesIpcMiss);
                t.FramesTimeout = ReadU32(hdr, DvHookShmLayout.OffFramesTimeout);
                byte[] diag = new byte[0x30];
                if (_proc.ReadMemory(pid, shmAbs + DvHookShmLayout.OffDiagFirstLen, diag, diag.Length))
                {
                    t.DiagFirstLen = ReadU32(diag, 0);
                    uint lo = ReadU32(diag, 4);
                    uint hi = ReadU32(diag, 8);
                    t.DiagFirstScLen = ReadU32(diag, 12);
                    t.DiagNalMaskHex = $"{hi:X8}:{lo:X8}";
                    t.DiagFirst16Hex = BitConverter.ToString(diag, 16, 16).Replace("-", "");
                }
            }
            return t;
        }

        /// <summary>
        /// Unconditional 1:1 restoration of libOMX.SDP.DVDE.Decoder.so.1.1.0 back to stock
        /// (restores original 4-byte blx ioctl@PLT, waits >25ms drain, zeroes r-xp cave & rw-p SHM,
        /// and restores Profile 5 PQ if active). Safe to call from stop(), Dispose(), or ExecStopPost!
        /// </summary>
        public bool RestoreToStock(out string message)
        {
            lock (_lock)
            {
                if (_p5ActivatedByHook)
                {
                    try { _p5Engine.RestoreDefault(); } catch { }
                    _p5ActivatedByHook = false;
                }

                int pid = _attachedPid > 0 ? _attachedPid : _proc.FindMuseServerPid();
                if (pid <= 0)
                {
                    ResetAttachedStateLocked("restored-no-muse");
                    message = "muse-server-not-running";
                    return true;
                }

                var maps = _proc.ReadProcMaps(pid);
                MuseMapEntry? rxp = FindDvdeRxpMap(maps);
                if (rxp == null)
                {
                    ResetAttachedStateLocked("restored-dvde-unmapped");
                    message = "dvde-not-mapped";
                    return true;
                }

                string libFile = File.Exists(rxp.Path) ? rxp.Path : _dvdeLibPath;
                _plan ??= ElfSymbolDiscovery.DiscoverFromFile(libFile);
                if (!_plan.IsValid)
                {
                    ResetAttachedStateLocked("restore-skipped-invalid-plan");
                    message = _plan.Error ?? "invalid-plan";
                    return false;
                }

                uint loadBase = rxp.Start - (uint)_plan.RxpFileOffset;
                uint shmAbs = loadBase + _plan.ShmRwVaddr;

                // Step 1: Flip SHM.Enabled = 0 immediately so no new frame enters the mailbox
                byte[] zero4 = new byte[4];
                _proc.WriteMemory(pid, shmAbs + DvHookShmLayout.OffEnabled, zero4, 4);

                // Step 2: Atomically restore original 4-byte blx ioctl@PLT under SIGSTOP bracket
                bool restoredCallsite = _proc.RunUnderSigStopBracket(pid, () =>
                    _proc.WriteMemory(pid, loadBase + _plan.HookCallsiteOffset, _plan.OriginalCallsiteBytes, 4));

                // Step 3: Drain (>50 ms max poll timeout inside cave) before zeroing r-xp cave & rw-p SHM
                Thread.Sleep(65);

                int caveZeroLen = _payload != null ? _payload.CodeCaveBytes.Length : (int)Math.Min(_plan.CodeCaveCapacity, 2048u);
                byte[] zeroCave = new byte[caveZeroLen];
                byte[] zeroShm = new byte[DvHookShmLayout.TotalBytes];

                bool zeroed = _proc.RunUnderSigStopBracket(pid, () =>
                {
                    bool a = _proc.WriteMemory(pid, loadBase + _plan.CodeCaveFileOffset, zeroCave, zeroCave.Length);
                    bool b = _proc.WriteMemory(pid, shmAbs, zeroShm, zeroShm.Length);
                    return a && b;
                });

                ResetAttachedStateLocked("stage2-restored-stock");
                message = (restoredCallsite && zeroed) ? "restored-1to1-stock" : "partial-restore";
                return restoredCallsite && zeroed;
            }
        }

        /// <summary>
        /// Verifies 1:1 SHA-256 of libOMX.SDP.DVDE.Decoder.so.1.1.0 r-xp segment in muse-server
        /// memory against the signed on-disk ELF file + confirms zeroed cave.
        /// </summary>
        public MuseHookVerifyResult VerifyStockRxp()
        {
            var res = new MuseHookVerifyResult { LibraryPath = _dvdeLibPath };
            int pid = _proc.FindMuseServerPid();
            res.MusePid = pid;
            if (pid <= 0)
            {
                res.Ok = true;
                res.RxpStockMatch = true;
                res.CaveZeroed = true;
                res.Message = "muse-server-not-running";
                return res;
            }

            var maps = _proc.ReadProcMaps(pid);
            MuseMapEntry? rxp = FindDvdeRxpMap(maps);
            if (rxp == null)
            {
                res.Ok = true;
                res.LibraryMapped = false;
                res.RxpStockMatch = true;
                res.CaveZeroed = true;
                res.Message = "dvde-not-mapped-stock";
                return res;
            }

            res.LibraryMapped = true;
            string libFile = File.Exists(rxp.Path) ? rxp.Path : _dvdeLibPath;
            res.LibraryPath = libFile;

            var plan = _plan ?? ElfSymbolDiscovery.DiscoverFromFile(libFile);
            if (!plan.IsValid)
            {
                res.Ok = false;
                res.Message = plan.Error ?? "invalid-elf-plan";
                return res;
            }

            uint loadBase = rxp.Start - (uint)plan.RxpFileOffset;
            byte[] memRxp = new byte[plan.RxpFileSize];
            if (!_proc.ReadMemory(pid, loadBase + (uint)plan.RxpFileOffset, memRxp, memRxp.Length))
            {
                res.Ok = false;
                res.Message = "read-mem-failed";
                return res;
            }

            res.DiskRxpSha256 = plan.RxpPrefixSha256;
            res.MemRxpSha256 = ElfSymbolDiscovery.Sha256Hex(memRxp, 0, memRxp.Length);
            res.RxpStockMatch = string.Equals(res.DiskRxpSha256, res.MemRxpSha256, StringComparison.Ordinal);

            int checkCaveLen = (int)Math.Min(plan.CodeCaveCapacity, 2048u);
            byte[] memCave = new byte[checkCaveLen];
            bool caveZero = _proc.ReadMemory(pid, loadBase + plan.CodeCaveFileOffset, memCave, checkCaveLen);
            if (caveZero)
            {
                for (int i = 0; i < memCave.Length; i++)
                    if (memCave[i] != 0) { caveZero = false; break; }
            }
            res.CaveZeroed = caveZero;
            res.Ok = res.RxpStockMatch && res.CaveZeroed;
            res.Message = res.Ok ? "stock-1to1-verified" : "modified-rxp-or-cave";
            return res;
        }

        /// <summary>Background runner for Stage 2 Layer-0A mode (1 ms when framesSeen > 0 / active, 10 ms idle).</summary>
        public async Task RunWatcherLoopAsync(CancellationToken ct)
        {
            int idlePolls = 0;
            long lastWdTicks = DateTime.UtcNow.Ticks;
            while (!ct.IsCancellationRequested)
            {
                if (!IsAttached)
                {
                    TryAttachOrVerify(out _);
                    try { await Task.Delay(250, ct); } catch (OperationCanceledException) { break; }
                    continue;
                }

                bool didWork = ProcessMailboxTick();
                if (didWork)
                {
                    idlePolls = 0;
                }
                else
                {
                    idlePolls++;
                    long frameTicks = Interlocked.Read(ref _lastFrameSeenTicks);
                    bool activePlayback = _lastObservedFramesSeen > 0 &&
                        frameTicks > 0 &&
                        (DateTime.UtcNow.Ticks - frameTicks) < (2 * TimeSpan.TicksPerSecond);
                    int delayMs = activePlayback ? 1 : (idlePolls < 60 ? 2 : 10);
                    try { await Task.Delay(delayMs, ct); } catch (OperationCanceledException) { break; }
                }

                // Fast 4 Hz (250 ms) Profile 5 PQ watchdog during first 6 s (catches avocd SDR->HDR transition quickly), then 1 Hz
                long nowTicks = DateTime.UtcNow.Ticks;
                if (_p5ActivatedByHook)
                {
                    long actAt = Interlocked.Read(ref _p5ActivatedAtTicks);
                    long wdInterval = (nowTicks - actAt) < (6 * TimeSpan.TicksPerSecond)
                        ? (TimeSpan.TicksPerSecond / 4)
                        : TimeSpan.TicksPerSecond;
                    if ((nowTicks - lastWdTicks) >= wdInterval)
                    {
                        lastWdTicks = nowTicks;
                        try { _p5Engine.CheckWatchdogTick(); } catch { }
                    }
                }
            }
        }

        private uint BuildFlags()
        {
            uint f = 0;
            if (_opts.StripDvRpuNal) f |= DvHookShmLayout.FlagStripDvRpu;
            if (_opts.StripProfile7ElNal) f |= DvHookShmLayout.FlagStripProfile7El;
            if (_opts.EnableProfile5VuiPatch) f |= DvHookShmLayout.FlagEnableProfile5Vui;
            return f;
        }

        private void ResetAttachedStateLocked(string status)
        {
            if (_p5ActivatedByHook)
            {
                try { _p5Engine.RestoreDefault(); } catch { }
                _p5ActivatedByHook = false;
            }
            _attachedPid = 0;
            _attachedLoadBase = 0;
            _lastHandledSeq = 0;
            _lastObservedFramesSeen = 0;
            _lastFrameSeenTicks = 0;
            _lastCachedP5SpsLen = 0;
            _status = status;
        }

        private static MuseMapEntry? FindDvdeRxpMap(List<MuseMapEntry> maps)
        {
            for (int i = 0; i < maps.Count; i++)
            {
                var m = maps[i];
                if (m.IsExec && !string.IsNullOrEmpty(m.Path) &&
                    Path.GetFileName(m.Path).StartsWith(ElfSymbolDiscovery.DvdeLibMatchPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return m;
                }
            }
            return null;
        }

        private static byte[] PrependStartCode4(byte[] nal)
        {
            var r = new byte[4 + nal.Length];
            r[0] = 0; r[1] = 0; r[2] = 0; r[3] = 1;
            Buffer.BlockCopy(nal, 0, r, 4, nal.Length);
            return r;
        }

        private static bool BytesEqual(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        internal static uint ReadU32(byte[] b, int o) => (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));
        internal static void WriteU32(byte[] b, int o, uint v)
        {
            b[o] = (byte)(v & 0xFF); b[o + 1] = (byte)((v >> 8) & 0xFF);
            b[o + 2] = (byte)((v >> 16) & 0xFF); b[o + 3] = (byte)((v >> 24) & 0xFF);
        }

        public void Dispose()
        {
            try { RestoreToStock(out _); } catch { }
            _proc.Dispose();
        }
    }

    /// <summary>
    /// Live Samsung Tizen 9 /proc/<pid>/mem private-COW backend with shared cross-shard flock
    /// (/tmp/vetro-muse-mem.lock) and all-threads SIGSTOP/SIGCONT bracket (never races with vetro-audio-bridge!).
    /// </summary>
    internal sealed unsafe class LinuxMuseProcessMemory : IMuseProcessMemory
    {
        private const int O_RDWR = 2;
        private const int O_CREAT = 0x40;
        private const int O_CLOEXEC = 0x80000;
        private const int LOCK_EX = 2;
        private const int LOCK_UN = 8;
        private const int SIGSTOP = 19;
        private const int SIGCONT = 18;
        private const string SharedMuseLockPath = "/tmp/vetro-muse-mem.lock";

        [DllImport("libc", SetLastError = true)] private static extern int open(string path, int flags, int mode);
        [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
        [DllImport("libc", SetLastError = true)] private static extern int flock(int fd, int operation);
        [DllImport("libc", SetLastError = true)] private static extern int kill(int pid, int sig);
        [DllImport("libc", SetLastError = true)] private static extern IntPtr pread64(int fd, byte* buf, IntPtr count, long offset);
        [DllImport("libc", SetLastError = true)] private static extern IntPtr pwrite64(int fd, byte* buf, IntPtr count, long offset);

        public int FindMuseServerPid()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return 0;
            try
            {
                foreach (string dir in Directory.EnumerateDirectories("/proc"))
                {
                    string name = Path.GetFileName(dir);
                    if (!int.TryParse(name, out int pid) || pid <= 1) continue;
                    string commPath = Path.Combine(dir, "comm");
                    if (!File.Exists(commPath)) continue;
                    string comm = File.ReadAllText(commPath).Trim();
                    if (string.Equals(comm, "muse-server", StringComparison.Ordinal))
                        return pid;
                }
            }
            catch { }
            return 0;
        }

        public List<MuseMapEntry> ReadProcMaps(int pid)
        {
            var list = new List<MuseMapEntry>(64);
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux) || pid <= 0) return list;
            try
            {
                foreach (string line in File.ReadLines($"/proc/{pid}/maps"))
                {
                    int sp1 = line.IndexOf(' ');
                    if (sp1 <= 0) continue;
                    int dash = line.IndexOf('-', 0, sp1);
                    if (dash <= 0) continue;
                    if (!uint.TryParse(line.Substring(0, dash), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint start)) continue;
                    if (!uint.TryParse(line.Substring(dash + 1, sp1 - dash - 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint end)) continue;

                    string perms = line.Length >= sp1 + 5 ? line.Substring(sp1 + 1, 4) : "----";
                    int sp2 = line.IndexOf(' ', sp1 + 6);
                    uint foff = 0;
                    if (sp2 > sp1 + 6)
                        uint.TryParse(line.Substring(sp1 + 6, sp2 - (sp1 + 6)), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out foff);

                    int pathIdx = line.IndexOf('/');
                    string path = pathIdx >= 0 ? line.Substring(pathIdx).Trim() : "";

                    list.Add(new MuseMapEntry
                    {
                        Start = start, End = end, FileOffset = foff,
                        IsRead = perms[0] == 'r', IsWrite = perms[1] == 'w', IsExec = perms[2] == 'x',
                        Path = path
                    });
                }
            }
            catch { }
            return list;
        }

        private readonly object _fdLock = new object();
        private int _cachedPid;
        private int _cachedMemFd = -1;

        private int EnsureMemFdLocked(int pid)
        {
            if (_cachedMemFd >= 0 && _cachedPid == pid)
                return _cachedMemFd;
            CloseMemFdLocked();
            int fd = open($"/proc/{pid}/mem", O_RDWR | O_CLOEXEC, 0);
            if (fd >= 0)
            {
                _cachedPid = pid;
                _cachedMemFd = fd;
            }
            return fd;
        }

        private void CloseMemFdLocked()
        {
            if (_cachedMemFd >= 0)
            {
                close(_cachedMemFd);
                _cachedMemFd = -1;
                _cachedPid = 0;
            }
        }

        public bool ReadMemory(int pid, uint addr, byte[] buffer, int count)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux) || pid <= 0 || count <= 0) return false;
            lock (_fdLock)
            {
                int fd = EnsureMemFdLocked(pid);
                if (fd < 0) return false;
                fixed (byte* p = buffer)
                {
                    int total = 0;
                    while (total < count)
                    {
                        long n = pread64(fd, p + total, (IntPtr)(count - total), (long)addr + total).ToInt64();
                        if (n <= 0)
                        {
                            CloseMemFdLocked();
                            return false;
                        }
                        total += (int)n;
                    }
                    return true;
                }
            }
        }

        public bool WriteMemory(int pid, uint addr, byte[] buffer, int count)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux) || pid <= 0 || count <= 0) return false;
            lock (_fdLock)
            {
                int fd = EnsureMemFdLocked(pid);
                if (fd < 0) return false;
                fixed (byte* p = buffer)
                {
                    int total = 0;
                    while (total < count)
                    {
                        long n = pwrite64(fd, p + total, (IntPtr)(count - total), (long)addr + total).ToInt64();
                        if (n <= 0)
                        {
                            CloseMemFdLocked();
                            return false;
                        }
                        total += (int)n;
                    }
                    return true;
                }
            }
        }

        public bool RunUnderSigStopBracket(int pid, Func<bool> action)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux) || pid <= 0) return false;
            int lockFd = open(SharedMuseLockPath, O_RDWR | O_CREAT | O_CLOEXEC, 0x1A4 /* 0644 */);
            if (lockFd >= 0) flock(lockFd, LOCK_EX);
            bool stopped = false;
            try
            {
                if (kill(pid, SIGSTOP) == 0)
                {
                    stopped = true;
                    WaitAllThreadsStopped(pid, maxWaitMs: 60);
                }
                return action();
            }
            finally
            {
                if (stopped) kill(pid, SIGCONT);
                if (lockFd >= 0)
                {
                    flock(lockFd, LOCK_UN);
                    close(lockFd);
                }
            }
        }

        private static void WaitAllThreadsStopped(int pid, int maxWaitMs)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string taskDir = $"/proc/{pid}/task";
            while (sw.ElapsedMilliseconds < maxWaitMs)
            {
                bool allStopped = true;
                try
                {
                    foreach (string td in Directory.EnumerateDirectories(taskDir))
                    {
                        string stPath = Path.Combine(td, "stat");
                        if (!File.Exists(stPath)) continue;
                        string stat = File.ReadAllText(stPath);
                        int rp = stat.LastIndexOf(')');
                        if (rp > 0 && rp + 2 < stat.Length)
                        {
                            char state = stat[rp + 2];
                            if (state != 'T' && state != 't' && state != 'Z')
                            {
                                allStopped = false;
                                break;
                            }
                        }
                    }
                }
                catch { break; }
                if (allStopped) return;
                Thread.Sleep(2);
            }
        }

        public void Dispose()
        {
            lock (_fdLock) CloseMemFdLocked();
        }
    }

    /// <summary>
    /// Deterministic in-memory mock of muse-server mapping a real S90C libOMX.SDP.DVDE.Decoder.so
    /// (+ dummy audio-bridge libraries) for 100% offline verification of Layer-0A attach, mailbox,
    /// zero-collision isolation, and 1:1 SHA-256 stock restore!
    /// </summary>
    internal sealed class InMemoryMockMuseProcess : IMuseProcessMemory
    {
        public const uint MockLoadBase = 0xA8200000u;
        public const uint MockAudioBase = 0xA9000000u;

        public int Pid { get; set; } = 20706;
        public string DvdePath { get; }
        public byte[] RxpPageMem { get; }
        public byte[] RwPageMem { get; }
        public uint RxpStart => MockLoadBase;
        public uint RwStart => MockLoadBase + 0x16000u;
        public int SigStopBracketsExecuted { get; private set; }
        public int AudioLibWriteAttempts { get; private set; }

        public InMemoryMockMuseProcess(byte[] realDvdeElfBytes, string dvdePath)
        {
            DvdePath = dvdePath;
            RxpPageMem = new byte[0x7000]; // 7 pages: 0x0000..0x7000 (covers r-xp 0..0x60e8 + zero cave 0x60e8..0x6ed0)
            int copyLen = Math.Min(0x6ED0, realDvdeElfBytes.Length);
            Buffer.BlockCopy(realDvdeElfBytes, 0, RxpPageMem, 0, copyLen);
            RwPageMem = new byte[0x2000]; // 2 pages: 0x16000..0x18000 (covers PT_LOAD[2] + .bss + SHM 0x17800..0x17FFF)
        }

        public int FindMuseServerPid() => Pid;

        public List<MuseMapEntry> ReadProcMaps(int pid) => new List<MuseMapEntry>
        {
            // Include audio-bridge libraries in /proc/maps to prove Stage 2 NEVER writes to them!
            new MuseMapEntry { Start = MockAudioBase, End = MockAudioBase + 0x13A000, IsRead = true, IsExec = true, Path = "/usr/lib/libmmfplayer.so.0.0.0" },
            new MuseMapEntry { Start = MockAudioBase + 0x200000, End = MockAudioBase + 0x280000, IsRead = true, IsExec = true, Path = "/usr/lib/gstreamer-1.0/libgstffmpeg.so" },
            new MuseMapEntry { Start = MockAudioBase + 0x300000, End = MockAudioBase + 0x30C000, IsRead = true, IsExec = true, Path = "/usr/lib/gstreamer-1.0/libgstmmpcmsink.so" },
            // Our exclusive Stage 2 target library:
            new MuseMapEntry { Start = RxpStart, End = RxpStart + (uint)RxpPageMem.Length, FileOffset = 0, IsRead = true, IsExec = true, Path = DvdePath },
            new MuseMapEntry { Start = RwStart, End = RwStart + (uint)RwPageMem.Length, FileOffset = 0x6000, IsRead = true, IsWrite = true, Path = DvdePath }
        };

        public bool ReadMemory(int pid, uint addr, byte[] buffer, int count)
        {
            if (addr >= RxpStart && addr + count <= RxpStart + RxpPageMem.Length)
            {
                Buffer.BlockCopy(RxpPageMem, (int)(addr - RxpStart), buffer, 0, count);
                return true;
            }
            if (addr >= RwStart && addr + count <= RwStart + RwPageMem.Length)
            {
                Buffer.BlockCopy(RwPageMem, (int)(addr - RwStart), buffer, 0, count);
                return true;
            }
            return false;
        }

        public bool WriteMemory(int pid, uint addr, byte[] buffer, int count)
        {
            if (addr >= MockAudioBase && addr < MockAudioBase + 0x400000)
            {
                AudioLibWriteAttempts++;
                throw new InvalidOperationException("COLLISION VIOLATION: Stage 2 attempted to write into vetro-audio-bridge memory!");
            }
            if (addr >= RxpStart && addr + count <= RxpStart + RxpPageMem.Length)
            {
                Buffer.BlockCopy(buffer, 0, RxpPageMem, (int)(addr - RxpStart), count);
                return true;
            }
            if (addr >= RwStart && addr + count <= RwStart + RwPageMem.Length)
            {
                Buffer.BlockCopy(buffer, 0, RwPageMem, (int)(addr - RwStart), count);
                return true;
            }
            return false;
        }

        public bool RunUnderSigStopBracket(int pid, Func<bool> action)
        {
            SigStopBracketsExecuted++;
            return action();
        }

        public void Dispose() { }
    }
}

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace DvBridge
{
    internal static partial class Qn91bObserver
    {
        // Private addresses never serialized. Only current caller/descriptor
        // lengths, flags, counters and the original ioctl return are exported.
        internal const int TArg=664,TALo=668,TAHi=672,THeader=676,THLo=680,THHi=684,TProbe=688,
            TOffset=692,TAlloc=696,TFilled=700,TFlags=704,TOriginal=708,TOutput=712,TReturn=716,
            TRetLen=720,TRetUsed=724,TReturnSeq=728,TCommit=732,TRestored=736,TPoolMask=740,TDqSeen=748,TDqMatch=752,TReuse=756,TFd=760,TRequestEl=780;
        private const int ReplacementRetainedMarker=6144;
        internal static byte[] NativeContinuousCode()
        {
            using var stream=typeof(Qn91bObserver).Assembly.GetManifestResourceStream("DvBridge.qn91b_fel_single.bin")
                ??throw new InvalidDataException("live-payload-missing");
            using var mem=new MemoryStream();stream.CopyTo(mem);var b=mem.ToArray();
            if(b.Length<128||b.Length>NativePayloadMax||(b.Length&1)!=0)throw new InvalidDataException("live-payload-size");
            return b;
        }
        private sealed class LiveReport
        {
            public string Result {get;set;}="not-started";
            public bool SubstituteBuffer=>true;
            public bool ContinuousSingleBuffer=>true;
            public bool DriverHashVerified {get;set;}
            public string? DriverSha256 {get;set;}
            public bool DqHookActive=>false;
            public string ReusePolicy=>"after-confirmed-qbuf-return";
            public uint ReuseCount {get;set;}
            public uint Accepted {get;set;}
            public uint NativeCacheHits {get;set;}
            public uint PassedUnchanged {get;set;}
            public uint OversizeFrames {get;set;}
            public uint ShortFrames {get;set;}
            public uint MaxInputBytes {get;set;}
            public uint BufferAllocationFailures {get;set;}
            public uint BufferAllocations {get;set;}
            public uint ReplacementBufferCapacity {get;set;}
            public uint AnnexBFrames {get;set;}
            public uint LengthPrefixedFrames {get;set;}
            public string? LastProfile {get;set;}
            public bool BufferReusable {get;set;}
            public uint CallerMapChecks {get;set;}
            public uint CallerMapExpandedChecks {get;set;}
            public uint CallerArgObservationOutsidePlan {get;set;}
            public string? CallerMapFailure {get;set;}
            public bool NoWriteLimit=>true;
            public int ReplacementBufferCount=>1;
            public MailboxStats? WorkerStats {get;set;}
            public string BufferStrategy=>"replacement-userptr";
            public bool? OriginalDescriptorRestored {get;set;}
            public bool ReplacementSlotReserved {get;set;}
            public bool ProbeObserved {get;set;}
            public bool Armed {get;set;}
            public bool OutcomeUnknown {get;set;}
            public uint Examined {get;set;}
            public uint NativeReason {get;set;}
            public bool MetadataVerified {get;set;}
            public int GeneratedSeiBytes {get;set;}
            public bool OmxOffsetVerified {get;set;}
            public uint? OmxOffset {get;set;}
            public uint? OmxAllocatedLength {get;set;}
            public uint? OmxFilledLength {get;set;}
            public uint? OmxFlags {get;set;}
            public uint Writes {get;set;}
            public uint? OriginalLength {get;set;}
            public uint? SubmittedLength {get;set;}
            public int? IoctlReturn {get;set;}
            public uint? ReturnedLength {get;set;}
            public uint? ReturnedBytesUsed {get;set;}
            public bool DriverAcceptanceObserved=>Accepted>0;
            public bool DriverAcceptanceProven=>false; // success of one QBUF is not proof of correct decode
            public bool FullAccessUnitProven=>false;
            public uint Timeouts {get;set;}
            public uint Rejected {get;set;}
            public uint MaxWrites=>(uint)PoolMaxWrites;
            public long DurationMs {get;set;}
        }
        internal const string SynchronousDriverSha256="d239940267d094c2279479765be51c9eaa6ff2b72ed04b80b9fe5bbfa1eabdc6";
        private static string VerifySynchronousDriver()
        {
            if(File.ReadAllText("/proc/sys/kernel/osrelease").Trim()!="5.4.77")
                throw new IOException("single-buffer-kernel-release-mismatch");
            string? path=new[]{"/lib/modules/5.4.77/kernel/soc/sdp_codec.ko","/usr/lib/modules/5.4.77/kernel/soc/sdp_codec.ko"}.FirstOrDefault(File.Exists);
            if(path==null)throw new IOException("single-buffer-driver-module-unavailable");
            using var f=File.OpenRead(path);
            if(f.Length!=1318958)throw new IOException("single-buffer-driver-size-mismatch");
            using var sha=System.Security.Cryptography.SHA256.Create();
            string actual=BitConverter.ToString(sha.ComputeHash(f)).Replace("-","").ToLowerInvariant();
            if(actual!=SynchronousDriverSha256)throw new IOException("single-buffer-driver-hash-mismatch");
            return actual;
        }
        private static string LiveReason(uint n)=>n switch {
            1=>"header-probed",2=>"one-buffer-submitted",10=>"descriptor-mismatch",11=>"caller-arg-map-refused",
            12=>"budget-or-state-refused",13=>"userptr-map-refused",14=>"omx-header-or-offset-refused",
            15=>"no-complete-fel-frame",16=>"cancelled",17=>"metadata-timeout",18=>"metadata-rejected",
            19=>"caller-changed",20=>"rpu-changed",21=>"native-b-refused",22=>"replacement-buffer-retained-reboot-required",23=>"previous-qbuf-unconfirmed-or-rejected",24=>"no-free-returned-slot",25=>"write-limit",_=>"no-live-result"};
        private static bool LiveMapFits(MuseMapEntry x,uint ptr,uint size,uint hint)=>
            x.Start>=4096&&x.End>x.Start&&x.IsRead&&x.IsWrite&&!x.IsExec&&!x.Path.StartsWith("/dev/",StringComparison.Ordinal)&&
            ptr>=x.Start&&ptr<x.End&&size<=x.End-ptr&&!((ulong)x.Start<(ulong)hint+StorageSize&&(ulong)x.End>hint);
        private static bool LiveWindowCovered(MuseMapEntry current,MuseMapEntry armed,uint hint)
        {
            if(armed.Start<4096||armed.End<=armed.Start||current.Start>armed.Start||current.End<armed.End||
                !LiveMapFits(current,armed.Start,armed.End-armed.Start,hint)||
                !string.Equals(current.Path,armed.Path,StringComparison.Ordinal))return false;
            // Anonymous ranges have no file offset. For file-backed intervals
            // the offset of every byte in the original window must agree.
            return string.IsNullOrEmpty(armed.Path)||
                (ulong)current.FileOffset+armed.Start-current.Start==armed.FileOffset;
        }
        private static bool LivePointerInWindow(uint ptr,uint size,MuseMapEntry window)=>
            ptr>=window.Start&&ptr<window.End&&size<=window.End-ptr;
        private static void ContinuousCallerMapSelfTest()
        {
            const uint hint=0x80000000;
            var armed=new MuseMapEntry{Start=0x10000,End=0x20000,IsRead=true,IsWrite=true};
            MuseMapEntry Map(uint start,uint end,bool read=true,bool write=true,bool exec=false,string path="",uint off=0)=>
                new MuseMapEntry{Start=start,End=end,IsRead=read,IsWrite=write,IsExec=exec,Path=path,FileOffset=off};
            if(!LiveWindowCovered(Map(0x10000,0x20000),armed,hint)||
               !LiveWindowCovered(Map(0xF000,0x21000),armed,hint)||
               LiveWindowCovered(Map(0x11000,0x21000),armed,hint)||
               LiveWindowCovered(Map(0xF000,0x1F000),armed,hint)||
               LiveWindowCovered(Map(0x10000,0x20000,write:false),armed,hint)||
               LiveWindowCovered(Map(0x10000,0x20000,read:false),armed,hint)||
               LiveWindowCovered(Map(0x10000,0x20000,exec:true),armed,hint)||
               LiveWindowCovered(Map(0x10000,0x20000,path:"/dev/video60"),armed,hint)||
               LiveWindowCovered(Map(0x10000,0x20000,path:"/some/file"),armed,hint)||
               LiveWindowCovered(Map(0x10000,0x90000000),armed,hint)||
               !LivePointerInWindow(0x1FFB8,0x48,armed)||
               LivePointerInWindow(0x1FFB9,0x48,armed)||
               LivePointerInWindow(0x20000,0x48,armed)||
               LivePointerInWindow(0xFFFF,0x48,armed))
                throw new Exception("continuous-caller-window-selftest");
            var file=Map(0x10000,0x20000,path:"/tmp/decoder-map",off:0x1000);
            if(!LiveWindowCovered(Map(0xF000,0x21000,path:file.Path),file,hint)||
               LiveWindowCovered(Map(0xF000,0x21000,path:file.Path,off:0x1000),file,hint)||
               LiveWindowCovered(Map(0x10000,0x20000,path:"/tmp/other",off:0x1000),file,hint))
                throw new Exception("continuous-file-window-selftest");
        }
        private static byte[]? LiveSei(byte[] rpu,int target,bool sawEl,out string? profile)
        {
            profile=null;
            var md=DvRpuParser.ParseNal(rpu,0,rpu.Length,strictCrc:true);
            if(md==null||!md.Valid||!md.CrcValid||!md.HasL1)return null;
            var kind=md.ClassifyProfile(sawEl);
            profile=kind.ToString();
            if(kind!=DvProfileKind.Profile7FelBl&&kind!=DvProfileKind.Profile7Mel&&kind!=DvProfileKind.Profile81)return null;
            var sei=Hdr10PlusConverter.BuildPrefixSeiNal(Hdr10PlusConverter.ComputeMetadata(md,new DvTransformOptions{TargetPeakNits=target,StrictRpuCrc=true}));
            return sei.Length>=8&&sei.Length<=768&&Hdr10PlusConverter.IsSt2094_40PrefixSei(sei,0,sei.Length)?sei:null;
        }
        private static void ContinuousProfileSelfTest(int target)
        {
            foreach(var kind in new[]{DvProfileKind.Profile7FelBl,DvProfileKind.Profile7Mel,DvProfileKind.Profile81,DvProfileKind.Profile5IptPqc2})
            {
                bool p7=kind==DvProfileKind.Profile7FelBl||kind==DvProfileKind.Profile7Mel;
                byte[] sample=DvRpuParser.BuildSyntheticRpuNal(62,2970,1600,profile7:p7,mel:kind==DvProfileKind.Profile7Mel,profile5:kind==DvProfileKind.Profile5IptPqc2);
                byte[]? sei=LiveSei(sample,target,kind==DvProfileKind.Profile7FelBl,out var detected);
                if(detected!=kind.ToString()||(sei!=null)!=(kind!=DvProfileKind.Profile5IptPqc2))
                    throw new Exception("continuous-profile-selftest:"+kind);
                sample[sample.Length/2]^=1;
                if(LiveSei(sample,target,kind==DvProfileKind.Profile7FelBl,out _)!=null)
                    throw new Exception("continuous-crc-selftest");
            }
        }
        private sealed partial class AutoTarget
        {
            private byte[] LiveHeader(bool verifyIdentity=true,byte[]? reuse=null)
            {
                if(C==null||(verifyIdentity&&!SamePid()))throw new IOException("live-target-changed");
                var h=reuse??new byte[832];
                if(!M.ReadMemory(Pid,C.Hint,h,h.Length))throw new IOException("live-header-read-failed");
                if(!OwnHeader(h,C)||U(h,OffEnabled)!=1)throw new IOException("live-owner-changed");
                return h;
            }
            private static void LiveProgress(LiveReport r,byte[] h)
            {
                r.Examined=U(h,OffSeen);r.Writes=U(h,OffWrites);r.ReuseCount=U(h,TReuse);
                r.NativeCacheHits=U(h,OffNativeCacheHits);r.PassedUnchanged=U(h,OffNoRpu)+U(h,OffMalformed);
                r.OversizeFrames=U(h,OffOverCap);r.ShortFrames=U(h,784);r.MaxInputBytes=U(h,788);r.BufferAllocationFailures=U(h,792);r.BufferAllocations=U(h,796);r.ReplacementBufferCapacity=U(h,800);r.AnnexBFrames=U(h,OffAnnexSeen);r.LengthPrefixedFrames=U(h,OffHvccSeen);
                r.Timeouts=U(h,OffMailTimeout);r.Rejected=U(h,OffMailReject);
                bool returned=r.Writes>0&&U(h,TCommit)!=0&&U(h,TReturnSeq)==U(h,TCommit)&&U(h,TReturn)==0&&
                    U(h,TRetLen)==U(h,TOutput)&&U(h,TRetUsed)==0&&U(h,TRestored)==1;
                r.Accepted=r.Writes>0?r.Writes-(returned?0u:1u):0;
                if(r.Writes>0&&returned){
                    r.OriginalLength=U(h,TOriginal);r.SubmittedLength=U(h,TOutput);r.IoctlReturn=0;
                    r.ReturnedLength=U(h,TRetLen);r.ReturnedBytesUsed=U(h,TRetUsed);r.OriginalDescriptorRestored=true;
                    r.ReplacementSlotReserved=true;
                }
            }
            public void RunContinuous(AutoLease lease,AutoTotals totals)
            {
                var r=totals.Live!;var c=C!;var timer=Stopwatch.StartNew();bool armed=false;bool liveArmed=false;
                uint aprobe=0,hprobe=0;uint hl=0,hh=0;MuseMapEntry? armedArg=null,armedHeader=null;
                MailboxMonitor? monitor=null;LinuxMuseProcessMemory? monitorMemory=null;
                var stats=new MailboxStats{DedicatedMonitor=true};string? monitorExit=null;
                long lastPoll=0,nextOffer=0,lastRequest=0,lastVerify=0,nextStatus=0;uint lastTimeouts=0,lastWrites=0;long lastWriteAt=0;
                try
                {
                    {r.DriverHashVerified=false;r.DriverSha256=VerifySynchronousDriver();r.DriverHashVerified=true;}
                    {
                        uint pin=U(Read(M,Pid,c.Hint+ReplacementRetainedMarker+(4u),4),0);
                        if(pin!=0&&pin!=2){
                            r.ReplacementSlotReserved=true;r.OutcomeUnknown=true;r.Result="replacement-buffer-retained-reboot-required";return;
                        }
                    }
                    // The initial guard resolves the caller's header
                    // pointer inside a known mapping. It cannot change a frame.
                    if(!Guard(cur=>{
                        if(!lease.Active()||!HasActiveDevice()||!cur.Observer||!cur.Ready||!AutoQuiet(cur.Header)||!AutoEligible(cur.Header))return false;
                        var map=M.ReadProcMaps(Pid).FirstOrDefault(x=>LiveMapFits(x,U(cur.Header,TArg),0x48,c.Hint));
                        if(map==null)return false;
                        byte[] plan=new byte[UsedBytes-OffMode];void Set(int at,uint val)=>MuseVideoHookEngine.WriteU32(plan,at-OffMode,val);
                        Set(OffPlanMagic,PlanMagic);Set(OffTrialKind,1);Set(TALo,map.Start);Set(TAHi,map.End);
                        return WriteVerify(M,Pid,c.Hint+OffMode,plan)&&WriteVerify(M,Pid,c.Hint+OffMode,Word(1));
                    },true)){r.Result="live-probe-arm-refused";return;}
                    armed=true;var h=LiveHeader();
                    while(lease.Active()&&timer.ElapsedMilliseconds<1800&&(U(h,OffMode)!=0||U(h,OffLock)!=0))
                    {Thread.Sleep(5);h=LiveHeader();}
                    if(!lease.Active()||U(h,OffMode)!=0||U(h,OffLock)!=0||U(h,TProbe)==0||U(h,OffReason)!=1)
                    {r.NativeReason=U(h,OffReason);r.Result="live-header-probe-incomplete";return;}
                    aprobe=U(h,TProbe);hprobe=U(h,THeader);r.ProbeObserved=true;armed=false;
                    // Revalidate all ranges in a short stop bracket. No copy of
                    // USERPTR or system data is done by the helper. Header ranges
                    // are rechecked again in native code at the actual call.
                    if(!Guard(cur=>{
                        if(!lease.Active()||!HasActiveDevice()||!cur.Observer||!cur.Ready||!AutoQuiet(cur.Header)||U(cur.Header,TProbe)!=aprobe||U(cur.Header,THeader)!=hprobe||U(cur.Header,OffWrites)!=0||U(cur.Header,OffTrialUsed)!=0)return false;
                        var maps=M.ReadProcMaps(Pid);
                        var arg=maps.FirstOrDefault(x=>LiveMapFits(x,U(cur.Header,TArg),0x48,c.Hint));
                        var hdr=maps.FirstOrDefault(x=>LiveMapFits(x,hprobe,0x44,c.Hint));
                        var frame=maps.FirstOrDefault(x=>AutoCaptureMapFits(cur.Header,x,c.Hint));
                        if(arg==null||hdr==null||frame==null)return false;
                        hl=hdr.Start;hh=hdr.End;armedArg=arg;armedHeader=hdr;
                        byte[] plan=new byte[UsedBytes-OffMode];void Set(int at,uint val)=>MuseVideoHookEngine.WriteU32(plan,at-OffMode,val);
                        Set(OffPlanMagic,PlanMagic);Set(OffTrialKind,4u);Set(TALo,arg.Start);Set(TAHi,arg.End);Set(THLo,hl);Set(THHi,hh);
                        Set(THeader,hprobe);Set(TOffset,uint.MaxValue);Set(OffMapStart,frame.Start);Set(OffMapEnd,frame.End);Set(OffAttempts,0u);Set(OffWriteBudget,r.MaxWrites);
                        if(!WriteVerify(M,Pid,c.Hint+OffMode,plan))return false;
                        armed=true;liveArmed=true;r.OutcomeUnknown=true;
                        return WriteVerify(M,Pid,c.Hint+OffMode,Word(1));
                    },true)){r.Result="live-live-arm-refused";return;}
                    r.Armed=true;liveArmed=true;armed=true;r.OutcomeUnknown=true;
                    // Keep the windows from the stopped, validated arm immutable.
                    var argWindow=armedArg??throw new IOException("live-arg-plan-missing");
                    var headerWindow=armedHeader??throw new IOException("live-header-plan-missing");
                    // High-priority fresh metadata service: a single sequence,
                    // no maps scans, UI polling, or reference reconstruction
                    // on the request path. Native code owns the payload.
                    var wait=Stopwatch.StartNew();uint handled=0;long completeAt=-1;
                    MailboxMonitor activeMonitor;
                    {
                        var activeMonitorMemory=new LinuxMuseProcessMemory(true);
                        monitorMemory=activeMonitorMemory;
                        activeMonitor=new MailboxMonitor((snapshot,st)=>{
                            if(!lease.Active())return lease.Exit;
                            if(!SamePid())return "decoder-process-changed";
                            long now=wait.ElapsedMilliseconds;
                            if(now>=lastVerify){
                                lastVerify=now+800;
                                if(!HasActiveDevice())return "decoder-device-released";
                                var state=Current(activeMonitorMemory);
                                if(!state.Observer||!state.Ready||U(state.Header,OffEnabled)!=1||!BufferMap(snapshot,activeMonitorMemory))return "buffer-map-changed";
                                // The original project verifies its hook and mailbox; it does not
                                // compare transient observations to exact map boundaries. On QN91B
                                // we still need the full armed native windows to be mapped RW.
                                // A larger safe VMA may cover an old window; never widen that
                                // native window. A transient TArg is telemetry, not a dereference:
                                // native code checks the actual caller/header bounds on each QBUF.
                                r.CallerMapChecks++;
                                if(U(state.Header,TALo)!=argWindow.Start||U(state.Header,TAHi)!=argWindow.End||
                                   U(state.Header,THLo)!=headerWindow.Start||U(state.Header,THHi)!=headerWindow.End)
                                {r.CallerMapFailure="plan-changed";return "caller-plan-changed";}
                                var maps=activeMonitorMemory.ReadProcMaps(Pid);
                                var argMap=maps.FirstOrDefault(x=>LiveWindowCovered(x,argWindow,c.Hint));
                                if(argMap==null){r.CallerMapFailure="argument-window-not-covered";return "caller-argument-map-changed";}
                                var headerMap=maps.FirstOrDefault(x=>LiveWindowCovered(x,headerWindow,c.Hint));
                                if(headerMap==null){r.CallerMapFailure="header-window-not-covered";return "caller-header-map-changed";}
                                if(argMap.Start!=argWindow.Start||argMap.End!=argWindow.End||
                                   headerMap.Start!=headerWindow.Start||headerMap.End!=headerWindow.End)
                                    r.CallerMapExpandedChecks++;
                                if(!LivePointerInWindow(U(snapshot,TArg),0x48,argWindow))
                                    r.CallerArgObservationOutsidePlan++;

                            }
                            if(now>=nextStatus){
                                nextStatus=now+500;
                                LiveProgress(r,snapshot);r.WorkerStats=st;r.DurationMs=now;
                                if(r.Writes!=lastWrites){lastWrites=r.Writes;lastWriteAt=now;}
                                bool converting=r.Writes>0&&now-lastWriteAt<1500;
                                r.Result=converting?"converting":"waiting-compatible-dv";
                                AutoStatus(converting?"converting":"observing",this,totals,snapshot,st,live:true);
                            }
                            return null;
                        });
                        monitor=activeMonitor;
                        activeMonitor.Offer(LiveHeader(),stats);
                    }
                    var fastHeader=new byte[832];var checkHeader=new byte[832];
                    while((monitorExit=activeMonitor.Check())==null)
                    {
                        long now=wait.ElapsedMilliseconds;
                        long pollGap=now-lastPoll;stats.MaxPollGapMs=Math.Max(stats.MaxPollGapMs,pollGap);lastPoll=now;
                        long readAt=wait.ElapsedMilliseconds;
                        h=LiveHeader(false,fastHeader);
                        stats.MaxHeaderReadMs=Math.Max(stats.MaxHeaderReadMs,wait.ElapsedMilliseconds-readAt);
                        uint seq=U(h,OffReqSeq),len=U(h,OffReqLen);
                        uint timeouts=U(h,OffMailTimeout);
                        if(timeouts>lastTimeouts){
                            stats.LastTimeoutObservation=new{utc=DateTime.UtcNow.ToString("O"),timeouts,newTimeouts=timeouts-lastTimeouts,qbufCalls=U(h,OffCount),requestSequence=seq,pollGapMs=pollGap,monitorHeartbeatAgeMs=stats.MonitorHeartbeatAgeMs};
                            lastTimeouts=timeouts;
                        }
                        if(U(h,OffMode)==1&&U(h,OffPending)==1&&seq!=0&&seq!=handled)
                        {
                            handled=seq;byte[]? sei=null;
                            var process=Stopwatch.StartNew();stats.RequestsSeen++;if(lastRequest!=0)stats.MaxRequestGapMs=Math.Max(stats.MaxRequestGapMs,now-lastRequest);lastRequest=now;
                            if(len>=12&&len<=768)
                            {
                                var requestAt=wait.ElapsedMilliseconds;
                                var raw=Read(M,Pid,c.Hint+ReqBuf,(int)len);
                                stats.MaxRequestReadMs=Math.Max(stats.MaxRequestReadMs,wait.ElapsedMilliseconds-requestAt);
                                var conversionAt=wait.ElapsedMilliseconds;
                                try{
                                    sei=LiveSei(raw,totals.TargetPeakNits,U(h,TRequestEl)==1,out var profile);
                                    if(profile!=null)r.LastProfile=profile;
                                }catch{sei=null;}
                                stats.MaxConversionMs=Math.Max(stats.MaxConversionMs,wait.ElapsedMilliseconds-conversionAt);
                            }
                            var cur=LiveHeader(false,checkHeader);
                            if(U(cur,OffMode)==1&&U(cur,OffReqSeq)==seq&&U(cur,OffPending)==1)
                            {
                                if(sei!=null){if(!WriteVerify(M,Pid,c.Hint+RespBuf,sei))throw new IOException("live-sei-write-failed");r.MetadataVerified=true;r.GeneratedSeiBytes=sei.Length;}
                                byte[] fields=new byte[8];MuseVideoHookEngine.WriteU32(fields,0,(uint)(sei?.Length??0));MuseVideoHookEngine.WriteU32(fields,4,sei!=null?1u:0u);
                                if(!WriteVerify(M,Pid,c.Hint+OffRespLen,fields))throw new IOException("live-response-write-failed");
                                var check=LiveHeader(false,checkHeader);
                                if(U(check,OffMode)==1&&U(check,OffReqSeq)==seq&&U(check,OffPending)==1){
                                    if(!WriteVerify(M,Pid,c.Hint+OffRespSeq,Word(seq)))throw new IOException("live-response-write-failed");
                                    stats.ResponsesPublished++;if(sei==null)stats.ResponsesRejected++;
                                }else stats.LateResponses++;
                            }
                            stats.MaxProcessingMs=Math.Max(stats.MaxProcessingMs,process.ElapsedMilliseconds);
                        }
                        if(now>=nextOffer){nextOffer=now+MailboxSnapshotMs;activeMonitor.CopyMetrics(stats);activeMonitor.Offer(h,stats);}
                        if(U(h,OffMode)==0&&U(h,OffLock)==0)
                        {
                            if(U(h,OffWrites)==0||U(h,TReturnSeq)==U(h,TCommit)&&U(h,TCommit)!=0)break;
                            if(completeAt<0)completeAt=wait.ElapsedMilliseconds;
                            if(wait.ElapsedMilliseconds-completeAt>1500)break;
                        }
                        Thread.Sleep(1);
                    }
                }
                finally
                {
                    // Disable mode first; an already committed ioctl may finish.
                    // Continuous rearm needs a positively verified previous return.
                    try{
                    if(armed&&SamePid()&&!Gone())
                    {
                        try{
                            if(!WriteVerify(M,Pid,c.Hint+OffMode,Word(0)))throw new IOException("live-disarm-failed");
                            var h=LiveHeader();var drain=Stopwatch.StartNew();
                            while(drain.ElapsedMilliseconds<1600&&(U(h,OffLock)!=0||(U(h,OffWrites)>0&&U(h,TReturnSeq)!=U(h,TCommit)))){Thread.Sleep(5);h=LiveHeader();}
                            if(liveArmed)
                            {
                                monitor?.StopAndJoin();monitor?.CopyMetrics(stats);
                                LiveProgress(r,h);r.NativeReason=U(h,OffReason);
                                r.IoctlReturn=null;r.ReturnedLength=null;r.ReturnedBytesUsed=null;r.OriginalDescriptorRestored=null;
                                totals.Writes+=r.Writes;totals.Timeouts+=r.Timeouts;totals.Rejects+=r.Rejected;totals.NativeCacheHits+=r.NativeCacheHits;

                                if(U(h,TOffset)!=uint.MaxValue){r.OmxOffset=U(h,TOffset);r.OmxAllocatedLength=U(h,TAlloc);r.OmxFilledLength=U(h,TFilled);r.OmxFlags=U(h,TFlags);}
                                if(r.Writes>0){r.OriginalLength=U(h,TOriginal);r.SubmittedLength=U(h,TOutput);r.OmxOffsetVerified=r.OmxOffset==0&&r.OmxFilledLength==r.OriginalLength&&r.OmxAllocatedLength.HasValue&&r.OriginalLength.HasValue&&r.OmxAllocatedLength.Value>=r.OriginalLength.Value;
                                    if(U(h,TCommit)!=0&&U(h,TCommit)==U(h,TReturnSeq)){r.IoctlReturn=unchecked((int)U(h,TReturn));r.ReturnedLength=U(h,TRetLen);r.ReturnedBytesUsed=U(h,TRetUsed);r.OriginalDescriptorRestored=U(h,TRestored)==1;}}
                                {r.WorkerStats=stats;if(r.Writes>0)totals.LiveEpisodes++;}
                                r.ReplacementSlotReserved=U(Read(M,Pid,c.Hint+ReplacementRetainedMarker+(4u),4),0)!=0;
                                r.OutcomeUnknown=U(h,OffLock)!=0||(r.ReplacementSlotReserved&&r.Writes==0&&(U(Read(M,Pid,c.Hint+ReplacementRetainedMarker+4u,4),0)==1))||(r.Writes>0&&(!r.IoctlReturn.HasValue||((r.OriginalDescriptorRestored!=true||!r.ReplacementSlotReserved))));
                                bool lastAccepted=r.Writes>0&&r.IoctlReturn==0&&r.ReturnedLength==r.SubmittedLength&&r.ReturnedBytesUsed==0&&(r.OriginalDescriptorRestored==true);
                                r.Accepted=r.Writes>0?r.Writes-(lastAccepted?0u:1u):0;
                                // The synchronous driver permits a new episode only after
                                // the last committed QBUF returned and descriptor was restored.
                                // A marker of 1 after crash/unknown return is never cleared.
                                if(!r.OutcomeUnknown&&r.Writes>0&&r.Accepted==r.Writes){
                                    r.BufferReusable=Guard(cur=>cur.Ready&&AutoQuiet(cur.Header)&&
                                        U(cur.Header,TCommit)!=0&&U(cur.Header,TReturnSeq)==U(cur.Header,TCommit)&&
                                        U(cur.Header,TReturn)==0&&U(cur.Header,TRetLen)==U(cur.Header,TOutput)&&
                                        U(cur.Header,TRetUsed)==0&&U(cur.Header,TRestored)==1&&
                                        WriteVerify(M,Pid,c.Hint+ReplacementRetainedMarker+4u,Word(2)),true);
                                    if(!r.BufferReusable)r.OutcomeUnknown=true;
                                }
                                r.Result=(r.OutcomeUnknown?"single-buffer-outcome-unconfirmed":r.Writes>0&&!lastAccepted?"single-buffer-qbuf-rejected":monitorExit!=null?"single-buffer-"+monitorExit:r.NativeReason<=1?"single-buffer-idle":"single-buffer-"+LiveReason(r.NativeReason));
                                stats.WorkerExit=r.Result;stats.DurationMs=timer.ElapsedMilliseconds;
                            }
                        }catch{r.OutcomeUnknown=liveArmed;r.Result="live-final-state-unconfirmed";throw;}
                    }
                    else if(liveArmed){monitor?.StopAndJoin();r.OutcomeUnknown=true;r.Result="live-decoder-lost-outcome-unconfirmed";}
                    }finally{monitor?.Dispose();monitorMemory?.Dispose();}
                    r.DurationMs=timer.ElapsedMilliseconds;
                    totals.LastExit=r.Result;
                }
            }
        }
    }
}

using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;

namespace DvBridge
{
    // One background controller per installation. In 0.2.0 uses continuous single replacement-buffer conversion.
    internal static partial class Qn91bObserver
    {
        private const string AutoVersion="0.2.0";
        // ABI 20 requires a fresh decoder when updating from an older ABI. Never replace an owned RX cave.
        private static bool universalMode;
        private const string AutoStatusFile="auto-status.json",AutoRestoreFile="auto-restore.json";
        private static string AutoConfigPath(int pid,string id,uint loadBase)=>
            $"/tmp/vetro-qn91b-auto090-{pid}-{id}-{loadBase:x8}.cfg";
        private static bool AutoQuiet(byte[] h)=>U(h,OffMode)==0&&U(h,OffLock)==0&&U(h,OffPending)==0;
        private static bool AutoEligible(byte[] h)=>U(h,OffCodec)==9&&U(h,OffType)==2&&
            U(h,OffMemory)==2&&U(h,OffBytesUsed)==0&&U(h,OffPtrPresent)==1&&
            U(h,OffLength)>=16&&U(h,OffLength)<=4*1024*1024;
        private static bool AutoFresh(byte[] h,uint baseline)=>U(h,OffEnabled)==1&&
            U(h,OffLock)==0&&U(h,OffCommit)==U(h,OffCount)&&U(h,OffCount)!=baseline;
        private static bool AutoCaptureMapFits(byte[] h,MuseMapEntry map,uint hint)
        {
            if(!AutoEligible(h)||!AutoQuiet(h)||U(h,OffEnabled)!=1||
               U(h,OffCount)==0||U(h,OffCount)!=U(h,OffCommit))return false;
            uint ptr=U(h,OffPointer),len=U(h,OffLength);
            return map.IsRead&&map.IsWrite&&!map.IsExec&&!map.Path.StartsWith("/dev/",StringComparison.Ordinal)&&
                map.Start>=4096&&map.End>map.Start&&ptr>=map.Start&&ptr<map.End&&
                (ulong)ptr+len<=map.End&&
                !((ulong)map.Start<(ulong)hint+StorageSize&&(ulong)map.End>hint);
        }
        // A telemetry record is independent of the activation timer. It must
        // never be reused by an arm or contain a pointer, raw RPU or frame data.
        private static object AutoHeaderDiagnostic(byte[] h)=>new{
            qbufCalls=U(h,OffCount),codecHex=U(h,OffCodec).ToString("x8"),
            bufferType=U(h,OffType),memoryType=U(h,OffMemory),
            bytesUsed=U(h,OffBytesUsed),bufferLength=U(h,OffLength),
            userPointerPresent=U(h,OffPtrPresent)==1,
            coherent=U(h,OffCount)!=0&&U(h,OffCount)==U(h,OffCommit)&&U(h,OffLock)==0,
            eligible=AutoEligible(h)
        };
        [DllImport("libc",EntryPoint="open",SetLastError=true)]
        private static extern int AutoOpen(string path,int flags,int mode);
        [DllImport("libc",EntryPoint="flock",SetLastError=true)]
        private static extern int AutoFlock(int fd,int operation);
        [DllImport("libc",EntryPoint="close",SetLastError=true)]
        private static extern int AutoClose(int fd);
        private sealed class AutoControllerLock:IDisposable
        {
            private int fd=-1;
            public AutoControllerLock()
            {
                fd=AutoOpen(Path.Combine(SessionDir,"controller.lock"),2|0x40|0x80000,0x180);
                if(fd<0)throw new IOException("auto-controller-lock-open");
                if(AutoFlock(fd,2|4)!=0){AutoClose(fd);fd=-1;throw new IOException("auto-controller-already-running");}
            }
            public void Dispose(){if(fd>=0){AutoFlock(fd,8);AutoClose(fd);fd=-1;}}
        }
        private sealed class AutoLease
        {
            private readonly Stopwatch timer=Stopwatch.StartNew();
            private long lastChecked=-1000,lastContact,stamp;
            public string Exit="running";
            public bool Active()
            {
                long now=timer.ElapsedMilliseconds;
                if(Exit!="running")return false;
                if(now-lastChecked<150)return true;
                lastChecked=now;
                if(File.Exists(Path.Combine(SessionDir,"finish"))){Exit="disabled";return false;}
                string file=Path.Combine(SessionDir,"lease");
                if(!File.Exists(file)){Exit="controller-lost";return false;}
                long current=File.GetLastWriteTimeUtc(file).Ticks;
                if(current!=stamp){stamp=current;lastContact=now;}
                if(now-lastContact>=30000){Exit="controller-lost";return false;}
                return true;
            }
        }
        private sealed partial class AutoTarget:IDisposable
        {
            public readonly LinuxMuseProcessMemory M;
            public readonly int Pid;
            public readonly string Id;
            public readonly uint Base;
            public readonly byte[] Raw;
            public readonly DvdeElfPlan Plan;
            private readonly string conf;
            public Config? C;
            public Payload? P;
            private bool initialized;
            private long badAllocationAt=-1;
            private readonly Stopwatch clock=Stopwatch.StartNew();
            public uint Baseline;
            public string Comm="", Device="";
            public bool Universal;
            public bool HasActiveDevice()
            {
                if(!Universal)return true;
                try{return SamePid()&&string.Join(",",OpenDecoderDevices(Pid,DecoderDevices()))==Device&&Device.Length>0;}catch{return false;}
            }
            public AutoTarget(LinuxMuseProcessMemory m,int pid,string id,uint b,byte[] raw,DvdeElfPlan plan)
            {
                M=m;Pid=pid;Id=id;Base=b;Raw=raw;Plan=plan;M.BindDecoder(pid,id,b);
                conf=AutoConfigPath(pid,id,b);
                C=ReadConfig(conf,b);P=C==null?null:Build(plan,C);
            }
            public static AutoTarget? Discover(bool universal=false)
            {
                var m=new LinuxMuseProcessMemory();
                try
                {
                    var owner=universal?StableDecoderOwner():null;
                    if(universal&&owner==null){m.Dispose();return null;}
                    int pid=universal?owner!.Pid:AutoFindDecoder();
                    if(pid<=1){m.Dispose();return null;}
                    string id=universal?owner!.Identity:Identity(pid);
                    var maps=m.ReadProcMaps(pid);
                    if(maps.Count==0)throw new IOException("decoder-maps-unavailable");
                    if(!maps.Any(x=>x.Path==Library&&x.IsExec)){m.Dispose();return null;}
                    byte[] raw=File.ReadAllBytes(Library);var plan=KnownPlan(raw);
                    uint b=LoadBase(m,pid,plan);
                    if((universal&&b!=owner!.Base)||Identity(pid)!=id){m.Dispose();return null;}
                    var t=new AutoTarget(m,pid,id,b,raw,plan){Comm=universal?owner!.Comm:"muse-server",Device=universal?owner!.Device:"",Universal=universal};
                    m.BindDecoder(pid,id,b,!universal);
                    if(!t.HasActiveDevice()){m.Dispose();return null;}
                    // Do not touch the live mapping until its exact code ownership is known.
                    t.Current();
                    return t;
                }
                catch{m.Dispose();throw;}
            }
            public bool SamePid(){try{return Identity(Pid)==Id;}catch{return false;}}
            public bool Same()
            {
                try{return SamePid()&&LoadBase(M,Pid,Plan)==Base;}catch{return false;}
            }
            // Only a positively identified process exit / mapping disappearance
            // counts as safe. An unreadable maps file is not proof of detachment.
            public bool Gone()
            {
                try
                {
                    if(!File.Exists($"/proc/{Pid}/stat"))return !Directory.Exists($"/proc/{Pid}");
                    if(Identity(Pid)!=Id)return true;
                    var maps=M.ReadProcMaps(Pid);
                    return maps.Count>0&&!maps.Any(x=>x.Path==Library&&x.IsExec&&x.Start==Base);
                }
                catch{return false;}
            }
            public State Current()=>Current(M);
            public State Current(IMuseProcessMemory memory)
            {
                if(!SamePid()||LoadBase(memory,Pid,Plan)!=Base)throw new IOException("decoder-target-changed");
                return Inspect(memory,Pid,Base,Raw,Plan,C,P);
            }
            private bool Guard(Func<State,bool> action,bool quiet)
            {
                // Very short, bounded retries for a busy writer or stop bracket.
                // No retry on an explicit guard refusal, unknown payload or map.
                for(int i=0;i<4;i++)
                {
                    var before=Current();
                    if(quiet&&before.Ready&&!AutoQuiet(before.Header)){Thread.Sleep(30);continue;}
                    bool refused=false;
                    bool ok=M.RunUnderSigStopBracket(Pid,()=>
                    {
                        if(!Same()){refused=true;return false;}
                        var s=Inspect(M,Pid,Base,Raw,Plan,C,P);
                        if(quiet&&s.Ready&&!AutoQuiet(s.Header))return false;
                        bool yes=action(s);refused=!yes;return yes;
                    });
                    if(ok)return true;
                    if(refused)return false;
                    Thread.Sleep(30);
                }
                return false;
            }
            public bool Detach()
            {
                if(Gone())return true;
                if(!Same())return false;
                bool ok=Guard(s=>
                {
                    // In-flight code remains untouched. Disarm before restoring
                    // the branch; never clear a page or overwrite an owned slot
                    // during an in-flight call.
                    bool disabled=true;
                    if(s.Ready&&C!=null)
                    {
                        bool modeOff=WriteVerify(M,Pid,C.Hint+OffMode,Word(0));
                        bool enabledOff=WriteVerify(M,Pid,C.Hint+OffEnabled,Word(0));
                        disabled=modeOff&&enabledOff;
                    }
                    bool stock=s.Stock||WriteVerify(M,Pid,checked(Base+Plan.HookCallsiteOffset),OriginalCall);
                    bool dqStock=P==null||P.DqCall.Length==0||WriteVerify(M,Pid,checked(Base+DqOffset),OriginalDq);
                    return disabled&&stock&&dqStock;
                },false);
                return ok&&Current().Stock;
            }
            public bool EnsureObserver()
            {
                var s=Current();
                if(!initialized)
                {
                    // Recovery from an interrupted controller: do not inherit
                    // a potentially armed trial. Restore its exact owned branch first.
                    if(!s.Stock || (s.Ready&&(U(s.Header,OffEnabled)!=0||U(s.Header,OffMode)!=0)))
                        if(!Detach())throw new IOException("owned-recovery-detach-failed");
                    initialized=true;s=Current();
                }
                if(s.Observer)
                {
                    if(!s.Ready||U(s.Header,OffEnabled)!=1||U(s.Header,OffMode)!=0)
                        throw new IOException("observer-not-passive");
                    return true;
                }
                if(s.Stock)
                {
                    if(C==null)
                    {
                        if(!s.Empty)throw new InvalidDataException("foreign-code-cave");
                        C=CreateConfig(conf,Base,ChooseHint(M,Pid));P=Build(Plan,C);
                    }
                    var c=C!;var pl=P!;
                    // A previously detached allocation can be used again, but
                    // never overwritten until its exact owned marker and quiet
                    // mailbox have been checked. The RX payload is never changed
                    // if already owned.
                    bool ok=Guard(cur=>
                    {
                        if(!HasActiveDevice()||!cur.Stock)return false;
                        uint call=checked(Base+Plan.HookCallsiteOffset);
                        if(cur.Ready)
                        {
                            if(!AutoQuiet(cur.Header)||U(cur.Header,OffEnabled)!=0)return false;
                            if(cur.Empty&&!WriteVerify(M,Pid,checked(Base+Plan.CodeCaveFileOffset),pl.Cave))return false;
                            if(!WriteVerify(M,Pid,c.Hint+OffMode,new byte[UsedBytes-OffMode]))return false;
                            if(!WriteVerify(M,Pid,c.Hint+OffEnabled,Word(1)))return false;
                            try{if((pl.DqCall.Length==0||WriteVerify(M,Pid,checked(Base+DqOffset),pl.DqCall))&&WriteVerify(M,Pid,call,pl.ObserverCall))return true;}catch{}
                            try{WriteVerify(M,Pid,c.Hint+OffEnabled,Word(0));WriteVerify(M,Pid,call,OriginalCall);if(pl.DqCall.Length!=0)WriteVerify(M,Pid,checked(Base+DqOffset),OriginalDq);}catch{}
                            return false;
                        }
                        if(!GapFree(M,Pid,c.Hint))return false;
                        if(cur.Empty&&!WriteVerify(M,Pid,checked(Base+Plan.CodeCaveFileOffset),pl.Cave))return false;
                        try{if(WriteVerify(M,Pid,call,pl.BootCall))return true;}catch{}
                        try{WriteVerify(M,Pid,call,OriginalCall);}catch{}
                        return false;
                    },true);
                    if(!ok)throw new IOException("guarded-auto-attach-refused");
                    s=Current();
                    Baseline=U(s.Header,OffCount);
                    return s.Observer&&s.Ready;
                }
                if(!s.Boot)throw new IOException("unexpected-decoder-state");
                if(!s.Ready)
                {
                    if(s.Allocation=="pending"){badAllocationAt=-1;return false;}
                    if(badAllocationAt<0)badAllocationAt=clock.ElapsedMilliseconds;
                    if(clock.ElapsedMilliseconds-badAllocationAt>2000)
                        throw new IOException("owned-allocation-not-confirmed:"+s.Allocation);
                    return false;
                }
                var cfg=C!;var payload=P!;
                bool promoted=Guard(cur=>
                {
                    if(!HasActiveDevice()||!cur.Boot||!cur.Ready||!AutoQuiet(cur.Header))return false;
                    if(!WriteVerify(M,Pid,cfg.Hint+OffEnabled,Word(1)))return false;
                    uint call=checked(Base+Plan.HookCallsiteOffset);
                    try{if((payload.DqCall.Length==0||WriteVerify(M,Pid,checked(Base+DqOffset),payload.DqCall))&&WriteVerify(M,Pid,call,payload.ObserverCall))return true;}catch{}
                    try{WriteVerify(M,Pid,call,payload.BootCall);if(payload.DqCall.Length!=0)WriteVerify(M,Pid,checked(Base+DqOffset),OriginalDq);WriteVerify(M,Pid,cfg.Hint+OffEnabled,Word(0));}catch{}
                    return false;
                },true);
                if(!promoted)throw new IOException("guarded-auto-promote-refused");
                Baseline=U(Current().Header,OffCount);
                return true;
            }
            public byte[] Header()
            {
                if(C==null||!SamePid())throw new IOException("auto-header-target");
                var h=Read(M,Pid,C.Hint,ObservationBytes);
                if(!OwnHeader(h,C))throw new IOException("auto-header-owner");
                return h;
            }
            public bool BufferMap(byte[] h)=>BufferMap(h,M);
            public bool BufferMap(byte[] h,IMuseProcessMemory memory)=>C!=null&&ValidMap(memory,Pid,U(h,OffMapStart),U(h,OffMapEnd),C.Hint);
            public State IdleState()
            {
                // The worker has ended and mode is off. Wait for any last native
                // request/relocation to finish; never clear or rearm a busy page.
                for(int i=0;i<12;i++)
                {
                    var s=Current();
                    if(s.Observer&&s.Ready&&AutoQuiet(s.Header))return s;
                    Thread.Sleep(25);
                }
                throw new IOException("mailbox-not-quiescent");
            }
            public void Dispose()=>M.Dispose();
        }

        private sealed class AutoTotals
        {
            public readonly int TargetPeakNits;
            public LiveReport Live=new LiveReport();
            public AutoTotals(int nits){TargetPeakNits=nits;}
            public long Writes,Timeouts,Rejects,MapRejects,LiveEpisodes,NativeCacheHits;
            public LiveReport? LastLiveReport;
            public string LastExit="";
        }
        private static void AutoStatus(string phase,AutoTarget? target,AutoTotals totals,
            byte[]? header=null,MailboxStats? worker=null,string? reason=null,bool live=false,
            bool restored=false,bool terminal=false,bool ok=true)
        {
            var h=header??new byte[UsedBytes];
            uint Field(int o)=>o+4<=h.Length?U(h,o):0;
            Publish(AutoStatusFile,JsonSerializer.Serialize(new{
                ok,version=AutoVersion,phase,terminal,enabled=!terminal,reason,
                transportMode=universalMode?"layer0a-universal":"layer0a-muse",stage=universalMode?3:2,
                pid=target?.Pid,process=target?.Comm,decoderDevice=target?.Device,selectionReason,qbufCalls=Field(OffCount),
                observerAttached=target!=null&&Field(OffEnabled)==1,
                originalCallsiteRestored=restored,
                pageAbiVersion=Version,conversionMode="live-buffer",liveEligible=totals.Live.DriverHashVerified&&!terminal,
                replacementSlots=PoolSlots,live=totals.Live,lastLiveReport=totals.LastLiveReport,
                observation=header==null||header.Length<ObservationBytes?null:AutoHeaderDiagnostic(h),
                mailboxPriority="dedicated-mailbox",monitorPeriodMs=MailboxMonitorPeriodMs,monitorWatchdogMs=MailboxMonitorWatchdogMs,
                liveDeadWorkerMisses=LiveDeadWorkerMisses,nativeCacheRefresh=NativeCacheRefresh,
                liveEpisodes=totals.LiveEpisodes,
                bufferRewrites=totals.Writes+(live?Field(OffWrites):0),
                nativeCacheHits=totals.NativeCacheHits+(live?Field(OffNativeCacheHits):0),
                consecutiveLiveTimeouts=live?Field(OffMisses):0,
                mailboxTimeouts=totals.Timeouts+(worker!=null&&live?Field(OffMailTimeout):0),
                mailboxRejected=totals.Rejects+(worker!=null&&live?Field(OffMailReject):0),
                mapRejected=totals.MapRejects+(worker!=null&&live?Field(OffMapReject):0),
                nativeMode=Field(OffMode),lastNativeReason=Field(OffReason),workerStats=worker,
                activeFraming=(Field(OffMode)>=2||live&&Field(OffRpuSeen)>0)?(Field(OffFormat)==1?"annex-b":"length-4-be"):null,
                lastExit=totals.LastExit,libraryRwWrites=0,mmioWrites=0,targetPeakNits=totals.TargetPeakNits,
                librarySha256=Hash,updatedUtc=DateTime.UtcNow.ToString("O")
            },Opts));
        }
        private static int AutoFindDecoder()
        {
            int found=0;
            foreach(string dir in Directory.EnumerateDirectories("/proc"))
            {
                if(!int.TryParse(Path.GetFileName(dir),out int pid)||pid<=1)continue;
                string comm;
                try{comm=File.ReadAllText(Path.Combine(dir,"comm")).Trim();}
                catch(FileNotFoundException){continue;}
                catch(DirectoryNotFoundException){continue;}
                catch(IOException) when(!Directory.Exists(dir)){continue;}
                if(comm!="muse-server")continue;
                if(found!=0)throw new IOException("multiple-decoder-processes");
                found=pid;
            }
            return found;
        }
        private static bool IsArmLinux()=>RuntimeInformation.IsOSPlatform(OSPlatform.Linux)&&RuntimeInformation.ProcessArchitecture==Architecture.Arm;

        public static int RunAutomatic(int targetPeakNits,bool universal=false)
        {
            if(!IsArmLinux())return Fail("expected-armv7-linux");
            if(Environment.GetEnvironmentVariable("QN91B_AUTO")!="090")return Fail("auto-service-required");
            universalMode=universal;
            if(!universal)selectionReason="legacy-muse-server";
            AutoTarget? target=null;
            var totals=new AutoTotals(targetPeakNits);
            AutoControllerLock? controller=null;
            bool restored=false,ok=true;
            string reason="disabled";
            try
            {
                controller=new AutoControllerLock();
                var lease=new AutoLease();
                if(!lease.Active())throw new IOException("auto-lease-not-ready");
                // Refuse the wrong firmware before any attachment attempt.
                KnownPlan(File.ReadAllBytes(Library));
                totals.Live.DriverSha256=VerifySynchronousDriver();totals.Live.DriverHashVerified=true;
                if(!IsAllowedTarget(targetPeakNits)||!WarmMailbox(targetPeakNits))throw new IOException("managed-warmup-failed");
                _=NativeContinuousCode(); // Check embedded payload bounds before attachment.
                if(!RestoreKnownTargets())throw new IOException("previous-owner-restoration-unverified");
                AutoStatus("waiting-decoder",null,totals);
                var idleClock=Stopwatch.StartNew();long nextIdleStatus=0,nextProbe=0,nextOwnerCheck=0;
                while(lease.Active())
                {
                    try
                    {
                        if(target!=null&&target.Gone())
                        {
                            target.Dispose();target=null;nextProbe=0;
                        }
                        if(universal&&target!=null&&idleClock.ElapsedMilliseconds>=nextOwnerCheck)
                        {
                            nextOwnerCheck=idleClock.ElapsedMilliseconds+500;
                            if(!target.HasActiveDevice())
                            {
                                if(!target.Detach())throw new IOException("previous-owner-detach-unverified");
                                target.Dispose();target=null;nextProbe=0;totals.LastExit="decoder-device-released";
                            }
                        }
                        if(target==null)
                        {
                            target=AutoTarget.Discover(universal);
                            if(target==null)
                            {
                                if(idleClock.ElapsedMilliseconds>=nextIdleStatus)
                                {nextIdleStatus=idleClock.ElapsedMilliseconds+1000;AutoStatus("waiting-decoder",null,totals);}
                                Thread.Sleep(300);continue;
                            }
                            nextProbe=0;
                        }
                        if(!target.EnsureObserver())
                        {
                            if(idleClock.ElapsedMilliseconds>=nextIdleStatus)
                            {nextIdleStatus=idleClock.ElapsedMilliseconds+1000;AutoStatus("allocating",target,totals,target.Current().Header);}
                            Thread.Sleep(75);continue;
                        }
                        var h=target.Header();
                        bool fresh=AutoFresh(h,target.Baseline);
                        if(fresh)target.Baseline=U(h,OffCount);
                        bool eligible=fresh&&AutoEligible(h);
                        
                        {
                            if(!eligible||idleClock.ElapsedMilliseconds<nextProbe){
                                if(idleClock.ElapsedMilliseconds>=nextIdleStatus){nextIdleStatus=idleClock.ElapsedMilliseconds+500;AutoStatus("observing",target,totals,h,reason:"waiting-for-fresh-buffer");}
                                Thread.Sleep(50);continue;
                            }
                            var prior=totals.Live;
                            if(prior.Armed||prior.Result!="not-started")
                                totals.Live=new LiveReport{DriverHashVerified=prior.DriverHashVerified,DriverSha256=prior.DriverSha256};
                            AutoStatus("sampling",target,totals,h,reason:"checking-current-decoder-buffer");
                            target.RunContinuous(lease,totals);
                            var result=totals.Live;
                            reason=result.Result;
                            totals.LastLiveReport=result;
                            if(target.Gone()){
                                target.Dispose();target=null;nextProbe=0;totals.LastExit="decoder-changed";
                                // New process / mapping gets its own verified private allocation.
                                continue;
                            }
                            // The same decoder can only be rearmed after confirmed
                            // successful return/restoration, or if no write occurred.
                            if(result.OutcomeUnknown||result.Accepted!=result.Writes||result.Writes>0&&!result.BufferReusable){
                                ok=false;break;
                            }
                            if(!lease.Active()){reason=lease.Exit;ok=true;break;}
                            if(!target.HasActiveDevice()){
                                if(!target.Detach())throw new IOException("previous-owner-detach-unverified");
                                target.Dispose();target=null;nextProbe=0;totals.LastExit="decoder-device-released";continue;
                            }
                            if(reason=="replacement-buffer-retained-reboot-required"){ok=false;break;}
                            totals.LastExit=reason;
                            var passive=target.IdleState();
                            target.Baseline=U(passive.Header,OffCount);
                            nextProbe=idleClock.ElapsedMilliseconds+500;
                            AutoStatus("observing",target,totals,passive.Header,reason:reason);
                            continue;
                        }
                    }
                    catch
                    {
                        if(target!=null&&target.Gone()){
                            totals.LastLiveReport=totals.Live;
                            target.Dispose();target=null;nextProbe=0;totals.LastExit="decoder-changed";Thread.Sleep(100);continue;
                        }
                        throw;
                    }
                }
                if(reason=="disabled"||ok&&!lease.Active())reason=lease.Exit;
            }
            catch(Exception e){ok=false;reason=e.Message;}
            finally
            {
                if(controller!=null)
                {
                    try{
                        restored=(target==null||target.Detach())&&RestoreAllOwned();
                    }
                    catch(Exception e){restored=false;reason+="; detach:"+e.Message;}
                    if(!restored){ok=false;reason+="; detach-not-verified";}
                    try{AutoStatus(ok?"stopped":"error",target,totals,reason:reason,restored:restored,terminal:true,ok:ok);}
                    catch{ok=false;}
                    target?.Dispose();controller.Dispose();
                }
            }
            Console.WriteLine(JsonSerializer.Serialize(new{ok,version=AutoVersion,reason,originalCallsiteRestored=restored},Opts));
            return ok?0:1;
        }

        private static bool RestoreAllOwned()
        {
            if(!RestoreKnownTargets())return false;
            using var muse=AutoTarget.Discover(false);
            if(muse==null)return true;
            var state=muse.Current();
            if(state.Stock&&(!state.Ready||(AutoQuiet(state.Header)&&U(state.Header,OffEnabled)==0)))return true;
            return muse.Detach();
        }

        public static int RestoreAutomatic()
        {
            if(!IsArmLinux())return Fail("expected-armv7-linux");
            bool ok=false;string reason="unverified";
            try
            {
                using var controller=new AutoControllerLock();
                KnownPlan(File.ReadAllBytes(Library));
                ok=RestoreAllOwned();
                reason=ok?"stock-callsite-or-decoder-unmapped":"detach-not-verified";
                Publish(AutoRestoreFile,JsonSerializer.Serialize(new{ok,version=AutoVersion,originalCallsiteRestored=ok,reason},Opts));
            }
            catch(Exception e){reason=e.Message;try{Publish(AutoRestoreFile,JsonSerializer.Serialize(new{ok=false,version=AutoVersion,originalCallsiteRestored=false,reason},Opts));}catch{}}
            Console.WriteLine(JsonSerializer.Serialize(new{ok,version=AutoVersion,originalCallsiteRestored=ok,reason},Opts));
            return ok?0:1;
        }

        private static void AutoSelfTest()
        {
            DecoderSelectionSelfTest();
            byte[] h=new byte[UsedBytes];
            void Set(int o,uint v)=>MuseVideoHookEngine.WriteU32(h,o,v);
            Set(OffEnabled,1);Set(OffCodec,9);Set(OffType,2);Set(OffMemory,2);
            Set(OffLength,200);Set(OffPtrPresent,1);Set(OffCount,5);Set(OffCommit,5);
            if(!AutoFresh(h,4)||AutoFresh(h,5)||!AutoEligible(h))throw new Exception("auto-fresh-test");
            Set(OffLock,1);if(AutoFresh(h,4)||AutoQuiet(h))throw new Exception("auto-busy-guard");Set(OffLock,0);
            Set(OffCodec,1);if(AutoEligible(h))throw new Exception("incompatible-codec");
        }
    }
}

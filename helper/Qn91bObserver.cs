using System;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace DvBridge
{
    // Dedicated anonymous mapping. The bootstrap asks mmap64 for a page with
    // a non-fixed hint; only its own successful allocation gets a unique marker.
    // After helper verifies the marker and exact map, a second RX slot is activated.
    // The library's RW mapping is NEVER read or written by this implementation.
    internal static partial class Qn91bObserver
    {
        internal const string Library="/usr/lib/omx/libOMX.SDP.DVDE.Decoder.so.0.0.0";
        internal const string Hash="cf813c3b8846a87d0a57cd6e994d32378c93bb456b59f14f43bd4742ce669825";
        internal const uint Magic=0x514E3931,Version=20;
        internal const int ObserverSlotOffset=256,NativePayloadMax=2880;
        internal const int OffEnabled=8,OffCount=12,OffCodec=16,OffIndex=20,OffType=24,
            OffBytesUsed=28,OffMemory=32,OffLength=36,OffPtrPresent=40,OffPointer=44,OffCommit=48,OffLock=52,OffCookie=56;
        internal const int ObservationBytes=60,UsedBytes=3376;
        // ABI 20: two pages for mailbox, cache and persistent allocator state.
        internal const int PoolSlots=1,PoolMaxWrites=0;
        internal const uint StorageSize=8192;
        internal const int OffMode=60,OffPlanMagic=64,OffRpuLen=68,OffSlotLen=72,OffMapStart=76,OffMapEnd=80,
            OffPreOk=84,OffWrites=88,OffAttempts=92,OffSeen=96,OffReason=100,OffPartial=104,OffMatches=108,
            OffComplete=112,OffPlausiblePartial=116,OffMapReject=120,OffAudSeen=124,OffVclSeen=128,
            OffRpuSeen=132,OffNoRpu=136,OffDifferent=140,OffElSeen=144,OffHdrSeen=148,OffMultiRpu=152,
            OffMalformed=156,OffCaptureCount=160,OffCaptureNext=164,OffBeforeVcl=168,OffAfterVcl=172,
            OffOverCap=176,OffReqSeq=180,OffRespSeq=184,OffReqLen=188,OffRespLen=192,OffRespStatus=196,
            OffMailOk=200,OffMailTimeout=204,OffMailReject=208,OffPending=212,OffWriteBudget=216,
            OffTrialKind=220,OffCacheRun=224,OffMisses=228,OffFormat=232,OffAnnexSeen=236,OffHvccSeen=240,OffTrialVerified=244,OffTrialUsed=248,OffNativeCacheHits=252,OffRpu=256,CaptureBase=1024,CaptureStride=784,
            ReqBuf=CaptureBase,RespBuf=CaptureBase+CaptureStride;
        private const uint PlanMagic=0x43504c4e,LiveLimit=864000,LiveAttemptLimit=LiveLimit*2;
        private const uint NativeCacheRefresh=17,LiveDeadWorkerMisses=12;
        private const uint PageSize=4096;
        private static readonly JsonSerializerOptions Opts=new JsonSerializerOptions{PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
        private static readonly byte[] OriginalCall={0xFE,0xF7,0x10,0xED};
        internal const uint DqOffset=0x2542;
        private static readonly byte[] OriginalDq={0xFE,0xF7,0x82,0xED};
        [DllImport("libc",SetLastError=true)]private static extern int chmod(string pathname,uint mode);
        private static uint U(byte[] b,int pos)=>MuseVideoHookEngine.ReadU32(b,pos);
        private static byte[] Word(uint value){byte[] b=new byte[4];MuseVideoHookEngine.WriteU32(b,0,value);return b;}
        private static bool Equal(byte[] a,byte[] b)=>a.SequenceEqual(b);
        private static bool Zero(byte[] b,int start=0){for(int i=start;i<b.Length;i++)if(b[i]!=0)return false;return true;}
        private static readonly string SessionDir=AppContext.BaseDirectory;
        private static readonly bool Session=Environment.GetEnvironmentVariable("QN91B_SESSION")=="070";
        private static void Publish(string file,string json)
        {
            string target=Path.Combine(SessionDir,file);
            File.WriteAllText(target+".new",json);
            File.Move(target+".new",target,true);
        }
        private static int Print(object o,bool ok){
            var json=JsonSerializer.Serialize(o,Opts);
            if(Session)Publish("result.json",json);
            Console.WriteLine(json);return ok?0:1;
        }
        private static int Fail(string detail)=>Print(new{ok=false,mode="qn91b-stage2-anonymous-observer",error=detail},false);
        internal static string Identity(int pid)
        {
            return ParseIdentity(File.ReadAllText($"/proc/{pid}/stat"));
        }
        private static string ParseIdentity(string stat)
        {
            int end=stat.LastIndexOf(')');
            if(end<0)throw new InvalidDataException("proc-stat-invalid");
            // Fields after comm start with field 3. Start time is field 22.
            // Walk only those tokens rather than allocating all /proc/stat fields.
            int pos=end+1;
            for(int i=0;i<=19;i++)
            {
                while(pos<stat.Length&&stat[pos]==' ')pos++;
                int start=pos;
                while(pos<stat.Length&&stat[pos]!=' '&&stat[pos]!='\n')pos++;
                if(start==pos)break;
                if(i==19)
                {
                    string value=stat.Substring(start,pos-start);
                    if(ulong.TryParse(value,out _))return value;
                    break;
                }
            }
            throw new InvalidDataException("proc-stat-short-or-invalid");
        }
        private static DvdeElfPlan KnownPlan(byte[] raw)
        {
            if(raw.Length!=30272||!string.Equals(ElfSymbolDiscovery.Sha256Hex(raw,0,raw.Length),Hash,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("firmware-sha256-mismatch");
            var p=ElfSymbolDiscovery.DiscoverFromBytes(raw,Library);
            if(!p.IsValid||p.RxpFileOffset!=0||p.RxpFileSize!=0x6170||p.RxpVaddr!=0||
               p.RwVaddr!=0x16ed0||p.RwMemSize!=0x2c4||p.InputBufferProcessStart!=0x2470||p.InputBufferProcessSize!=964||
               p.HookCallsiteOffset!=0x2626||!Equal(p.OriginalCallsiteBytes,OriginalCall)||
               p.PltIoctl!=0x1048||p.PltPoll==0||p.CodeCaveFileOffset!=0x6170||p.CodeCaveCapacity!=3424||p.PltMmap64==0||p.PltMunmap==0||p.PltMalloc==0||p.PltFree==0)
                throw new InvalidDataException("exact-elf-plan-or-mmap-import-mismatch:"+p.Error);
            if(!Equal(raw.Skip((int)DqOffset).Take(4).ToArray(),OriginalDq)||!LengthOriginVerified(raw))throw new InvalidDataException("omx-filled-length-origin-mismatch");
            return p;
        }
        // Exact instructions from the known firmware: cache pBuffer and nFilledLen,
        // zero v4l2_buffer, then set USERPTR and length using those saved words.
        private static bool LengthOriginVerified(byte[] raw)
        {
            bool At(int offset,params byte[] bytes)=>offset>=0&&offset+bytes.Length<=raw.Length&&
                raw.AsSpan(offset,bytes.Length).SequenceEqual(bytes);
            return At(0x248e,0xd5,0xf8,0x04,0xc1)&&At(0x2498,0xdc,0xf8,0x08,0x40)&&
                At(0x24a4,0x08,0x94)&&At(0x24a8,0xdc,0xf8,0x10,0x40)&&At(0x24ae,0x07,0x94)&&
                At(0x25dc,0x08,0x9c)&&At(0x25e0,0x23,0x94)&&At(0x25e4,0x07,0x9c)&&At(0x25f2,0x24,0x94)&&
                At(0x24c4,0xc4,0xf8,0x44,0xc0)&&At(0x251e,0x0d,0xf1,0x58,0x0b)&&
                At(0x259e,0x06,0x9b)&&At(0x25a0,0x5a,0x6c)&&At(0x25a4,0x12,0x6c)&&
                At(0x2616,0x5a,0x46)&&At(0x2626,0xfe,0xf7,0x10,0xed);
        }
        private sealed class Config
        {
            public uint Base,Hint,Cookie;
        }
        private sealed class Payload
        {
            public byte[] Cave=Array.Empty<byte>(),BootCall=Array.Empty<byte>(),ObserverCall=Array.Empty<byte>(),DqCall=Array.Empty<byte>();
            public int BootstrapBytes,ObserverBytes;
        }
        private sealed class State
        {
            public bool Stock,Boot,Observer,Partial,Empty,Owned;
            public string Allocation="not-prepared";
            public byte[] Header=new byte[(int)PageSize];
            public bool Ready=>Allocation=="ready";
        }
        private static byte[] Read(IMuseProcessMemory m,int pid,uint address,int len)
        {
            byte[] b=new byte[len];if(!m.ReadMemory(pid,address,b,len))throw new IOException("live-read-failed");return b;
        }
        private static uint LoadBase(IMuseProcessMemory m,int pid,DvdeElfPlan p)
        {
            var rx=m.ReadProcMaps(pid).SingleOrDefault(x=>x.Path==Library&&x.IsRead&&x.IsExec&&!x.IsWrite&&x.FileOffset==0);
            if(rx==null||rx.End-rx.Start<p.CodeCaveFileOffset+p.CodeCaveCapacity)throw new InvalidDataException("exact-rx-map-not-found");
            return rx.Start;
        }
        private static bool GapFree(IMuseProcessMemory m,int pid,uint hint)
        {
            ulong start=(ulong)hint-0x10000,end=(ulong)hint+0x10000+StorageSize;
            var maps=m.ReadProcMaps(pid);
            return maps.Count>0 && maps.Any(x=>x.Path==Library) && !maps.Any(x=>(ulong)x.Start<end&&(ulong)x.End>start);
        }
        private static uint ChooseHint(IMuseProcessMemory m,int pid)
        {
            var maps=m.ReadProcMaps(pid);
            if(maps.Count==0||!maps.Any(x=>x.Path==Library))throw new InvalidDataException("maps-not-readable");
            // 64 KiB-aligned candidate, with a large cushion on either side.
            // mmap is not fixed and therefore cannot overwrite anything even if the gap changes.
            for(uint h=0x60000000;h<0xA0000000;h+=0x100000)
            {
                ulong start=(ulong)h-0x10000,end=(ulong)h+0x10000+StorageSize;
                if(!maps.Any(x=>(ulong)x.Start<end&&(ulong)x.End>start))return h;
            }
            throw new InvalidDataException("no-suitable-nonfixed-mmap-hint");
        }
        private static Config? ReadConfig(string path,uint b)
        {
            if(!File.Exists(path))return null;
            var fi=new FileInfo(path);
            if(fi.Length<10||fi.Length>80)throw new InvalidDataException("config-length-invalid");
            string[] x=File.ReadAllText(path).Trim().Split(':');
            if((x.Length!=3&&x.Length!=4)||!uint.TryParse(x[0],NumberStyles.HexNumber,CultureInfo.InvariantCulture,out uint loadBase)||
                !uint.TryParse(x[1],NumberStyles.HexNumber,CultureInfo.InvariantCulture,out uint hint)||
                !uint.TryParse(x[2],NumberStyles.HexNumber,CultureInfo.InvariantCulture,out uint cookie)||
                loadBase!=b||hint<0x60000000||hint>=0xA0000000||(hint&0xffff)!=0||cookie==0)
                throw new InvalidDataException("config-invalid-or-process-map-changed");
            if(x.Length!=4||x[3]!="3")throw new InvalidDataException("previous-experimental-allocation-reboot-required");
            return new Config{Base=b,Hint=hint,Cookie=cookie};
        }
        private static Config CreateConfig(string path,uint b,uint hint)
        {
            uint cookie=BitConverter.ToUInt32(Guid.NewGuid().ToByteArray(),0);
            if(cookie==0)cookie=1;
            using(var f=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                if(chmod(path,0x180u)!=0)throw new IOException("config-permission-failed");
                byte[] text=System.Text.Encoding.ASCII.GetBytes($"{b:x8}:{hint:x8}:{cookie:x8}:3\n");
                f.Write(text,0,text.Length);f.Flush();
            }
            return new Config{Base=b,Hint=hint,Cookie=cookie};
        }
        private static Payload Build(DvdeElfPlan p,Config cfg)
        {
            var boot=Thumb2VideoHookEmitter.EmitQn91bAnonymousBootstrap(p,cfg.Hint,cfg.Cookie);
            var obs=Thumb2VideoHookEmitter.EmitQn91bAnonymousObserver(p,cfg.Base,cfg.Hint);
            if(boot.CodeCaveBytes.Length>ObserverSlotOffset||obs.CodeCaveBytes.Length>p.CodeCaveCapacity-ObserverSlotOffset)
                throw new InvalidDataException("slot-overflow");
            byte[] cave=new byte[(int)p.CodeCaveCapacity];
            Buffer.BlockCopy(boot.CodeCaveBytes,0,cave,0,boot.CodeCaveBytes.Length);
            Buffer.BlockCopy(obs.CodeCaveBytes,0,cave,ObserverSlotOffset,obs.CodeCaveBytes.Length);
            return new Payload{Cave=cave,BootCall=boot.CallsitePatch4B,ObserverCall=obs.CallsitePatch4B,DqCall=obs.DqCallsitePatch4B,
                BootstrapBytes=boot.CodeCaveBytes.Length,ObserverBytes=obs.CodeCaveBytes.Length};
        }
        private static void Allocation(IMuseProcessMemory m,int pid,Config cfg,State s)
        {
            var overlapping=m.ReadProcMaps(pid).Where(x=>x.Start<cfg.Hint+StorageSize&&x.End>cfg.Hint).ToList();
            if(overlapping.Count==0){s.Allocation="pending";return;}
            var map=overlapping.SingleOrDefault(x=>x.Start==cfg.Hint&&x.End==cfg.Hint+StorageSize&&
                x.IsRead&&x.IsWrite&&!x.IsExec&&x.FileOffset==0&&x.Path=="");
            if(map==null||overlapping.Count!=1){s.Allocation="address-occupied-or-map-not-exact";return;}
            byte[] h=Read(m,pid,cfg.Hint,(int)PageSize);
            if(U(h,0)==Magic&&U(h,4)==Version&&U(h,OffCookie)==cfg.Cookie&&
                U(h,OffEnabled)<=1&&U(h,OffLock)<=1&&U(h,OffMode)<=1&&U(h,OffTrialUsed)<=1&&U(h,OffTrialVerified)<=1&&Zero(h,UsedBytes))
                {s.Allocation="ready";s.Header=h;return;}
            // mmap may have returned and not yet published its marker; never write until recognized.
            s.Allocation="mapping-without-owned-marker";
        }
        private static State Inspect(IMuseProcessMemory m,int pid,uint b,byte[] raw,DvdeElfPlan p,Config? cfg,Payload? payload)
        {
            byte[] stock=raw.Take(p.RxpFileSize).ToArray();
            byte[] live=Read(m,pid,b,stock.Length),cave=Read(m,pid,checked(b+p.CodeCaveFileOffset),(int)p.CodeCaveCapacity);
            var s=new State{Stock=Equal(stock,live),Empty=Zero(cave)};
            if(payload!=null)
            {
                var boot=(byte[])stock.Clone();var obs=(byte[])stock.Clone();
                Buffer.BlockCopy(payload.BootCall,0,boot,(int)p.HookCallsiteOffset,4);
                Buffer.BlockCopy(payload.ObserverCall,0,obs,(int)p.HookCallsiteOffset,4);
                s.Boot=Equal(boot,live);s.Owned=Equal(payload.Cave,cave);
                if(payload.DqCall.Length==4)
                {
                    bool onlyQ=Equal(obs,live);
                    Buffer.BlockCopy(payload.DqCall,0,obs,(int)DqOffset,4);
                    s.Observer=Equal(obs,live);
                    var onlyD=(byte[])stock.Clone();Buffer.BlockCopy(payload.DqCall,0,onlyD,(int)DqOffset,4);
                    var bootD=(byte[])boot.Clone();Buffer.BlockCopy(payload.DqCall,0,bootD,(int)DqOffset,4);
                    s.Partial=onlyQ||Equal(onlyD,live)||Equal(bootD,live);
                }
                else s.Observer=Equal(obs,live);
            }
            if((!s.Stock&&!s.Boot&&!s.Observer&&!s.Partial)||(!s.Empty&&!s.Owned)||((s.Boot||s.Observer||s.Partial)&&!s.Owned))
                throw new InvalidDataException("live-rx-or-code-cave-not-recognized; reboot-required");
            if(cfg!=null)Allocation(m,pid,cfg,s);
            return s;
        }
        private static bool WriteVerify(IMuseProcessMemory m,int pid,uint addr,byte[] bytes)
        {
            return m.WriteMemory(pid,addr,bytes,bytes.Length)&&Equal(Read(m,pid,addr,bytes.Length),bytes);
        }
        private static bool ValidMap(IMuseProcessMemory m,int pid,uint start,uint end,uint hint)
        {
            if(start<4096||end<=start||((ulong)start<hint+StorageSize&&(ulong)end>hint))return false;
            return m.ReadProcMaps(pid).Any(x=>x.Start==start&&x.End==end&&x.IsRead&&x.IsWrite&&!x.IsExec&&
                !x.Path.StartsWith("/dev/",StringComparison.Ordinal));
        }
        private static bool OwnHeader(byte[] h,Config cfg)=>U(h,0)==Magic&&U(h,4)==Version&&U(h,OffCookie)==cfg.Cookie;
        private static bool WarmMailbox(int targetPeakNits=1700)
        {
            // Warm both below-target and roll-off/trim conversion paths.
            var warm=DvRpuParser.BuildSyntheticRpuNal(62,Hdr10PlusConverter.NitsToPq12(200),1200,profile7:true,mel:true);
            var bright=DvRpuParser.BuildSyntheticRpuNal(62,Hdr10PlusConverter.NitsToPq12(3500),2000,profile7:true,mel:true,l2Trim:new DvTrimPass{
                TargetMaxPq=3079,TrimSlope=2048,TrimOffset=2048,TrimPower=2048,
                TrimChromaWeight=2048,TrimSatGain=2048,MsWeight=4095});
            return LiveSei(warm,targetPeakNits,false,out _)!=null&&LiveSei(bright,targetPeakNits,false,out _)!=null;
        }
        private sealed class MailboxStats
        {
            public string WorkerExit {get;set;}="deadline";
            public long MaxRequestGapMs {get;set;}
            public int CacheHits {get;set;}
            public int CacheMisses {get;set;}
            public int RequestsSeen {get;set;}
            public int ResponsesPublished {get;set;}
            public int ResponsesRejected {get;set;}
            public int LateResponses {get;set;}
            public long MaxConversionMs {get;set;}
            public long MaxProcessingMs {get;set;}
            public long MaxPollGapMs {get;set;}
            public long MaxMonitorMs {get;set;}
            public long MaxInlineMaintenanceMs {get;set;}
            public int MonitorChecks {get;set;}
            public bool MonitorInProgress {get;set;}
            public long MonitorHeartbeatAgeMs {get;set;}
            public bool DedicatedMonitor {get;set;}
            public MailboxStats Snapshot()=>(MailboxStats)MemberwiseClone();
            public long MaxHeaderReadMs {get;set;}
            public long MaxIdentityCheckMs {get;set;}
            public long MaxRequestReadMs {get;set;}
            public object? LastTimeoutObservation {get;set;}
            public long DurationMs {get;set;}
        }
        public static int SelfTest(int targetPeakNits=1700,bool allTargets=true)
        {
            try
            {
                var p=new DvdeElfPlan{IsValid=true,HookCallsiteOffset=0x2626,CodeCaveFileOffset=0x6170,
                    CodeCaveCapacity=3424,PltIoctl=0x1048,PltPoll=0x1058,PltMmap64=0x1020,PltMunmap=0x1030,PltMalloc=0x1068,PltFree=0x1078};
                var c=new Config{Base=0xace9a000,Hint=0x60000000,Cookie=0x89abcdef};
                var pl=Build(p,c);
                if(pl.BootstrapBytes<64||pl.ObserverBytes<64||pl.Cave.Length!=3424||
                   Equal(pl.BootCall,pl.ObserverCall)||pl.BootCall.Length!=4||pl.ObserverCall.Length!=4||
                   pl.DqCall.Length!=0||pl.ObserverBytes>p.CodeCaveCapacity-ObserverSlotOffset)
                    throw new Exception("continuous-emitter-check-failed");
                if(UsedBytes>PageSize||StorageSize!=8192)
                    throw new Exception("native-layout");
                if(!WarmMailbox(targetPeakNits))throw new Exception("mailbox-warmup");
                int[] verifiedTargets=allTargets?AllowedTargetNits:new[]{targetPeakNits};
                TargetSelfTest(verifiedTargets);
                uint savedMmap=p.PltMmap64;bool rejected=false;p.PltMmap64=0;
                try{Build(p,c);}catch(InvalidOperationException){rejected=true;}
                if(!rejected)throw new Exception("missing-mmap-import-guard-failed");p.PltMmap64=savedMmap;
                uint savedMalloc=p.PltMalloc;p.PltMalloc=0;rejected=false;
                try{Build(p,c);}catch(InvalidOperationException){rejected=true;}
                if(!rejected)throw new Exception("missing-allocator-import-guard-failed");p.PltMalloc=savedMalloc;
                AutoSelfTest();
                MailboxMonitorSelfTest();
                ContinuousCallerMapSelfTest();
                Qn91bL1Regression.SelfTest();
                foreach(int nits in verifiedTargets)ContinuousProfileSelfTest(nits);
                return Print(new{ok=true,mode="continuous-observer-offline",autoControllerVersion=AutoVersion,unifiedHelper=true,
                    singleBufferEmitterVerified=true,driverHashGateForSingleBuffer=true,
                    replacementSlots=PoolSlots,continuousMaxWrites=PoolMaxWrites,mailboxMonitorVerified=true,callerWindowPolicyVerified=true,dynamicBufferEmitterVerified=true,maxInputBytes=4*1024*1024,
                    monitorPeriodMs=MailboxMonitorPeriodMs,monitorWatchdogMs=MailboxMonitorWatchdogMs,
                    nativeCacheRefresh=NativeCacheRefresh,liveDeadWorkerMisses=LiveDeadWorkerMisses,
                    observerSlotOffset=ObserverSlotOffset,pageAbiVersion=Version,targetPeakNits,
                    targetsVerified=verifiedTargets,bootstrapBytes=pl.BootstrapBytes,observerBytes=pl.ObserverBytes,
                    continuousBlobBytes=NativeContinuousCode().Length,storageBytes=StorageSize,libraryRwWrites=0,
                    mmioWrites=0,profileAndCrcVerified=true,l1RegressionVerified=true},true);
            }
            catch(Exception ex){return Fail(ex.Message);}
        }
    }
}

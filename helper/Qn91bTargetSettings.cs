using System;
using System.IO;
using System.Linq;

namespace DvBridge
{
    internal static partial class Qn91bObserver
    {
        private static readonly int[] AllowedTargetNits={400,600,1000,1300,1500,1600,1700,1800,2000};
        internal static bool IsAllowedTarget(int nits)=>AllowedTargetNits.Contains(nits);

        // Independent decode of our actual serialized replacement, not a check
        // of a config echo. Tests verify the ST 2094-40 target and curve flag.
        private static (int target,bool curve) ReadTestSei(byte[] sei)
        {
            if(!Hdr10PlusConverter.IsSt2094_40PrefixSei(sei,0,sei.Length))throw new IOException("target-sei");
            byte[] rbsp=HevcCodecUtils.RemoveEpb(sei,2,sei.Length-2);
            if(rbsp.Length<13||rbsp[0]!=4||rbsp[1]+3!=rbsp.Length)
                throw new IOException("target-sei-payload");
            var bits=new HevcBitReader(rbsp,9);
            if(bits.ReadBits(2)!=1)throw new IOException("target-window");
            int target=(int)bits.ReadBits(27);
            if(bits.ReadBool())throw new IOException("target-peak-grid");
            for(int i=0;i<4;i++)bits.ReadBits(17);
            if(bits.ReadBits(4)!=9)throw new IOException("target-distribution");
            for(int i=0;i<9;i++){bits.ReadBits(7);bits.ReadBits(17);}
            bits.ReadBits(10);
            if(bits.ReadBool())throw new IOException("target-mastering-grid");
            return (target,bits.ReadBool());
        }
        private static void TargetSelfTest(int[] targets)
        {
            foreach(int target in targets)
            {
                // Exercise below, between and above target, also switching on/off
                // the optional Bezier fields and the corresponding filler length.
                foreach(int max in new[]{200,1400,3500})
                {
                    byte[] rpu=DvRpuParser.BuildSyntheticRpuNal(62,Hdr10PlusConverter.NitsToPq12(max),1200,profile7:true,mel:true);
                    byte[]? slot=LiveSei(rpu,target,false,out _);
                    if(slot==null)throw new IOException("target-cache-rejected:"+target);
                    var parsed=ReadTestSei(slot);
                    double actualMax=Hdr10PlusConverter.Pq12ToNits(Hdr10PlusConverter.NitsToPq12(max));
                    if(parsed.target!=target||parsed.curve!=(actualMax>target*1.01))
                        throw new IOException("target-sei-mismatch:"+target);
                }
            }
        }
        // Diagnostic does not attach, alter RX, disarm or clear retained memory.
        // Lock excludes a simultaneous controller; the manager also requires an
        // inactive service before staging/executing this command.
        public static int VerifyAutomatic(bool universal=false)
        {
            if(!IsArmLinux())return Fail("expected-armv7-linux");
            try
            {
                using var controller=new AutoControllerLock();
                KnownPlan(File.ReadAllBytes(Library));
                if(!RestoreKnownTargets(true))return Fail("previous-owner-stock-unverified");
                using var target=AutoTarget.Discover(universal);
                if(universal&&target==null&&selectionReason!="no-active-decoder")return Fail("verification-inconclusive:"+selectionReason);
                if(target==null)
                    return Print(new{ok=true,version=AutoVersion,mode="qn91b-read-only-stock-check",librarySha256=Hash,
                        firmwareVerified=true,knownTargetsStock=true,selectionReason=universal?selectionReason:"legacy-muse-server",decoderMapped=false,originalCallsiteRestored=(bool?)null,
                        caveRetained=(bool?)null,libraryRwWrites=0,mmioWrites=0,bufferRewrites=0},true);
                var s=target.Current();
                bool quiet=!s.Ready||(AutoQuiet(s.Header)&&U(s.Header,OffEnabled)==0);
                bool ok=s.Stock&&quiet;
                return Print(new{ok,version=AutoVersion,mode="qn91b-read-only-stock-check",librarySha256=Hash,
                    firmwareVerified=true,knownTargetsStock=true,selectionReason=universal?selectionReason:"legacy-muse-server",decoderMapped=true,pid=target.Pid,originalCallsiteRestored=s.Stock,
                    caveRetained=s.Owned,stockCaveEmpty=s.Empty,mailboxQuiescent=quiet,
                    libraryRwWrites=0,mmioWrites=0,bufferRewrites=0},ok);
            }
            catch(Exception e){return Fail(e.Message);}
        }
    }
}

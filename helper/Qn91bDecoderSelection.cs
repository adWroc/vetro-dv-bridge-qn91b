using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace DvBridge
{
    internal static partial class Qn91bObserver
    {
        private sealed class DecoderOwner
        {
            public int Pid;
            public string Identity="", Comm="", Device="";
            public uint Base;
            public bool Same(DecoderOwner other)=>Pid==other.Pid&&Identity==other.Identity&&Base==other.Base&&Device==other.Device;
        }
        private static string selectionReason="not-scanned";
        [DllImport("libc", EntryPoint="readlink", SetLastError=true)]
        private static extern IntPtr ReadLink(string path, [Out] byte[] buffer, UIntPtr size);
        private static bool IsDvdeName(string name)
        {
            const string prefix="sdp-dvde-dec";
            return name.StartsWith(prefix,StringComparison.Ordinal)&&name.Length>prefix.Length&&
                name.Substring(prefix.Length).All(c=>c>='0'&&c<='9');
        }
        private static HashSet<string> DecoderDevices()
        {
            var result=new HashSet<string>(StringComparer.Ordinal);
            foreach(string path in Directory.EnumerateDirectories("/sys/class/video4linux","video*"))
            {
                string name;
                try{name=File.ReadAllText(Path.Combine(path,"name")).Trim();}
                catch(FileNotFoundException){continue;}
                catch(DirectoryNotFoundException){continue;}
                if(IsDvdeName(name))result.Add("/dev/"+Path.GetFileName(path));
            }
            if(result.Count==0)throw new IOException("dvde-sysfs-devices-unavailable");
            return result;
        }
        private static string[] OpenDecoderDevices(int pid,HashSet<string> devices)
        {
            var found=new HashSet<string>(StringComparer.Ordinal);
            var buffer=new byte[512];
            foreach(string fd in Directory.EnumerateFileSystemEntries($"/proc/{pid}/fd"))
            {
                long n=ReadLink(fd,buffer,new UIntPtr((uint)buffer.Length)).ToInt64();
                if(n<0)
                {
                    int error=Marshal.GetLastWin32Error();
                    if(error==2||error==3)continue; // fd closed during enumeration
                    throw new IOException("decoder-fd-unreadable:"+error);
                }
                if(n>=buffer.Length)continue;
                string path=Encoding.UTF8.GetString(buffer,0,(int)n);
                if(devices.Contains(path))found.Add(path);
            }
            return found.OrderBy(x=>x,StringComparer.Ordinal).ToArray();
        }
        private static DecoderOwner? UniqueOwner(List<DecoderOwner> candidates)
            =>candidates.Count==1?candidates[0]:null;
        private static DecoderOwner? ScanDecoderOwners()
        {
            var devices=DecoderDevices();
            var candidates=new List<DecoderOwner>();
            using var memory=new LinuxMuseProcessMemory(true);
            foreach(string dir in Directory.EnumerateDirectories("/proc"))
            {
                if(!int.TryParse(Path.GetFileName(dir),out int pid)||pid<=1)continue;
                try
                {
                    string id=Identity(pid);
                    var maps=memory.ReadProcMapsStrict(pid);
                    var rx=maps.Where(x=>x.Path==Library&&x.IsRead&&x.IsExec&&!x.IsWrite&&x.FileOffset==0).ToArray();
                    if(rx.Length==0)continue;
                    var fds=OpenDecoderDevices(pid,devices);
                    if(fds.Length==0)continue;
                    if(Identity(pid)!=id)continue;
                    if(rx.Length!=1){selectionReason="ambiguous-rx-map";return null;}
                    candidates.Add(new DecoderOwner{Pid=pid,Identity=id,Base=rx[0].Start,
                        Comm=File.ReadAllText(Path.Combine(dir,"comm")).Trim(),Device=string.Join(",",fds)});
                }
                catch(IOException) when(!Directory.Exists(dir)){continue;}
            }
            selectionReason=candidates.Count==0?"no-active-decoder":candidates.Count==1?"single-owner":"multiple-active-decoder-owners";
            return UniqueOwner(candidates);
        }
        private static DecoderOwner? StableDecoderOwner()
        {
            try
            {
                var first=ScanDecoderOwners();
                if(first==null)return null;
                Thread.Sleep(200);
                var second=ScanDecoderOwners();
                if(second==null||!first.Same(second)){selectionReason="owner-changing";return null;}
                selectionReason="stable-decoder-owner";return second;
            }
            catch(Exception e){selectionReason="discovery-unavailable:"+e.GetType().Name;return null;}
        }
        // Restoration uses exact persistent ownership records, never the active-owner selector.
        private static bool RestoreKnownTargets(bool verifyOnly=false)
        {
            byte[] raw=File.ReadAllBytes(Library);var plan=KnownPlan(raw);
            const string prefix="vetro-qn91b-auto090-";
            foreach(string file in Directory.EnumerateFiles("/tmp",prefix+"*.cfg"))
            {
                var parts=Path.GetFileNameWithoutExtension(file).Substring(prefix.Length).Split('-');
                if(parts.Length!=3||!int.TryParse(parts[0],out int pid)||pid<=1||
                   !ulong.TryParse(parts[1],out _)||
                   !uint.TryParse(parts[2],NumberStyles.HexNumber,CultureInfo.InvariantCulture,out uint b))return false;
                string dir=$"/proc/{pid}";
                if(!Directory.Exists(dir))continue;
                try
                {
                    if(Identity(pid)!=parts[1])continue;
                    using var m=new LinuxMuseProcessMemory();
                    var maps=m.ReadProcMapsStrict(pid);
                    if(maps.Count==0)return false;
                    if(!maps.Any(x=>x.Path==Library&&x.IsExec&&x.Start==b))continue;
                    if(LoadBase(m,pid,plan)!=b)return false;
                    using var t=new AutoTarget(m,pid,parts[1],b,raw,plan);
                    if(verifyOnly){var state=t.Current();if(!state.Stock||(state.Ready&&(!AutoQuiet(state.Header)||U(state.Header,OffEnabled)!=0)))return false;}
                    else if(!t.Detach())return false;
                }
                catch(IOException) when(!Directory.Exists(dir)){continue;}
            }
            return true;
        }
        private static void DecoderSelectionSelfTest()
        {
            var a=new DecoderOwner{Pid=1,Identity="10",Base=0x1000,Device="/dev/video60",Comm="web"};
            var b=new DecoderOwner{Pid=2,Identity="11",Base=0x1000,Device="/dev/video60",Comm="muse-server"};
            if(!IsDvdeName("sdp-dvde-dec0")||IsDvdeName("sdp-dvde-dec")||IsDvdeName("sdp-vdec0")||
                UniqueOwner(new List<DecoderOwner>())!=null||
                UniqueOwner(new List<DecoderOwner>{a})!=a||
                UniqueOwner(new List<DecoderOwner>{a,b})!=null||a.Same(b))throw new Exception("decoder-selection-test");
        }
    }
}

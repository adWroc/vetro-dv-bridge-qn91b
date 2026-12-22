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

    internal interface IMuseProcessMemory : IDisposable
    {
        int FindMuseServerPid();
        List<MuseMapEntry> ReadProcMaps(int pid);
        bool ReadMemory(int pid, uint addr, byte[] buffer, int count);
        bool WriteMemory(int pid, uint addr, byte[] buffer, int count);
        bool RunUnderSigStopBracket(int pid, Func<bool> action);
    }

    internal static class MuseVideoHookEngine
    {
        internal static uint ReadU32(byte[] b, int o) => (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));
        internal static void WriteU32(byte[] b, int o, uint v)
        {
            b[o] = (byte)(v & 0xFF); b[o + 1] = (byte)((v >> 8) & 0xFF);
            b[o + 2] = (byte)((v >> 16) & 0xFF); b[o + 3] = (byte)((v >> 24) & 0xFF);
        }

    }

    internal sealed unsafe class LinuxMuseProcessMemory : IMuseProcessMemory
    {
        private const int O_RDWR = 2;
        private readonly bool readOnly;
        public LinuxMuseProcessMemory(bool readOnly=false){this.readOnly=readOnly;}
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
            int fd = open($"/proc/{pid}/mem", (readOnly?0:O_RDWR) | O_CLOEXEC, 0);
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
            if(readOnly)return false;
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
            if(readOnly)return false;
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux) || pid <= 1) return false;
            int lockFd = open(SharedMuseLockPath, O_RDWR | O_CREAT | O_CLOEXEC, 0x1A4);
            if (lockFd < 0) return false;
            bool locked = false;
            bool stopped = false;
            try
            {
                // Nonblocking coordinated lock; if any condition fails, never invoke action.
                if (flock(lockFd, LOCK_EX | 4 /* LOCK_NB */) != 0) return false;
                locked = true;
                string comm = File.ReadAllText($"/proc/{pid}/comm").Trim();
                if (comm != "muse-server") return false;
                string stat = File.ReadAllText($"/proc/{pid}/stat");
                int rp = stat.LastIndexOf(')');
                if (rp < 0 || rp + 2 >= stat.Length || stat[rp + 2] == 'T' || stat[rp + 2] == 't') return false;
                if (kill(pid, SIGSTOP) != 0) return false;
                stopped = true;
                if (!WaitAllThreadsStopped(pid, maxWaitMs: 120)) return false;
                return action();
            }
            catch { return false; }
            finally
            {
                if (stopped) kill(pid, SIGCONT);
                if (locked) flock(lockFd, LOCK_UN);
                close(lockFd);
            }
        }

        private static bool WaitAllThreadsStopped(int pid, int maxWaitMs)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string taskDir = $"/proc/{pid}/task";
            while (sw.ElapsedMilliseconds < maxWaitMs)
            {
                bool allStopped = true;
                int count = 0;
                try
                {
                    foreach (string td in Directory.EnumerateDirectories(taskDir))
                    {
                        string stat = File.ReadAllText(Path.Combine(td, "stat"));
                        int rp = stat.LastIndexOf(')');
                        if (rp <= 0 || rp + 2 >= stat.Length) { allStopped = false; break; }
                        char state = stat[rp + 2];
                        count++;
                        if (state != 'T' && state != 't' && state != 'Z') { allStopped = false; break; }
                    }
                }
                catch { return false; }
                if (allStopped && count > 0) return true;
                Thread.Sleep(2);
            }
            return false;
        }

        public void Dispose()
        {
            lock (_fdLock) CloseMemFdLocked();
        }
    }

}

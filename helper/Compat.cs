using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace DvBridge
{
    internal sealed class CpuInfo
    {
        public int Cores { get; set; }
        public string Architecture { get; set; } = "";
        public string Model { get; set; } = "";
        public string Features { get; set; } = "";
        public string Source { get; set; } = "";

        public static CpuInfo Read()
        {
            var info = new CpuInfo
            {
                Architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
                Cores = Environment.ProcessorCount,
                Source = "dotnet-env"
            };
            try
            {
                if (File.Exists("/proc/cpuinfo"))
                {
                    int procs = 0;
                    string? model = null;
                    string? features = null;
                    foreach (var line in File.ReadLines("/proc/cpuinfo"))
                    {
                        if (line.StartsWith("processor", StringComparison.OrdinalIgnoreCase)) procs++;
                        else if (model == null && (line.StartsWith("model name", StringComparison.OrdinalIgnoreCase) || line.StartsWith("Hardware", StringComparison.OrdinalIgnoreCase)))
                        {
                            int idx = line.IndexOf(':');
                            if (idx >= 0) model = line.Substring(idx + 1).Trim();
                        }
                        else if (features == null && line.StartsWith("Features", StringComparison.OrdinalIgnoreCase))
                        {
                            int idx = line.IndexOf(':');
                            if (idx >= 0) features = line.Substring(idx + 1).Trim();
                        }
                    }
                    if (procs > 0) info.Cores = procs;
                    if (!string.IsNullOrEmpty(model)) info.Model = model;
                    if (!string.IsNullOrEmpty(features)) info.Features = features;
                    info.Source = "/proc/cpuinfo";
                }
            }
            catch { }
            return info;
        }
    }

    internal static class LocalAddressGuard
    {
        private static readonly object LockObj = new object();
        private static long _cacheAtTicks;
        private static HashSet<string> _ownIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static bool IsLocal(IPAddress? addr)
        {
            if (addr == null) return false;
            if (addr.IsIPv4MappedToIPv6) addr = addr.MapToIPv4();
            if (IPAddress.IsLoopback(addr)) return true;

            string s = addr.ToString();
            int pct = s.IndexOf('%');
            if (pct >= 0) s = s.Substring(0, pct);

            return GetOwnIps().Contains(s);
        }

        private static HashSet<string> GetOwnIps()
        {
            long now = DateTime.UtcNow.Ticks;
            lock (LockObj)
            {
                if (_ownIps.Count > 0 && (now - _cacheAtTicks) < TimeSpan.TicksPerSecond * 5)
                    return _ownIps;

                var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                    {
                        foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                        {
                            var ip = ua.Address;
                            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
                            string str = ip.ToString();
                            int pct = str.IndexOf('%');
                            if (pct >= 0) str = str.Substring(0, pct);
                            set.Add(str);
                        }
                    }
                }
                catch { }
                _ownIps = set;
                _cacheAtTicks = now;
                return _ownIps;
            }
        }
    }
}

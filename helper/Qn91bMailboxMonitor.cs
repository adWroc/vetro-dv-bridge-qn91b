using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace DvBridge
{
    internal static partial class Qn91bObserver
    {
        private const int MailboxSnapshotMs=100,MailboxMonitorPeriodMs=200,MailboxMonitorWatchdogMs=2000;

        // Only the mailbox owner can write to the decoder. Maintenance receives
        // detached snapshots, has its own read-only memory handle, and signals
        // termination by publishing a reference; no shared lock in the fast path.
        private sealed class MailboxMonitor:IDisposable
        {
            private sealed class Snapshot
            {
                public readonly byte[] Header;
                public readonly MailboxStats Stats;
                public Snapshot(byte[] header,MailboxStats stats)
                {Header=(byte[])header.Clone();Stats=stats.Snapshot();}
            }
            private readonly Func<byte[],MailboxStats,string?> work;
            private readonly ManualResetEventSlim stop=new ManualResetEventSlim(false);
            private readonly Thread thread;
            private Snapshot? latest;
            private string? reason;
            private Exception? failure;
            private long lastCompletedTicks,maxDurationMs;
            private int completed,inProgress,joined;
            public MailboxMonitor(Func<byte[],MailboxStats,string?> work)
            {
                this.work=work;
                thread=new Thread(Run){IsBackground=true,Name="qn91b-monitor"};
                // Best effort only; don't request RT privileges or change decoder priority.
                try{thread.Priority=ThreadPriority.BelowNormal;}catch(Exception){}
                thread.Start();
            }
            public void Offer(byte[] header,MailboxStats stats)
            {
                // Latest-value channel: no queue, no wait for a slow reader.
                Interlocked.CompareExchange(ref lastCompletedTicks,Stopwatch.GetTimestamp(),0);
                Volatile.Write(ref latest,new Snapshot(header,stats));
            }
            private static long AgeMs(long from,long now)=>
                from==0?0:Math.Max(0,(long)((now-from)*1000.0/Stopwatch.Frequency));
            public string? StopReason=>Volatile.Read(ref reason);
            public void ThrowIfFailed()
            {
                var error=Volatile.Read(ref failure);
                if(error!=null)throw new IOException("auto-monitor-failed: "+error.Message,error);
            }
            public string? Check()
            {
                ThrowIfFailed();
                string? why=StopReason;
                if(why!=null)return why;
                long last=Interlocked.Read(ref lastCompletedTicks);
                if(last!=0&&WatchdogExpired(last,Stopwatch.GetTimestamp()))
                    throw new IOException("auto-monitor-stalled");
                return null;
            }
            private static bool WatchdogExpired(long last,long now)=>
                now-last>=Stopwatch.Frequency*MailboxMonitorWatchdogMs/1000L;
            public static void CheckWatchdogTest()
            {
                long boundary=Stopwatch.Frequency*MailboxMonitorWatchdogMs/1000L;
                if(WatchdogExpired(1,boundary)||!WatchdogExpired(1,boundary+1))
                    throw new Exception("monitor-test-watchdog-boundary");
            }
            public void CopyMetrics(MailboxStats stats)
            {
                stats.MaxMonitorMs=Interlocked.Read(ref maxDurationMs);
                stats.MonitorChecks=Volatile.Read(ref completed);
                stats.MonitorInProgress=Volatile.Read(ref inProgress)!=0;
                stats.MonitorHeartbeatAgeMs=AgeMs(Interlocked.Read(ref lastCompletedTicks),Stopwatch.GetTimestamp());
            }
            private void Run()
            {
                try
                {
                    while(!stop.IsSet)
                    {
                        var s=Volatile.Read(ref latest);
                        if(s==null)
                        {
                            if(stop.Wait(10))break;
                            continue;
                        }
                        long started=Stopwatch.GetTimestamp();
                        Volatile.Write(ref inProgress,1);
                        string? why=work(s.Header,s.Stats);
                        long done=Stopwatch.GetTimestamp();
                        Interlocked.Exchange(ref maxDurationMs,Math.Max(Interlocked.Read(ref maxDurationMs),AgeMs(started,done)));
                        Interlocked.Exchange(ref lastCompletedTicks,done);
                        Interlocked.Increment(ref completed);
                        Volatile.Write(ref inProgress,0);
                        if(why!=null){Volatile.Write(ref reason,why);break;}
                        // Maintain a ~200ms cadence including work time. No
                        // backlog and no requests placed on the mailbox thread.
                        int wait=(int)Math.Max(10,MailboxMonitorPeriodMs-AgeMs(started,done));
                        if(stop.Wait(wait))break;
                    }
                }
                catch(Exception error){Volatile.Write(ref failure,error);}
                finally{Volatile.Write(ref inProgress,0);}
            }
            public void StopAndJoin()
            {
                if(Interlocked.Exchange(ref joined,1)!=0)return;
                stop.Set();
                // Called only after mode=0 (or before arming on failure).
                // Never re-arm or overwrite terminal status while an old
                // maintenance callback could still be reading/publishing.
                thread.Join();
            }
            public void Dispose(){StopAndJoin();stop.Dispose();}
        }

        // Compiled offline self-test. A deliberately blocked monitor cannot
        // block publication of updated progress, or mutate the worker's state.
        private static void MailboxMonitorSelfTest()
        {
            MailboxMonitor.CheckWatchdogTest();
            string procStat="123 (name with ) nested) S "+string.Join(" ",System.Linq.Enumerable.Repeat("0",18))+" 123456789 0 0";
            if(ParseIdentity(procStat)!="123456789")throw new Exception("monitor-test-proc-identity");
            bool badIdentity=false;
            try{ParseIdentity("123 (short) S 1");}catch(InvalidDataException){badIdentity=true;}
            if(!badIdentity)throw new Exception("monitor-test-short-identity");
            using var entered=new ManualResetEventSlim(false);
            using var release=new ManualResetEventSlim(false);
            byte[] header=new byte[OffRpu];
            var stats=new MailboxStats{RequestsSeen=1};
            int calls=0;
            using(var monitor=new MailboxMonitor((h,s)=>
            {
                if(Interlocked.Increment(ref calls)==1)
                {
                    entered.Set();
                    if(!release.Wait(3000))throw new Exception("monitor-test-release");
                    if(h[0]!=7||s.RequestsSeen!=1)throw new Exception("monitor-snapshot-mutated");
                }
                else if(h[0]==9&&s.RequestsSeen==2)return "buffer-map-changed";
                return null;
            }))
            {
                try
                {
                    header[0]=7;monitor.Offer(header,stats);
                    if(!entered.Wait(3000))throw new Exception("monitor-test-start");
                    header[0]=9;stats.RequestsSeen=2;
                    for(int i=0;i<100;i++)monitor.Offer(header,stats);
                    monitor.CopyMetrics(stats);
                    if(!stats.MonitorInProgress||monitor.Check()!=null)throw new Exception("monitor-test-isolation");
                }
                finally{release.Set();}
                var watch=Stopwatch.StartNew();
                while(monitor.Check()==null&&watch.ElapsedMilliseconds<3000)Thread.Sleep(10);
                if(monitor.Check()!="buffer-map-changed")throw new Exception("monitor-test-stop-signal");
            }
            using(var monitor=new MailboxMonitor((h,s)=>throw new InvalidDataException("test-owner")))
            {
                monitor.Offer(header,stats);var watch=Stopwatch.StartNew();bool failed=false;
                while(watch.ElapsedMilliseconds<3000)
                {
                    try{monitor.Check();}catch(IOException e) when(e.InnerException is InvalidDataException){failed=true;break;}
                    Thread.Sleep(10);
                }
                if(!failed)throw new Exception("monitor-test-fail-closed");
            }
        }
    }
}

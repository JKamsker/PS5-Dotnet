using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

// Timing probe for the NativeAOT payload: sleeps, timed waits and timers, alone and while the GC runs.
var total = Stopwatch.StartNew();
void Log(string what, Stopwatch sw) => Console.WriteLine($"[{total.ElapsedMilliseconds,6} ms] {what}: {sw.ElapsedMilliseconds} ms");

// The SDK's clock_nanosleep is a bare stub for syscall 244: does the PS5 kernel implement it?
foreach (var (name, call) in new (string, Func<int>)[]
{
    ("clock_nanosleep(MONOTONIC, relative 100 ms)", () => { var t = new Libc.Timespec { Sec = 0, Nsec = 100_000_000 }; return Libc.clock_nanosleep(Libc.ClockMonotonic, 0, ref t, IntPtr.Zero); }),
    ("clock_nanosleep(MONOTONIC, TIMER_ABSTIME now+100 ms)", () => { Libc.clock_gettime(Libc.ClockMonotonic, out var now); var t = new Libc.Timespec { Sec = now.Sec + (now.Nsec + 100_000_000) / 1_000_000_000, Nsec = (now.Nsec + 100_000_000) % 1_000_000_000 }; return Libc.clock_nanosleep(Libc.ClockMonotonic, Libc.TimerAbstime, ref t, IntPtr.Zero); }),
    ("nanosleep(100 ms)", () => { var t = new Libc.Timespec { Sec = 0, Nsec = 100_000_000 }; return Libc.nanosleep(ref t, IntPtr.Zero); }),
})
{
    var sc = Stopwatch.StartNew();
    var task = Task.Run(call);
    bool finished = task.Wait(3000);
    Log(finished ? $"{name} -> {task.Result}" : $"{name} HUNG (3 s)", sc);
}

// Thread.Join: completes when the runtime sees the thread exit.
{
    var th = new Thread(() => Thread.Sleep(100)) { Name = "joinee" };
    var sj = Stopwatch.StartNew();
    th.Start();
    bool joined = th.Join(5000);
    Log(joined ? "Thread.Join returned" : "Thread.Join TIMED OUT (5 s)", sj);
}

// Kestrel's shutdown: dispose a listening socket that has an accept pending.
foreach (bool viaTask in new[] { false, true })
{
    var ls = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    ls.Bind(new IPEndPoint(IPAddress.Loopback, 0));
    ls.Listen();
    var acc = ls.AcceptAsync();
    await Task.Delay(200);
    var sw0 = Stopwatch.StartNew();
    var disp = Task.Run(() => ls.Dispose());
    var first = await Task.WhenAny(disp, Task.Delay(5000));
    Log(first == disp ? "listen socket Dispose returned" : "listen socket Dispose HUNG (5 s)", sw0);
    var r0 = await Task.WhenAny(acc, Task.Delay(3000));
    Console.WriteLine(r0 == acc ? $"  pending accept completed: {acc.Exception?.InnerException?.GetType().Name ?? acc.Status.ToString()}" : "  pending accept NOT completed");
    if (first != disp) break;
}

for (int i = 0; i < 3; i++)
{
    var sw = Stopwatch.StartNew();
    Thread.Sleep(500);
    Log($"Thread.Sleep(500) #{i}", sw);
}

var mres = new ManualResetEventSlim();
var w = Stopwatch.StartNew();
mres.Wait(700);
Log("ManualResetEventSlim.Wait(700)", w);

var d = Stopwatch.StartNew();
await Task.Delay(1500);
Log("Task.Delay(1500)", d);

var t = Stopwatch.StartNew();
var fired = new TaskCompletionSource();
using (var timer = new Timer(_ => fired.TrySetResult(), null, 2000, Timeout.Infinite))
{
    var done = await Task.WhenAny(fired.Task, Task.Run(() => Thread.Sleep(6000)));
    Log(done == fired.Task ? "Timer(2000) fired" : "Timer(2000) DID NOT FIRE within 6 s", t);
}

// A background sleeper (like Kestrel's heartbeat) while this thread makes the GC run.
long beats = 0, worst = 0;
var stop = false;
var sleeper = new Thread(() =>
{
    while (!Volatile.Read(ref stop))
    {
        var s = Stopwatch.StartNew();
        Thread.Sleep(200);
        Interlocked.Increment(ref beats);
        long e = s.ElapsedMilliseconds;
        if (e > Interlocked.Read(ref worst)) Interlocked.Exchange(ref worst, e);
    }
}) { IsBackground = true, Name = "sleeper" };
sleeper.Start();
var g = Stopwatch.StartNew();
long sink = 0;
var keep = new byte[4096][];
// Thread-pool workers allocating with survivors: real GCs that must suspend busy threads.
Parallel.For(0, 4, _ =>
{
    var rnd = new Random();
    while (g.ElapsedMilliseconds < 6000)
    {
        var a = new byte[rnd.Next(1024, 128 * 1024)];
        keep[rnd.Next(keep.Length)] = a;
        Interlocked.Add(ref sink, a.Length);
    }
});
Console.WriteLine($"[{total.ElapsedMilliseconds,6} ms] sleeper during GC churn: beats={Interlocked.Read(ref beats)} worst={Interlocked.Read(ref worst)} ms gen0={GC.CollectionCount(0)}");

long before = Interlocked.Read(ref beats);
Thread.Sleep(3000);
Console.WriteLine($"[{total.ElapsedMilliseconds,6} ms] sleeper after churn (3 s idle): beats +{Interlocked.Read(ref beats) - before} worst={Interlocked.Read(ref worst)} ms");

// Same, with a long timer pending (like RUN_SECONDS).
var longTimer = Stopwatch.StartNew();
var longFired = new TaskCompletionSource();
using var lt = new Timer(_ => longFired.TrySetResult(), null, 8000, Timeout.Infinite);
for (int i = 0; i < 4; i++)
{
    var s = Stopwatch.StartNew();
    for (int k = 0; k < 2000; k++) keep[k] = new byte[16 * 1024];
    Thread.Sleep(1000);
    Log($"churn+Sleep(1000) #{i}", s);
}
var r = await Task.WhenAny(longFired.Task, Task.Delay(10000));
Log(r == longFired.Task ? "Timer(8000) fired" : "Timer(8000) DID NOT FIRE", longTimer);
Volatile.Write(ref stop, true);
Console.WriteLine($"gen0={GC.CollectionCount(0)} gen1={GC.CollectionCount(1)} gen2={GC.CollectionCount(2)} server={System.Runtime.GCSettings.IsServerGC}");
Console.WriteLine($"done beats={Interlocked.Read(ref beats)} worst={Interlocked.Read(ref worst)} sink={sink}");
return 0;

static class Libc
{
    public const int ClockMonotonic = 4, TimerAbstime = 1;
    public struct Timespec { public long Sec; public long Nsec; }
    [System.Runtime.InteropServices.DllImport("libc")] public static extern int clock_nanosleep(int clock, int flags, ref Timespec request, IntPtr remain);
    [System.Runtime.InteropServices.DllImport("libc")] public static extern int nanosleep(ref Timespec request, IntPtr remain);
    [System.Runtime.InteropServices.DllImport("libc")] public static extern int clock_gettime(int clock, out Timespec now);
}

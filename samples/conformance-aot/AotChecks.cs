using System.Diagnostics;
using System.Runtime.InteropServices;
using static Harness;

/// <summary>
/// Checks for what the NativeAOT payload does differently from ps5host (group aot): its own start code, thread
/// bookkeeping, sleeps and unwinder. Each one covers a problem found on the console (docs/nativeaot.md).
/// </summary>
static class AotChecks
{
    public static void Run()
    {
        Group("aot");
        Check("native C++ exception (throw/catch 5 frames deep)", () =>
        {
            int r = Native.ps5aot_cxx_exception_selftest(5);
            return r == 5 ? "caught" : throw new InvalidOperationException($"self-test returned {r}");
        });
        Check("fork is refused before the kernel (ps5syscalls.c: forking took the console offline)", () =>
        {
            const int ENOSYS = 78; // FreeBSD
            int r = Native.ps5aot_fork_selftest();
            return r == -ENOSYS ? "ENOSYS" : throw new InvalidOperationException($"self-test returned {r}");
        });
        Check("Thread.Join after the thread ends", () =>
        {
            var t = new Thread(() => Thread.Sleep(50));
            t.Start();
            return t.Join(5000) ? "joined" : throw new TimeoutException("Join did not return");
        });
        Check("200 short-lived threads joined", () =>
        {
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 200; i++)
            {
                var t = new Thread(() => { });
                t.Start();
                if (!t.Join(5000))
                    throw new TimeoutException($"thread {i} did not finish");
            }
            return $"{sw.ElapsedMilliseconds} ms";
        }, 60);
        Check("Thread.Sleep(200) sleeps", () =>
        {
            var sw = Stopwatch.StartNew();
            Thread.Sleep(200);
            long ms = sw.ElapsedMilliseconds;
            return ms is >= 195 and < 1000 ? $"{ms} ms" : throw new InvalidOperationException($"slept {ms} ms");
        });
        Check("Timer fires after 1 s", async () =>
        {
            var sw = Stopwatch.StartNew();
            var fired = new TaskCompletionSource();
            using var timer = new Timer(_ => fired.TrySetResult(), null, 1000, Timeout.Infinite);
            await fired.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return (object?)$"{sw.ElapsedMilliseconds} ms";
        });
        Check("RuntimeIdentifier", () =>
            RuntimeInformation.RuntimeIdentifier == "freebsd-x64" ? RuntimeInformation.RuntimeIdentifier
                : throw new InvalidOperationException(RuntimeInformation.RuntimeIdentifier));
    }

    static class Native
    {
        // Defined in the AOT start code (hosts/ps5host/ps5host.cpp, PS5_NATIVEAOT); linked directly (DirectPInvoke).
        [DllImport("ps5aot")]
        internal static extern int ps5aot_cxx_exception_selftest(int depth);

        [DllImport("ps5aot")]
        internal static extern int ps5aot_fork_selftest();
    }
}

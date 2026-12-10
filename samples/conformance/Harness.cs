using System.Diagnostics;

/// <summary>Runs checks one by one on their own thread with a timeout, so a hang or crash-prone API cannot stop the run.</summary>
static class Harness
{
    static int s_pass, s_fail, s_timeout;
    static readonly List<string> s_failures = new();
    static string s_group = "";

    public static void Group(string name)
    {
        s_group = name;
        Console.WriteLine($"--- {name} ({Resources()})");
    }

    /// <summary>" after N ms" since ps5host started (it exports PS5HOST_START_MS on CLOCK_MONOTONIC, the clock behind
    /// Environment.TickCount64), or "" when not started by ps5host.</summary>
    public static string SinceHostStart() =>
        long.TryParse(Environment.GetEnvironmentVariable("PS5HOST_START_MS"), out long start)
            ? $" {Environment.TickCount64 - start} ms after host start"
            : "";

    /// <summary>Threads and memory right now: what a long run on the console tends to run out of.</summary>
    public static string Resources()
    {
        var gc = GC.GetGCMemoryInfo();
        string threads;
        try { threads = Process.GetCurrentProcess().Threads.Count.ToString(); }
        catch (Exception e) { threads = e.GetType().Name; }
        return $"threads {threads}, pool {ThreadPool.ThreadCount}, heap {GC.GetTotalMemory(false) >> 20} MiB, " +
               $"committed {gc.TotalCommittedBytes >> 20} MiB, working set {Environment.WorkingSet >> 20} MiB";
    }

    // CONFORMANCE_ONLY=io,tls runs only those groups.
    static readonly string[]? s_only = Environment.GetEnvironmentVariable("CONFORMANCE_ONLY")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static void Check(string name, Func<object?> body, int timeoutSeconds = 20)
    {
        if (s_only is not null && !s_only.Contains(s_group, StringComparer.OrdinalIgnoreCase))
            return;
        object? result = null;
        Exception? error = null;
        var sw = Stopwatch.StartNew();
        var thread = new Thread(() =>
        {
            try { result = body(); }
            catch (Exception e) { error = e; }
        }, 4 * 1024 * 1024) { IsBackground = true };
        string label = $"{s_group}/{name}";
        try
        {
            thread.Start();
        }
        catch (OutOfMemoryException e) // pthread_create failed: record it, keep the run going
        {
            s_fail++;
            s_failures.Add($"{label}: cannot start check thread ({e.Message})");
            Console.WriteLine($"[FAIL] {name}: cannot start check thread: {e.Message} ({Resources()})");
            return;
        }
        if (!thread.Join(TimeSpan.FromSeconds(timeoutSeconds)))
        {
            s_timeout++;
            s_failures.Add($"{label}: TIMEOUT");
            Console.WriteLine($"[TIME] {name} (> {timeoutSeconds} s)");
            return;
        }
        if (error is null)
        {
            s_pass++;
            Console.WriteLine($"[PASS] {name}: {Short(result)} ({sw.ElapsedMilliseconds} ms)");
        }
        else
        {
            s_fail++;
            var root = error is AggregateException { InnerException: { } inner } ? inner : error;
            string msg = $"{root.GetType().Name}: {root.Message}";
            s_failures.Add($"{label}: {Short(msg)}");
            Console.WriteLine($"[FAIL] {name}: {Short(msg)}");
            for (var cause = root.InnerException; cause is not null; cause = cause.InnerException)
                Console.WriteLine($"       <- {cause.GetType().Name}: {Short(cause.Message)}");
            if (Environment.GetEnvironmentVariable("CONFORMANCE_STACKS") == "1")
                Console.WriteLine(root.ToString());
        }
    }

    public static void Check(string name, Func<Task<object?>> body, int timeoutSeconds = 20) =>
        Check(name, () => body().GetAwaiter().GetResult(), timeoutSeconds);

    public static int Summary()
    {
        Console.WriteLine($"=== {s_pass} passed, {s_fail} failed, {s_timeout} timed out");
        foreach (var f in s_failures)
            Console.WriteLine($"  - {f}");
        return s_fail + s_timeout;
    }

    static string Short(object? o)
    {
        string s = o switch
        {
            null => "null",
            byte[] b => Convert.ToHexString(b.AsSpan(0, Math.Min(8, b.Length))) + (b.Length > 8 ? "…" : ""),
            _ => o.ToString() ?? "",
        };
        s = s.Replace('\n', ' ').Replace('\r', ' ');
        return s.Length > 140 ? s[..140] + "…" : s;
    }
}

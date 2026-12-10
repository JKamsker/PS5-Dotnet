using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using static Harness;

namespace ConformanceWeb;

/// <summary>
/// Bounded GC / threading / async stress (about 15 s). Live data stays below ~100 MiB, far under the 512 MiB
/// GC heap hard limit the PS5 host sets; every phase is time-boxed and verifies its results.
/// </summary>
static class StressChecks
{
    const long LiveBudgetBytes = 96L << 20;
    static readonly int Workers = Math.Clamp(Environment.ProcessorCount, 2, 8);

    public static void Run(string workDir)
    {
        Group("stress");
        GcSnapshot? baseline = null;
        var total = new Stopwatch();
        Check("baseline", () =>
        {
            total.Start();
            baseline = GcSnapshot.Take();
            return $"{Workers} workers, server GC={GCSettings.IsServerGC}, latency={GCSettings.LatencyMode}, {baseline}";
        }, 10);
        Check("parallel allocation churn (SOH/LOH/POH, verified)", () => AllocationChurn(TimeSpan.FromSeconds(4)), 40);
        Check("async tasks (Delay, timers, SemaphoreSlim, Channels)", () => AsyncMix(), 40);
        Check("ThreadPool burst with blocking work", () => ThreadPoolBurst(), 40);
        Check("ConcurrentDictionary contention", () => DictionaryContention(TimeSpan.FromSeconds(2)), 30);
        Check("async FileStream I/O (32 x 1 MiB)", () => FileIo(workDir), 40);
        Check("finalizers + weak references", () => Finalizers(), 30);
        Check("NoGC region", () => NoGcRegion(), 30);
        Check("GC.Collect(2, compacting) + LOH compaction + pinning", () => Compaction(), 40);
        Check("GC statistics", () =>
        {
            var info = GC.GetGCMemoryInfo();
            var now = GcSnapshot.Take();
            string detail = $"gc0/1/2 {now.Gen0}/{now.Gen1}/{now.Gen2} (stress +{now.Gen0 - baseline?.Gen0}/+{now.Gen1 - baseline?.Gen1}/+{now.Gen2 - baseline?.Gen2}), "
                + $"heap {info.HeapSizeBytes >> 20} MiB, committed {info.TotalCommittedBytes >> 20} MiB, limit {info.TotalAvailableMemoryBytes >> 20} MiB, "
                + $"pause total {now.Pause.TotalMilliseconds:F0} ms ({info.PauseTimePercentage:F1}% of time), allocated {now.Allocated >> 20} MiB, stress {total.Elapsed.TotalSeconds:F1} s";
            Console.WriteLine($"       stress: {detail}");
            return $"gc {now.Gen0}/{now.Gen1}/{now.Gen2} heap {info.HeapSizeBytes >> 20} MiB committed {info.TotalCommittedBytes >> 20} MiB pause {now.Pause.TotalMilliseconds:F0} ms alloc {now.Allocated >> 20} MiB";
        }, 10);
    }

    static object? AllocationChurn(TimeSpan duration)
    {
        var before = GcSnapshot.Take();
        long perWorker = LiveBudgetBytes / Workers;
        long arrays = 0, verified = 0;
        var clock = Stopwatch.StartNew();
        Parallel.For(0, Workers, new ParallelOptions { MaxDegreeOfParallelism = Workers }, worker =>
        {
            var rng = new Random(worker);
            var window = new Queue<(byte[] Data, byte Seed)>();
            var garbage = new List<string>();
            long live = 0, localArrays = 0, localVerified = 0;
            while (clock.Elapsed < duration)
            {
                int kind = rng.Next(100);
                byte[] data = kind switch
                {
                    < 70 => new byte[rng.Next(16, 8 * 1024)],
                    < 90 => GC.AllocateUninitializedArray<byte>(rng.Next(85_000, 1 << 20)),
                    _ => GC.AllocateArray<byte>(rng.Next(1024, 64 * 1024), pinned: true),
                };
                byte seed = (byte)rng.Next(256);
                Fill(data, seed);
                window.Enqueue((data, seed));
                live += data.Length;
                localArrays++;
                garbage.Add(new string('x', rng.Next(1, 64)));
                if (garbage.Count > 1000)
                    garbage.Clear();
                while (live > perWorker)
                {
                    var (old, oldSeed) = window.Dequeue();
                    VerifyFill(old, oldSeed);
                    live -= old.Length;
                    localVerified++;
                }
            }
            foreach (var (data, seed) in window)
            {
                VerifyFill(data, seed);
                localVerified++;
            }
            Interlocked.Add(ref arrays, localArrays);
            Interlocked.Add(ref verified, localVerified);
        });
        var d = GcSnapshot.Take().Since(before);
        Verify.That(verified == arrays, $"verified {verified} of {arrays}");
        return $"{arrays} arrays verified, {d.Allocated >> 20} MiB allocated, gc +{d.Gen0}/+{d.Gen1}/+{d.Gen2}, pause {d.Pause.TotalMilliseconds:F0} ms";
    }

    static void Fill(byte[] data, byte seed)
    {
        for (int i = 0; i < data.Length; i++)
            data[i] = (byte)(seed + i * 7);
    }

    static void VerifyFill(byte[] data, byte seed)
    {
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] != (byte)(seed + i * 7))
                throw new InvalidDataException($"heap corruption: array of {data.Length} bytes differs at {i}");
        }
    }

    static async Task<object?> AsyncMix()
    {
        var sw = Stopwatch.StartNew();

        // 2000 tasks, at most 64 inside the semaphore, each awaiting three short delays.
        using var gate = new SemaphoreSlim(64);
        int current = 0, peak = 0;
        var gated = Enumerable.Range(0, 2000).Select(async i =>
        {
            await gate.WaitAsync();
            try
            {
                int now = Interlocked.Increment(ref current);
                InterlockedMax(ref peak, now);
                for (int k = 0; k < 3; k++)
                    await Task.Delay(1 + (i + k) % 4);
                Interlocked.Decrement(ref current);
                return i;
            }
            finally
            {
                gate.Release();
            }
        });
        long gatedSum = (await Task.WhenAll(gated)).Sum(i => (long)i);
        Verify.That(gatedSum == 1999L * 2000 / 2 && peak <= 64, $"semaphore phase: sum {gatedSum}, peak {peak}");

        // Bounded channel: 4 producers x 50k items, 4 consumers.
        var channel = Channel.CreateBounded<int>(1024);
        const int producers = 4, perProducer = 50_000;
        var produce = Enumerable.Range(0, producers).Select(async _ =>
        {
            for (int i = 1; i <= perProducer; i++)
                await channel.Writer.WriteAsync(i);
        }).ToArray();
        var consume = Enumerable.Range(0, 4).Select(async _ =>
        {
            long sum = 0;
            await foreach (int v in channel.Reader.ReadAllAsync())
                sum += v;
            return sum;
        }).ToArray();
        await Task.WhenAll(produce);
        channel.Writer.Complete();
        long channelSum = (await Task.WhenAll(consume)).Sum();
        Verify.That(channelSum == producers * (long)perProducer * (perProducer + 1) / 2, $"channel sum {channelSum}");

        // Timers: PeriodicTimer ticks and 100 one-shot System.Threading.Timers.
        using var periodic = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
        int ticks = 0;
        while (ticks < 20 && await periodic.WaitForNextTickAsync())
            ticks++;
        var fired = Enumerable.Range(0, 100).Select(i =>
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var timer = new Timer(_ => tcs.TrySetResult(), null, 5 + i % 20, Timeout.Infinite);
            return tcs.Task.ContinueWith(_ => timer.Dispose(), TaskScheduler.Default);
        });
        await Task.WhenAll(fired).WaitAsync(TimeSpan.FromSeconds(10));
        return $"2000 gated tasks (peak {peak}/64), channel 200k items, 20 periodic ticks, 100 timers in {sw.ElapsedMilliseconds} ms";
    }

    static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while (value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen) { }
    }

    static object? ThreadPoolBurst()
    {
        const int items = 200;
        int startThreads = ThreadPool.ThreadCount, peakThreads = startThreads;
        ThreadPool.GetMinThreads(out int minWorkers, out _);
        long completedBefore = ThreadPool.CompletedWorkItemCount;
        // Not disposed: after a timeout, queued items still signal it.
        var done = new CountdownEvent(items);
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < items; i++)
        {
            bool syncOverAsync = i % 2 == 0;
            ThreadPool.UnsafeQueueUserWorkItem(_ =>
            {
                // Half sleep, half block on a task (the pool injects threads for the latter).
                if (syncOverAsync)
                    Task.Delay(50).Wait();
                else
                    Thread.Sleep(50);
                SHA256.HashData(new byte[16 * 1024]);
                InterlockedMax(ref peakThreads, ThreadPool.ThreadCount);
                done.Signal();
            }, null);
        }
        if (!done.Wait(TimeSpan.FromSeconds(30)))
            throw new TimeoutException($"{done.CurrentCount} of {items} work items still pending after 30 s (threads {ThreadPool.ThreadCount})");
        long completed = ThreadPool.CompletedWorkItemCount - completedBefore;
        return $"{items} x 50 ms blocking in {sw.ElapsedMilliseconds} ms, threads {startThreads} -> peak {peakThreads} (min {minWorkers}), {completed} items completed";
    }

    static object? DictionaryContention(TimeSpan duration)
    {
        var dict = new ConcurrentDictionary<int, long>();
        long ops = 0, reads = 0;
        var clock = Stopwatch.StartNew();
        Parallel.For(0, Workers, new ParallelOptions { MaxDegreeOfParallelism = Workers }, worker =>
        {
            var rng = new Random(worker);
            long local = 0, localReads = 0;
            while (clock.Elapsed < duration)
            {
                for (int i = 0; i < 1000; i++)
                {
                    dict.AddOrUpdate(rng.Next(1024), 1, (_, v) => v + 1);
                    if (dict.TryGetValue(rng.Next(1024), out _))
                        localReads++;
                }
                local += 1000;
            }
            Interlocked.Add(ref ops, local);
            Interlocked.Add(ref reads, localReads);
        });
        long sum = dict.Values.Sum();
        Verify.That(sum == ops, $"lost updates: {sum} != {ops}");
        return $"{Workers} threads, {ops} AddOrUpdate on 1024 keys ({ops / clock.Elapsed.TotalSeconds:F0}/s), no lost updates, {reads} hits";
    }

    static async Task<object?> FileIo(string workDir)
    {
        string dir = Path.Combine(workDir, "stress-io");
        Directory.CreateDirectory(dir);
        var sw = Stopwatch.StartNew();
        try
        {
            await Task.WhenAll(Enumerable.Range(0, 32).Select(i => WriteAndVerify(Path.Combine(dir, $"f{i}.bin"), i)));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
        return $"32 MiB written + read back async (SHA-256 ok) in {sw.ElapsedMilliseconds} ms ({64_000.0 / Math.Max(1, sw.ElapsedMilliseconds):F0} MB/s r+w)";
    }

    static async Task WriteAndVerify(string path, int seed)
    {
        var data = new byte[1 << 20];
        new Random(seed).NextBytes(data);
        await using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
        {
            for (int offset = 0; offset < data.Length; offset += 64 * 1024)
                await fs.WriteAsync(data.AsMemory(offset, 64 * 1024));
            await fs.FlushAsync();
        }
        var read = new byte[data.Length];
        await using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous))
            await fs.ReadExactlyAsync(read);
        if (!SHA256.HashData(read).AsSpan().SequenceEqual(SHA256.HashData(data)))
            throw new InvalidDataException($"{Path.GetFileName(path)}: read-back differs");
    }

    sealed class Finalizable
    {
        public static int Finalized;
        ~Finalizable() => Interlocked.Increment(ref Finalized);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static WeakReference MakeFinalizable(int count)
    {
        Finalizable? last = null;
        for (int i = 0; i < count; i++)
            last = new Finalizable();
        return new WeakReference(last);
    }

    static object? Finalizers()
    {
        const int count = 10_000;
        int before = Volatile.Read(ref Finalizable.Finalized);
        var weak = MakeFinalizable(count);
        var table = new ConditionalWeakTable<object, string>();
        AddEphemeron(table);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        int finalized = Volatile.Read(ref Finalizable.Finalized) - before;
        Verify.That(!weak.IsAlive, "weak reference still alive after full GC");
        Verify.That(finalized >= count, $"only {finalized} of {count} finalizers ran");
        Verify.That(!table.Any(), "ConditionalWeakTable entry survived its key");
        return $"{finalized}/{count} finalizers ran, weak ref cleared, ConditionalWeakTable entry collected";
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void AddEphemeron(ConditionalWeakTable<object, string> table) => table.Add(new object(), "value");

    static object? NoGcRegion()
    {
        const long budget = 16 << 20;
        Verify.That(GC.TryStartNoGCRegion(budget), "TryStartNoGCRegion returned false");
        int gen0 = GC.CollectionCount(0);
        var keep = new List<byte[]>();
        try
        {
            for (long allocated = 0; allocated < budget / 2; allocated += 4096)
                keep.Add(new byte[4096]);
        }
        finally
        {
            if (GCSettings.LatencyMode == GCLatencyMode.NoGCRegion)
                GC.EndNoGCRegion();
        }
        int during = GC.CollectionCount(0) - gen0;
        Verify.That(during == 0, $"{during} GCs inside the no-GC region");
        return $"{keep.Count} x 4 KiB allocated inside a 16 MiB no-GC region, 0 GCs";
    }

    static object? Compaction()
    {
        // Fragment the LOH: 48 x 1 MiB, then drop every other block.
        var blocks = new byte[48][];
        for (int i = 0; i < blocks.Length; i++)
        {
            blocks[i] = new byte[1 << 20];
            blocks[i][^1] = (byte)i;
        }
        for (int i = 1; i < blocks.Length; i += 2)
            blocks[i] = null!;

        // A pinned small object must not move during a compacting GC.
        var pinnedArray = new byte[256];
        var handle = GCHandle.Alloc(pinnedArray, GCHandleType.Pinned);
        try
        {
            nint address = handle.AddrOfPinnedObject();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
            var fragmented = GC.GetGCMemoryInfo(GCKind.FullBlocking);
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            var sw = Stopwatch.StartNew();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            double ms = sw.Elapsed.TotalMilliseconds;
            var compacted = GC.GetGCMemoryInfo(GCKind.FullBlocking);
            for (int i = 0; i < blocks.Length; i += 2)
                Verify.That(blocks[i][^1] == (byte)i, $"LOH block {i} corrupted after compaction");
            Verify.That(handle.AddrOfPinnedObject() == address, "pinned object moved");
            Verify.That(GCSettings.LargeObjectHeapCompactionMode == GCLargeObjectHeapCompactionMode.Default, "CompactOnce was not reset");
            return $"fragmented {fragmented.FragmentedBytes >> 20} -> {compacted.FragmentedBytes >> 20} MiB, compacted={compacted.Compacted}, gen2 GC {ms:F1} ms, pin held";
        }
        finally
        {
            handle.Free();
            GC.KeepAlive(blocks);
        }
    }
}

sealed record GcSnapshot(int Gen0, int Gen1, int Gen2, long Allocated, TimeSpan Pause)
{
    public static GcSnapshot Take() =>
        new(GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), GC.GetTotalAllocatedBytes(precise: true), GC.GetTotalPauseDuration());

    public GcSnapshot Since(GcSnapshot? earlier) => earlier is null ? this :
        new(Gen0 - earlier.Gen0, Gen1 - earlier.Gen1, Gen2 - earlier.Gen2, Allocated - earlier.Allocated, Pause - earlier.Pause);

    public override string ToString() => $"gc {Gen0}/{Gen1}/{Gen2}, allocated {Allocated >> 20} MiB, pause {Pause.TotalMilliseconds:F0} ms";
}

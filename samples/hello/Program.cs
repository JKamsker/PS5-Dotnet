using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

// First CoreCLR program on the PS5: exercises JIT, GC, exceptions, threads, files and sockets.
static void Step(string name, Func<string> test)
{
    var sw = Stopwatch.StartNew();
    try
    {
        Console.WriteLine($"[ ok ] {name}: {test()} ({sw.ElapsedMilliseconds} ms)");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[FAIL] {name}: {ex.GetType().Name}: {ex.Message}");
    }
}

Console.WriteLine($"Hello from .NET {Environment.Version} on {RuntimeInformation.OSDescription} ({RuntimeInformation.RuntimeIdentifier})");
Console.WriteLine($"ProcessorCount={Environment.ProcessorCount} 64bit={Environment.Is64BitProcess} PageSize={Environment.SystemPageSize}");

Step("compiled loop", () => { long s = 0; for (int i = 0; i < 50_000_000; i++) s += i ^ (i >> 3); return s.ToString(); });
Step("LINQ + generics", () => Enumerable.Range(1, 1000).Where(i => i % 7 == 0).Select(i => i * i).Sum().ToString());
Step("managed exception", () => { try { throw new InvalidOperationException("boom"); } catch (InvalidOperationException e) { return "caught " + e.Message; } });
Step("NullReferenceException (hardware fault)", () => { try { string? s = null; return s!.Length.ToString(); } catch (NullReferenceException) { return "caught NRE"; } });
Step("DivideByZero (hardware fault)", () => { try { int z = 0; return (10 / z).ToString(); } catch (DivideByZeroException) { return "caught DBZ"; } });
Step("GC alloc 200 MB churn", () =>
{
    long total = 0;
    for (int i = 0; i < 200; i++) { var a = new byte[1024 * 1024]; a[^1] = 1; total += a.Length; }
    GC.Collect();
    var info = GC.GetGCMemoryInfo();
    return $"allocated {total >> 20} MiB, gen0={GC.CollectionCount(0)} gen2={GC.CollectionCount(2)} heap={info.HeapSizeBytes >> 20} MiB limit={info.TotalAvailableMemoryBytes >> 20} MiB";
});
Step("threads + Parallel.For", () => { long sum = 0; Parallel.For(0, 1000, i => Interlocked.Add(ref sum, i)); return sum.ToString(); });
Step("async/await + Task.Delay", () => Task.Run(async () => { await Task.Delay(50); return "resumed on thread " + Environment.CurrentManagedThreadId; }).GetAwaiter().GetResult());
Step("file IO", () =>
{
    var path = Path.Combine(AppContext.BaseDirectory, "hello-test.txt");
    File.WriteAllText(path, "written by .NET on PS5");
    var text = File.ReadAllText(path);
    File.Delete(path);
    return text;
});
Step("TCP loopback", () =>
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    using var client = new TcpClient();
    client.Connect(IPAddress.Loopback, port);
    using var server = listener.AcceptTcpClient();
    client.GetStream().Write("ping"u8);
    var buf = new byte[4];
    server.GetStream().ReadExactly(buf);
    listener.Stop();
    return System.Text.Encoding.ASCII.GetString(buf) + " via port " + port;
});
Console.WriteLine("done");
return 42;

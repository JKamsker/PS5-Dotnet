using System.Diagnostics;
using System.Runtime.InteropServices;

// ASP.NET Core (Kestrel, minimal APIs) running on the PS5 under CoreCLR with the JIT.
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://0.0.0.0:5000");
var app = builder.Build();
var started = Stopwatch.StartNew();
long requests = 0;

app.MapGet("/", () => $"Hello from ASP.NET Core on {RuntimeInformation.FrameworkDescription}, running on a PS5 ({RuntimeInformation.OSDescription})\n");

app.MapGet("/info", () =>
{
    Interlocked.Increment(ref requests);
    var gc = GC.GetGCMemoryInfo();
    return Results.Json(new
    {
        runtime = RuntimeInformation.FrameworkDescription,
        os = RuntimeInformation.OSDescription,
        rid = RuntimeInformation.RuntimeIdentifier,
        processors = Environment.ProcessorCount,
        uptimeSeconds = (long)started.Elapsed.TotalSeconds,
        requests,
        gcHeapMiB = gc.HeapSizeBytes >> 20,
        gcCommittedMiB = gc.TotalCommittedBytes >> 20,
        gcLimitMiB = gc.TotalAvailableMemoryBytes >> 20,
        gen0 = GC.CollectionCount(0),
        gen2 = GC.CollectionCount(2),
        // Environment.WorkingSet and System.Diagnostics.Process need sysctl(KERN_PROC_PID), which the PS5 refuses.
    });
});

app.MapGet("/fib/{n:int}", (int n) =>
{
    static long Fib(int k) => k < 2 ? k : Fib(k - 1) + Fib(k - 2);
    var sw = Stopwatch.StartNew();
    long r = Fib(Math.Clamp(n, 0, 40));
    return $"fib({n}) = {r} in {sw.ElapsedMilliseconds} ms\n";
});

app.MapPost("/echo", async (HttpRequest req) =>
{
    using var reader = new StreamReader(req.Body);
    return await reader.ReadToEndAsync();
});

// Lets the payload end cleanly from the PC: curl -X POST http://<ps5>:5000/shutdown
app.MapPost("/shutdown", (IHostApplicationLifetime life) => { life.StopApplication(); return "bye\n"; });

app.Run();

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

// ASP.NET Core (Kestrel, minimal APIs) running on the PS5: under CoreCLR with the JIT (ps5host), or published with
// NativeAOT as its own payload (port/publish-aot.sh). JSON goes through a source-generated context, which both need.
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://0.0.0.0:5000");
// LAN demo: keep a single request from taking much of the 512 MiB GC heap.
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 1024 * 1024);
var app = builder.Build();
// ps5host exports its start time (CLOCK_MONOTONIC ms, the base of Environment.TickCount64): report startup.
app.Lifetime.ApplicationStarted.Register(() =>
{
    if (long.TryParse(Environment.GetEnvironmentVariable("PS5HOST_START_MS"), out long hostStart))
        Console.WriteLine($"web: listening {Environment.TickCount64 - hostStart} ms after the host started");
});
var started = Stopwatch.StartNew();
long requests = 0;

app.MapGet("/", () => $"Hello from ASP.NET Core on {RuntimeInformation.FrameworkDescription}, running on a PS5 ({RuntimeInformation.OSDescription})\n");

// Which build of this app is running: the informational version set at build time (-p:InformationalVersion=...)
// and the module version id, which changes with every compile. Used to show that replacing only the app's files
// on the console (host and framework untouched) changes what the server returns.
app.MapGet("/version", () =>
{
    var assembly = typeof(Program).Assembly;
    return Results.Json(new VersionInfo(
        assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion,
        assembly.ManifestModule.ModuleVersionId,
        RuntimeInformation.FrameworkDescription), WebJson.Default.VersionInfo);
});

app.MapGet("/info", () =>
{
    Interlocked.Increment(ref requests);
    var gc = GC.GetGCMemoryInfo();
    return Results.Json(new ServerInfo(
        RuntimeInformation.FrameworkDescription,
        RuntimeInformation.OSDescription,
        RuntimeInformation.RuntimeIdentifier,
        System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported ? "jit" : "nativeaot",
        Environment.ProcessorCount,
        (long)started.Elapsed.TotalSeconds,
        Interlocked.Read(ref requests),
        gc.HeapSizeBytes >> 20,
        gc.TotalCommittedBytes >> 20,
        gc.TotalAvailableMemoryBytes >> 20,
        GC.CollectionCount(0),
        GC.CollectionCount(2),
        Environment.WorkingSet >> 20), WebJson.Default.ServerInfo);
});

app.MapGet("/fib/{n:int}", (int n) =>
{
    static long Fib(int k) => k < 2 ? k : Fib(k - 1) + Fib(k - 2);
    var sw = Stopwatch.StartNew();
    long r = Fib(Math.Clamp(n, 0, 32)); // bounded CPU per request
    return $"fib({n}) = {r} in {sw.ElapsedMilliseconds} ms\n";
});

app.MapPost("/echo", async (HttpRequest req) =>
{
    using var reader = new StreamReader(req.Body);
    return await reader.ReadToEndAsync();
});

// Remote stop, only if a token is configured (ps5host.conf: env.SHUTDOWN_TOKEN=<secret>):
//   curl -X POST -H "X-Shutdown-Token: <secret>" http://<ps5>:5000/shutdown
// Without a token there is no such endpoint; stop the payload with `python port/deploy.py kill`.
// The token travels as plain HTTP on the LAN: this guards against accidents, not against someone on the network.
const int MinTokenLength = 16;
string? shutdownToken = app.Configuration["SHUTDOWN_TOKEN"];
if (!string.IsNullOrEmpty(shutdownToken) && shutdownToken.Length < MinTokenLength)
    throw new InvalidOperationException($"SHUTDOWN_TOKEN must have at least {MinTokenLength} characters");
if (!string.IsNullOrEmpty(shutdownToken))
{
    // Compare hashes so neither content nor length leaks through timing.
    byte[] expected = SHA256.HashData(Encoding.UTF8.GetBytes(shutdownToken));
    app.MapPost("/shutdown", (HttpRequest req, IHostApplicationLifetime life) =>
    {
        byte[] given = SHA256.HashData(Encoding.UTF8.GetBytes(req.Headers["X-Shutdown-Token"].ToString()));
        if (!CryptographicOperations.FixedTimeEquals(given, expected))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        life.StopApplication();
        return Results.Text("bye\n");
    });
}

// Optional time limit for test runs (env.RUN_SECONDS=90): the payload ends by itself.
if (int.TryParse(app.Configuration["RUN_SECONDS"], out int runSeconds) && runSeconds > 0)
    _ = Task.Delay(TimeSpan.FromSeconds(runSeconds)).ContinueWith(_ => app.Lifetime.StopApplication());

app.Run();

internal sealed record VersionInfo(string? Build, Guid Mvid, string Runtime);

internal sealed record ServerInfo(
    string Runtime, string Os, string Rid, string CodeGen, int Processors, long UptimeSeconds, long Requests,
    long GcHeapMiB, long GcCommittedMiB, long GcLimitMiB, int Gen0, int Gen2, long WorkingSetMiB);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(VersionInfo))]
[JsonSerializable(typeof(ServerInfo))]
internal sealed partial class WebJson : JsonSerializerContext;

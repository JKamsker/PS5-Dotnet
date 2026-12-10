using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using static Harness;

namespace ConformanceWeb;

public sealed record JsonMessage(string Message);

// Source-generated JSON metadata: NativeAOT has no reflection-based serializer (without it every endpoint returns 500).
[JsonSerializable(typeof(JsonMessage))]
internal sealed partial class PerfJson : JsonSerializerContext;

/// <summary>
/// Startup numbers and a loopback HTTP benchmark: client and server share the process (and its 5 cores on the
/// console), so the numbers are a floor for what a LAN client would see, not a Kestrel maximum.
/// </summary>
static class PerfChecks
{
    const int Concurrency = 32;
    const string PlainText = "Hello, World!";
    static Task<PerfServer>? s_server;

    public static void Run()
    {
        Group("perf");
        int seconds = BenchSeconds();
        Check("process start -> perf group", () => ProcessUptime(), 10);
        Check("JIT statistics", () =>
            $"{System.Runtime.JitInfo.GetCompiledMethodCount()} methods, {System.Runtime.JitInfo.GetCompiledILBytes() >> 10} KiB IL, JIT time {System.Runtime.JitInfo.GetCompilationTime().TotalMilliseconds:F0} ms", 10);
        Check("slim app start (Kestrel 127.0.0.1)", async () =>
        {
            s_server = PerfServer.StartAsync();
            var server = await s_server;
            return $"{server.StartMilliseconds} ms, {server.Url}";
        }, 90);
        Check($"GET /plaintext ({Concurrency} conns, {seconds} s)", () => Bench("/plaintext", PlainText, seconds), seconds + 90);
        Check($"GET /json ({Concurrency} conns, {seconds} s)", () => Bench("/json", "{\"message\":\"Hello, World!\"}", seconds), seconds + 90);
        Check("stop", async () =>
        {
            if (s_server is null)
                return "not started";
            var server = await s_server.WaitAsync(TimeSpan.FromSeconds(30));
            var sw = Stopwatch.StartNew();
            await server.DisposeAsync();
            return $"stopped in {sw.ElapsedMilliseconds} ms";
        }, 40);
    }

    static int BenchSeconds() =>
        int.TryParse(Environment.GetEnvironmentVariable("CONFORMANCE_BENCH_SECONDS"), out int s) && s > 0 ? Math.Min(s, 300) : 10;

    static object? ProcessUptime()
    {
        try
        {
            var start = Process.GetCurrentProcess().StartTime;
            return $"{(DateTime.Now - start).TotalSeconds:F2} s since process start ({start:HH:mm:ss.fff})";
        }
        catch (Exception e)
        {
            // The PS5 kernel may refuse the start-time query; report what is known instead of failing.
            string cpu;
            try { cpu = $"{Process.GetCurrentProcess().TotalProcessorTime.TotalSeconds:F1} s CPU"; }
            catch (Exception inner) { cpu = $"CPU time unavailable ({inner.GetType().Name})"; }
            return $"StartTime unavailable ({e.GetType().Name}: {e.Message}); {cpu}";
        }
    }

    static async Task<object?> Bench(string path, string expected, int seconds)
    {
        var server = await (s_server ?? throw new InvalidOperationException("server not started")).WaitAsync(TimeSpan.FromSeconds(30));
        string url = server.Url + path;
        using var client = HttpTools.Client(configure: h =>
        {
            h.MaxConnectionsPerServer = Concurrency;
            h.PooledConnectionLifetime = Timeout.InfiniteTimeSpan;
        });

        // Cold: the first request ever made to this endpoint (fresh connection; endpoint code not yet jitted).
        var sw = Stopwatch.StartNew();
        string body = await HttpTools.GetOk(client, url);
        double coldMs = sw.Elapsed.TotalMilliseconds;
        Verify.That(body == expected, $"body '{body}'");
        int expectedLength = System.Text.Encoding.UTF8.GetByteCount(expected);

        await RunLoad(client, url, expectedLength, TimeSpan.FromSeconds(Math.Clamp(seconds / 5.0, 1, 3)));
        var gcBefore = GcSnapshot.Take();
        var load = await RunLoad(client, url, expectedLength, TimeSpan.FromSeconds(seconds));
        var gc = GcSnapshot.Take().Since(gcBefore);

        double rps = load.Latencies.Length / load.Elapsed.TotalSeconds;
        string summary = $"{rps:F0} req/s p50 {P(load, 0.50):F2} p95 {P(load, 0.95):F2} p99 {P(load, 0.99):F2} max {P(load, 1):F1} ms, err {load.Errors}, cold {coldMs:F0} ms";
        Console.WriteLine($"       perf {path}: {summary}; {load.Latencies.Length} requests in {load.Elapsed.TotalSeconds:F1} s, "
            + $"{Concurrency} concurrent, gc +{gc.Gen0}/+{gc.Gen1}/+{gc.Gen2} pause {gc.Pause.TotalMilliseconds:F0} ms, allocated {gc.Allocated >> 20} MiB");
        if (load.Errors > 0)
            throw new InvalidDataException($"{load.Errors} errors (first: {load.FirstError}); {summary}");
        return summary;
    }

    static double P(LoadResult load, double percentile)
    {
        if (load.Latencies.Length == 0)
            return double.NaN;
        int index = (int)Math.Ceiling(percentile * load.Latencies.Length) - 1;
        return load.Latencies[Math.Clamp(index, 0, load.Latencies.Length - 1)];
    }

    sealed record LoadResult(double[] Latencies, long Errors, string? FirstError, TimeSpan Elapsed);

    static async Task<LoadResult> RunLoad(HttpClient client, string url, int expectedLength, TimeSpan duration)
    {
        long errors = 0;
        string? firstError = null;
        var perLoop = new List<double>[Concurrency];
        var clock = Stopwatch.StartNew();
        var loops = Enumerable.Range(0, Concurrency).Select(i => Task.Run(async () =>
        {
            var latencies = perLoop[i] = new List<double>(8192);
            while (clock.Elapsed < duration)
            {
                long t0 = Stopwatch.GetTimestamp();
                string? error = null;
                try
                {
                    using var response = await client.GetAsync(url);
                    byte[] bytes = await response.Content.ReadAsByteArrayAsync();
                    if (!response.IsSuccessStatusCode)
                        error = $"HTTP {(int)response.StatusCode}";
                    else if (bytes.Length != expectedLength)
                        error = $"body length {bytes.Length}";
                }
                catch (Exception e)
                {
                    error = $"{e.GetType().Name}: {e.Message}";
                }
                latencies.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                if (error is not null)
                {
                    Interlocked.Increment(ref errors);
                    Interlocked.CompareExchange(ref firstError, error, null);
                }
            }
        })).ToArray();
        await Task.WhenAll(loops);
        var elapsed = clock.Elapsed;
        var all = perLoop.SelectMany(l => l).ToArray();
        Array.Sort(all);
        return new LoadResult(all, errors, firstError, elapsed);
    }
}

/// <summary>Minimal Kestrel app for the benchmark (CreateSlimBuilder, HTTP/1.1 on 127.0.0.1, no logging).</summary>
sealed class PerfServer : IAsyncDisposable
{
    public required WebApplication App { get; init; }
    public required string Url { get; init; }
    public required long StartMilliseconds { get; init; }

    public static async Task<PerfServer> StartAsync()
    {
        var sw = Stopwatch.StartNew();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, PerfJson.Default));
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Listen(IPAddress.Loopback, 0, o => o.Protocols = HttpProtocols.Http1);
        });
        var app = builder.Build();
        app.MapGet("/plaintext", () => "Hello, World!");
        app.MapGet("/json", () => new JsonMessage("Hello, World!"));
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(80));
            await app.StartAsync(cts.Token);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
        string url = app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First();
        return new PerfServer { App = app, Url = url, StartMilliseconds = sw.ElapsedMilliseconds };
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await App.StopAsync(cts.Token);
        }
        finally
        {
            await App.DisposeAsync();
        }
    }
}

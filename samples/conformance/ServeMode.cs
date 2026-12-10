using System.Diagnostics;
using System.Net;
using System.Runtime;
using System.Runtime.InteropServices;
using ConformanceWeb;
using Microsoft.AspNetCore.Server.Kestrel.Core;

/// <summary>
/// CONFORMANCE_SERVE_SECONDS=N: serve /plaintext, /json and /info on 0.0.0.0:5000 (LAN, for a PC-side load test)
/// for N seconds, then stop. There is deliberately no shutdown endpoint.
/// </summary>
static class ServeMode
{
    const int Port = 5000;

    public static void RunIfRequested()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("CONFORMANCE_SERVE_SECONDS"), out int seconds) || seconds <= 0)
            return;
        try
        {
            ServeAsync(seconds).GetAwaiter().GetResult();
        }
        catch (Exception e)
        {
            Console.WriteLine($"serve: failed: {e.GetType().Name}: {e.Message}");
        }
    }

    static async Task ServeAsync(int seconds)
    {
        var started = Stopwatch.StartNew();
        long requests = 0;
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Listen(IPAddress.Any, Port, o => o.Protocols = HttpProtocols.Http1);
        });
        var app = builder.Build();
        app.Use((ctx, next) =>
        {
            Interlocked.Increment(ref requests);
            return next(ctx);
        });
        app.MapGet("/plaintext", () => "Hello, World!");
        app.MapGet("/json", () => new JsonMessage("Hello, World!"));
        app.MapGet("/info", () =>
        {
            var gc = GC.GetGCMemoryInfo();
            return TypedResults.Json(new
            {
                runtime = RuntimeInformation.FrameworkDescription,
                os = RuntimeInformation.OSDescription,
                rid = RuntimeInformation.RuntimeIdentifier,
                processors = Environment.ProcessorCount,
                serverGc = GCSettings.IsServerGC,
                serveUptimeSeconds = Math.Round(started.Elapsed.TotalSeconds, 1),
                processUptimeSeconds = ProcessUptimeSeconds(),
                requests = Interlocked.Read(ref requests),
                gcHeapMiB = gc.HeapSizeBytes >> 20,
                gcCommittedMiB = gc.TotalCommittedBytes >> 20,
                gcLimitMiB = gc.TotalAvailableMemoryBytes >> 20,
                gcPauseTotalMs = Math.Round(GC.GetTotalPauseDuration().TotalMilliseconds, 1),
                gen0 = GC.CollectionCount(0),
                gen1 = GC.CollectionCount(1),
                gen2 = GC.CollectionCount(2),
                threadPoolThreads = ThreadPool.ThreadCount,
            });
        });

        try
        {
            await app.StartAsync();
            Console.WriteLine($"serve: listening on 0.0.0.0:{Port} for {seconds} s,{Harness.SinceHostStart()}");
            await Task.Delay(TimeSpan.FromSeconds(seconds));
        }
        finally
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { await app.StopAsync(cts.Token); }
            catch (Exception e) { Console.WriteLine($"serve: stop failed: {e.GetType().Name}: {e.Message}"); }
            await app.DisposeAsync();
        }
        Console.WriteLine($"serve: handled {Interlocked.Read(ref requests)} requests ({Harness.Resources()})");
        Console.WriteLine("serve: done");
    }

    static double? ProcessUptimeSeconds()
    {
        try { return Math.Round((DateTime.Now - Process.GetCurrentProcess().StartTime).TotalSeconds, 1); }
        catch (Exception) { return null; } // The PS5 may refuse the start-time query; /info reports null then.
    }
}

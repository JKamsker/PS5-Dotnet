using ConformanceWeb;
using static Harness;

/// <summary>
/// ASP.NET Core feature checks (group aspnet), bounded GC/threading stress (stress) and loopback HTTP benchmarks (perf).
/// Loopback only: every server listens on 127.0.0.1 and every client talks to it.
/// </summary>
static class WebChecks
{
    // The app starts inside the first aspnet check, so CONFORMANCE_ONLY without aspnet starts nothing.
    static Task<WebTestApp>? s_app;
    const int StartTimeoutSeconds = 150;
    // Checks wait for a slow start only until this deadline, so a hung start costs ~150 s in total, not 30 s per check.
    static DateTime s_startDeadline;

    public static void Run(string workDir)
    {
        RunAspNet(workDir);
        StressChecks.Run(workDir);
        PerfChecks.Run();
    }

    static void RunAspNet(string workDir)
    {
        Group("aspnet");
        Check("start (http, h2c, https on 127.0.0.1)", async () =>
        {
            s_startDeadline = DateTime.UtcNow.AddSeconds(StartTimeoutSeconds + 5);
            s_app = WebTestApp.StartAsync(workDir, CancellationToken.None);
            var w = await s_app;
            return $"{w.StartMilliseconds} ms: {w.Http1} {w.H2c} {w.Https}";
        }, StartTimeoutSeconds);
        Check("minimal API: route + query binding", Web(AspNetChecks.MinimalRouteQuery), 90);
        Check("minimal API: JSON body + TypedResults", Web(AspNetChecks.MinimalJsonBody), 60);
        Check("minimal API: route group + endpoint filter", Web(AspNetChecks.RouteGroupFilter), 45);
        Check("exception handler -> ProblemDetails", Web(AspNetChecks.ProblemDetails), 45);
        Check("MVC model binding (route/query/JSON/form/multipart)", Web(AspNetChecks.MvcModelBinding), 90);
        Check("MVC DataAnnotations -> 400 ProblemDetails", Web(AspNetChecks.MvcValidation), 45);
        Check("MVC Razor view (layout, tag helpers, partial, view component)", Web(AspNetChecks.MvcView), 90);
        Check("Razor Pages (GET + antiforgery POST)", Web(AspNetChecks.RazorPage), 90);
        Check("Blazor static SSR page", Web(AspNetChecks.BlazorStaticSsr), 90);
        Check("Blazor SSR EditForm (antiforgery POST)", Web(AspNetChecks.BlazorSsrForm), 60);
        Check("Blazor InteractiveServer prerender", Web(AspNetChecks.BlazorPrerender), 60);
        Check("Blazor circuit: negotiate + blazorpack handshake", Web(RealtimeChecks.BlazorHandshake), 60);
        Check("Blazor circuit: StartCircuit", Web(RealtimeChecks.BlazorStartCircuit), 60);
        Check("Blazor circuit: UpdateRootComponents -> RenderBatch", Web(RealtimeChecks.BlazorRenderBatch), 60);
        Check("SignalR invoke (WebSockets forced)", Web(RealtimeChecks.SignalRInvoke), 90);
        Check("SignalR server-to-client stream", Web(RealtimeChecks.SignalRStream), 60);
        Check("SignalR client-to-server stream + callback", Web(RealtimeChecks.SignalRUpstreamAndCallback), 60);
        Check("WebSocket echo (UseWebSockets)", Web(RealtimeChecks.WebSocketEcho), 45);
        Check("WebSocket permessage-deflate", Web(RealtimeChecks.WebSocketDeflate), 45);
        Check("Server-Sent Events", Web(RealtimeChecks.ServerSentEvents), 45);
        Check("static files (ETag, 304, Range)", Web(AspNetChecks.StaticFiles), 45);
        Check("static assets (wwwroot, blazor.web.js)", Web(AspNetChecks.StaticAssets), 45);
        Check("response compression gzip", Web(AspNetChecks.Gzip), 45);
        Check("response compression brotli", Web(AspNetChecks.Brotli), 45);
        Check("output caching", Web(AspNetChecks.OutputCache), 45);
        Check("rate limiting (fixed window -> 429)", Web(AspNetChecks.RateLimiting), 45);
        Check("cookie authentication + authorization", Web(AspNetChecks.CookieAuth), 60);
        Check("data protection round-trip", Web(AspNetChecks.DataProtection), 45);
        Check("health checks", Web(AspNetChecks.HealthChecks), 45);
        Check("hosted BackgroundService", Web(AspNetChecks.HostedService), 30);
        Check("large bodies (8 MiB chunked up / down)", Web(AspNetChecks.LargeBodies), 90);
        Check("HTTPS (self-signed, validation callback)", Web(AspNetChecks.Https11), 60);
        Check("HTTP/2 over TLS (ALPN) + multiplexing", Web(AspNetChecks.Http2Tls), 60);
        Check("HTTP/2 cleartext (h2c prior knowledge)", Web(AspNetChecks.H2c), 45);
        Check("QUIC support (HTTP/3 prerequisite)", AspNetChecks.Quic, 30);
        Check("server log (unexpected warnings/errors)", Web(w => Task.FromResult(AspNetChecks.ServerLog(w))), 10);
        Check("stop", () => StopAsync(), 60);
    }

    /// <summary>Runs a check against the started app; on failure, the server's new warnings/errors become the inner exceptions.</summary>
    static Func<Task<object?>> Web(Func<WebTestApp, Task<object?>> body) => async () =>
    {
        var app = await WaitForApp();
        int mark = app.Logs.Count;
        try
        {
            return await body(app);
        }
        catch (Exception e)
        {
            var server = app.Logs.Since(mark);
            if (server.Length == 0)
                throw;
            Exception chain = e;
            foreach (var entry in server.Take(3).Reverse())
                chain = new ServerLogException(entry, chain);
            throw new WebCheckException($"{e.GetType().Name}: {e.Message}", chain);
        }
    };

    static Task<WebTestApp> WaitForApp()
    {
        if (s_app is null)
            throw new InvalidOperationException("app not started");
        var remaining = s_startDeadline - DateTime.UtcNow;
        return remaining > TimeSpan.Zero ? s_app.WaitAsync(remaining)
            : s_app.IsCompleted ? s_app : throw new TimeoutException("app start did not finish (see the start check)");
    }

    static async Task<object?> StopAsync()
    {
        if (s_app is null)
            return "not started";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // A start that is still running (timed-out start check) is awaited, then stopped.
        var app = await s_app.WaitAsync(TimeSpan.FromSeconds(30));
        await app.DisposeAsync();
        return $"stopped in {sw.ElapsedMilliseconds} ms";
    }
}

sealed class WebCheckException(string message, Exception inner) : Exception(message, inner);

/// <summary>A server-side log entry recorded while a failing check ran.</summary>
sealed class ServerLogException(string entry, Exception inner) : Exception(entry, inner);

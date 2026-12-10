using System.Diagnostics;

// Which part of host shutdown hangs under NativeAOT? Each step runs with a time limit.
var total = Stopwatch.StartNew();
void Say(string s) => Console.WriteLine($"[{total.ElapsedMilliseconds,6} ms] {s}");

async Task<bool> Step(string name, Func<Task> body, int limitMs = 8000)
{
    var sw = Stopwatch.StartNew();
    var t = Task.Run(body);
    var done = await Task.WhenAny(t, Task.Delay(limitMs));
    Say(done == t ? $"{name}: {(t.IsFaulted ? "FAILED " + t.Exception!.InnerException!.Message : "ok")} ({sw.ElapsedMilliseconds} ms)" : $"{name}: HUNG ({limitMs} ms)");
    return done == t;
}

string what = args.Length > 0 ? args[0] : Environment.GetEnvironmentVariable("PROBE") ?? "all";
Say($"probe {what}");

if (what is "all" or "nolifetime")
{
    var b = Host.CreateApplicationBuilder();
    b.Services.AddSingleton<IHostLifetime, NoopLifetime>();
    using var h = b.Build();
    await Step("generic host, no-op lifetime: start", () => h.StartAsync());
    await Step("generic host, no-op lifetime: stop", () => h.StopAsync());
}

if (what is "all" or "console")
{
    var b = Host.CreateApplicationBuilder();
    using var h = b.Build();
    await Step("generic host, ConsoleLifetime: start", () => h.StartAsync());
    await Step("generic host, ConsoleLifetime: stop", () => h.StopAsync());
}

if (what is "all" or "kestrel")
{
    var b = WebApplication.CreateSlimBuilder();
    b.Services.AddSingleton<IHostLifetime, NoopLifetime>();
    b.WebHost.UseUrls("http://127.0.0.1:5001");
    var app = b.Build();
    app.MapGet("/", () => "x");
    await Step("kestrel, no-op lifetime: start", () => app.StartAsync());
    await Step("kestrel, no-op lifetime: stop", () => app.StopAsync());
}

if (what is "all" or "kestrel-console")
{
    var b = WebApplication.CreateSlimBuilder();
    b.WebHost.UseUrls("http://127.0.0.1:5002");
    var app = b.Build();
    app.MapGet("/", () => "x");
    await Step("kestrel, ConsoleLifetime: start", () => app.StartAsync());
    await Step("kestrel, ConsoleLifetime: stop", () => app.StopAsync());
}

Say("done");
return 0;

sealed class NoopLifetime : IHostLifetime
{
    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

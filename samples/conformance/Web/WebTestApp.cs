using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Threading.RateLimiting;
using ConformanceWeb.Web.Components;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.FileProviders;

namespace ConformanceWeb;

/// <summary>
/// One in-process Kestrel app with every feature the aspnet group checks. Listens on 127.0.0.1 only, dynamic ports:
/// HTTP/1.1, HTTP/2 cleartext (prior knowledge) and HTTPS (HTTP/1.1 + HTTP/2 via ALPN).
/// </summary>
sealed class WebTestApp : IAsyncDisposable
{
    public required WebApplication App { get; init; }
    public required string Http1 { get; init; }
    public required string H2c { get; init; }
    public required string Https { get; init; }
    public required X509Certificate2 Cert { get; init; }
    public required CaptureLoggerProvider Logs { get; init; }
    public required HttpClient Client { get; init; }
    public required string StaticAssetsMode { get; init; }
    public required long StartMilliseconds { get; init; }

    public static async Task<WebTestApp> StartAsync(string workDir, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var cert = TestCert.Create();
        var logs = new CaptureLoggerProvider();
        string staticDir = Path.Combine(workDir, "aspnet-static");
        Directory.CreateDirectory(staticDir);
        File.WriteAllText(Path.Combine(staticDir, "hello.txt"), Payload.Text[..2048]);

        var app = Build(cert, logs, staticDir, out string staticAssetsMode);
        try
        {
            await app.StartAsync(cancellationToken);
            // Order of the addresses = order of the Listen calls in Build.
            var addresses = app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.ToArray();
            var http = addresses.Where(a => a.StartsWith("http://", StringComparison.Ordinal)).ToArray();
            var https = addresses.Where(a => a.StartsWith("https://", StringComparison.Ordinal)).ToArray();
            Verify.That(http.Length == 2 && https.Length == 1, $"unexpected server addresses: {string.Join(" ", addresses)}");
            return new WebTestApp
            {
                App = app,
                Http1 = http[0],
                H2c = http[1],
                Https = https[0],
                Cert = cert,
                Logs = logs,
                Client = HttpTools.Client(cert),
                StaticAssetsMode = staticAssetsMode,
                StartMilliseconds = sw.ElapsedMilliseconds,
            };
        }
        catch
        {
            await app.DisposeAsync();
            cert.Dispose();
            throw;
        }
    }

    static WebApplication Build(X509Certificate2 cert, CaptureLoggerProvider logs, string staticDir, out string staticAssetsMode)
    {
        var assembly = typeof(WebTestApp).Assembly;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            // The web app lives inside the conformance exe: views, pages and components are compiled into it.
            ApplicationName = assembly.GetName().Name,
            Args = [],
        });
        // dotnet run / build output: maps wwwroot and framework assets (blazor.web.js) through the runtime manifest.
        // Publish output (what the console runs) has no runtime manifest; then this is a no-op.
        builder.WebHost.UseStaticWebAssets();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = 64 << 20;
            kestrel.Listen(IPAddress.Loopback, 0, o => o.Protocols = HttpProtocols.Http1);
            kestrel.Listen(IPAddress.Loopback, 0, o => o.Protocols = HttpProtocols.Http2);
            kestrel.Listen(IPAddress.Loopback, 0, o =>
            {
                o.Protocols = HttpProtocols.Http1AndHttp2;
                o.UseHttps(cert);
            });
        });

        AddServices(builder.Services, assembly);

        var app = builder.Build();
        app.UseExceptionHandler();
        app.UseResponseCompression();
        app.UseWebSockets();
        app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(staticDir), RequestPath = "/files" });
        bool hasEndpointsManifest = File.Exists(Path.Combine(AppContext.BaseDirectory, $"{assembly.GetName().Name}.staticwebassets.endpoints.json"));
        if (!hasEndpointsManifest)
            app.UseStaticFiles();
        app.UseRouting();
        app.UseRateLimiter();
        app.UseOutputCache();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseAntiforgery();

        if (hasEndpointsManifest)
            app.MapStaticAssets();
        staticAssetsMode = hasEndpointsManifest ? "MapStaticAssets" : "UseStaticFiles(wwwroot)";

        WebEndpoints.Map(app);
        app.MapControllers();
        app.MapRazorPages();
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
        app.MapHub<TestHub>("/hubs/test");
        app.MapHealthChecks("/healthz");
        return app;
    }

    static void AddServices(IServiceCollection services, System.Reflection.Assembly assembly)
    {
        services.AddControllersWithViews()
            .ConfigureApplicationPartManager(manager =>
            {
                // Normally discovered from ApplicationName; added explicitly in case the host names the entry assembly differently.
                foreach (var part in ApplicationPartFactory.GetApplicationPartFactory(assembly).GetApplicationParts(assembly))
                {
                    if (!manager.ApplicationParts.Any(p => p.GetType() == part.GetType() && p.Name == part.Name))
                        manager.ApplicationParts.Add(part);
                }
            })
            .AddRazorOptions(o =>
            {
                o.ViewLocationFormats.Insert(0, "/Web/Views/{1}/{0}.cshtml");
                o.ViewLocationFormats.Insert(1, "/Web/Views/Shared/{0}.cshtml");
            });
        services.AddRazorPages(o => o.RootDirectory = "/Web/Pages");
        services.AddRazorComponents().AddInteractiveServerComponents();
        services.AddSignalR();
        services.AddResponseCompression(o =>
        {
            o.EnableForHttps = true;
            o.Providers.Add<BrotliCompressionProvider>();
            o.Providers.Add<GzipCompressionProvider>();
        });
        services.AddOutputCache();
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddFixedWindowLimiter("fixed", w =>
            {
                w.PermitLimit = 3;
                w.Window = TimeSpan.FromSeconds(60);
                w.QueueLimit = 0;
                w.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
            });
        });
        services.AddProblemDetails();
        services.AddHealthChecks().AddCheck("self", () => Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy("ok"));
        services.AddAuthentication(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(o =>
            {
                o.Events.OnRedirectToLogin = ctx =>
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                };
            });
        services.AddAuthorization();
        services.AddSingleton<BackgroundProbe>();
        services.AddHostedService<ProbeBackgroundService>();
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
            Client.Dispose();
            Cert.Dispose();
        }
    }
}

/// <summary>Set by <see cref="ProbeBackgroundService"/> to show that hosted services run.</summary>
sealed class BackgroundProbe
{
    public TaskCompletionSource<DateTime> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Ticks;
}

sealed class ProbeBackgroundService(BackgroundProbe probe) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        probe.Started.TrySetResult(DateTime.UtcNow);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                Interlocked.Increment(ref probe.Ticks);
        }
        catch (OperationCanceledException) { }
    }
}

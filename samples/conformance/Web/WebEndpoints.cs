using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;

namespace ConformanceWeb;

public sealed record Greeting(string Name, int Times, string Text);
public sealed record OrderRequest(string Item, int Quantity);
public sealed record OrderReceipt(int Id, string Item, int Quantity, decimal Total);
public sealed record UploadResult(long Length, string Sha256);

/// <summary>Minimal-API endpoints of the aspnet test app.</summary>
static class WebEndpoints
{
    static int s_orderId;

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api");
        api.MapGet("/hello/{name}", (string name, int? times) =>
            TypedResults.Ok(new Greeting(name, times ?? 1, string.Join(" ", Enumerable.Repeat($"hi {name}", times ?? 1)))));
        api.MapPost("/orders", CreateOrder);
        api.MapGet("/throw", string () => throw new InvalidOperationException("boom from /api/throw"));
        api.MapGet("/sse", (CancellationToken ct) => TypedResults.ServerSentEvents(Ticks(3, ct), eventType: "tick"));

        // Route group with an endpoint filter: adds a header, short-circuits ?deny=1 with 403.
        var filtered = api.MapGroup("/filtered").AddEndpointFilter(async (ctx, next) =>
        {
            if (ctx.HttpContext.Request.Query.ContainsKey("deny"))
                return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
            ctx.HttpContext.Response.Headers["X-Filter"] = "hit";
            return await next(ctx);
        });
        filtered.MapGet("/value/{id:int}", (int id) => TypedResults.Ok(new { id, doubled = id * 2 }));

        app.MapGet("/compress", () => TypedResults.Text(Payload.Text, "text/plain"));
        app.MapGet("/cached", () => TypedResults.Text(Guid.NewGuid().ToString("N"))).CacheOutput(p => p.Expire(TimeSpan.FromSeconds(60)));
        app.MapGet("/limited", () => TypedResults.Text("ok")).RequireRateLimiting("fixed");
        app.MapGet("/proto", Protocol);
        app.MapPost("/upload", Upload);
        app.MapGet("/download", Download);

        app.MapPost("/auth/login", async (HttpContext ctx, string user) =>
        {
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, user)], CookieAuthenticationDefaults.AuthenticationScheme);
            await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
            return TypedResults.Ok("signed in");
        });
        app.MapGet("/auth/me", (ClaimsPrincipal user) => TypedResults.Text(user.Identity?.Name ?? "?")).RequireAuthorization();

        app.Map("/ws/echo", WebSocketEcho);
    }

    static Results<Created<OrderReceipt>, ValidationProblem> CreateOrder(OrderRequest order)
    {
        if (order.Quantity <= 0 || string.IsNullOrWhiteSpace(order.Item))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                [nameof(OrderRequest.Quantity)] = ["Quantity must be positive."],
            });
        }
        int id = Interlocked.Increment(ref s_orderId);
        return TypedResults.Created($"/api/orders/{id}", new OrderReceipt(id, order.Item, order.Quantity, order.Quantity * 2.5m));
    }

    static async IAsyncEnumerable<string> Ticks(int count, [EnumeratorCancellation] CancellationToken ct)
    {
        for (int i = 1; i <= count; i++)
        {
            yield return $"tick {i}";
            await Task.Delay(20, ct);
        }
    }

    static string Protocol(HttpContext ctx)
    {
        var tls = ctx.Features.Get<ITlsHandshakeFeature>();
        var alpn = ctx.Features.Get<ITlsApplicationProtocolFeature>();
        string alpnText = alpn is null ? "-" : System.Text.Encoding.ASCII.GetString(alpn.ApplicationProtocol.Span);
        return $"{ctx.Request.Protocol} https={ctx.Request.IsHttps} tls={tls?.Protocol.ToString() ?? "-"} alpn={alpnText} cipher={tls?.NegotiatedCipherSuite?.ToString() ?? "-"} conn={ctx.Connection.Id}";
    }

    static async Task<UploadResult> Upload(HttpRequest request)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long total = 0;
        int n;
        while ((n = await request.Body.ReadAsync(buffer)) > 0)
        {
            hash.AppendData(buffer, 0, n);
            total += n;
        }
        return new UploadResult(total, Convert.ToHexString(hash.GetHashAndReset()));
    }

    static async Task Download(HttpContext ctx, int mb)
    {
        long length = (long)Math.Clamp(mb, 1, 32) << 20;
        ctx.Response.ContentType = "application/octet-stream";
        ctx.Response.ContentLength = length;
        var buffer = new byte[64 * 1024];
        for (long offset = 0; offset < length; offset += buffer.Length)
        {
            int count = (int)Math.Min(buffer.Length, length - offset);
            Payload.FillPattern(buffer.AsSpan(0, count), offset);
            await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, count), ctx.RequestAborted);
        }
    }

    /// <summary>Echoes every message with its type; ?deflate enables permessage-deflate if the client offers it.</summary>
    static async Task WebSocketEcho(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        bool deflate = ctx.Request.Query.ContainsKey("deflate");
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext { DangerousEnableCompression = deflate });
        var buffer = new byte[64 * 1024];
        var message = new MemoryStream();
        while (ws.State == WebSocketState.Open)
        {
            message.SetLength(0);
            ValueWebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(buffer.AsMemory(), ctx.RequestAborted);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", ctx.RequestAborted);
                    return;
                }
                message.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);
            await ws.SendAsync(message.ToArray(), result.MessageType, true, ctx.RequestAborted);
        }
    }
}

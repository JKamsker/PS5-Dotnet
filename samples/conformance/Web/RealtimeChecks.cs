using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;

namespace ConformanceWeb;

/// <summary>Checks over long-lived connections: SignalR, raw WebSockets, Server-Sent Events, the Blazor circuit.</summary>
static class RealtimeChecks
{
    static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(60);

    static HubConnection Hub(WebTestApp w) => new HubConnectionBuilder()
        .WithUrl($"{w.Http1}/hubs/test", HttpTransportType.WebSockets, o =>
        {
            o.HttpMessageHandlerFactory = handler =>
            {
                if (handler is HttpClientHandler h)
                    h.UseProxy = false;
                return handler;
            };
            o.WebSocketConfiguration = ws => ws.Proxy = null;
        })
        .Build();

    public static async Task<object?> SignalRInvoke(WebTestApp w)
    {
        await using var connection = Hub(w);
        using var cts = new CancellationTokenSource(StepTimeout);
        await connection.StartAsync(cts.Token);
        string transport = await connection.InvokeAsync<string>("Transport", cts.Token);
        string echo = await connection.InvokeAsync<string>("Echo", "ps5 ✓", cts.Token);
        int sum = await connection.InvokeAsync<int>("Add", 40, 2, cts.Token);
        Verify.That(transport == "WebSockets", $"transport {transport}");
        Verify.That(echo == "ps5 ✓" && sum == 42, $"echo '{echo}' sum {sum}");
        return $"transport={transport} echo ok, Add=42, connection {connection.ConnectionId}";
    }

    public static async Task<object?> SignalRStream(WebTestApp w)
    {
        await using var connection = Hub(w);
        using var cts = new CancellationTokenSource(StepTimeout);
        await connection.StartAsync(cts.Token);
        var items = new List<int>();
        await foreach (int i in connection.StreamAsync<int>("Counter", 20, 5, cts.Token))
            items.Add(i);
        Verify.That(items.SequenceEqual(Enumerable.Range(0, 20)), $"stream {string.Join(",", items)}");
        return "IAsyncEnumerable<int> 0..19 streamed to client";
    }

    public static async Task<object?> SignalRUpstreamAndCallback(WebTestApp w)
    {
        await using var connection = Hub(w);
        using var cts = new CancellationTokenSource(StepTimeout);
        var notified = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<string>("notify", text => notified.TrySetResult(text));
        await connection.StartAsync(cts.Token);

        long sum = await connection.InvokeAsync<long>("Sum", Values(100), cts.Token);
        Verify.That(sum == 5050, $"upstream sum {sum}");
        await connection.InvokeAsync("Notify", "ping", cts.Token);
        string text = await notified.Task.WaitAsync(cts.Token);
        Verify.That(text == "PING", $"callback '{text}'");
        return "client->server stream Sum(1..100)=5050, server->client callback 'PING'";

        static async IAsyncEnumerable<int> Values(int count)
        {
            for (int i = 1; i <= count; i++)
            {
                yield return i;
                if (i % 25 == 0)
                    await Task.Yield();
            }
        }
    }

    public static async Task<object?> WebSocketEcho(WebTestApp w)
    {
        using var ws = new ClientWebSocket();
        ws.Options.Proxy = null;
        using var cts = new CancellationTokenSource(StepTimeout);
        await ws.ConnectAsync(new Uri($"{WsBase(w)}/ws/echo"), cts.Token);

        await ws.SendAsync(Encoding.UTF8.GetBytes("hello ps5"), WebSocketMessageType.Text, true, cts.Token);
        var (type, text) = await ReceiveMessage(ws, cts.Token);
        Verify.That(type == WebSocketMessageType.Text && Encoding.UTF8.GetString(text) == "hello ps5", "text echo");

        var binary = new byte[256 * 1024];
        Payload.FillPattern(binary, 0);
        await ws.SendAsync(binary, WebSocketMessageType.Binary, true, cts.Token);
        var (binType, echoed) = await ReceiveMessage(ws, cts.Token);
        Verify.That(binType == WebSocketMessageType.Binary && echoed.AsSpan().SequenceEqual(binary), "binary echo differs");

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", cts.Token);
        return $"text + 256 KiB binary echoed, close {ws.CloseStatus}";
    }

    public static async Task<object?> WebSocketDeflate(WebTestApp w)
    {
        using var ws = new ClientWebSocket();
        ws.Options.Proxy = null;
        ws.Options.DangerousDeflateOptions = new WebSocketDeflateOptions();
        ws.Options.CollectHttpResponseDetails = true;
        using var cts = new CancellationTokenSource(StepTimeout);
        await ws.ConnectAsync(new Uri($"{WsBase(w)}/ws/echo?deflate=1"), cts.Token);
        string extensions = ws.HttpResponseHeaders?.TryGetValue("Sec-WebSocket-Extensions", out var v) == true ? string.Join(",", v) : "";
        Verify.Contains(extensions, "permessage-deflate", "Sec-WebSocket-Extensions");

        byte[] text = Encoding.UTF8.GetBytes(Payload.Text[..65536]);
        await ws.SendAsync(text, WebSocketMessageType.Text, true, cts.Token);
        var (_, echoed) = await ReceiveMessage(ws, cts.Token);
        Verify.That(echoed.AsSpan().SequenceEqual(text), "deflated echo differs");
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", cts.Token);
        return $"negotiated '{extensions}', 64 KiB text echoed";
    }

    public static async Task<object?> ServerSentEvents(WebTestApp w)
    {
        using var cts = new CancellationTokenSource(StepTimeout);
        using var response = await w.Client.GetAsync($"{w.Http1}/api/sse", HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Verify.That(response.StatusCode == HttpStatusCode.OK, $"status {(int)response.StatusCode}");
        Verify.That(response.Content.Headers.ContentType?.MediaType == "text/event-stream", $"content type {response.Content.Headers.ContentType}");
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cts.Token));
        var data = new List<string>();
        int events = 0;
        while (await reader.ReadLineAsync(cts.Token) is { } line)
        {
            if (line == "event: tick")
                events++;
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
                data.Add(line[6..]);
        }
        Verify.That(events == 3 && data.SequenceEqual(["tick 1", "tick 2", "tick 3"]), $"events {events}, data {string.Join("|", data)}");
        return "3 'tick' events streamed (TypedResults.ServerSentEvents)";
    }

    public static async Task<object?> BlazorHandshake(WebTestApp w)
    {
        using var cts = new CancellationTokenSource(StepTimeout);
        await using var circuit = await BlazorCircuitClient.ConnectAsync(w.Http1, w.Client, cts.Token);
        return $"negotiate transports [{circuit.Transports}], WebSocket, blazorpack handshake -> {{}}";
    }

    public static async Task<object?> BlazorStartCircuit(WebTestApp w)
    {
        using var cts = new CancellationTokenSource(StepTimeout);
        await using var circuit = await BlazorCircuitClient.ConnectAsync(w.Http1, w.Client, cts.Token);
        string circuitId = await StartCircuit(w, circuit, cts.Token);
        return $"StartCircuit -> circuit id ({circuitId.Length} chars)";
    }

    public static async Task<object?> BlazorRenderBatch(WebTestApp w)
    {
        using var cts = new CancellationTokenSource(StepTimeout);
        string html = await HttpTools.GetOk(w.Client, $"{w.Http1}/blazor/interactive");
        string marker = BlazorCircuitClient.FindServerMarker(html);
        string state = BlazorCircuitClient.FindApplicationState(html);

        await using var circuit = await BlazorCircuitClient.ConnectAsync(w.Http1, w.Client, cts.Token);
        await StartCircuit(w, circuit, cts.Token);
        // What blazor.web.js sends for a prerendered InteractiveServer component (WebRootComponentManager).
        string operations = $"{{\"batchId\":1,\"operations\":[{{\"type\":\"add\",\"ssrComponentId\":1,\"marker\":{marker}}}]}}";
        await circuit.SendAsync("UpdateRootComponents", [operations, state], cts.Token);

        var args = await circuit.WaitForInvocationAsync("JS.RenderBatch", cts.Token);
        long batchId = Convert.ToInt64(args[0]);
        byte[] batch = args[1] as byte[] ?? throw new InvalidDataException($"render batch payload is {args[1]?.GetType().Name ?? "null"}");
        Verify.That(batch.AsSpan().IndexOf("ps5-counter"u8) >= 0, "render batch does not contain the component's markup");
        await circuit.SendAsync("OnRenderCompleted", [batchId, null], cts.Token);
        return $"UpdateRootComponents -> JS.RenderBatch #{batchId} ({batch.Length} bytes); server calls: {string.Join(",", circuit.Received.Distinct())}";
    }

    static async Task<string> StartCircuit(WebTestApp w, BlazorCircuitClient circuit, CancellationToken ct)
    {
        string baseUri = $"{w.Http1}/";
        var result = await circuit.InvokeAsync("StartCircuit", [baseUri, $"{baseUri}blazor/interactive", "[]", ""], ct);
        return result as string is { Length: > 0 } id ? id : throw new InvalidDataException($"StartCircuit returned {result ?? "null"}; server calls: {string.Join(",", circuit.Received)}");
    }

    static string WsBase(WebTestApp w) => w.Http1.Replace("http://", "ws://", StringComparison.Ordinal);

    static async Task<(WebSocketMessageType Type, byte[] Data)> ReceiveMessage(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        var message = new MemoryStream();
        ValueWebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(buffer.AsMemory(), ct);
            if (result.MessageType == WebSocketMessageType.Close)
                throw new InvalidDataException($"closed by server: {ws.CloseStatus} {ws.CloseStatusDescription}");
            message.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);
        return (result.MessageType, message.ToArray());
    }
}

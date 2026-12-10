using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ConformanceWeb;

/// <summary>
/// Speaks Blazor Server's circuit transport by hand, the way blazor.web.js does: SignalR negotiate, WebSocket,
/// JSON handshake for the "blazorpack" (MessagePack) hub protocol, then binary hub messages.
/// </summary>
sealed partial class BlazorCircuitClient : IAsyncDisposable
{
    const byte RecordSeparator = 0x1e;
    const int Invocation = 1, Completion = 3, Ping = 6, Close = 7;

    readonly ClientWebSocket _ws;
    readonly byte[] _receive = new byte[64 * 1024];
    byte[] _pending = new byte[64 * 1024];
    int _pendingCount;
    int _nextInvocationId;

    /// <summary>Targets of server-to-client invocations seen so far, in order.</summary>
    public List<string> Received { get; } = new();

    public string Transports { get; private set; } = "";

    BlazorCircuitClient(ClientWebSocket ws) => _ws = ws;

    public static async Task<BlazorCircuitClient> ConnectAsync(string baseUrl, HttpClient http, CancellationToken ct)
    {
        using var negotiate = await http.PostAsync($"{baseUrl}/_blazor/negotiate?negotiateVersion=1", content: null, ct);
        string json = await HttpTools.Expect(negotiate, System.Net.HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(json);
        string token = doc.RootElement.GetProperty("connectionToken").GetString() ?? throw new InvalidDataException("no connectionToken");
        string transports = string.Join(",", doc.RootElement.GetProperty("availableTransports").EnumerateArray()
            .Select(t => t.GetProperty("transport").GetString()));

        var ws = new ClientWebSocket();
        ws.Options.Proxy = null;
        var client = new BlazorCircuitClient(ws) { Transports = transports };
        try
        {
            string wsUrl = baseUrl.Replace("http://", "ws://", StringComparison.Ordinal) + $"/_blazor?id={Uri.EscapeDataString(token)}";
            await ws.ConnectAsync(new Uri(wsUrl), ct);
            await ws.SendAsync(Encoding.UTF8.GetBytes("{\"protocol\":\"blazorpack\",\"version\":1}\u001e"), WebSocketMessageType.Text, true, ct);
            string response = await client.ReadHandshakeAsync(ct);
            if (response != "{}")
                throw new InvalidDataException($"handshake response: {response}");
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    async Task<string> ReadHandshakeAsync(CancellationToken ct)
    {
        while (true)
        {
            int end = Array.IndexOf(_pending, RecordSeparator, 0, _pendingCount);
            if (end >= 0)
            {
                string text = Encoding.UTF8.GetString(_pending, 0, end);
                Consume(end + 1);
                return text;
            }
            await ReceiveMoreAsync(ct);
        }
    }

    /// <summary>Calls a hub method and returns its result (Completion message); other messages are recorded.</summary>
    public async Task<object?> InvokeAsync(string target, object?[] args, CancellationToken ct)
    {
        string id = (++_nextInvocationId).ToString();
        await SendFrameAsync(MiniMsgPack.Frame(Invocation, MiniMsgPack.EmptyMap, id, target, args, Array.Empty<object?>()), ct);
        while (true)
        {
            var message = await ReadMessageAsync(ct);
            if ((long)message[0]! == Completion && (string?)message[2] == id)
            {
                long kind = (long)message[3]!;
                if (kind == 1)
                    throw new InvalidDataException($"{target} failed on the server: {message[4]}");
                return kind == 3 ? message[4] : null;
            }
        }
    }

    /// <summary>Fire-and-forget hub call (no invocation id), like connection.send() in JS.</summary>
    public Task SendAsync(string target, object?[] args, CancellationToken ct) =>
        SendFrameAsync(MiniMsgPack.Frame(Invocation, MiniMsgPack.EmptyMap, null, target, args, Array.Empty<object?>()), ct);

    /// <summary>Waits for a server-to-client invocation of <paramref name="target"/> and returns its arguments.</summary>
    public async Task<object?[]> WaitForInvocationAsync(string target, CancellationToken ct)
    {
        while (true)
        {
            var message = await ReadMessageAsync(ct);
            if ((long)message[0]! == Invocation && (string?)message[3] == target)
                return (object?[])message[4]!;
        }
    }

    async Task<object?[]> ReadMessageAsync(CancellationToken ct)
    {
        while (true)
        {
            if (MiniMsgPack.TryReadFrame(_pending.AsSpan(0, _pendingCount), out int header, out int length))
            {
                int pos = header;
                var message = MiniMsgPack.Read(_pending.AsSpan(0, header + length), ref pos) as object?[]
                    ?? throw new InvalidDataException("hub message is not an array");
                Consume(header + length);
                switch ((long)message[0]!)
                {
                    case Ping:
                        continue;
                    case Close:
                        throw new InvalidDataException($"server closed the circuit: {(message.Length > 1 ? message[1] : null) ?? "no error"}; seen: {string.Join(",", Received)}");
                    case Invocation:
                        Received.Add((string?)message[3] ?? "?");
                        break;
                }
                return message;
            }
            await ReceiveMoreAsync(ct);
        }
    }

    async Task ReceiveMoreAsync(CancellationToken ct)
    {
        var result = await _ws.ReceiveAsync(_receive.AsMemory(), ct);
        if (result.MessageType == WebSocketMessageType.Close)
            throw new InvalidDataException($"WebSocket closed by server: {_ws.CloseStatus} {_ws.CloseStatusDescription}; seen: {string.Join(",", Received)}");
        if (_pendingCount + result.Count > _pending.Length)
            Array.Resize(ref _pending, Math.Max(_pending.Length * 2, _pendingCount + result.Count));
        _receive.AsSpan(0, result.Count).CopyTo(_pending.AsSpan(_pendingCount));
        _pendingCount += result.Count;
    }

    void Consume(int count)
    {
        _pending.AsSpan(count, _pendingCount - count).CopyTo(_pending);
        _pendingCount -= count;
    }

    Task SendFrameAsync(byte[] frame, CancellationToken ct) => _ws.SendAsync(frame.AsMemory(), WebSocketMessageType.Binary, true, ct).AsTask();

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_ws.State == WebSocketState.Open)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", cts.Token);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException)
        {
            // Best-effort close of a test connection; the check result is already decided.
        }
        _ws.Dispose();
    }

    /// <summary>The first prerendered InteractiveServer component marker (&lt;!--Blazor:{...}--&gt;) in a page.</summary>
    public static string FindServerMarker(string html)
    {
        foreach (Match m in MarkerRegex().Matches(html))
        {
            if (m.Groups[1].Value.Contains("\"type\":\"server\"", StringComparison.Ordinal))
                return m.Groups[1].Value;
        }
        throw new InvalidDataException($"no server component marker in page: {HttpTools.Trim(html, 300)}");
    }

    /// <summary>Persisted component state the page carries (&lt;!--Blazor-Server-Component-State:...--&gt;), or "".</summary>
    public static string FindApplicationState(string html) => StateRegex().Match(html) is { Success: true } m ? m.Groups[1].Value : "";

    [GeneratedRegex(@"<!--Blazor:(\{.*?\})-->", RegexOptions.Singleline)]
    private static partial Regex MarkerRegex();

    [GeneratedRegex(@"<!--Blazor-Server-Component-State:([A-Za-z0-9+/=]+)-->")]
    private static partial Regex StateRegex();
}

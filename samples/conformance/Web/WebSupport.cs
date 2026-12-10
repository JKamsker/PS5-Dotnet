using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace ConformanceWeb;

/// <summary>Keeps the server's warnings and errors (plus data-protection info) so a failing check can show them.</summary>
sealed class CaptureLoggerProvider : ILoggerProvider
{
    const int MaxEntries = 2000;
    readonly List<string> _entries = new();

    public ILogger CreateLogger(string categoryName) => new CaptureLogger(this, categoryName);

    public void Dispose() { }

    public int Count { get { lock (_entries) return _entries.Count; } }

    public string[] Since(int index)
    {
        lock (_entries)
            return _entries.Skip(index).ToArray();
    }

    public string[] Matching(string text)
    {
        lock (_entries)
            return _entries.Where(e => e.Contains(text, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    void Add(string entry)
    {
        lock (_entries)
        {
            if (_entries.Count < MaxEntries)
                _entries.Add(entry);
        }
    }

    sealed class CaptureLogger(CaptureLoggerProvider owner, string category) : ILogger
    {
        readonly bool _verbose = category.StartsWith("Microsoft.AspNetCore.DataProtection", StringComparison.Ordinal);
        readonly string _shortCategory = category[(category.LastIndexOf('.') + 1)..];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= (_verbose ? LogLevel.Information : LogLevel.Warning);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;
            var root = exception?.GetBaseException();
            string error = root is null ? "" : $" | {root.GetType().Name}: {root.Message}";
            owner.Add($"{logLevel} {_shortCategory}: {formatter(state, exception)}{error}");
        }
    }
}

static class TestCert
{
    /// <summary>In-memory self-signed ECDSA P-256 server certificate for localhost / 127.0.0.1.</summary>
    public static X509Certificate2 Create()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
        // Round-trip through PFX so the private key is usable by every TLS backend (SChannel needs a persisted key).
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }
}

static class HttpTools
{
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(80);

    /// <summary>Loopback client: no proxy, no automatic decompression; TLS accepted only for <paramref name="trusted"/>.</summary>
    public static HttpClient Client(X509Certificate2? trusted = null, bool cookies = false, Action<SocketsHttpHandler>? configure = null)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = cookies,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(15),
        };
        if (cookies)
            handler.CookieContainer = new CookieContainer();
        if (trusted is not null)
        {
            byte[] expected = trusted.RawData;
            handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, _) =>
            {
                Interlocked.Increment(ref s_validations);
                return cert is not null && cert.GetRawCertData().AsSpan().SequenceEqual(expected);
            };
        }
        configure?.Invoke(handler);
        return new HttpClient(handler) { Timeout = RequestTimeout };
    }

    static int s_validations;

    /// <summary>How often a certificate validation callback ran (proves the callback path is used).</summary>
    public static int Validations => Volatile.Read(ref s_validations);

    public static async Task<string> Expect(HttpResponseMessage response, HttpStatusCode status)
    {
        string body = await response.Content.ReadAsStringAsync();
        if (response.StatusCode != status)
            throw new InvalidDataException($"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery}: expected {(int)status}, got {(int)response.StatusCode}: {Trim(body)}");
        return body;
    }

    public static async Task<string> GetOk(HttpClient client, string url) => await Expect(await client.GetAsync(url), HttpStatusCode.OK);

    public static string Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var v) || response.Content.Headers.TryGetValues(name, out v) ? string.Join(",", v) : "";

    public static string Trim(string s, int max = 200)
    {
        s = s.ReplaceLineEndings(" ");
        return s.Length > max ? s[..max] + "…" : s;
    }
}

static class Verify
{
    public static void That(bool condition, string message)
    {
        if (!condition)
            throw new InvalidDataException(message);
    }

    public static void Contains(string haystack, string needle, string what)
    {
        if (!haystack.Contains(needle, StringComparison.Ordinal))
            throw new InvalidDataException($"{what}: missing '{needle}' in: {HttpTools.Trim(haystack, 300)}");
    }
}

/// <summary>Deterministic payloads shared by server endpoints and client checks.</summary>
static class Payload
{
    public static readonly string Text = BuildText();

    static string BuildText()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 2000; i++)
            sb.Append("line ").Append(i).Append(": the quick brown fox jumps over the lazy PS5\n");
        return sb.ToString();
    }

    public static byte PatternByte(long i) => (byte)((i * 31 + 7) % 251);

    public static void FillPattern(Span<byte> buffer, long offset)
    {
        for (int i = 0; i < buffer.Length; i++)
            buffer[i] = PatternByte(offset + i);
    }
}

/// <summary>Request body without a known length, so HttpClient sends it chunked.</summary>
sealed class ChunkedContent(byte[] data, int chunkSize) : HttpContent
{
    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        for (int offset = 0; offset < data.Length; offset += chunkSize)
            await stream.WriteAsync(data.AsMemory(offset, Math.Min(chunkSize, data.Length - offset)));
    }

    protected override bool TryComputeLength(out long length)
    {
        length = -1;
        return false;
    }
}

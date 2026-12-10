using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Quic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;

namespace ConformanceWeb;

/// <summary>HTTP-level checks of the aspnet group (minimal APIs, MVC, Razor, Blazor SSR, middleware, TLS/HTTP2).</summary>
static partial class AspNetChecks
{
    static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    public static async Task<object?> MinimalRouteQuery(WebTestApp w)
    {
        string json = await HttpTools.GetOk(w.Client, $"{w.Http1}/api/hello/ps5?times=2");
        var g = JsonSerializer.Deserialize<Greeting>(json, Json)!;
        Verify.That(g is { Name: "ps5", Times: 2, Text: "hi ps5 hi ps5" }, $"unexpected body: {json}");
        return json;
    }

    public static async Task<object?> MinimalJsonBody(WebTestApp w)
    {
        using var created = await w.Client.PostAsJsonAsync($"{w.Http1}/api/orders", new OrderRequest("disc", 4));
        var receipt = JsonSerializer.Deserialize<OrderReceipt>(await HttpTools.Expect(created, HttpStatusCode.Created), Json)!;
        Verify.That(receipt is { Item: "disc", Quantity: 4, Total: 10.0m }, $"unexpected receipt: {receipt}");
        string location = created.Headers.Location?.ToString() ?? "";
        Verify.That(location == $"/api/orders/{receipt.Id}", $"Location: '{location}'");

        using var invalid = await w.Client.PostAsJsonAsync($"{w.Http1}/api/orders", new OrderRequest("disc", 0));
        string problem = await HttpTools.Expect(invalid, HttpStatusCode.BadRequest);
        Verify.That(invalid.Content.Headers.ContentType?.MediaType == "application/problem+json", $"content type {invalid.Content.Headers.ContentType}");
        Verify.Contains(problem, "Quantity", "validation problem");
        return $"201 Created {location} total={receipt.Total}; invalid -> 400 problem+json";
    }

    public static async Task<object?> RouteGroupFilter(WebTestApp w)
    {
        using var ok = await w.Client.GetAsync($"{w.Http1}/api/filtered/value/21");
        string body = await HttpTools.Expect(ok, HttpStatusCode.OK);
        Verify.That(HttpTools.Header(ok, "X-Filter") == "hit", "filter header missing");
        Verify.Contains(body, "\"doubled\":42", "filtered endpoint");
        using var denied = await w.Client.GetAsync($"{w.Http1}/api/filtered/value/21?deny=1");
        await HttpTools.Expect(denied, HttpStatusCode.Forbidden);
        return $"{body} X-Filter=hit; ?deny -> 403";
    }

    public static async Task<object?> ProblemDetails(WebTestApp w)
    {
        using var response = await w.Client.GetAsync($"{w.Http1}/api/throw");
        string body = await HttpTools.Expect(response, HttpStatusCode.InternalServerError);
        Verify.That(response.Content.Headers.ContentType?.MediaType == "application/problem+json", $"content type {response.Content.Headers.ContentType}");
        Verify.Contains(body, "\"status\":500", "problem details");
        return $"500 problem+json ({body.Length} bytes)";
    }

    public static async Task<object?> MvcModelBinding(WebTestApp w)
    {
        string get = await HttpTools.GetOk(w.Client, $"{w.Http1}/mvc/api/items/7?tag=blue");
        Verify.Contains(get, "\"id\":7,\"name\":\"blue\",\"source\":\"route+query\"", "route+query");

        using var created = await w.Client.PostAsJsonAsync($"{w.Http1}/mvc/api/items", new { name = "disc", quantity = 3 });
        string json = await HttpTools.Expect(created, HttpStatusCode.Created);
        Verify.Contains(json, "\"source\":\"json x3\"", "JSON body");
        Verify.That(created.Headers.Location?.AbsolutePath == "/mvc/api/items/42", $"Location {created.Headers.Location}");

        using var form = await w.Client.PostAsync($"{w.Http1}/mvc/api/form",
            new FormUrlEncodedContent([new("name", "ps5"), new("age", "5")]));
        Verify.Contains(await HttpTools.Expect(form, HttpStatusCode.OK), "\"name\":\"ps5\",\"age\":5", "urlencoded form");

        using var multipart = new MultipartFormDataContent
        {
            { new StringContent("console"), "name" },
            { new StringContent("6"), "age" },
            { new ByteArrayContent(new byte[1000]), "file", "a.bin" },
        };
        using var upload = await w.Client.PostAsync($"{w.Http1}/mvc/api/form", multipart);
        Verify.Contains(await HttpTools.Expect(upload, HttpStatusCode.OK), "\"fileName\":\"a.bin\",\"fileLength\":1000", "multipart form");
        return "route+query, JSON body (201 + Location), urlencoded form, multipart IFormFile";
    }

    public static async Task<object?> MvcValidation(WebTestApp w)
    {
        using var response = await w.Client.PostAsJsonAsync($"{w.Http1}/mvc/api/items", new { name = "x", quantity = 0 });
        string body = await HttpTools.Expect(response, HttpStatusCode.BadRequest);
        Verify.That(response.Content.Headers.ContentType?.MediaType == "application/problem+json", $"content type {response.Content.Headers.ContentType}");
        Verify.Contains(body, "\"errors\"", "ValidationProblemDetails");
        Verify.Contains(body, "Name", "Name error");
        Verify.Contains(body, "Quantity", "Quantity error");
        return $"400 problem+json with Name+Quantity errors ({body.Length} bytes)";
    }

    public static async Task<object?> MvcView(WebTestApp w)
    {
        string html = await HttpTools.GetOk(w.Client, $"{w.Http1}/mvc/view/console");
        Verify.Contains(html, "data-layout=\"ps5-layout\"", "layout");
        Verify.Contains(html, "<title>MVC view - ps5 layout</title>", "layout title from ViewData");
        Verify.Contains(html, "<h1 id=\"mvc-title\">Hello console</h1>", "model");
        Verify.Contains(html, "href=\"/mvc/view/linked\"", "anchor tag helper");
        Verify.Contains(html, "<strong class=\"shout\">QUIET!</strong>", "custom tag helper");
        Verify.That(Regex.Count(html, "class=\"partial-item\"") == 3, "expected 3 partials");
        Verify.Contains(html, "view component greets console", "view component");
        Verify.Contains(html, "footer section", "section");
        return $"layout, ViewData, anchor + custom tag helper, 3 partials, view component, section ({html.Length} bytes)";
    }

    public static async Task<object?> RazorPage(WebTestApp w)
    {
        using var client = HttpTools.Client(cookies: true);
        string html = await HttpTools.GetOk(client, $"{w.Http1}/razorpage/ps5");
        Verify.Contains(html, "Razor Page: hello ps5", "GET");
        string token = AntiforgeryToken(html);

        using var posted = await client.PostAsync($"{w.Http1}/razorpage",
            new FormUrlEncodedContent([new("Name", "console"), new("__RequestVerificationToken", token)]));
        Verify.Contains(await HttpTools.Expect(posted, HttpStatusCode.OK), "Razor Page: posted console", "POST");

        using var forged = await client.PostAsync($"{w.Http1}/razorpage", new FormUrlEncodedContent([new("Name", "evil")]));
        await HttpTools.Expect(forged, HttpStatusCode.BadRequest);
        return "GET route param, POST with antiforgery token -> 200, without -> 400";
    }

    public static async Task<object?> BlazorStaticSsr(WebTestApp w)
    {
        string html = await HttpTools.GetOk(w.Client, $"{w.Http1}/blazor/ssr?name=ps5");
        Verify.Contains(html, "Hello ps5 from static SSR", "[SupplyParameterFromQuery]");
        Verify.That(Regex.Count(html, "class=\"ssr-item\"") == 3, "expected 3 items");
        Verify.Contains(html, "<title>Blazor SSR</title>", "PageTitle/HeadOutlet");
        Verify.That(Regex.IsMatch(html, @"src=""_framework/blazor\.web(\.[a-z0-9]+)?\.js"""), "no blazor.web.js script tag (plain or fingerprinted)");
        Verify.That(!html.Contains("<!--Blazor:{", StringComparison.Ordinal), "static page must not have interactive markers");
        return $"query parameter, loop, PageTitle in head ({html.Length} bytes)";
    }

    public static async Task<object?> BlazorSsrForm(WebTestApp w)
    {
        using var client = HttpTools.Client(cookies: true);
        string html = await HttpTools.GetOk(client, $"{w.Http1}/blazor/form");
        string token = AntiforgeryToken(html);
        Verify.Contains(html, "name=\"_handler\" value=\"greet\"", "form handler field");

        using var posted = await client.PostAsync($"{w.Http1}/blazor/form", new FormUrlEncodedContent(
            [new("_handler", "greet"), new("__RequestVerificationToken", token), new("Input.Name", "console")]));
        Verify.Contains(await HttpTools.Expect(posted, HttpStatusCode.OK), "submitted console", "EditForm submit");

        using var forged = await client.PostAsync($"{w.Http1}/blazor/form",
            new FormUrlEncodedContent([new("_handler", "greet"), new("Input.Name", "evil")]));
        await HttpTools.Expect(forged, HttpStatusCode.BadRequest);
        return "EditForm + DataAnnotations: POST with token -> submitted, without -> 400";
    }

    public static async Task<object?> BlazorPrerender(WebTestApp w)
    {
        string html = await HttpTools.GetOk(w.Client, $"{w.Http1}/blazor/interactive");
        string marker = BlazorCircuitClient.FindServerMarker(html);
        Verify.Contains(html, "ps5-counter", "prerendered component");
        Verify.Contains(html, "Count: 5", "prerendered parameter");
        Verify.Contains(marker, "\"descriptor\":", "marker descriptor");
        Verify.Contains(marker, "\"prerenderId\":", "marker prerenderId");
        return $"prerendered Count: 5, server marker {marker.Length} bytes";
    }

    public static async Task<object?> StaticFiles(WebTestApp w)
    {
        string url = $"{w.Http1}/files/hello.txt";
        using var first = await w.Client.GetAsync(url);
        string body = await HttpTools.Expect(first, HttpStatusCode.OK);
        Verify.That(body == Payload.Text[..2048], "content mismatch");
        Verify.That(first.Content.Headers.ContentType?.MediaType == "text/plain", $"content type {first.Content.Headers.ContentType}");
        var etag = first.Headers.ETag ?? throw new InvalidDataException("no ETag");
        Verify.That(first.Content.Headers.LastModified is not null, "no Last-Modified");

        using var conditional = new HttpRequestMessage(HttpMethod.Get, url);
        conditional.Headers.IfNoneMatch.Add(etag);
        using var notModified = await w.Client.SendAsync(conditional);
        await HttpTools.Expect(notModified, HttpStatusCode.NotModified);

        using var range = new HttpRequestMessage(HttpMethod.Get, url);
        range.Headers.Range = new RangeHeaderValue(5, 14);
        using var partial = await w.Client.SendAsync(range);
        string slice = await HttpTools.Expect(partial, HttpStatusCode.PartialContent);
        Verify.That(slice == Payload.Text[5..15], $"range body '{slice}'");
        return $"200 + ETag/Last-Modified, If-None-Match -> 304, Range -> 206 ({partial.Content.Headers.ContentRange})";
    }

    public static async Task<object?> StaticAssets(WebTestApp w)
    {
        string css = await HttpTools.GetOk(w.Client, $"{w.Http1}/site.css");
        Verify.Contains(css, "ps5-static-asset marker", "wwwroot/site.css");
        using var js = await w.Client.GetAsync($"{w.Http1}/_framework/blazor.web.js");
        string script = await HttpTools.Expect(js, HttpStatusCode.OK);
        Verify.That(script.Length > 10_000, $"blazor.web.js only {script.Length} bytes");
        return $"{w.StaticAssetsMode}: site.css, blazor.web.js {script.Length} bytes";
    }

    public static Task<object?> Gzip(WebTestApp w) => Compressed(w, "gzip", s => new GZipStream(s, CompressionMode.Decompress));

    public static Task<object?> Brotli(WebTestApp w) => Compressed(w, "br", s => new BrotliStream(s, CompressionMode.Decompress));

    static async Task<object?> Compressed(WebTestApp w, string encoding, Func<Stream, Stream> decompress)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{w.Http1}/compress");
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue(encoding));
        using var response = await w.Client.SendAsync(request);
        await HttpTools.Expect(response, HttpStatusCode.OK);
        Verify.That(response.Content.Headers.ContentEncoding.Contains(encoding), $"Content-Encoding '{string.Join(",", response.Content.Headers.ContentEncoding)}'");
        byte[] compressed = await response.Content.ReadAsByteArrayAsync();
        using var reader = new StreamReader(decompress(new MemoryStream(compressed)), Encoding.UTF8);
        Verify.That(await reader.ReadToEndAsync() == Payload.Text, "decompressed body differs");
        return $"{Payload.Text.Length} -> {compressed.Length} bytes ({encoding})";
    }

    public static async Task<object?> OutputCache(WebTestApp w)
    {
        string first = await HttpTools.GetOk(w.Client, $"{w.Http1}/cached");
        using var second = await w.Client.GetAsync($"{w.Http1}/cached");
        string again = await HttpTools.Expect(second, HttpStatusCode.OK);
        Verify.That(first == again, $"not cached: {first} vs {again}");
        return $"same body twice, Age={second.Headers.Age?.TotalSeconds.ToString() ?? "-"}";
    }

    public static async Task<object?> RateLimiting(WebTestApp w)
    {
        var codes = new List<int>();
        for (int i = 0; i < 4; i++)
        {
            using var r = await w.Client.GetAsync($"{w.Http1}/limited");
            codes.Add((int)r.StatusCode);
        }
        Verify.That(codes.SequenceEqual([200, 200, 200, 429]), $"status codes {string.Join(",", codes)}");
        return $"fixed window 3: {string.Join(",", codes)}";
    }

    public static async Task<object?> CookieAuth(WebTestApp w)
    {
        using var client = HttpTools.Client(cookies: true);
        using var anonymous = await client.GetAsync($"{w.Http1}/auth/me");
        await HttpTools.Expect(anonymous, HttpStatusCode.Unauthorized);
        using var login = await client.PostAsync($"{w.Http1}/auth/login?user=ps5", content: null);
        await HttpTools.Expect(login, HttpStatusCode.OK);
        string me = await HttpTools.GetOk(client, $"{w.Http1}/auth/me");
        Verify.That(me == "ps5", $"user '{me}'");
        return "anonymous -> 401, sign-in cookie -> authorized as ps5";
    }

    public static Task<object?> DataProtection(WebTestApp w)
    {
        var protector = w.App.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("conformance");
        string secret = protector.Protect("ps5 secret");
        string plain = protector.Unprotect(secret);
        Verify.That(plain == "ps5 secret", "round-trip failed");
        string repository = w.Logs.Matching("repository").FirstOrDefault() ?? w.Logs.Matching("DataProtection").FirstOrDefault() ?? "no key-repository log";
        return Task.FromResult<object?>($"round-trip ok; {repository}");
    }

    public static async Task<object?> HealthChecks(WebTestApp w)
    {
        string body = await HttpTools.GetOk(w.Client, $"{w.Http1}/healthz");
        Verify.That(body == "Healthy", $"health '{body}'");
        return body;
    }

    public static async Task<object?> HostedService(WebTestApp w)
    {
        var probe = w.App.Services.GetRequiredService<BackgroundProbe>();
        var started = await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var sw = Stopwatch.StartNew();
        while (Volatile.Read(ref probe.Ticks) < 2 && sw.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(50);
        Verify.That(probe.Ticks >= 2, $"PeriodicTimer ticks {probe.Ticks}");
        return $"started {started:HH:mm:ss.fff}Z, {probe.Ticks} PeriodicTimer ticks";
    }

    public static async Task<object?> LargeBodies(WebTestApp w)
    {
        const int size = 8 << 20;
        var data = new byte[size];
        new Random(5).NextBytes(data);
        var sw = Stopwatch.StartNew();
        using var upload = await w.Client.PostAsync($"{w.Http1}/upload", new ChunkedContent(data, 100_000));
        var result = JsonSerializer.Deserialize<UploadResult>(await HttpTools.Expect(upload, HttpStatusCode.OK), Json)!;
        double upMs = sw.Elapsed.TotalMilliseconds;
        Verify.That(result.Length == size && result.Sha256 == Convert.ToHexString(SHA256.HashData(data)), $"upload mismatch: {result}");

        sw.Restart();
        using var download = await w.Client.GetAsync($"{w.Http1}/download?mb=8", HttpCompletionOption.ResponseHeadersRead);
        await HttpTools.Expect(download, HttpStatusCode.OK);
        await using var stream = await download.Content.ReadAsStreamAsync();
        var buffer = new byte[64 * 1024];
        long offset = 0;
        int n;
        while ((n = await stream.ReadAsync(buffer)) > 0)
        {
            for (int i = 0; i < n; i++)
            {
                if (buffer[i] != Payload.PatternByte(offset + i))
                    throw new InvalidDataException($"download byte {offset + i} differs");
            }
            offset += n;
        }
        Verify.That(offset == size, $"downloaded {offset} bytes");
        return $"8 MiB chunked upload (SHA-256 ok) {8000 / upMs:F0} MB/s, download {8000 / sw.Elapsed.TotalMilliseconds:F0} MB/s";
    }

    public static async Task<object?> Https11(WebTestApp w)
    {
        int before = HttpTools.Validations;
        using var client = HttpTools.Client(w.Cert);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{w.Https}/proto") { Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
        using var response = await client.SendAsync(request);
        string body = await HttpTools.Expect(response, HttpStatusCode.OK);
        Verify.That(body.StartsWith("HTTP/1.1 https=True", StringComparison.Ordinal), body);
        Verify.That(HttpTools.Validations > before, "certificate validation callback did not run");
        return body[..body.IndexOf(" conn=", StringComparison.Ordinal)];
    }

    public static async Task<object?> Http2Tls(WebTestApp w)
    {
        using var client = HttpTools.Client(w.Cert);
        client.DefaultRequestVersion = HttpVersion.Version20;
        client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact;
        using var first = await client.GetAsync($"{w.Https}/proto");
        string body = await HttpTools.Expect(first, HttpStatusCode.OK);
        Verify.That(first.Version == HttpVersion.Version20, $"response version {first.Version}");
        Verify.That(body.StartsWith("HTTP/2 https=True", StringComparison.Ordinal) && body.Contains("alpn=h2", StringComparison.Ordinal), body);

        // 50 concurrent requests multiplexed on one connection.
        var responses = await Task.WhenAll(Enumerable.Range(0, 50).Select(async _ =>
        {
            using var r = await client.GetAsync($"{w.Https}/proto");
            return (r.Version, Body: await HttpTools.Expect(r, HttpStatusCode.OK));
        }));
        var connections = responses.Select(r => r.Body[(r.Body.IndexOf("conn=", StringComparison.Ordinal) + 5)..]).Distinct().Count();
        Verify.That(responses.All(r => r.Version == HttpVersion.Version20), "a response was not HTTP/2");
        // SocketsHttpHandler keeps one HTTP/2 connection per server unless EnableMultipleHttp2Connections is set.
        Verify.That(connections == 1, $"50 requests used {connections} connections, expected 1 (multiplexed)");
        string tls = body[..body.IndexOf(" conn=", StringComparison.Ordinal)];
        return $"{tls}; 50 concurrent on {connections} connection(s)";
    }

    public static async Task<object?> H2c(WebTestApp w)
    {
        using var client = HttpTools.Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{w.H2c}/proto") { Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
        using var response = await client.SendAsync(request);
        string body = await HttpTools.Expect(response, HttpStatusCode.OK);
        Verify.That(response.Version == HttpVersion.Version20 && body.StartsWith("HTTP/2 https=False", StringComparison.Ordinal), $"{response.Version}: {body}");
        return "HTTP/2 prior knowledge over cleartext";
    }

#pragma warning disable CA1416 // Reported on every platform on purpose: the value is the result.
    public static object? Quic()
    {
        static string Probe(Func<bool> f)
        {
            try { return f().ToString(); }
            catch (Exception e) { return e.GetType().Name; }
        }
        return $"QuicListener.IsSupported={Probe(() => QuicListener.IsSupported)} QuicConnection.IsSupported={Probe(() => QuicConnection.IsSupported)}";
    }
#pragma warning restore CA1416

    public static object? ServerLog(WebTestApp w)
    {
        // The /api/throw check logs one expected error.
        var entries = w.Logs.Since(0).Where(e => !e.Contains("boom from /api/throw", StringComparison.Ordinal) && !e.StartsWith("Information", StringComparison.Ordinal)).ToArray();
        // Known, harmless on a console without a key vault: data protection keys stored unencrypted.
        string[] allowed = ["No XML encryptor configured", "Storing keys in a directory"];
        var unexpected = entries.Where(e => !allowed.Any(a => e.Contains(a, StringComparison.Ordinal))).ToArray();
        foreach (var e in unexpected.Take(10))
            Console.WriteLine($"       server: {HttpTools.Trim(e, 300)}");
        Verify.That(unexpected.Length == 0, $"{unexpected.Length} unexpected warning/error log entries (first: {HttpTools.Trim(unexpected.FirstOrDefault() ?? "", 200)})");
        return $"no unexpected warnings or errors ({entries.Length - unexpected.Length} known data-protection warnings)";
    }

    static string AntiforgeryToken(string html) =>
        TokenRegex().Match(html) is { Success: true } m ? m.Groups[1].Value : throw new InvalidDataException("no __RequestVerificationToken in form");

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*?value=\"([^\"]+)\"")]
    private static partial Regex TokenRegex();
}

using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using static Harness;
#if PS5_AOT
using ConformanceWeb;
#endif

// Broad runtime conformance check for the PS5 port. Everything stays on the console: loopback networking only,
// files under the working directory. Each check is isolated (own thread, timeout).
string work = Path.Combine(Environment.CurrentDirectory, "conformance-tmp");
Directory.CreateDirectory(work);
Console.WriteLine($"{RuntimeInformation.FrameworkDescription} on {RuntimeInformation.OSDescription} ({RuntimeInformation.RuntimeIdentifier})");
// CONFORMANCE_SERVE_SECONDS=N: serve on the LAN first (PC-side load test), then run the checks.
CrashTest.RunIfRequested();
#if !PS5_AOT
ServeMode.RunIfRequested();
#endif

Group("environment");
Check("ProcessorCount", () => Environment.ProcessorCount);
Check("MachineName", () => Environment.MachineName);
Check("UserName", () => Environment.UserName);
Check("ProcessId/Path", () => $"{Environment.ProcessId} {Environment.ProcessPath}");
Check("WorkingSet", () => Environment.WorkingSet);
Check("TickCount64", () => Environment.TickCount64);
Check("GetFolderPath(UserProfile)", () => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
Check("Path.GetTempPath", () => Path.GetTempPath());
Check("Path.GetTempFileName", () => { var f = Path.GetTempFileName(); File.Delete(f); return f; });

Group("process");
Check("GetCurrentProcess basics", () => { var p = Process.GetCurrentProcess(); return $"{p.Id} {p.ProcessName}"; });
Check("StartTime", () => Process.GetCurrentProcess().StartTime);
Check("TotalProcessorTime", () => Process.GetCurrentProcess().TotalProcessorTime);
Check("WorkingSet64", () => Process.GetCurrentProcess().WorkingSet64);
Check("Threads.Count", () => Process.GetCurrentProcess().Threads.Count);
Check("GetProcesses", () => Process.GetProcesses().Length);
// Child processes: the kernel only executes signed programs, so Process.Start cannot run anything useful; it must fail
// with an exception. System.Native checks access(X_OK) before it forks, and payload files are not executable (EACCES);
// had it forked, the child would fail in execve (ENOEXEC) and _exit. fork itself: conformance-aot, group aot.
Check("Process.Start of a non-program fails cleanly", () =>
{
    Directory.CreateDirectory(work);
    string notProgram = Path.Combine(work, "not-a-program");
    File.WriteAllBytes(notProgram, [0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07]);
    File.SetUnixFileMode(notProgram, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    try
    {
        using var p = Process.Start(new ProcessStartInfo(notProgram) { UseShellExecute = false });
        throw new InvalidOperationException($"started pid {p?.Id}");
    }
    catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode is 8 or 13)
    {
        return $"Win32Exception {e.NativeErrorCode} ({(e.NativeErrorCode == 8 ? "ENOEXEC" : "EACCES")})";
    }
}, 30);

Group("gc");
Check("IsServerGC/LatencyMode", () => $"{GCSettings.IsServerGC} {GCSettings.LatencyMode}");
Check("GetGCMemoryInfo", () => { var i = GC.GetGCMemoryInfo(); return $"limit {i.TotalAvailableMemoryBytes >> 20} MiB load {i.MemoryLoadBytes >> 20} MiB"; });
Check("LOH 64 MiB + collect", () => { var a = new byte[64 << 20]; a[^1] = 1; GC.Collect(2, GCCollectionMode.Forced, true, true); return GC.GetTotalMemory(false) >> 20; });
Check("Pinned array", () => GC.AllocateArray<byte>(1 << 16, pinned: true).Length);
Check("Deep recursion (10k frames)", () => Recurse(10_000));

Group("crypto");
Check("RandomNumberGenerator", () => RandomNumberGenerator.GetBytes(16));
Check("SHA256", () => SHA256.HashData("ps5"u8));
Check("HMACSHA256", () => HMACSHA256.HashData(new byte[32], "ps5"u8));
Check("AES-GCM", () => { using var g = new AesGcm(new byte[32], 16); var c = new byte[3]; var t = new byte[16]; g.Encrypt(new byte[12], "ps5"u8, c, t); return t; });
Check("AES-CBC", () => { using var a = Aes.Create(); return a.EncryptCbc(new byte[16], new byte[16]); });
Check("RSA 2048 sign/verify", () => { using var r = RSA.Create(2048); var s = r.SignData("x"u8.ToArray(), HashAlgorithmName.SHA256, RSASignaturePadding.Pss); return r.VerifyData("x"u8.ToArray(), s, HashAlgorithmName.SHA256, RSASignaturePadding.Pss); });
Check("ECDsa P-256", () => { using var e = ECDsa.Create(ECCurve.NamedCurves.nistP256); return e.VerifyData("x"u8, e.SignData("x"u8, HashAlgorithmName.SHA256), HashAlgorithmName.SHA256); });
Check("PBKDF2", () => Rfc2898DeriveBytes.Pbkdf2("pw"u8, new byte[16], 1000, HashAlgorithmName.SHA256, 32));
Check("Self-signed X509", () => SelfSigned().Subject);

Group("tls");
Check("SslStream loopback TLS", async () =>
{
    using var cert = SelfSigned();
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var serverTask = Task.Run(async () =>
    {
        using var c = await listener.AcceptTcpClientAsync();
        using var ssl = new SslStream(c.GetStream());
        await ssl.AuthenticateAsServerAsync(cert);
        var buf = new byte[4];
        await ssl.ReadExactlyAsync(buf);
        await ssl.WriteAsync(buf);
        return ssl.SslProtocol;
    });
    using var client = new TcpClient();
    await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
    using var cssl = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
    await HandshakeWithServerError(cssl.AuthenticateAsClientAsync("localhost"), serverTask);
    await cssl.WriteAsync("ping"u8.ToArray());
    var echo = new byte[4];
    await cssl.ReadExactlyAsync(echo);
    return $"{await serverTask} {cssl.NegotiatedCipherSuite} {Encoding.ASCII.GetString(echo)}";
});

Check("HttpClient HTTPS (loopback, self-signed)", async () =>
{
    using var cert = SelfSigned();
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    var server = Task.Run(async () =>
    {
        using var c = await listener.AcceptTcpClientAsync();
        using var ssl = new SslStream(c.GetStream());
        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = cert,
            ApplicationProtocols = [SslApplicationProtocol.Http11],
        });
        var reader = new StreamReader(ssl);
        while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
        await ssl.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nhello"u8.ToArray());
    });
    using var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
    using var http = new HttpClient(handler);
    var body = await WithServerError(http.GetStringAsync($"https://127.0.0.1:{port}/"), server);
    await server;
    return body;
});
Check("X509Chain with system roots", () =>
{
    using var chain = new X509Chain();
    return $"{X509Chain.Create().ChainPolicy.RevocationMode} roots={new X509Store(StoreName.Root, StoreLocation.LocalMachine).Let(s => { s.Open(OpenFlags.ReadOnly); return s.Certificates.Count; })}";
});

Group("globalization");
Check("CurrentCulture", () => $"{CultureInfo.CurrentCulture.Name} / UI {CultureInfo.CurrentUICulture.Name}");
Check("Invariant mode?", () => AppContext.TryGetSwitch("System.Globalization.Invariant", out var on) && on);
Check("de-DE number", () => 1234567.891.ToString("N2", new CultureInfo("de-DE")));
Check("de-DE date", () => new DateTime(2026, 12, 9).ToString("D", new CultureInfo("de-DE")));
Check("Culture compare (ä vs z, de)", () => string.Compare("ä", "z", new CultureInfo("de-DE"), CompareOptions.None));
Check("tr-TR ToUpper(i)", () => "i".ToUpper(new CultureInfo("tr-TR")));
Check("IdnMapping", () => new IdnMapping().GetAscii("bücher.example"));
Check("Normalize FormD", () => "é".Normalize(NormalizationForm.FormD).Length);

Group("time");
Check("TimeZoneInfo.Local", () => $"{TimeZoneInfo.Local.Id} {TimeZoneInfo.Local.BaseUtcOffset}");
Check("FindSystemTimeZoneById(Europe/Vienna)", () => TimeZoneInfo.FindSystemTimeZoneById("Europe/Vienna").DisplayName);
Check("Now - UtcNow", () => (DateTime.Now - DateTime.UtcNow).TotalHours.ToString("F1"));
Check("Stopwatch resolution", () => Stopwatch.Frequency);

Group("io");
Check("File write/read/move/copy", () =>
{
    string a = Path.Combine(work, "a.txt"), b = Path.Combine(work, "b.txt"), c = Path.Combine(work, "c.txt");
    File.WriteAllText(a, "ps5");
    File.Move(a, b, true);
    File.Copy(b, c, true);
    return File.ReadAllText(c);
});
Check("FileStream async + RandomAccess", async () =>
{
    string f = Path.Combine(work, "r.bin");
    await using (var fs = new FileStream(f, FileMode.Create, FileAccess.Write, FileShare.None, 4096, true))
        await fs.WriteAsync(new byte[1 << 20]);
    using var h = File.OpenHandle(f);
    return RandomAccess.GetLength(h);
});
Check("File.SetLastWriteTimeUtc", () =>
{
    string f = Path.Combine(work, "times.txt");
    File.WriteAllText(f, "x");
    var when = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    File.SetLastWriteTimeUtc(f, when);
    return File.GetLastWriteTimeUtc(f) == when ? "ok" : throw new InvalidDataException(File.GetLastWriteTimeUtc(f).ToString("O"));
});
Check("FileShare.None lock", () =>
{
    string f = Path.Combine(work, "lock.bin");
    using var fs = new FileStream(f, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
    try { using var fs2 = new FileStream(f, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return "second open succeeded (no lock)"; }
    catch (IOException) { return "locked"; }
});
Check("Enumerate recursive", () => Directory.EnumerateFiles(Environment.CurrentDirectory, "*", SearchOption.AllDirectories).Count());
Check("DriveInfo", () => string.Join(",", DriveInfo.GetDrives().Take(4).Select(d => $"{d.Name}:{d.DriveFormat}")));
Check("Data drive free space", () => new DriveInfo(work).AvailableFreeSpace >> 30);
Check("MemoryMappedFile (file)", () =>
{
    string f = Path.Combine(work, "mm.bin");
    File.WriteAllBytes(f, new byte[1 << 16]);
    using var mmf = MemoryMappedFile.CreateFromFile(f);
    using var v = mmf.CreateViewAccessor();
    v.Write(100, 42);
    return v.ReadInt32(100);
});
Check("MemoryMappedFile (anonymous)", () => { using var m = MemoryMappedFile.CreateNew(null, 1 << 20); using var v = m.CreateViewAccessor(); v.Write(0, 7L); return v.ReadInt64(0); });
Check("FileSystemWatcher", () =>
{
    // Create, change, rename and delete in a subfolder; expect each kind of event (with subdirectories included).
    string dir = Path.Combine(work, "fsw");
    if (Directory.Exists(dir)) Directory.Delete(dir, true);
    Directory.CreateDirectory(Path.Combine(dir, "sub"));
    var seen = new System.Collections.Concurrent.ConcurrentQueue<string>();
    using var w = new FileSystemWatcher(dir) { IncludeSubdirectories = true };
    w.Created += (_, e) => seen.Enqueue($"C:{e.Name}");
    w.Changed += (_, e) => seen.Enqueue($"M:{e.Name}");
    w.Renamed += (_, e) => seen.Enqueue($"R:{e.OldName}>{e.Name}");
    w.Deleted += (_, e) => seen.Enqueue($"D:{e.Name}");
    w.EnableRaisingEvents = true;
    string f = Path.Combine(dir, "sub", "a.txt");
    File.WriteAllText(f, "x");
    Thread.Sleep(600);
    File.AppendAllText(f, "more");
    Thread.Sleep(600);
    File.Move(f, Path.Combine(dir, "sub", "b.txt"));
    Thread.Sleep(600);
    File.Delete(Path.Combine(dir, "sub", "b.txt"));
    var deadline = Stopwatch.StartNew();
    string[] expected = ["C:sub/a.txt", "M:sub/a.txt", "R:sub/a.txt>sub/b.txt", "D:sub/b.txt"];
    while (deadline.ElapsedMilliseconds < 3000 && !expected.All(seen.Contains))
        Thread.Sleep(100);
    var missing = expected.Where(x => !seen.Contains(x)).ToArray();
    return missing.Length == 0 ? string.Join(" ", seen.Distinct()) : throw new TimeoutException($"missing {string.Join(", ", missing)}; got {string.Join(" ", seen)}");
});

Group("compression");
Check("GZip", () => Roundtrip(s => new GZipStream(s, CompressionLevel.Optimal, leaveOpen: true), s => new GZipStream(s, CompressionMode.Decompress)));
Check("Brotli", () => Roundtrip(s => new BrotliStream(s, CompressionLevel.Optimal, leaveOpen: true), s => new BrotliStream(s, CompressionMode.Decompress)));
Check("ZipArchive", () =>
{
    string z = Path.Combine(work, "t.zip");
    File.Delete(z);
    using (var a = ZipFile.Open(z, ZipArchiveMode.Create)) using (var w = new StreamWriter(a.CreateEntry("x.txt").Open())) w.Write("ps5");
    using var r = ZipFile.OpenRead(z);
    return r.Entries.Count;
});

Group("network");
Check("Dns localhost", () => string.Join(",", Dns.GetHostAddresses("localhost").Select(a => a.ToString())));
// Only the name: resolving it would need /etc/hosts or a DNS query on the LAN (conformance stays on loopback).
Check("Dns.GetHostName", () => Dns.GetHostName() is { Length: > 0 } name ? name : throw new InvalidDataException("empty host name"));
Check("NetworkInterfaces", () => string.Join(",", NetworkInterface.GetAllNetworkInterfaces().Select(n => $"{n.Name}:{n.OperationalStatus}")));
Check("Active TCP listeners", () => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Length);
Check("TCP IPv6 loopback", async () => await Echo(IPAddress.IPv6Loopback));
Check("UDP loopback", async () =>
{
    using var a = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    using var b = new UdpClient();
    await b.SendAsync("ps5"u8.ToArray(), (IPEndPoint)a.Client.LocalEndPoint!);
    return Encoding.ASCII.GetString((await a.ReceiveAsync()).Buffer);
});
Check("Unix domain socket", async () =>
{
    // Sockets cannot be bound on /data (EOPNOTSUPP); the system tmpfs works.
    string sockDir = Directory.Exists("/system_tmp") ? "/system_tmp" : work;
    string path = Path.Combine(sockDir, $"u{Environment.ProcessId}.sock");
    File.Delete(path);
    using var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    server.Bind(new UnixDomainSocketEndPoint(path));
    server.Listen();
    using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    await client.ConnectAsync(new UnixDomainSocketEndPoint(path));
    using var accepted = await server.AcceptAsync();
    await client.SendAsync("ps5"u8.ToArray());
    var buf = new byte[3];
    await accepted.ReceiveAsync(buf);
    return Encoding.ASCII.GetString(buf);
});
Check("HttpListener + HttpClient", async () =>
{
    int port = FreePort();
    using var l = new HttpListener();
    l.Prefixes.Add($"http://127.0.0.1:{port}/");
    l.Start();
    var serve = Task.Run(async () =>
    {
        var ctx = await l.GetContextAsync();
        var bytes = "hello"u8.ToArray();
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    });
    using var http = new HttpClient();
    var body = await http.GetStringAsync($"http://127.0.0.1:{port}/");
    await serve;
    return body;
});
Check("Socket.SendFile", async () =>
{
    string f = Path.Combine(work, "sendfile.bin");
    File.WriteAllBytes(f, new byte[100_000]);
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    using var c = new TcpClient();
    await c.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
    using var s = await listener.AcceptSocketAsync();
    s.SendFile(f);
    s.Shutdown(SocketShutdown.Send);
    long total = 0;
    var buf = new byte[65536];
    int n;
    while ((n = await c.GetStream().ReadAsync(buf)) > 0) total += n;
    return total;
});

Group("ipc");
Check("Anonymous pipe", () =>
{
    using var server = new AnonymousPipeServerStream(PipeDirection.Out);
    using var client = new AnonymousPipeClientStream(PipeDirection.In, server.ClientSafePipeHandle);
    server.Write("ps5"u8);
    var buf = new byte[3];
    client.ReadExactly(buf);
    return Encoding.ASCII.GetString(buf);
});
Check("Named pipe", async () =>
{
    string name = $"ps5pipe{Environment.ProcessId}";
    using var server = new NamedPipeServerStream(name);
    var wait = server.WaitForConnectionAsync();
    using var client = new NamedPipeClientStream(".", name);
    await client.ConnectAsync(5000);
    await wait;
    await client.WriteAsync("ps5"u8.ToArray());
    var buf = new byte[3];
    await server.ReadExactlyAsync(buf);
    return Encoding.ASCII.GetString(buf);
});
// readlink() on a regular file fails with EINVAL. The SDK's raw syscall stub returned 22 instead (as a length), which
// made LinkTarget 22 bytes of garbage; the host now links an error-checking readlink (ps5syscalls.c).
Check("readlink of a regular file (LinkTarget)", () =>
{
    // A file of our own: Assembly.Location is empty under NativeAOT.
    string f = Path.Combine(work, "regular.txt");
    File.WriteAllText(f, "x");
    return new FileInfo(f).LinkTarget is null ? "null" : throw new InvalidDataException("LinkTarget of a regular file");
});
Check("Named Mutex", () => { using var m = new Mutex(false, "ps5-conformance"); m.WaitOne(); m.ReleaseMutex(); return "ok"; });
Check("PosixSignalRegistration(SIGTERM)", () => { using var r = PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => { }); return "registered"; });

Group("threading");
Check("Timer fires", () => { using var e = new ManualResetEventSlim(); using var t = new Timer(_ => e.Set(), null, 50, -1); return e.Wait(2000); });
Check("Thread.Priority", () => { var t = new Thread(() => { }) { Priority = ThreadPriority.AboveNormal }; t.Start(); t.Join(); return "set"; });
Check("ThreadPool 200 work items", () => { int n = 0; Parallel.For(0, 200, _ => Interlocked.Increment(ref n)); return n; });
Check("Thread stack 8 MiB", () => { int depth = 0; var t = new Thread(() => depth = Recurse(100_000), 8 << 20); t.Start(); t.Join(); return depth; });

Group("interop");
Check("NativeMemory", () => { unsafe { void* p = NativeMemory.AlignedAlloc(4096, 64); NativeMemory.AlignedFree(p); } return "ok"; });
Check("DllImport libc getpid", () => LibC.getpid());
Check("NativeLibrary.Load(libc)", () => NativeLibrary.TryLoad("libc", out var h) ? $"{h:X}" : throw new DllNotFoundException("libc"));
Check("Function pointer callback", () => { unsafe { delegate* unmanaged<int, int> f = &Callbacks.Twice; return f(21); } });

Group("diagnostics");
Check("StackTrace with lines", () => new StackTrace(true).GetFrame(0)?.GetFileLineNumber());
Check("EventListener runtime events", () =>
{
    using var l = new RuntimeListener();
    GC.Collect();
    Thread.Sleep(500);
    return l.Count;
});
Check("Activity", () => { using var a = new Activity("x").Start(); return a.Id is not null; });

Group("console");
Check("Console.Out", () => { Console.Out.Flush(); return "ok"; });
Check("Console.IsInputRedirected", () => Console.IsInputRedirected);
Check("Console.WindowWidth", () => Console.WindowWidth);

#if PS5_AOT
// NativeAOT build (samples/conformance-aot): no JIT, so no plugins, dynamic code or MVC/Razor/Blazor.
AotChecks.Run();        // what is specific to the AOT payload (native C++ exceptions, process start, sleeps)
StressChecks.Run(work);
PerfChecks.Run();
#else
PluginChecks.Run();     // plugins built separately (samples/plugins), loaded from plugins/
DynamicChecks.Run();    // expression trees, IL emit, emitted assemblies, dynamic binder
WebChecks.Run(work);    // aspnet, stress, perf (needs the ASP.NET Core framework: deploy.py conf ... aspnetcore=1)
#endif

int failures = Summary();
try { Directory.Delete(work, true); } catch { }
return failures == 0 ? 0 : 1;

static int Recurse(int n) => n == 0 ? 0 : 1 + Recurse(n - 1);

static X509Certificate2 SelfSigned()
{
    using var key = RSA.Create(2048);
    var req = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
}

// Runs the client side of a loopback test; if it fails, reports the server's error as the inner exception.
static async Task<T> WithServerError<T>(Task<T> client, Task server)
{
    try { return await client; }
    catch (Exception e)
    {
        await Task.WhenAny(server, Task.Delay(2000));
        if (server.Exception?.InnerException is { } serverError)
            throw new IOException($"client: {e.Message} / server: {serverError.GetType().Name}", serverError);
        throw;
    }
}

static async Task<bool> HandshakeWithServerError(Task client, Task server)
{
    await WithServerError(client.ContinueWith(t => { t.GetAwaiter().GetResult(); return true; }), server);
    return true;
}

static int Roundtrip(Func<Stream, Stream> compress, Func<Stream, Stream> decompress)
{
    var data = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("ps5 dotnet ", 1000)));
    var ms = new MemoryStream();
    using (var c = compress(ms)) c.Write(data);
    var compressedSize = ms.Length;
    using var d = decompress(new MemoryStream(ms.ToArray()));
    var outMs = new MemoryStream();
    d.CopyTo(outMs);
    return outMs.ToArray().SequenceEqual(data) ? (int)compressedSize : throw new InvalidDataException("mismatch");
}

static async Task<object?> Echo(IPAddress address)
{
    var listener = new TcpListener(address, 0);
    listener.Start();
    using var c = new TcpClient(address.AddressFamily);
    await c.ConnectAsync(address, ((IPEndPoint)listener.LocalEndpoint).Port);
    using var s = await listener.AcceptTcpClientAsync();
    await c.GetStream().WriteAsync("ps5"u8.ToArray());
    var buf = new byte[3];
    await s.GetStream().ReadExactlyAsync(buf);
    listener.Stop();
    return Encoding.ASCII.GetString(buf);
}

static int FreePort()
{
    var l = new TcpListener(IPAddress.Loopback, 0);
    l.Start();
    int p = ((IPEndPoint)l.LocalEndpoint).Port;
    l.Stop();
    return p;
}

static partial class LibC
{
    [LibraryImport("libc")]
    internal static partial int getpid();
}

static class Callbacks
{
    [UnmanagedCallersOnly]
    public static int Twice(int x) => x * 2;
}

sealed class RuntimeListener : System.Diagnostics.Tracing.EventListener
{
    public int Count;
    protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
            EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Informational, (System.Diagnostics.Tracing.EventKeywords)1);
    }
    protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e) => Interlocked.Increment(ref Count);
}

static class Extensions
{
    public static TResult Let<T, TResult>(this T value, Func<T, TResult> f) => f(value);
}

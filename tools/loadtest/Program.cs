using System.Diagnostics;
using System.Net;

// HTTP load generator for runs against the console over the LAN (PC side).
//   dotnet run --project tools/loadtest -- <url> [seconds=20] [concurrency=32] [warmupSeconds=3]
// Prints one line: requests/s, latency percentiles (nearest rank), errors, and the first (cold) request's latency.
// Closed loop: each connection sends its next request when the previous one is done, so a server stall lowers the
// sample count instead of showing up as many slow requests (coordinated omission); read p99/max with that in mind.
if (args.Length < 1)
{
    Console.Error.WriteLine("usage: loadtest <url> [seconds=20] [concurrency=32] [warmupSeconds=3]");
    return 2;
}
var url = new Uri(args[0]);
int seconds = args.Length > 1 ? int.Parse(args[1]) : 20;
int concurrency = args.Length > 2 ? int.Parse(args[2]) : 32;
int warmupSeconds = args.Length > 3 ? int.Parse(args[3]) : 3;

using var client = new HttpClient(new SocketsHttpHandler
{
    MaxConnectionsPerServer = concurrency,
    PooledConnectionLifetime = Timeout.InfiniteTimeSpan,
    AutomaticDecompression = DecompressionMethods.None,
}) { Timeout = TimeSpan.FromSeconds(10) };

var cold = Stopwatch.StartNew();
using (var first = await client.GetAsync(url))
    first.EnsureSuccessStatusCode();
double coldMs = cold.Elapsed.TotalMilliseconds;

await RunPhase(TimeSpan.FromSeconds(warmupSeconds));
(List<double> latencies, int errors, TimeSpan elapsed) = await RunPhase(TimeSpan.FromSeconds(seconds));

latencies.Sort();
double P(double q) => latencies.Count == 0 ? double.NaN : latencies[Math.Clamp((int)Math.Ceiling(q * latencies.Count) - 1, 0, latencies.Count - 1)];
Console.WriteLine(
    $"{url.AbsolutePath}: {latencies.Count / elapsed.TotalSeconds:F0} req/s, {latencies.Count} ok, {errors} errors, " +
    $"p50 {P(0.50):F1} ms, p95 {P(0.95):F1} ms, p99 {P(0.99):F1} ms, max {(latencies.Count > 0 ? latencies[^1] : double.NaN):F1} ms, " +
    $"cold first request {coldMs:F1} ms ({concurrency} connections, {seconds} s)");
return errors == 0 ? 0 : 1;

async Task<(List<double>, int, TimeSpan)> RunPhase(TimeSpan duration)
{
    var all = new List<double>[concurrency];
    int errorCount = 0;
    var total = Stopwatch.StartNew();
    var deadline = DateTime.UtcNow + duration;
    await Task.WhenAll(Enumerable.Range(0, concurrency).Select(async i =>
    {
        var mine = all[i] = new List<double>(4096);
        while (DateTime.UtcNow < deadline)
        {
            long start = Stopwatch.GetTimestamp();
            try
            {
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseContentRead);
                if (response.IsSuccessStatusCode)
                    mine.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                else
                    Interlocked.Increment(ref errorCount);
            }
            catch (Exception)
            {
                Interlocked.Increment(ref errorCount);
                await Task.Delay(100); // the server may be gone: don't spin on instant connection errors
            }
        }
    }));
    return (all.SelectMany(l => l).ToList(), errorCount, total.Elapsed);
}

using Telexi.Models;
using Telexi.Services;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;

using var cache = new RouteCache();
var pickup = new MapPointRequest { Lat = 15.1205, Lng = 108.7923 };
var dropoff = new MapPointRequest { Lat = 15.1305, Lng = 108.8023 };
var loads = 0;

Task<MapRoute?> Load(CancellationToken _) {
    loads++;
    return Task.FromResult<MapRoute?>(new MapRoute(2.4m, 8, "encoded-route"));
}

await cache.GetOrLoadAsync(pickup, dropoff, Load, CancellationToken.None);
await cache.GetOrLoadAsync(pickup, dropoff, Load, CancellationToken.None);
Check(loads == 1, "Repeated coordinates reuse a successful route");

await cache.GetOrLoadAsync(dropoff, pickup, Load, CancellationToken.None);
Check(loads == 2, "The reverse route has a separate cache entry");

var missing = new MapPointRequest { Lat = 15.1405, Lng = 108.8123 };
await cache.GetOrLoadAsync(pickup, missing, _ => { loads++; return Task.FromResult<MapRoute?>(null); }, CancellationToken.None);
await cache.GetOrLoadAsync(pickup, missing, _ => { loads++; return Task.FromResult<MapRoute?>(null); }, CancellationToken.None);
Check(loads == 4, "Unavailable routes are retried after recovery");

var parallelPoint = new MapPointRequest { Lat = 15.1505, Lng = 108.8223 };
var concurrentLoads = 0;
var routes = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => cache.GetOrLoadAsync(pickup, parallelPoint,
    async token => { Interlocked.Increment(ref concurrentLoads); await Task.Delay(50, token); return new MapRoute(4m, 10, "route"); }, CancellationToken.None)));
Check(concurrentLoads == 1 && routes.All(route => route?.DistanceKm == 4m),
    "Sixty-four simultaneous route requests share one successful provider call");
var cancelPoint = new MapPointRequest { Lat = 15.1515, Lng = 108.8223 };
using (var cancellation = new CancellationTokenSource())
{
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var cancelled = cache.GetOrLoadAsync(pickup, cancelPoint, async token =>
    {
        entered.SetResult(); await Task.Delay(Timeout.Infinite, token); return null;
    }, cancellation.Token);
    await entered.Task;
    var follower = cache.GetOrLoadAsync(pickup, cancelPoint, _ => Task.FromResult<MapRoute?>(new MapRoute(5m, 12, null)), CancellationToken.None);
    cancellation.Cancel();
    try { await cancelled; } catch (OperationCanceledException) { }
    Check((await follower)?.DistanceKm == 5m, "An abandoned route load releases waiting requests");
}

var root = Path.Combine(Path.GetTempPath(), "telexi-load-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Security:DataKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
        ["Security:DataDirectory"] = Path.Combine(root, "private")
    }).Build();
    var environment = new LoadEnvironment(root);
    var store = new EncryptedBookingStore(settings, environment);
    var statuses = new EncryptedBookingStatusStore(settings, environment);
    const int count = 2000;
    var codes = Enumerable.Range(0, count).Select(index => $"TX261029{index:00000000}").ToArray();
    var tokens = new string[count];
    var seed = Stopwatch.StartNew();
    for (var i = 0; i < count; i++)
    {
        tokens[i] = statuses.Register(codes[i], "4-seater");
        await store.SaveAsync(new Booking(codes[i], "Khách giả lập", "0901234567", "Điểm đón", "Điểm đến",
            "4-seater", null, DateTimeOffset.UtcNow, 5m, 10, null, null, false, false, false, null, null), CancellationToken.None);
    }
    Console.WriteLine($"MEASURE seed={count} encrypted bookings+statuses elapsed_ms={seed.Elapsed.TotalMilliseconds:F0}");
    var reloaded = new EncryptedBookingStore(settings, environment);
    var cold = Stopwatch.StartNew();
    Check(await reloaded.FindByCodeAsync(codes[^1], CancellationToken.None) is not null, "Cold index finds the latest persisted booking");
    Console.WriteLine($"MEASURE cold_index_ms={cold.Elapsed.TotalMilliseconds:F1}");
    var timings = new double[1000];
    var batch = Stopwatch.StartNew();
    await Parallel.ForEachAsync(Enumerable.Range(0, timings.Length), new ParallelOptions { MaxDegreeOfParallelism = 32 }, async (i, token) =>
    {
        var timer = Stopwatch.StartNew();
        if (await reloaded.FindByCodeAsync(codes[i % count], token) is null
            || statuses.GetStatus(codes[i % count], tokens[i % count]) is null) throw new Exception("Lost booking");
        timings[i] = timer.Elapsed.TotalMilliseconds;
    });
    Array.Sort(timings);
    Console.WriteLine($"MEASURE lookups=1000 concurrency=32 elapsed_ms={batch.Elapsed.TotalMilliseconds:F1} p95_ms={timings[949]:F1} max_ms={timings[^1]:F1}");
    var admin = Stopwatch.StartNew();
    var history = await reloaded.ReadHistoryAsync(1, 20, new HashSet<string>(), CancellationToken.None);
    Check(history.Summary.TotalCount == count && history.Items.Count == 20, "Load fixture keeps all bookings and paginates correctly");
    Console.WriteLine($"MEASURE admin_scan_records={count} elapsed_ms={admin.Elapsed.TotalMilliseconds:F1}");
    var driver = new DriverRecipient(Guid.NewGuid(), "Tài xế giả lập", "12345", true, "0901234567", 4, "Sedan", "76A-12345");
    var claim = Stopwatch.StartNew();
    var attempts = await Task.WhenAll(Enumerable.Range(0, 32).Select(i => Task.Run(() => statuses.TryAccept(codes[i], driver))));
    Check(attempts.Count(result => result == BookingClaimResult.Accepted) == 1,
        "One driver cannot win multiple immediate bookings under concurrent load");
    Console.WriteLine($"MEASURE claim_race=32 elapsed_ms={claim.Elapsed.TotalMilliseconds:F1} winners=1");
    Console.WriteLine($"MEASURE process_working_set_mb={Process.GetCurrentProcess().WorkingSet64 / 1048576d:F1}");
}
finally { Directory.Delete(root, recursive: true); }

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
    Console.WriteLine("PASS " + message);
}

sealed class LoadEnvironment(string root) : IWebHostEnvironment
{
    public string ApplicationName { get; set; } = "Telexi";
    public string EnvironmentName { get; set; } = "Development";
    public string ContentRootPath { get; set; } = root;
    public string WebRootPath { get; set; } = Path.Combine(root, "wwwroot");
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
}

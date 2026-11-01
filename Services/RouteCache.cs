using System.Globalization;
using Microsoft.Extensions.Caching.Memory;
using Telexi.Models;

namespace Telexi.Services;

public sealed class RouteCache : IDisposable
{
    private const long MaxBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(3);
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = MaxBytes });
    // Fixed stripes avoid both duplicate concurrent loads and an unbounded dictionary of locks.
    private readonly SemaphoreSlim[] _loads = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<MapRoute?> GetOrLoadAsync(MapPointRequest pickup, MapPointRequest dropoff,
        Func<CancellationToken, Task<MapRoute?>> load, CancellationToken cancellationToken)
    {
        var key = $"{Number(pickup.Lat)},{Number(pickup.Lng)}:{Number(dropoff.Lat)},{Number(dropoff.Lng)}";
        if (_cache.TryGetValue(key, out MapRoute? cached)) return cached;

        var gate = _loads[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_loads.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (_cache.TryGetValue(key, out cached)) return cached;
            var route = await load(cancellationToken);
            if (route is not null)
            {
                var size = 128L + 2L * (key.Length + (route.EncodedPoints?.Length ?? 0));
                if (size <= MaxBytes)
                    _cache.Set(key, route, new MemoryCacheEntryOptions
                    {
                        AbsoluteExpirationRelativeToNow = Lifetime,
                        Size = size
                    });
            }
            return route;
        }
        finally { gate.Release(); }
    }

    public void Dispose() => _cache.Dispose();

    private static string Number(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
}

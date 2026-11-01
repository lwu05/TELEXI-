using Microsoft.Extensions.Options;
using Telexi.Models;

namespace Telexi.Services;

public sealed record QuoteResult(MapRoute? Route, PriceQuote? Price, MapRoute? ReturnRoute = null);

public sealed class QuoteService
{
    private readonly VietmapClient _maps;
    private readonly RouteCache _routeCache;
    private readonly IOptionsMonitor<PricingConfig> _pricing;

    public QuoteService(VietmapClient maps, RouteCache routeCache, IOptionsMonitor<PricingConfig> pricing)
    {
        _maps = maps;
        _routeCache = routeCache;
        _pricing = pricing;
    }

    public async Task<QuoteResult> EstimateAsync(MapRouteRequest request, CancellationToken cancellationToken)
    {
        if (!VietmapClient.IsVietnamPoint(request.Pickup) || !VietmapClient.IsVietnamPoint(request.Dropoff))
            return new QuoteResult(null, null);

        var outwardTask = _routeCache.GetOrLoadAsync(request.Pickup!, request.Dropoff!,
            token => _maps.RouteAsync(request.Pickup!, request.Dropoff!, token), cancellationToken);
        var returnTask = request.IsRoundTrip
            ? _routeCache.GetOrLoadAsync(request.Dropoff!, request.Pickup!,
                token => _maps.RouteAsync(request.Dropoff!, request.Pickup!, token), cancellationToken)
            : Task.FromResult<MapRoute?>(null);
        await Task.WhenAll(outwardTask, returnTask);
        var route = await outwardTask;
        var returnRoute = await returnTask;
        if (route is null) return new QuoteResult(null, null);
        if (request.IsRoundTrip && returnRoute is null) return new QuoteResult(route, null);
        var input = new QuoteInput(request.ServiceType, route.DistanceKm,
            request.PickupTime ?? DateTimeOffset.UtcNow, request.IsRoundTrip,
            request.IsAirport, request.IsStation,
            request.PickupLocation, request.DropoffLocation);
        return new QuoteResult(route, PricingCalculator.Calculate(_pricing.CurrentValue, input), returnRoute);
    }
}

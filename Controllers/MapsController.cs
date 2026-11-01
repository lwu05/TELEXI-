using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Telexi.Models;
using Telexi.Services;

namespace Telexi.Controllers;

[Route("api/maps")]
[EnableRateLimiting("maps")]
[RequestSizeLimit(2048)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class MapsController : Controller
{
    private readonly VietmapClient _maps;
    private readonly QuoteService _quotes;
    private readonly VerifiedMapPoint _verifiedPoints;

    public MapsController(VietmapClient maps, QuoteService quotes, VerifiedMapPoint verifiedPoints)
    {
        _maps = maps;
        _quotes = quotes;
        _verifiedPoints = verifiedPoints;
    }

    [HttpPost("search"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Search([FromBody] MapSearchRequest? request, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid || request?.Text is null || request.Text.Trim().Length is < 2 or > 120) return BadRequest();
        var focus = new MapPointRequest { Lat = request.FocusLat ?? 15.1205, Lng = request.FocusLng ?? 108.7923 };
        var matches = await _maps.SearchAsync(request.Text.Trim(), focus, cancellationToken);
        return matches is null ? StatusCode(503, new { message = "Tìm địa chỉ tạm thời không khả dụng." }) : Ok(matches);
    }

    [HttpPost("place"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Place([FromBody] MapPlaceRequest? request, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid || request?.RefId is null || request.RefId.Length is < 5 or > 512) return BadRequest();
        var place = await _maps.PlaceAsync(request.RefId, cancellationToken);
        return place is null ? StatusCode(503, new { message = "Không tìm được tọa độ địa chỉ." })
            : Ok(new { place.Display, place.Lat, place.Lng, Proof = _verifiedPoints.Issue(place) });
    }

    [HttpPost("reverse"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Reverse([FromBody] MapPointRequest? request, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid || !VietmapClient.IsVietnamPoint(request)) return BadRequest();
        var place = await _maps.ReverseAsync(request!, cancellationToken);
        return place is null ? StatusCode(503, new { message = "Không tìm được địa chỉ tại vị trí này." })
            : Ok(new { place.Display, place.Lat, place.Lng, Proof = _verifiedPoints.Issue(place) });
    }

    [HttpPost("route"), ValidateAntiForgeryToken]
    [RequestSizeLimit(8192)]
    public async Task<IActionResult> Route([FromBody] MapRouteRequest? request, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid || request is null || !VietmapClient.IsVietnamPoint(request.Pickup) || !VietmapClient.IsVietnamPoint(request.Dropoff))
            return BadRequest();
        if (request.ServiceType is not ("4-seater" or "7-seater")
            || request.PickupLocation?.Length > 200 || request.DropoffLocation?.Length > 200
            || (request.PickupTime is { } time && (time < DateTimeOffset.UtcNow.AddDays(-1)
                || time > DateTimeOffset.UtcNow.AddDays(31))))
            return BadRequest();
        if (!_verifiedPoints.IsValid(request.Pickup, request.PickupLocation)
            || !_verifiedPoints.IsValid(request.Dropoff, request.DropoffLocation))
            return BadRequest(new { message = "Vị trí đã thay đổi. Vui lòng chọn lại địa chỉ trên bản đồ." });
        var result = await _quotes.EstimateAsync(request, cancellationToken);
        return result.Route is null
            ? StatusCode(503, new { message = "Tuyến đường tạm thời không khả dụng." })
            : Ok(new
            {
                result.Route.DistanceKm,
                result.Route.DurationMinutes,
                result.Route.EncodedPoints,
                ReturnDistanceKm = result.ReturnRoute?.DistanceKm,
                ReturnDurationMinutes = result.ReturnRoute?.DurationMinutes,
                TotalDistanceKm = request.IsRoundTrip
                    ? result.ReturnRoute is { } back ? result.Route.DistanceKm + back.DistanceKm : (decimal?)null
                    : result.Route.DistanceKm,
                QuoteLow = result.Price?.Low,
                QuoteHigh = result.Price?.High
            });
    }
}

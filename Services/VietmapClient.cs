using System.Globalization;
using System.Text.Json;
using Telexi.Models;

namespace Telexi.Services;

public sealed record MapLocation(string Display, double Lat, double Lng);
public sealed record MapSuggestion(string Display, string RefId);
public sealed record MapRoute(decimal DistanceKm, int DurationMinutes, string? EncodedPoints);

public sealed class VietmapClient
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(8),
        MaxResponseContentBufferSize = 1_000_000
    };
    private readonly string? _key;
    private readonly SemaphoreSlim _requests = new(16, 16);

    public VietmapClient(IConfiguration configuration) => _key = configuration["SiteSettings:VietmapApiKey"];
    public bool IsConfigured => !string.IsNullOrWhiteSpace(_key);

    public static bool IsVietnamPoint(MapPointRequest? point) =>
        point is not null && double.IsFinite(point.Lat) && double.IsFinite(point.Lng)
        && point.Lat is >= 7 and <= 24 && point.Lng is >= 102 and <= 118;

    public async Task<IReadOnlyList<MapSuggestion>?> SearchAsync(string text, MapPointRequest? focus, CancellationToken cancellationToken)
    {
        if (text.Length is < 2 or > 120 || text.Any(char.IsControl)) return [];
        var latitude = IsVietnamPoint(focus) ? focus!.Lat : 15.1205;
        var longitude = IsVietnamPoint(focus) ? focus!.Lng : 108.7923;
        var query = $"text={Uri.EscapeDataString(text)}&focus={Number(latitude)},{Number(longitude)}&display_type=5";
        using var json = await FetchAsync("autocomplete/v4", query, cancellationToken);
        if (json is null || json.RootElement.ValueKind != JsonValueKind.Array) return null;
        return json.RootElement.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Object)
            .Select(item => new MapSuggestion(ReadString(item, "display"), ReadString(item, "ref_id")))
            .Where(item => item.Display.Length is > 0 and <= 250 && item.RefId.Length is > 0 and <= 512)
            .OrderByDescending(item => item.Display.Contains("Quảng Ngãi", StringComparison.OrdinalIgnoreCase))
            .Take(8).ToArray();
    }

    public async Task<MapLocation?> PlaceAsync(string refId, CancellationToken cancellationToken)
    {
        if (refId.Length is < 5 or > 512 || refId.Any(char.IsControl)) return null;
        using var json = await FetchAsync("place/v4", $"refid={Uri.EscapeDataString(refId)}", cancellationToken);
        return json is null ? null : ParseLocation(json.RootElement);
    }

    public async Task<MapLocation?> ReverseAsync(MapPointRequest point, CancellationToken cancellationToken)
    {
        if (!IsVietnamPoint(point)) return null;
        var query = $"lat={Number(point.Lat)}&lng={Number(point.Lng)}&display_type=5";
        using var json = await FetchAsync("reverse/v4", query, cancellationToken);
        if (json is null || json.RootElement.ValueKind != JsonValueKind.Array || json.RootElement.GetArrayLength() == 0)
            return null;
        return ParseLocation(json.RootElement[0]);
    }

    public async Task<MapRoute?> RouteAsync(MapPointRequest pickup, MapPointRequest dropoff, CancellationToken cancellationToken)
    {
        if (!IsVietnamPoint(pickup) || !IsVietnamPoint(dropoff)) return null;
        var query = $"vehicle=car&points_encoded=true&point={Number(pickup.Lat)},{Number(pickup.Lng)}&point={Number(dropoff.Lat)},{Number(dropoff.Lng)}";
        using var json = await FetchAsync("route/v4", query, cancellationToken);
        if (json is null || !json.RootElement.TryGetProperty("paths", out var paths)
            || paths.ValueKind != JsonValueKind.Array || paths.GetArrayLength() == 0)
            return null;

        var path = paths[0];
        if (!path.TryGetProperty("distance", out var distanceValue) || distanceValue.ValueKind != JsonValueKind.Number
            || !distanceValue.TryGetDecimal(out var meters) || meters is <= 0 or > 2_000_000
            || !path.TryGetProperty("time", out var timeValue) || timeValue.ValueKind != JsonValueKind.Number
            || !timeValue.TryGetInt64(out var milliseconds) || milliseconds is <= 0 or > 604_800_000)
            return null;
        var encoded = ReadString(path, "points");
        return new MapRoute(Math.Round(meters / 1000m, 2, MidpointRounding.AwayFromZero),
            (int)Math.Ceiling(milliseconds / 60_000d), encoded.Length <= 200_000 ? encoded : null);
    }

    private async Task<JsonDocument?> FetchAsync(string endpoint, string query, CancellationToken cancellationToken)
    {
        if (!IsConfigured) return null;
        if (!await _requests.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken)) return null;
        var uri = $"https://maps.vietmap.vn/api/{endpoint}?apikey={Uri.EscapeDataString(_key!)}&{query}";
        try
        {
            using var response = await Client.GetAsync(uri, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            return await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 32 }, cancellationToken);
        }
        catch (HttpRequestException) { return null; }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
        finally { _requests.Release(); }
    }

    private static MapLocation? ParseLocation(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("lat", out var latValue)
            || !item.TryGetProperty("lng", out var lngValue)
            || latValue.ValueKind != JsonValueKind.Number || lngValue.ValueKind != JsonValueKind.Number
            || !latValue.TryGetDouble(out var lat) || !lngValue.TryGetDouble(out var lng))
            return null;
        var point = new MapPointRequest { Lat = lat, Lng = lng };
        var display = ReadString(item, "display");
        return IsVietnamPoint(point) && display.Length is > 0 and <= 250 ? new MapLocation(display, lat, lng) : null;
    }

    private static string ReadString(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? string.Empty : string.Empty;

    private static string Number(double number) => number.ToString("0.######", CultureInfo.InvariantCulture);
}

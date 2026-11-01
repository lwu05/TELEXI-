using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Telexi.Models;

namespace Telexi.Services;

public sealed class VerifiedMapPoint
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);
    private readonly IDataProtector _protector;

    private sealed record Payload(double Lat, double Lng, string DisplayDigest, DateTimeOffset IssuedAt);

    public VerifiedMapPoint(IDataProtectionProvider provider) =>
        _protector = provider.CreateProtector("Telexi.VerifiedMapPoint.v1");

    public string Issue(MapLocation location) => _protector.Protect(JsonSerializer.Serialize(
        new Payload(location.Lat, location.Lng, Digest(InputRules.Clean(location.Display)), DateTimeOffset.UtcNow)));

    public bool IsValid(MapPointRequest? point, string? display)
    {
        if (point?.Proof is not { Length: > 0 and <= 2048 } || !VietmapClient.IsVietnamPoint(point)
            || string.IsNullOrWhiteSpace(display))
            return false;

        try
        {
            var payload = JsonSerializer.Deserialize<Payload>(_protector.Unprotect(point.Proof));
            if (payload is null) return false;
            var age = DateTimeOffset.UtcNow - payload.IssuedAt;
            return age >= TimeSpan.Zero && age <= Lifetime
                && payload.Lat == point.Lat && payload.Lng == point.Lng
                && string.Equals(payload.DisplayDigest, Digest(InputRules.Clean(display)), StringComparison.Ordinal);
        }
        catch (CryptographicException) { return false; }
        catch (FormatException) { return false; }
        catch (JsonException) { return false; }
    }

    public static MapPointRequest WithoutProof(MapPointRequest point) =>
        new() { Lat = point.Lat, Lng = point.Lng };

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

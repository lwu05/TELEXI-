using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Telexi.Models;

public static partial class BookingCode
{
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    // Eight base-32 characters keep 40 random bits while making the code easier to read aloud.
    public static string Create(DateTimeOffset createdAt)
    {
        var random = RandomNumberGenerator.GetBytes(5);
        ulong value = 0;
        foreach (var item in random) value = (value << 8) | item;

        Span<char> suffix = stackalloc char[8];
        for (var index = suffix.Length - 1; index >= 0; index--)
        {
            suffix[index] = Alphabet[(int)(value & 31)];
            value >>= 5;
        }

        return "TX" + createdAt.ToString("yyMMdd", System.Globalization.CultureInfo.InvariantCulture) + new string(suffix);
    }

    // Existing bookings retain their original codes and Telegram buttons.
    public static bool IsValid(string code) => NewCodePattern().IsMatch(code) || LegacyCodePattern().IsMatch(code);

    [GeneratedRegex("^TX[0-9]{6}[A-HJ-NP-Z2-9]{8}$", RegexOptions.CultureInvariant)]
    private static partial Regex NewCodePattern();

    [GeneratedRegex("^TX[0-9]{8}[0-9A-F]{12}$", RegexOptions.CultureInvariant)]
    private static partial Regex LegacyCodePattern();
}

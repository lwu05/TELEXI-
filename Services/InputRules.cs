using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Telexi.Services;

public static partial class InputRules
{
    [GeneratedRegex("^(?:03[2-9]|05[2689]|07[06789]|08[1-9]|09[0-9])[0-9]{7}$")]
    private static partial Regex MobilePattern();

    public static bool ValidPhone(string phone)
    {
        var normalized = phone.Replace(" ", "").Replace(".", "").Replace("-", "")
            .Replace("(", "").Replace(")", "");
        if (normalized.StartsWith("+84", StringComparison.Ordinal)) normalized = "0" + normalized[3..];
        else if (normalized.StartsWith("84", StringComparison.Ordinal)) normalized = "0" + normalized[2..];
        return MobilePattern().IsMatch(normalized);
    }

    public static string Clean(string value) => value.Trim().Normalize(NormalizationForm.FormC);

    public static bool ValidSingleLine(string value, int min, int max)
    {
        var cleaned = Clean(value);
        return cleaned.Length >= min && cleaned.Length <= max && !cleaned.Any(character =>
            char.IsControl(character) || CharUnicodeInfo.GetUnicodeCategory(character) is
                UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);
    }
}

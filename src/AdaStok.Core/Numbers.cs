using System.Globalization;
using System.Text.RegularExpressions;

namespace AdaStok.Core;

/// <summary>
/// Reads and writes quantities in the number format of the business, not the language of the reader.
/// 1.250 is one thousand two hundred fifty in Indonesian format and one and a quarter in English format.
/// </summary>
public static partial class Numbers
{
    [GeneratedRegex(@"^(\d{1,3}(\.\d{3})+|\d+)(,\d+)?$")]
    private static partial Regex Indonesian();

    [GeneratedRegex(@"^(\d{1,3}(,\d{3})+|\d+)(\.\d+)?$")]
    private static partial Regex English();

    /// <summary>Null when the text is not a plain number in this format. It never guesses.</summary>
    public static decimal? Parse(string? text, string locale)
    {
        text = text?.Trim() ?? "";
        var comma = locale == "id-ID";
        if (text.Length is 0 or > 30 || !(comma ? Indonesian() : English()).IsMatch(text)) return null;
        var plain = comma ? text.Replace(".", "").Replace(',', '.') : text.Replace(",", "");
        return decimal.TryParse(plain, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    public static string Format(decimal value, string locale) => value.ToString("#,0.######", CultureInfo.GetCultureInfo(locale));
}

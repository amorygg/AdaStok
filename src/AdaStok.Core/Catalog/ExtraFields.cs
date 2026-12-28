using System.Globalization;
using System.Text.RegularExpressions;

namespace AdaStok.Core.Catalog;

public enum FieldType { Text, Choice, Number, Date, YesNo }

/// <summary>
/// One thing a business wants to know about its items, such as a shelf note or a delivery route. The key never changes,
/// so the business can rename the field in either language without touching what is stored.
/// </summary>
public sealed record ExtraField(string Key, string? NameId, string? NameEn, FieldType Type, bool Required, IReadOnlyList<string> Choices)
{
    /// <summary>The name in the reader's language, or in the other one when the business gave only that.</summary>
    public string Name(string language) => (language == "id" ? NameId ?? NameEn : NameEn ?? NameId)!;
}

/// <summary>
/// Reads and checks extra values. They describe an item and are stored as plain text in one fixed form per type.
/// Quantities, prices and stock never go through here.
/// </summary>
public static partial class ExtraFields
{
    /// <summary>Counts hidden fields too, because their values are kept.</summary>
    public const int MostFields = 20;
    public const int MostChoices = 50;
    public const int TextLimit = 200;
    public const string Prefix = "x-";

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NotInKeys();

    /// <summary>An empty text means nobody filled it in, which is not the same as zero or no.</summary>
    public static Outcome<string?> Read(ExtraField field, string? typed, string locale)
    {
        var text = Variants.Clean(typed);
        if (text.Length == 0) return field.Required ? Wrong(field, "extra_required") : (string?)null;
        switch (field.Type)
        {
            case FieldType.Choice:
                return field.Choices.Contains(text) ? text : Wrong(field, "extra_choice");
            case FieldType.Number:
                if (Numbers.Parse(text, locale) is not { } number) return Error.Invalid("number_format", Prefix + field.Key) with { Names = [locale] };
                return number < Units.Limit && Units.Fits(number, Units.StoredScale) ? number.ToString("0.######", CultureInfo.InvariantCulture) : Wrong(field, "extra_number");
            case FieldType.Date:
                return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? text : Wrong(field, "extra_date");
            case FieldType.YesNo:
                return text is "yes" or "no" ? text : Wrong(field, "extra_choice");
            default:
                return text.Length <= TextLimit && !text.Any(char.IsControl) ? text : Wrong(field, "extra_long");
        }
    }

    /// <summary>
    /// Reads a whole form. What is stored under fields the form does not show, because they are hidden now, stays as it was.
    /// </summary>
    public static Outcome<Dictionary<string, string>> ReadAll(IReadOnlyList<ExtraField> fields, IReadOnlyDictionary<string, string> typed, IReadOnlyDictionary<string, string> stored, string locale)
    {
        var next = new Dictionary<string, string>(stored);
        foreach (var field in fields)
        {
            var read = Read(field, typed.GetValueOrDefault(field.Key), locale);
            if (!read.Ok) return read.Error!;
            if (read.Value is { } value) next[field.Key] = value; else next.Remove(field.Key);
        }
        return next;
    }

    /// <summary>The first field that keeps an item from being in use: a required value is missing, or a choice no longer exists.</summary>
    public static ExtraField? Unfinished(IReadOnlyList<ExtraField> fields, IReadOnlyDictionary<string, string> stored) =>
        fields.FirstOrDefault(f => stored.TryGetValue(f.Key, out var value) ? f.Type == FieldType.Choice && !f.Choices.Contains(value) : f.Required);

    /// <summary>Makes a key from the first name, such as route_group. A later rename keeps it.</summary>
    public static string KeyFor(string name, IReadOnlyCollection<string> taken)
    {
        var plain = NotInKeys().Replace(name.ToLowerInvariant(), "_").Trim('_');
        var key = plain.Length == 0 ? "field" : plain[..Math.Min(plain.Length, 36)].TrimEnd('_');
        for (var (next, n) = (key, 2); ; next = $"{key}_{n++}") if (!taken.Contains(next)) return next;
    }

    /// <summary>Names holds the field's name in Indonesian and in English, so the message can use the reader's language.</summary>
    public static Error Wrong(ExtraField field, string code) => Error.Invalid(code, Prefix + field.Key) with { Names = [field.Name("id"), field.Name("en")] };
}

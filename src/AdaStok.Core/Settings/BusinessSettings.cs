using AdaStok.Core.Access;

namespace AdaStok.Core.Settings;

public static class Modules
{
    public const string Catalog = "catalog";
    public const string DirectReceipt = "direct_receipt";
    public const string DirectIssue = "direct_issue";
    public const string Counts = "counts";
    public const string Reorder = "reorder";
    public const string Purchasing = "purchasing";
    public const string Reservations = "reservations";
    public const string Transfers = "transfers";
    public const string Returns = "returns";
    public const string Variants = "variants";
    public const string Labels = "labels";

    public static readonly IReadOnlyList<string> All =
        [Catalog, Variants, Labels, DirectReceipt, DirectIssue, Counts, Reorder, Purchasing, Reservations, Transfers, Returns];

    /// <summary>The work a person loses when the module is switched off.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> UsedBy = new Dictionary<string, string[]>
    {
        [Labels] = [Permissions.PrintLabels],
        [DirectReceipt] = [Permissions.Receive],
        [DirectIssue] = [Permissions.Issue],
        [Counts] = [Permissions.SubmitCount, Permissions.ApproveAdjustment],
        [Purchasing] = [Permissions.ManagePurchasing],
        [Reservations] = [Permissions.Reserve],
        [Transfers] = [Permissions.Move],
        [Returns] = [Permissions.StartReturn],
    };
}

public sealed record BusinessSettings(
    string Template, int TemplateVersion, string Currency, string TimeZone, string Locale,
    IReadOnlyList<string> EnabledModules, bool SeparateReviewer)
{
    public static readonly IReadOnlyList<string> Currencies = ["IDR", "MYR", "SGD", "USD"];
    public static readonly IReadOnlyList<string> Locales = ["id-ID", "en"];
    public static readonly IReadOnlyList<string> TimeZones =
        ["Asia/Jakarta", "Asia/Makassar", "Asia/Jayapura", "Asia/Kuala_Lumpur", "Asia/Singapore", "Etc/UTC"];

    public IReadOnlyList<Error> Validate()
    {
        var errors = new List<Error>();
        if (!Currencies.Contains(Currency)) errors.Add(Error.Invalid("unknown_currency", nameof(Currency)));
        if (!Locales.Contains(Locale)) errors.Add(Error.Invalid("unknown_locale", nameof(Locale)));
        if (!TimeZones.Contains(TimeZone)) errors.Add(Error.Invalid("unknown_time_zone", nameof(TimeZone)));
        if (EnabledModules.Except(Modules.All).Any()) errors.Add(Error.Invalid("unknown_module", nameof(EnabledModules)));
        if (!Has(Modules.Catalog)) errors.Add(Error.Invalid("catalog_required", nameof(EnabledModules)));
        if (Has(Modules.Reservations) && !Has(Modules.DirectIssue)) errors.Add(Error.Invalid("reservations_need_issue", nameof(EnabledModules)));
        if (Has(Modules.Returns) && !Has(Modules.DirectIssue)) errors.Add(Error.Invalid("returns_need_issue", nameof(EnabledModules)));
        return errors;
    }

    public bool Has(string module) => EnabledModules.Contains(module);

    /// <summary>Same modules in the same order, so equal choices compare and store equally.</summary>
    public BusinessSettings Normalize() => this with { EnabledModules = [.. EnabledModules.Distinct().OrderBy(IndexOf)] };

    public IReadOnlyList<SettingChange> ChangesTo(BusinessSettings next)
    {
        var changes = new List<SettingChange>();
        void Compare(string field, string before, string after) { if (before != after) changes.Add(new(field, before, after)); }
        Compare(nameof(Currency), Currency, next.Currency);
        Compare(nameof(TimeZone), TimeZone, next.TimeZone);
        Compare(nameof(Locale), Locale, next.Locale);
        Compare(nameof(SeparateReviewer), OnOff(SeparateReviewer), OnOff(next.SeparateReviewer));
        foreach (var module in Modules.All)
            Compare($"module:{module}", OnOff(Has(module)), OnOff(next.Has(module)));
        return changes;
    }

    private static string OnOff(bool value) => value ? "on" : "off";

    private static int IndexOf(string module)
    {
        for (var i = 0; i < Modules.All.Count; i++) if (Modules.All[i] == module) return i;
        return int.MaxValue;
    }
}

public sealed record SettingChange(string Field, string Before, string After);

/// <summary>Starting choices copied into revision 1. Editing a template never changes an existing business.</summary>
public sealed record BusinessTemplate(string Key, int Version, bool SuggestSeparateReviewer, IReadOnlyList<string> EnabledModules)
{
    public static readonly IReadOnlyList<BusinessTemplate> All =
    [
        new("retail", 1, false, [Modules.Catalog, Modules.DirectReceipt, Modules.DirectIssue, Modules.Counts, Modules.Reorder]),
        new("wholesale", 1, true, [Modules.Catalog, Modules.DirectIssue, Modules.Counts, Modules.Reorder, Modules.Purchasing, Modules.Reservations, Modules.Transfers]),
        new("clothing", 1, false, [Modules.Catalog, Modules.Variants, Modules.Labels, Modules.DirectReceipt, Modules.DirectIssue, Modules.Counts, Modules.Returns]),
    ];

    public static BusinessTemplate? Find(string key) => All.FirstOrDefault(t => t.Key == key);

    /// <summary>Review starts off because a new business has one person. The owner turns it on once a second reviewer joins.</summary>
    public BusinessSettings Start(string currency, string timeZone, string locale) =>
        new BusinessSettings(Key, Version, currency, timeZone, locale, EnabledModules, SeparateReviewer: false).Normalize();
}

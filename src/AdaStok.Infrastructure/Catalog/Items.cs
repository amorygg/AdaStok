using System.Text.RegularExpressions;
using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Catalog;

public sealed record NewItem(string? Name, string? Category, string? Code, string? BaseUnit, int Scale,
    IReadOnlyDictionary<string, string>? Variants = null, string? PackLabel = null, decimal? PackFactor = null, string? PackCode = null, IReadOnlyDictionary<string, string>? Extras = null);

public sealed record ItemRow(Guid Id, string Code, string Name, string? Category, IReadOnlyDictionary<string, string> Options, string BaseUnit, bool Active);
public sealed record NewItemForm(IReadOnlyList<ExtraField> Fields);
public sealed record CodeView(Guid Id, string Code, CodeOrigin Origin, bool Shared);
public sealed record PackView(Guid Id, string Label, bool IsBase, decimal Factor, int EntryScale, DateTimeOffset CreatedAt, DateTimeOffset? RetiredAt, Guid? ReplacesId, IReadOnlyList<CodeView> Codes);
public sealed record ItemView(ItemRow Item, Guid ProductId, IReadOnlyList<string> Axes, int Scale, IReadOnlyList<PackView> Packs, IReadOnlyList<ItemRow> Siblings, IReadOnlyList<ExtraValue> Extras);

/// <summary>One thing a scanned code can mean.</summary>
public sealed record Match(ItemRow Item, PackView Pack);

public sealed record LabelView(ItemRow Item, PackView Pack, string? Code);

/// <summary>
/// Exact holds what the text identifies: one entry is an answer, several need a person to choose.
/// Similar holds partial matches and is only filled when nothing is exact.
/// </summary>
public sealed record FindView(string? Text, IReadOnlyList<Match> Exact, IReadOnlyList<ItemRow> Similar, string? NextAfter);

public sealed partial class Items(TenantGate gate)
{
    public const int PageSize = 50;
    public const int VariantLimit = 100;
    private static readonly Needs ToRead = new(Permissions.ReadStock, Module: Modules.Catalog);
    private static readonly Needs ToEdit = new(Permissions.ManageCatalog, Reach.WholeBusiness, Module: Modules.Catalog);

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9 ._/+-]{0,59}$")]
    private static partial Regex SkuFormat();

    public Task<Visit<FindView>> FindAsync(Caller caller, Guid tenantId, string? text, string? after = null, CancellationToken cancel = default) =>
        gate.RunAsync<FindView>(caller, tenantId, ToRead, async scope =>
        {
            text = text?.Trim();
            if (string.IsNullOrEmpty(text))
            {
                var page = await RowsAsync(scope.Db.Skus.Where(s => after == null || string.Compare(s.CodeKey, after) > 0).OrderBy(s => s.CodeKey).Take(PageSize + 1), cancel);
                return new FindView(null, [], [.. page.Take(PageSize)], page.Count > PageSize ? page[PageSize - 1].Code.ToUpperInvariant() : null);
            }
            var exact = await ResolveAsync(scope.Db, text, cancel);
            if (exact.Count > 0) return new FindView(text, exact, [], null);

            var similar = await RowsAsync(Search(scope.Db, text).OrderByDescending(s => s.Active).ThenBy(s => s.CodeKey).Take(PageSize), cancel);
            return new FindView(text, [], similar, null);
        }, cancel);

    public Task<Visit<ItemView>> GetAsync(Caller caller, Guid tenantId, Guid skuId, CancellationToken cancel = default) =>
        gate.RunAsync<ItemView>(caller, tenantId, ToRead, async scope =>
        {
            var db = scope.Db;
            var sku = await db.Skus.AsNoTracking().Include(s => s.Product).SingleOrDefaultAsync(s => s.Id == skuId, cancel);
            if (sku is null) return Error.NotFound;
            var siblings = await RowsAsync(db.Skus.Where(s => s.ProductId == sku.ProductId && s.Id != skuId).OrderByDescending(s => s.Active).ThenBy(s => s.CodeKey).Take(VariantLimit), cancel);
            return new ItemView(ToRow(sku), sku.ProductId, sku.Product.Axes, sku.Scale, (await PacksAsync(db, [skuId], cancel))[skuId], siblings, Fields.Values(await Fields.ActiveAsync(db, cancel), sku.Extras));
        }, cancel);

    /// <summary>What to print for one pack. Code is empty until an owner makes one, because staff cannot issue codes.</summary>
    public Task<Visit<LabelView>> LabelAsync(Caller caller, Guid tenantId, Guid skuId, Guid packId, CancellationToken cancel = default) =>
        gate.RunAsync<LabelView>(caller, tenantId, new(Permissions.PrintLabels, Module: Modules.Labels), async scope =>
        {
            var item = (await RowsAsync(scope.Db.Skus.Where(s => s.Id == skuId), cancel)).SingleOrDefault();
            if (item is null || (await PacksAsync(scope.Db, [skuId], cancel))[skuId].SingleOrDefault(p => p.Id == packId) is not { } pack) return Error.NotFound;
            return new LabelView(item, pack, pack.Codes.FirstOrDefault(c => c.Origin == CodeOrigin.Internal)?.Code);
        }, cancel);

    /// <summary>Checks that the person may edit the catalog, before a form is shown or its numbers are read. Returns the extra fields to ask for.</summary>
    public Task<Visit<NewItemForm>> ToAddAsync(Caller caller, Guid tenantId, CancellationToken cancel = default) =>
        gate.RunAsync<NewItemForm>(caller, tenantId, ToEdit, async scope => new NewItemForm(await Fields.ActiveAsync(scope.Db, cancel)), cancel);

    /// <summary>Adds a product with one SKU, or with every combination of the given sizes, colors or materials.</summary>
    public Task<Visit<Guid>> AddAsync(Caller caller, Guid tenantId, NewItem form, CancellationToken cancel = default) =>
        gate.RunAsync<Guid>(caller, tenantId, ToEdit, async scope =>
        {
            var name = Variants.Clean(form.Name);
            if (name.Length is 0 or > 200) return Error.Invalid("item_name_required", "Name");
            var category = Variants.Clean(form.Category);
            if (category.Length > 100) return Error.Invalid("name_required", "Category");
            if (Units.Find(form.BaseUnit) is not { } unit) return Error.Invalid("unit_required", "BaseUnit");
            if (form.Scale < 0 || form.Scale > unit.MaxScale) return Error.Invalid("scale_range", "Scale");

            var axes = (form.Variants ?? new Dictionary<string, string>()).Where(v => Axes.All.Contains(v.Key))
                .Select(v => (Axis: v.Key, Values: Variants.Values(v.Value))).Where(v => v.Values.Count > 0).OrderBy(v => Axes.All.ToList().IndexOf(v.Axis)).ToList();
            if (axes.Count > 0 && !scope.Settings.Modules.Contains(Modules.Variants)) return Error.Invalid("variants_off", "Name");
            if (axes.Aggregate(1L, (n, a) => n * a.Values.Count) > VariantLimit) return Error.Invalid("too_many_variants", axes[0].Axis);
            if (axes.SelectMany(a => a.Values).Any(v => v.Length > 60)) return Error.Invalid("option_long", axes[0].Axis);

            var extras = ExtraFields.ReadAll(await Fields.ToWriteAsync(scope.Db, tenantId, cancel), form.Extras ?? new Dictionary<string, string>(), new Dictionary<string, string>(), scope.Settings.Locale);
            if (!extras.Ok) return extras.Error!;

            var product = new Product { TenantId = tenantId, Id = Guid.CreateVersion7(), Name = name, Category = category.Length > 0 ? category : null, Axes = [.. axes.Select(a => a.Axis)], CreatedAt = scope.Now };
            scope.Db.Products.Add(product);
            var rows = Variants.Combine(axes).Select(o => (Options: o, Code: axes.Count == 0 ? (form.Code ?? "").Trim() : Variants.Code(form.Code ?? "", o.Values))).ToList();
            if (await CheckCodesAsync(scope.Db, [.. rows.Select(v => v.Code)], cancel) is { } wrong) return wrong;
            Guid? first = null;
            foreach (var (options, code) in rows)
            {
                var sku = AddSku(scope, product, code, unit.Key, form.Scale, options, extras.Value);
                first ??= sku.Id;
                if (Variants.Clean(form.PackLabel).Length == 0 && form.PackFactor is null) continue;
                // A printed code belongs to one variant, so it is only read for a product without variants.
                if (await AddPackAsync(scope, sku, form.PackLabel, form.PackFactor ?? 0, 0, null, cancel) is { Ok: false } bad) return bad.Error!;
                if (axes.Count == 0 && !string.IsNullOrWhiteSpace(form.PackCode)
                    && await AddCodeAsync(scope, scope.Db.Packs.Local.Single(p => p.SkuId == sku.Id && !p.IsBase), form.PackCode, false, cancel) is { } problem) return problem with { Field = "PackCode" };
            }
            return first!.Value;
        }, cancel);

    /// <summary>Adds the combinations a product does not have yet. Existing variants stay as they are.</summary>
    public Task<Visit<int>> AddVariantsAsync(Caller caller, Guid tenantId, Guid skuId, string? prefix, IReadOnlyDictionary<string, string> values, CancellationToken cancel = default) =>
        gate.RunAsync<int>(caller, tenantId, ToEdit with { Module = Modules.Variants }, async scope =>
        {
            var model = await scope.Db.Skus.AsNoTracking().Include(s => s.Product).SingleOrDefaultAsync(s => s.Id == skuId, cancel);
            if (model is null) return Error.NotFound;
            var product = model.Product;
            if (product.Axes.Length == 0) return Error.Conflict("no_variants");
            var axes = product.Axes.Select(a => (Axis: a, Values: Variants.Values(values.GetValueOrDefault(a)))).ToList();
            if (axes.FirstOrDefault(a => a.Values.Count == 0) is { Axis: { } missing }) return Error.Invalid("option_required", missing);
            if (axes.Aggregate(1L, (n, a) => n * a.Values.Count) > VariantLimit) return Error.Invalid("too_many_variants", axes[0].Axis);
            if (axes.SelectMany(a => a.Values).Any(v => v.Length > 60)) return Error.Invalid("option_long", axes[0].Axis);

            var existing = await scope.Db.Skus.Where(s => s.ProductId == product.Id && s.Active).Select(s => s.OptionKey).ToHashSetAsync(cancel);
            var rows = Variants.Combine(axes).Where(o => !existing.Contains(Variants.Key(o))).Select(o => (Options: o, Code: Variants.Code(prefix ?? "", o.Values))).ToList();
            if (rows.Count == 0) return Error.Conflict("variants_exist");
            if (await CheckCodesAsync(scope.Db, [.. rows.Select(v => v.Code)], cancel) is { } wrong) return wrong;
            // New sizes start with the extra values of the one they were added from, so those have to be complete.
            if (ExtraFields.Unfinished(await Fields.ToWriteAsync(scope.Db, tenantId, cancel), model.Extras) is { } open) return ExtraFields.Wrong(open, "extra_first") with { Field = null };
            foreach (var (options, code) in rows) AddSku(scope, product, code, model.BaseUnit, model.Scale, options, model.Extras);
            return rows.Count;
        }, cancel);

    public Task<Visit<bool>> RenameAsync(Caller caller, Guid tenantId, Guid skuId, string? name, string? category, string? code, CancellationToken cancel = default) =>
        EditAsync<bool>(caller, tenantId, skuId, async (scope, sku) =>
        {
            var product = await scope.Db.Products.SingleAsync(p => p.Id == sku.ProductId, cancel);
            var (cleanName, cleanCategory, cleanCode) = (Variants.Clean(name), Variants.Clean(category), (code ?? "").Trim());
            if (cleanName.Length is 0 or > 200) return Error.Invalid("item_name_required", "Name");
            if (cleanCategory.Length > 100) return Error.Invalid("name_required", "Category");
            if (!SkuFormat().IsMatch(cleanCode)) return Error.Invalid("sku_format", "Code");
            var key = cleanCode.ToUpperInvariant();
            if (await scope.Db.Skus.AnyAsync(s => s.CodeKey == key && s.Id != skuId, cancel)) return Error.Conflict("sku_taken", "Code", [cleanCode]);
            var before = $"{sku.Code} {product.Name}";
            (product.Name, product.Category, sku.Code, sku.CodeKey) = (cleanName, cleanCategory.Length > 0 ? cleanCategory : null, cleanCode, key);
            if ($"{sku.Code} {product.Name}" is var after && after != before) scope.Audit("item.renamed", after, ("before", before));
            return true;
        }, cancel);

    /// <summary>Saves the extra values of one item. A size or color can have values of its own.</summary>
    public Task<Visit<bool>> DescribeAsync(Caller caller, Guid tenantId, Guid skuId, IReadOnlyDictionary<string, string> typed, CancellationToken cancel = default) =>
        EditAsync<bool>(caller, tenantId, skuId, async (scope, sku) =>
        {
            var fields = await Fields.ToWriteAsync(scope.Db, tenantId, cancel);
            var read = ExtraFields.ReadAll(fields, typed, sku.Extras, scope.Settings.Locale);
            if (!read.Ok) return read.Error!;
            await scope.Db.Entry(sku).Reference(s => s.Product).LoadAsync(cancel);
            Describe(scope, sku, read.Value, fields);
            return true;
        }, cancel);

    internal static void Describe(TenantScope scope, Sku sku, Dictionary<string, string> next, IReadOnlyList<ExtraField> fields)
    {
        // A line break cannot occur inside a value, so it separates before from after.
        var changes = fields.Select(f => (Field: f, Before: sku.Extras.GetValueOrDefault(f.Key), After: next.GetValueOrDefault(f.Key))).Where(c => c.Before != c.After)
            .Select(c => ($"{ExtraFields.Prefix}{c.Field.Name("id")}", $"{c.Before}\n{c.After}")).ToArray();
        if (changes.Length == 0) return;
        sku.Extras = next;
        scope.Audit("item.described", $"{sku.Code} {sku.Product.Name}", changes);
    }

    public Task<Visit<bool>> SetActiveAsync(Caller caller, Guid tenantId, Guid skuId, bool active, CancellationToken cancel = default) =>
        EditAsync<bool>(caller, tenantId, skuId, async (scope, sku) =>
        {
            if (sku.Active == active) return true;
            if (active && await scope.Db.Skus.AnyAsync(s => s.ProductId == sku.ProductId && s.OptionKey == sku.OptionKey && s.Active, cancel)) return Error.Conflict("variant_exists");
            if (active && ExtraFields.Unfinished(await Fields.ToWriteAsync(scope.Db, tenantId, cancel), sku.Extras) is { } open) return ExtraFields.Wrong(open, "extra_first") with { Field = null };
            sku.Active = active;
            scope.Audit(active ? "item.restored" : "item.archived", sku.Code);
            return true;
        }, cancel);

    public Task<Visit<Guid>> AddPackAsync(Caller caller, Guid tenantId, Guid skuId, string? label, decimal factor, int entryScale, string? printedCode = null, CancellationToken cancel = default) =>
        EditAsync<Guid>(caller, tenantId, skuId, async (scope, sku) =>
        {
            var pack = await AddPackAsync(scope, sku, label, factor, entryScale, null, cancel);
            if (!pack.Ok) return pack.Error!;
            if (!string.IsNullOrWhiteSpace(printedCode) && await AddCodeAsync(scope, pack.Value, printedCode, false, cancel) is { } problem) return problem with { Field = "PackCode" };
            return pack.Value.Id;
        }, cancel);

    /// <summary>
    /// The supplier now ships a different size. The old size is retired and a new one takes its name.
    /// When both carry the same printed code, a scan stops for a choice until the old boxes are gone.
    /// </summary>
    public Task<Visit<Guid>> ResizeAsync(Caller caller, Guid tenantId, Guid skuId, Guid packId, decimal factor, bool sameCodes, CancellationToken cancel = default) =>
        EditAsync<Guid>(caller, tenantId, skuId, async (scope, sku) =>
        {
            var old = await scope.Db.Packs.SingleOrDefaultAsync(p => p.Id == packId && p.SkuId == skuId, cancel);
            if (old is null) return Error.NotFound;
            if (old.IsBase || old.RetiredAt is not null) return Error.Conflict("pack_fixed");
            if (old.Factor == factor) return Error.Invalid("factor_same", "Factor");
            if (PackMath.CheckFactor(factor, old.EntryScale, sku.Scale) is { } bad) return bad;
            old.RetiredAt = scope.Now;
            await scope.Db.SaveChangesAsync(cancel);

            var next = NewPack(scope, sku, old.Label, factor, old.EntryScale, old.Id);
            scope.Db.Packs.Add(next);
            if (sameCodes)
                foreach (var code in await scope.Db.ItemCodes.Where(c => c.PackId == old.Id && c.EndedAt == null && c.Origin == CodeOrigin.Printed).Select(c => c.Code).ToListAsync(cancel))
                    scope.Db.ItemCodes.Add(NewCode(scope, next, code, CodeOrigin.Printed));
            scope.Audit("pack.resized", $"{sku.Code} {old.Label}", ("size", $"{Exact(old.Factor)} > {Exact(factor)}"));
            return next.Id;
        }, cancel);

    /// <summary>Stops a size from being bought. Its codes still resolve, because old goods may be counted or returned.</summary>
    public Task<Visit<bool>> RetirePackAsync(Caller caller, Guid tenantId, Guid skuId, Guid packId, CancellationToken cancel = default) =>
        EditAsync<bool>(caller, tenantId, skuId, async (scope, sku) =>
        {
            var pack = await scope.Db.Packs.SingleOrDefaultAsync(p => p.Id == packId && p.SkuId == skuId, cancel);
            if (pack is null) return Error.NotFound;
            if (pack.IsBase) return Error.Conflict("pack_fixed");
            if (pack.RetiredAt is not null) return true;
            pack.RetiredAt = scope.Now;
            scope.Audit("pack.retired", $"{sku.Code} {pack.Label}", ("size", Exact(pack.Factor)));
            return true;
        }, cancel);

    /// <summary>Records a code printed by a supplier. Sharing it with another pack must be confirmed by the person adding it.</summary>
    public Task<Visit<bool>> AddCodeAsync(Caller caller, Guid tenantId, Guid skuId, Guid packId, string? code, bool shared, CancellationToken cancel = default) =>
        EditAsync<bool>(caller, tenantId, skuId, async (scope, sku) =>
        {
            var pack = await scope.Db.Packs.Include(p => p.Sku).SingleOrDefaultAsync(p => p.Id == packId && p.SkuId == skuId, cancel);
            if (pack is null) return Error.NotFound;
            return await AddCodeAsync(scope, pack, code, shared, cancel) is { } problem ? problem : true;
        }, cancel);

    /// <summary>Issues a code for labels the business prints itself. A retired size can get one too, to relabel old boxes still on a shelf.</summary>
    public Task<Visit<string>> IssueCodeAsync(Caller caller, Guid tenantId, Guid skuId, Guid packId, CancellationToken cancel = default) =>
        EditAsync<string>(caller, tenantId, skuId, async (scope, sku) =>
        {
            var pack = await scope.Db.Packs.SingleOrDefaultAsync(p => p.Id == packId && p.SkuId == skuId, cancel);
            if (pack is null) return Error.NotFound;
            if (await scope.Db.ItemCodes.FirstOrDefaultAsync(c => c.PackId == packId && c.Origin == CodeOrigin.Internal && c.EndedAt == null, cancel) is { } existing) return existing.Code;
            var last = await scope.Db.ItemCodes.Where(c => c.Origin == CodeOrigin.Internal).MaxAsync(c => (string?)c.Code, cancel);
            var sequence = last is null ? 1 : Ean13.SequenceOf(last) + 1;
            // A supplier code could already look like ours. Skip it, or one scan would mean two things.
            while (await scope.Db.ItemCodes.AnyAsync(c => c.Code == Ean13.FromSequence(sequence), cancel)) sequence++;
            var code = Ean13.FromSequence(sequence);
            scope.Db.ItemCodes.Add(NewCode(scope, pack, code, CodeOrigin.Internal));
            scope.Audit("code.issued", $"{sku.Code} {pack.Label}", ("code", code));
            return code;
        }, cancel);

    public Task<Visit<bool>> EndCodeAsync(Caller caller, Guid tenantId, Guid skuId, Guid codeId, CancellationToken cancel = default) =>
        EditAsync<bool>(caller, tenantId, skuId, async (scope, sku) =>
        {
            var code = await scope.Db.ItemCodes.Include(c => c.Pack).SingleOrDefaultAsync(c => c.Id == codeId && c.SkuId == skuId, cancel);
            if (code is null) return Error.NotFound;
            if (code.EndedAt is not null) return true;
            code.EndedAt = scope.Now;
            scope.Audit("code.ended", $"{sku.Code} {code.Pack.Label}", ("code", code.Code), ("size", Exact(code.Pack.Factor)));
            return true;
        }, cancel);

    /// <summary>Every word must appear somewhere, so "kaos merah m" finds the red M shirt.</summary>
    internal static IQueryable<Sku> Search(TenantDb db, string text)
    {
        var matches = db.Skus.AsQueryable();
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(6))
        {
            var like = $"%{word.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
            var option = $"%={like[1..]}";
            // One list of all that matches, joined once. Written as alternatives in one condition, a word that matches very
            // many codes made the database go through all of them again for every item.
            var found = db.Skus.Where(s => EF.Functions.ILike(s.Code, like) || EF.Functions.ILike(s.OptionKey, option)).Select(s => s.Id)
                .Concat(db.Skus.Where(s => EF.Functions.ILike(s.Product.Name, like)).Select(s => s.Id))
                .Concat(db.ItemCodes.Where(c => c.EndedAt == null && EF.Functions.ILike(c.Code, like)).Select(c => c.SkuId))
                .Concat(Fields.Matching(db, like));
            matches = matches.Where(s => found.Contains(s.Id));
        }
        return matches;
    }

    /// <summary>Everything an exact code or SKU can mean. Codes compare as text, so 001200 and 1200 stay different.</summary>
    internal static async Task<IReadOnlyList<Match>> ResolveAsync(TenantDb db, string text, CancellationToken cancel)
    {
        var key = text.ToUpperInvariant();
        var hits = await db.ItemCodes.AsNoTracking().Where(c => c.Code == text && c.EndedAt == null).Select(c => new { c.SkuId, c.PackId }).ToListAsync(cancel);
        var named = await db.Packs.AsNoTracking().Where(p => p.IsBase && p.Sku.CodeKey == key).Select(p => new { p.SkuId, PackId = p.Id }).ToListAsync(cancel);
        // A typed SKU names the item, not a pack. It adds a meaning only when the code did not already lead to that item.
        hits.AddRange(named.Where(n => hits.All(h => h.SkuId != n.SkuId)));
        if (hits.Count == 0) return [];
        var ids = hits.Select(h => h.SkuId).Distinct().ToList();
        var rows = (await RowsAsync(db.Skus.Where(s => ids.Contains(s.Id)), cancel)).ToDictionary(r => r.Id);
        var packs = await PacksAsync(db, ids, cancel);
        return [.. hits.Select(h => new Match(rows[h.SkuId], packs[h.SkuId].Single(p => p.Id == h.PackId))).OrderBy(m => m.Pack.RetiredAt is not null).ThenBy(m => m.Item.Code).ThenBy(m => m.Pack.Factor)];
    }

    internal static async Task<Dictionary<Guid, IReadOnlyList<PackView>>> PacksAsync(TenantDb db, IReadOnlyCollection<Guid> skuIds, CancellationToken cancel)
    {
        var packs = await db.Packs.AsNoTracking().Where(p => skuIds.Contains(p.SkuId)).ToListAsync(cancel);
        var codes = await db.ItemCodes.AsNoTracking().Where(c => skuIds.Contains(c.SkuId) && c.EndedAt == null)
            .Select(c => new { c.Id, c.PackId, c.Code, c.Origin, Shared = db.ItemCodes.Any(o => o.Code == c.Code && o.EndedAt == null && o.PackId != c.PackId) }).ToListAsync(cancel);
        return packs.GroupBy(p => p.SkuId).ToDictionary(g => g.Key, g => (IReadOnlyList<PackView>)
            [.. g.OrderBy(p => p.RetiredAt is not null).ThenByDescending(p => p.IsBase).ThenBy(p => p.Factor).ThenByDescending(p => p.CreatedAt).Select(p => new PackView(p.Id, p.Label, p.IsBase, p.Factor, p.EntryScale, p.CreatedAt, p.RetiredAt, p.ReplacesId,
                [.. codes.Where(c => c.PackId == p.Id).OrderBy(c => c.Code).Select(c => new CodeView(c.Id, c.Code, c.Origin, c.Shared))]))]);
    }

    internal static string Exact(decimal value) => value.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);

    private Task<Visit<T>> EditAsync<T>(Caller caller, Guid tenantId, Guid skuId, Func<TenantScope, Sku, Task<Outcome<T>>> work, CancellationToken cancel) =>
        gate.RunAsync<T>(caller, tenantId, ToEdit, async scope =>
        {
            // Two people editing one item take turns, so a box size cannot be replaced twice at once.
            var sku = await scope.Db.Skus.FromSql($"SELECT * FROM adastok.skus WHERE tenant_id = {tenantId} AND id = {skuId} FOR UPDATE").SingleOrDefaultAsync(cancel);
            return sku is null ? Error.NotFound : await work(scope, sku);
        }, cancel);

    internal static string? FirstBadCode(IEnumerable<string> codes) => codes.FirstOrDefault(c => !SkuFormat().IsMatch(c));

    /// <summary>For an import, after the caller checked that the code is free and well formed. Required extra fields stay empty and are listed as missing.</summary>
    internal static void AddCountedInPieces(TenantScope scope, string code, string name)
    {
        var product = new Product { TenantId = scope.TenantId, Id = Guid.CreateVersion7(), Name = name, CreatedAt = scope.Now };
        scope.Db.Products.Add(product);
        AddSku(scope, product, code, "piece", 0, new Dictionary<string, string>(), new Dictionary<string, string>());
    }

    private static async Task<Error?> CheckCodesAsync(TenantDb db, IReadOnlyList<string> codes, CancellationToken cancel)
    {
        if (codes.Any(c => !SkuFormat().IsMatch(c))) return Error.Invalid("sku_format", "Code");
        var keys = codes.Select(c => c.ToUpperInvariant()).ToList();
        var taken = await db.Skus.Where(s => keys.Contains(s.CodeKey)).OrderBy(s => s.CodeKey).Select(s => s.Code).Take(5).ToListAsync(cancel);
        taken.AddRange(codes.GroupBy(c => c.ToUpperInvariant()).Where(g => g.Count() > 1).Select(g => g.First()).Take(5));
        return taken.Count > 0 ? Error.Conflict("sku_taken", "Code", taken) : null;
    }

    private static Sku AddSku(TenantScope scope, Product product, string code, string unit, int scale, IReadOnlyDictionary<string, string> options, IReadOnlyDictionary<string, string> extras)
    {
        var sku = new Sku { TenantId = scope.TenantId, Id = Guid.CreateVersion7(), ProductId = product.Id, Code = code, CodeKey = code.ToUpperInvariant(), BaseUnit = unit, Scale = scale, Options = new(options), OptionKey = Variants.Key(options), Extras = new(extras), CreatedAt = scope.Now };
        scope.Db.Skus.Add(sku);
        scope.Db.Packs.Add(new Pack { TenantId = scope.TenantId, Id = Guid.CreateVersion7(), SkuId = sku.Id, Label = unit, LabelKey = unit.ToUpperInvariant(), IsBase = true, Factor = 1, EntryScale = scale, CreatedAt = scope.Now });
        scope.Audit("item.added", $"{code} {product.Name}", ("unit", unit));
        return sku;
    }

    private static async Task<Outcome<Pack>> AddPackAsync(TenantScope scope, Sku sku, string? label, decimal factor, int entryScale, Guid? replaces, CancellationToken cancel)
    {
        var clean = Variants.Clean(label);
        if (clean.Length is 0 or > 40) return Error.Invalid("pack_label_required", "PackLabel");
        if (PackMath.CheckFactor(factor, entryScale, sku.Scale) is { } bad) return bad with { Field = "PackFactor" };
        var key = clean.ToUpperInvariant();
        if (key == sku.BaseUnit.ToUpperInvariant() || await scope.Db.Packs.AnyAsync(p => p.SkuId == sku.Id && p.LabelKey == key && p.RetiredAt == null, cancel)) return Error.Conflict("pack_label_taken", "PackLabel");
        var pack = NewPack(scope, sku, clean, factor, entryScale, replaces);
        scope.Db.Packs.Add(pack);
        scope.Audit("pack.added", $"{sku.Code} {clean}", ("size", Exact(factor)));
        return pack;
    }

    private static async Task<Error?> AddCodeAsync(TenantScope scope, Pack pack, string? code, bool shared, CancellationToken cancel)
    {
        var clean = (code ?? "").Trim();
        if (clean.Length is 0 or > 64 || clean.Any(char.IsControl)) return Error.Invalid("code_required", "Code");
        var holders = await scope.Db.ItemCodes.Where(c => c.Code == clean && (c.EndedAt == null || c.Origin == CodeOrigin.Internal))
            .Select(c => new { c.PackId, c.Origin, c.EndedAt, Sku = c.Pack.Sku.Code, c.Pack.Label, c.Pack.Factor }).ToListAsync(cancel);
        if (holders.Any(h => h.PackId == pack.Id && h.EndedAt == null)) return Error.Conflict("code_already_here", "Code");
        // Labels printed here identify one pack for good. Only supplier codes can overlap.
        if (holders.Any(h => h.Origin == CodeOrigin.Internal)) return Error.Conflict("code_is_internal", "Code", [.. holders.Select(h => h.Sku).Distinct()]);
        if (holders.Count > 0 && !shared) return Error.Conflict("code_shared", "Code", [.. holders.Select(h => $"{h.Sku} {h.Label} ({Exact(h.Factor)})")]);
        scope.Db.ItemCodes.Add(NewCode(scope, pack, clean, CodeOrigin.Printed));
        scope.Audit("code.added", $"{pack.Sku?.Code ?? scope.Db.Skus.Local.Single(s => s.Id == pack.SkuId).Code} {pack.Label}", ("code", clean));
        return null;
    }

    private static Pack NewPack(TenantScope scope, Sku sku, string label, decimal factor, int entryScale, Guid? replaces) => new()
    {
        TenantId = scope.TenantId, Id = Guid.CreateVersion7(), SkuId = sku.Id, Label = label, LabelKey = label.ToUpperInvariant(),
        Factor = factor, EntryScale = entryScale, ReplacesId = replaces, CreatedAt = scope.Now,
    };

    private static ItemCode NewCode(TenantScope scope, Pack pack, string code, CodeOrigin origin) =>
        new() { TenantId = scope.TenantId, Id = Guid.CreateVersion7(), SkuId = pack.SkuId, PackId = pack.Id, Code = code, Origin = origin, AddedAt = scope.Now };

    private static ItemRow ToRow(Sku s) => new(s.Id, s.Code, s.Product.Name, s.Product.Category, s.Options, s.BaseUnit, s.Active);

    internal static async Task<List<ItemRow>> RowsAsync(IQueryable<Sku> skus, CancellationToken cancel) =>
        [.. (await skus.AsNoTracking().Include(s => s.Product).ToListAsync(cancel)).Select(ToRow)];
}

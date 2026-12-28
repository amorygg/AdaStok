using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Catalog;

/// <summary>What the person typed. The type is read only for a new field, because stored values are in the form of their type.</summary>
public sealed record FieldForm(string? NameId, string? NameEn, FieldType Type, bool Required, string? Choices);

/// <summary>Missing counts items in use without a value.</summary>
public sealed record FieldView(Guid Id, ExtraField Field, bool Active, int Missing);
public sealed record FieldList(IReadOnlyList<FieldView> Fields);
public sealed record FillView(Guid Id, ExtraField Field, IReadOnlyList<ItemRow> Items, int Missing);

public sealed record ExtraValue(ExtraField Field, string? Value);

/// <summary>Extra fields a business defines for its items. They are hidden rather than deleted, so no value is ever lost.</summary>
public sealed class Fields(TenantGate gate)
{
    public const int FillPage = 25;
    private static readonly Needs ToDefine = new(Permissions.PublishSettings, Reach.WholeBusiness, Module: Modules.Catalog);
    private static readonly Needs ToFill = new(Permissions.ManageCatalog, Reach.WholeBusiness, Module: Modules.Catalog);

    public Task<Visit<FieldList>> ListAsync(Caller caller, Guid tenantId, CancellationToken cancel = default) =>
        gate.RunAsync<FieldList>(caller, tenantId, ToDefine, async scope =>
        {
            var rows = await scope.Db.FieldDefinitions.AsNoTracking().OrderByDescending(f => f.Active).ThenBy(f => f.Id).ToListAsync(cancel);
            var missing = await scope.Db.Database.SqlQuery<MissingCount>($"""
                SELECT f.id AS field, count(s.id)::int AS items FROM adastok.field_definitions f
                JOIN adastok.skus s ON s.tenant_id = f.tenant_id AND s.active AND NOT jsonb_exists(s.extras, f.key) WHERE f.active GROUP BY f.id
                """).ToDictionaryAsync(m => m.Field, m => m.Items, cancel);
            return new FieldList([.. rows.Select(f => new FieldView(f.Id, ToField(f), f.Active, missing.GetValueOrDefault(f.Id)))]);
        }, cancel);

    /// <summary>Adds a field, or changes the names, the choices and whether it is required.</summary>
    public Task<Visit<Guid>> SaveAsync(Caller caller, Guid tenantId, Guid? fieldId, FieldForm form, CancellationToken cancel = default) =>
        ChangeAsync<Guid>(caller, tenantId, fieldId, async (scope, row, all) =>
        {
            var (nameId, nameEn) = (Named(form.NameId), Named(form.NameEn));
            if (nameId is null && nameEn is null || nameId?.Length > 60 || nameEn?.Length > 60) return Error.Invalid("extra_name", "NameId");
            // Two fields that read the same in either language could not be told apart on a form.
            var names = new[] { nameId, nameEn }.OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (all.Any(f => f.Active && f.Id != row?.Id && (f.NameId is { } id && names.Contains(id) || f.NameEn is { } en && names.Contains(en)))) return Error.Conflict("extra_name_taken", "NameId");

            var type = row?.Type ?? form.Type;
            var choices = type == FieldType.Choice ? Variants.Values(form.Choices) : [];
            if (type == FieldType.Choice && (choices.Count is < 2 or > ExtraFields.MostChoices || choices.Any(c => c.Length > 60))) return Error.Invalid("extra_choices", "Choices");
            if (row is null)
            {
                if (all.Count >= ExtraFields.MostFields) return Error.Conflict("extra_full");
                row = new FieldDefinition { TenantId = tenantId, Id = Guid.CreateVersion7(), Key = ExtraFields.KeyFor((nameId ?? nameEn)!, [.. all.Select(f => f.Key)]), NameId = nameId, NameEn = nameEn, Type = type, Required = form.Required, Choices = [.. choices], Active = true, CreatedAt = scope.Now };
                scope.Db.FieldDefinitions.Add(row);
                scope.Audit("field.added", (nameId ?? nameEn)!, ("required", form.Required ? "on" : "off"));
                return row.Id;
            }
            var gone = row.Choices.Except(choices).ToArray();
            var used = gone.Length == 0 ? [] : await scope.Db.Database.SqlQuery<string>($"SELECT DISTINCT extras ->> {row.Key} AS \"Value\" FROM adastok.skus WHERE active AND extras ->> {row.Key} = ANY ({gone})").ToListAsync(cancel);
            if (used.Count > 0) return Error.Conflict("extra_choice_used", "Choices", [.. used.Order()]);
            var before = (row.NameId, row.NameEn, row.Required, string.Join(", ", row.Choices));
            (row.NameId, row.NameEn, row.Required, row.Choices) = (nameId, nameEn, form.Required, [.. choices]);
            if (before != (nameId, nameEn, form.Required, string.Join(", ", choices))) scope.Audit("field.changed", (nameId ?? nameEn)!, ("required", form.Required ? "on" : "off"));
            return row.Id;
        }, cancel);

    /// <summary>Hides a field everywhere, or shows it again with the values it had.</summary>
    public Task<Visit<bool>> SetActiveAsync(Caller caller, Guid tenantId, Guid fieldId, bool active, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, fieldId, (scope, row, all) =>
        {
            if (row!.Active == active) return Task.FromResult<Outcome<bool>>(true);
            var names = new[] { row.NameId, row.NameEn }.OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (active && all.Any(f => f.Active && (f.NameId is { } id && names.Contains(id) || f.NameEn is { } en && names.Contains(en)))) return Task.FromResult<Outcome<bool>>(Error.Conflict("extra_name_taken"));
            row.Active = active;
            scope.Audit(active ? "field.shown" : "field.hidden", (row.NameId ?? row.NameEn)!);
            return Task.FromResult<Outcome<bool>>(true);
        }, cancel);

    /// <summary>Items in use that lack this value, so a new field can be filled in as a list instead of one item at a time.</summary>
    public Task<Visit<FillView>> ToFillAsync(Caller caller, Guid tenantId, Guid fieldId, CancellationToken cancel = default) =>
        gate.RunAsync<FillView>(caller, tenantId, ToFill, async scope =>
        {
            var row = await scope.Db.FieldDefinitions.AsNoTracking().SingleOrDefaultAsync(f => f.Id == fieldId && f.Active, cancel);
            if (row is null) return Error.NotFound;
            var lacking = Lacking(scope.Db, tenantId, row.Key);
            return new FillView(row.Id, ToField(row), await Items.RowsAsync(lacking.OrderBy(s => s.CodeKey).Take(FillPage), cancel), await lacking.CountAsync(cancel));
        }, cancel);

    /// <summary>Saves the rows that were filled in and leaves the empty ones for later. One wrong value saves nothing.</summary>
    public Task<Visit<int>> FillAsync(Caller caller, Guid tenantId, Guid fieldId, IReadOnlyDictionary<Guid, string> typed, CancellationToken cancel = default) =>
        gate.RunAsync<int>(caller, tenantId, ToFill, async scope =>
        {
            var filled = typed.Where(t => !string.IsNullOrWhiteSpace(t.Value)).ToDictionary();
            if (filled.Count == 0) return Error.Invalid("extra_nothing");
            var ids = filled.Keys.ToArray();
            var skus = await scope.Db.Skus.FromSql($"SELECT * FROM adastok.skus WHERE tenant_id = {tenantId} AND id = ANY ({ids}) ORDER BY id FOR UPDATE").Include(s => s.Product).ToListAsync(cancel);
            if (skus.Count != ids.Length || (await LockedAsync(scope.Db, tenantId, cancel)).SingleOrDefault(f => f.Id == fieldId && f.Active) is not { } row) return Error.NotFound;
            foreach (var sku in skus.OrderBy(s => s.CodeKey))
            {
                var read = ExtraFields.Read(ToField(row), filled[sku.Id], scope.Settings.Locale);
                if (!read.Ok) return read.Error! with { Field = $"v-{sku.Id}" };
                // Someone else filled this one in while the list was open. Their value stays.
                if (sku.Extras.ContainsKey(row.Key)) continue;
                Items.Describe(scope, sku, new(sku.Extras) { [row.Key] = read.Value! }, [ToField(row)]);
            }
            return skus.Count;
        }, cancel);

    internal static async Task<IReadOnlyList<ExtraField>> ActiveAsync(TenantDb db, CancellationToken cancel) =>
        [.. (await db.FieldDefinitions.AsNoTracking().Where(f => f.Active).OrderBy(f => f.Id).ToListAsync(cancel)).Select(ToField)];

    /// <summary>For saving values. The share lock keeps a choice from being removed while an item is being given it.</summary>
    internal static async Task<IReadOnlyList<ExtraField>> ToWriteAsync(TenantDb db, Guid tenantId, CancellationToken cancel) =>
        [.. (await LockedAsync(db, tenantId, cancel)).Where(f => f.Active).Select(ToField)];

    /// <summary>Items whose value contains the text. Only words and choices are searched, because "no" is not a search for every item without a lid.</summary>
    internal static IQueryable<Guid> Matching(TenantDb db, string like) =>
        db.Skus.FromSql($"""
            SELECT s.* FROM adastok.field_definitions f JOIN adastok.skus s ON s.tenant_id = f.tenant_id
            WHERE f.active AND f.type IN ('text', 'choice') AND s.extras ->> f.key ILIKE {like}
            """).Select(s => s.Id);

    internal static IReadOnlyList<ExtraValue> Values(IReadOnlyList<ExtraField> fields, IReadOnlyDictionary<string, string> stored) =>
        [.. fields.Select(f => new ExtraValue(f, stored.GetValueOrDefault(f.Key)))];

    private Task<Visit<T>> ChangeAsync<T>(Caller caller, Guid tenantId, Guid? fieldId, Func<TenantScope, FieldDefinition?, IReadOnlyList<FieldDefinition>, Task<Outcome<T>>> work, CancellationToken cancel) =>
        gate.RunAsync<T>(caller, tenantId, ToDefine with { AccessChange = true }, async scope =>
        {
            // The business row is locked by AccessChange, so two new fields cannot both take the last free place.
            var all = await scope.Db.FieldDefinitions.FromSql($"SELECT * FROM adastok.field_definitions WHERE tenant_id = {tenantId} ORDER BY id FOR UPDATE").ToListAsync(cancel);
            var row = all.SingleOrDefault(f => f.Id == fieldId);
            return fieldId is not null && row is null ? Error.NotFound : await work(scope, row, all);
        }, cancel);

    private static Task<List<FieldDefinition>> LockedAsync(TenantDb db, Guid tenantId, CancellationToken cancel) =>
        db.FieldDefinitions.FromSql($"SELECT * FROM adastok.field_definitions WHERE tenant_id = {tenantId} ORDER BY id FOR SHARE").AsNoTracking().ToListAsync(cancel);

    private static IQueryable<Sku> Lacking(TenantDb db, Guid tenantId, string key) =>
        db.Skus.FromSql($"SELECT * FROM adastok.skus WHERE tenant_id = {tenantId} AND active AND NOT jsonb_exists(extras, {key})");

    private static string? Named(string? text) => Variants.Clean(text) is { Length: > 0 } clean ? clean : null;
    private static ExtraField ToField(FieldDefinition f) => new(f.Key, f.NameId, f.NameEn, f.Type, f.Required, f.Choices);
    private sealed record MissingCount(Guid Field, int Items);
}

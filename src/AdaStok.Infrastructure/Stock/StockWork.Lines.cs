using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Stock;

/// <summary>Scanning, typing quantities and handing a draft to someone else.</summary>
public sealed partial class StockWork
{
    /// <summary>
    /// Finds what a code means and puts it on the draft. It never confirms anything. The scan key makes a doubled
    /// hardware signal count once, while a second deliberate scan carries a new key and counts again.
    /// </summary>
    public Task<Visit<ScanResult>> ScanAsync(Caller caller, Guid tenantId, Guid documentId, string? text, Guid scanKey, CancellationToken cancel = default) =>
        ChangeAsync<ScanResult>(caller, tenantId, documentId, async (scope, document) =>
        {
            text = text?.Trim() ?? "";
            if (text.Length == 0) return new ScanResult(ScanOutcome.Unknown, null, "", [], []);
            if (document.LastScanKey == scanKey) return new ScanResult(ScanOutcome.Repeated, null, text, [], []);
            document.LastScanKey = scanKey;
            var exact = await Items.ResolveAsync(scope.Db, text, cancel);
            // A typed item code says which item, not which pack. Offer its packs instead of assuming single pieces.
            if (exact is [{ Pack.IsBase: true } named] && !named.Pack.Codes.Any(c => c.Code == text))
            {
                var packs = (await Items.PacksAsync(scope.Db, [named.Item.Id], cancel))[named.Item.Id].Where(p => p.RetiredAt is null).ToList();
                if (packs.Count > 1) return new ScanResult(ScanOutcome.Choose, null, text, [.. packs.Select(p => new Match(named.Item, p))], []);
            }
            if (exact is [var only]) return await PutAsync(scope, document, only.Pack.Id, text, cancel);
            if (exact.Count > 1) return new ScanResult(ScanOutcome.Choose, null, text, exact, []);
            var rows = await Items.RowsAsync(Items.Search(scope.Db, text).Where(s => s.Active).OrderBy(s => s.CodeKey).Take(8), cancel);
            var all = await Items.PacksAsync(scope.Db, [.. rows.Select(r => r.Id)], cancel);
            return new ScanResult(ScanOutcome.Unknown, null, text, [], [.. rows.SelectMany(r => all[r.Id].Where(p => p.RetiredAt is null).Select(p => new Match(r, p)))]);
        }, cancel);

    /// <summary>Adds the pack a person picked after a code was unclear.</summary>
    public Task<Visit<ScanResult>> AddPackAsync(Caller caller, Guid tenantId, Guid documentId, Guid packId, Condition condition = Condition.Good, CancellationToken cancel = default) =>
        ChangeAsync<ScanResult>(caller, tenantId, documentId, (scope, document) => PutAsync(scope, document, packId, "", cancel, condition), cancel);

    /// <summary>
    /// Opens a second line for the part of a delivery that is damaged or refused. A broken piece in a box is not a
    /// broken box, so the person says which pack they mean when the item has more than one.
    /// </summary>
    public Task<Visit<ScanResult>> SplitAsync(Caller caller, Guid tenantId, Guid documentId, Guid lineId, Condition condition, CancellationToken cancel = default) =>
        ChangeAsync<ScanResult>(caller, tenantId, documentId, async (scope, document) =>
        {
            var skuId = await scope.Db.DocumentLines.Where(l => l.DocumentId == documentId && l.Id == lineId && !l.Removed).Select(l => (Guid?)l.SkuId).SingleOrDefaultAsync(cancel);
            if (skuId is not { } sku || !MayBe(document.Kind, condition) || condition == Condition.Good) return Error.NotFound;
            var packs = (await Items.PacksAsync(scope.Db, [sku], cancel))[sku].Where(p => p.RetiredAt is null).ToList();
            if (packs is [var only]) return await PutAsync(scope, document, only.Id, "", cancel, condition);
            var item = (await Items.RowsAsync(scope.Db.Skus.Where(s => s.Id == sku), cancel)).Single();
            return new ScanResult(ScanOutcome.Choose, null, item.Code, [.. packs.Select(p => new Match(item, p))], [], condition);
        }, cancel);

    /// <summary>Saves all typed quantities, or none when one of them cannot be read or would leave a fraction.</summary>
    public Task<Visit<bool>> SetQuantitiesAsync(Caller caller, Guid tenantId, Guid documentId, IReadOnlyDictionary<Guid, string> typed, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, documentId, async (scope, document) =>
        {
            var lines = await scope.Db.DocumentLines.Include(l => l.Pack).Include(l => l.Sku).Where(l => l.DocumentId == documentId && !l.Removed).ToListAsync(cancel);
            foreach (var line in lines.Where(l => typed.ContainsKey(l.Id)))
            {
                var text = typed[line.Id].Trim();
                if (text.Length == 0) { (line.Entered, line.Quantity) = (null, null); continue; }
                if (await IsCodeAsync(scope.Db, text, cancel)) return Error.Invalid("quantity_is_code", line.Id.ToString()) with { Names = [text] };
                if (Numbers.Parse(text, scope.Settings.Locale) is not { } entered) return Error.Invalid("number_format", line.Id.ToString()) with { Names = [scope.Settings.Locale] };
                var converted = PackMath.ToBase(entered, line.Factor, line.Pack.EntryScale, line.Sku.Scale);
                if (!converted.Ok) return Error.Invalid(converted.Error!.Code == "quantity_fraction" ? "line_fraction" : "quantity_range", line.Id.ToString());
                (line.Entered, line.Quantity) = (entered, converted.Value);
            }
            return true;
        }, cancel);

    public Task<Visit<bool>> RemoveLineAsync(Caller caller, Guid tenantId, Guid documentId, Guid lineId, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, documentId, async (scope, _) =>
        {
            var line = await scope.Db.DocumentLines.SingleOrDefaultAsync(l => l.DocumentId == documentId && l.Id == lineId, cancel);
            if (line is null) return Error.NotFound;
            line.Removed = true;
            return true;
        }, cancel);

    /// <summary>Takes back one scan: one pack less, or the line itself when the scan had just added it.</summary>
    public Task<Visit<bool>> UndoScanAsync(Caller caller, Guid tenantId, Guid documentId, Guid lineId, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, documentId, async (scope, _) =>
        {
            var line = await scope.Db.DocumentLines.SingleOrDefaultAsync(l => l.DocumentId == documentId && l.Id == lineId && !l.Removed, cancel);
            if (line is null) return Error.NotFound;
            if (line.Entered is > 1) (line.Entered, line.Quantity) = (line.Entered - 1, (line.Entered - 1) * line.Factor);
            else line.Removed = true;
            return true;
        }, cancel);

    public Task<Visit<bool>> SetScanModeAsync(Caller caller, Guid tenantId, Guid documentId, bool addsOne, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, documentId, (_, document) => { document.ScanAddsOne = addsOne; return Done<bool>(true); }, cancel);

    public Task<Visit<bool>> TakeOverAsync(Caller caller, Guid tenantId, Guid documentId, string? reason, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, documentId, (scope, document) =>
        {
            if (Variants.Clean(reason) is not { Length: > 0 and <= 300 } why) return Done<bool>(Error.Invalid("note_required", "TakeOverReason"));
            if (document.AssignedToId == scope.Member.Id) return Done<bool>(true);
            scope.Audit("work.taken_over", document.Number, ("from", document.AssignedTo.DisplayName), ("note", why), ("version", $"{document.Version}"));
            document.AssignedToId = scope.Member.Id;
            return Done<bool>(true);
        }, cancel, anyone: true);

    public Task<Visit<DocumentKind>> DiscardAsync(Caller caller, Guid tenantId, Guid documentId, CancellationToken cancel = default) =>
        ChangeAsync<DocumentKind>(caller, tenantId, documentId, async (scope, document) =>
        {
            document.State = DocumentState.Void;
            await ReleaseSlipAsync(scope, documentId, cancel);
            scope.Audit("work.discarded", document.Number);
            return document.Kind;
        }, cancel);

    /// <summary>
    /// A scanner types into whichever field has the cursor. Without this check, scanning the next box while a quantity
    /// is open would record its barcode as the amount.
    /// </summary>
    internal static async Task<bool> IsCodeAsync(TenantDb db, string text, CancellationToken cancel) =>
        text.All(char.IsAsciiDigit) && (text.Length >= 8 || text.Length > 1 && text[0] == '0' || await db.ItemCodes.AnyAsync(c => c.Code == text && c.EndedAt == null, cancel));

    /// <summary>What is refused from a transfer simply stays on the way, so only a supplier's delivery can have refused lines.</summary>
    private static bool MayBe(DocumentKind kind, Condition condition) => condition == Condition.Good || kind == DocumentKind.Receipt || kind == DocumentKind.Arrival && condition == Condition.Damaged;

    private async Task<Outcome<ScanResult>> PutAsync(TenantScope scope, Document document, Guid packId, string text, CancellationToken cancel, Condition condition = Condition.Good)
    {
        var pack = await scope.Db.Packs.AsNoTracking().Include(p => p.Sku).SingleOrDefaultAsync(p => p.Id == packId, cancel);
        if (pack is null || !MayBe(document.Kind, condition)) return Error.NotFound;
        if (document.Kind == DocumentKind.Receipt && !pack.Sku.Active) return Error.Conflict("item_not_received", names: [pack.Sku.Code]);
        var source = (await Sources.OfAsync(scope, document, cancel))?.Where(s => s.SkuId == pack.SkuId).ToList();
        // A supplier may bring something nobody ordered. It stays on the draft until the buyer adds it to the order.
        if (source is { Count: 0 } && document.OrderId is null) return Error.Conflict("not_on_source", names: [pack.Sku.Code]);
        var lines = await scope.Db.DocumentLines.Where(l => l.DocumentId == document.Id).ToListAsync(cancel);
        var one = document.ScanAddsOne && text.Length > 0;
        if (lines.FirstOrDefault(l => l.PackId == packId && l.Condition == condition && !l.Removed) is { } there)
        {
            if (!one) return new ScanResult(ScanOutcome.AlreadyThere, there.Id, text, [], []);
            (there.Entered, there.Quantity) = ((there.Entered ?? 0) + 1, ((there.Entered ?? 0) + 1) * there.Factor);
            return new ScanResult(ScanOutcome.AddedOne, there.Id, text, [], []);
        }
        if (lines.Count >= MostLines) return Error.Conflict("work_full");
        // One sale can hold an item twice, in boxes and in pieces. The part with the most left takes a new line.
        var from = source?.MaxBy(s => s.Left);
        Guid? aside = condition == Condition.Damaged ? await Places.QuarantineAsync(scope.Db, document.SiteId, cancel) : null;
        // A damaged piece of a delivery starts in the set-aside place. One from a transfer goes there from the truck.
        var at = document.ToPlaceId is null && aside is { } straight ? straight : from?.LocationId ?? document.PlaceId!.Value;
        var line = Ledger.NewLine(scope, document, lines.Select(l => l.LineNo).DefaultIfEmpty(0).Max() + 1, pack.SkuId, packId, pack.Factor, at, one ? 1 : null, from?.HoldId);
        (line.ToLocationId, line.Condition, line.SourceLineId, line.OrderLineId) = (document.ToPlaceId is null ? null : aside ?? document.ToPlaceId, condition, from?.LineId, from?.OrderLineId);
        scope.Db.DocumentLines.Add(line);
        return new ScanResult(one ? ScanOutcome.AddedOne : ScanOutcome.Added, line.Id, text, [], []);
    }
}

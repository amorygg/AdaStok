using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Stock;

/// <summary>A delivery that goods of unknown origin may have come from.</summary>
public sealed record DeliveryChoice(Guid LineId, string Supplier, string Number, string? SlipNo, DateOnly Day, decimal Left);

/// <summary>Supplier is empty when nobody knows the delivery. Deliveries then offers the ones that could be named.</summary>
public sealed record AsideRow(Guid LineId, ItemRow Item, decimal Quantity, decimal Left, SiteView Site, DocumentLink Source, DateTimeOffset Since, string By, string? Why, string? Supplier,
    IReadOnlyList<DeliveryChoice> Deliveries, bool MayRestock, bool MaySendBack, bool MayWriteOff, bool OwnWork);
public sealed record AsideList(IReadOnlyList<AsideRow> Rows, IReadOnlyList<SiteView> Sites, IReadOnlyList<PlaceView> Places, DateOnly Today);

/// <summary>
/// Goods that are here but may not be sold: damaged on arrival, broken in the shop, brought back by a customer.
/// Each piece leaves this list once, back to the shelf, back to the supplier or written off.
/// </summary>
public sealed class SetAside(TenantGate gate)
{
    private static readonly Needs ToSee = new(Permissions.ReadStock);

    /// <summary>The documents that put goods here.</summary>
    private static readonly DocumentKind[] Arrivals = [DocumentKind.Receipt, DocumentKind.Move, DocumentKind.Arrival, DocumentKind.Return];

    public Task<Visit<AsideList>> ListAsync(Caller caller, Guid tenantId, CancellationToken cancel = default) =>
        gate.RunAsync<AsideList>(caller, tenantId, ToSee, async scope =>
        {
            var sites = (await StockViews.SitesAsync(scope, Permissions.ReadStock, cancel)).Where(s => MaySee(scope, s.Id)).ToList();
            if (sites.Count == 0) return new Error(ErrorKind.Forbidden, "permission_needed", Permissions.Move);
            return new AsideList(await OpenAsync(scope, [.. sites.Select(s => s.Id)], null, cancel), sites, await Places.OfAsync(scope.Db, [.. sites.Select(s => s.Id)], cancel), Ledger.Today(scope));
        }, cancel);

    /// <summary>
    /// Settles some or all of what is left of one line. Writing goods off loses their value, so it takes someone who may
    /// approve corrections, and where the business requires a second person, not the one who set them aside.
    /// </summary>
    public Task<Visit<Guid>> DecideAsync(Caller caller, Guid tenantId, Guid lineId, DocumentKind outcome, string? quantity, string? reason, Guid? placeId, Guid commandKey, Guid? deliveryLineId = null, CancellationToken cancel = default) =>
        gate.RunAsync<Guid>(caller, tenantId, ToSee, async scope =>
        {
            var db = scope.Db;
            if (outcome is not (DocumentKind.Restock or DocumentKind.SupplierReturn or DocumentKind.WriteOff)) return Error.Invalid("aside_choice", "Outcome");
            var line = await db.DocumentLines.AsNoTracking().Include(l => l.Sku).Include(l => l.Document).SingleOrDefaultAsync(l => l.Id == lineId, cancel);
            if (line is null || !scope.Can(Permissions.ReadStock, line.Document.SiteId) || !MaySee(scope, line.Document.SiteId)) return Error.NotFound;
            var site = line.Document.SiteId;
            await Ledger.LockChainAsync(scope, line.DocumentId, cancel);
            var why = Variants.Clean(reason);
            var fingerprint = Ledger.Fingerprint("aside", lineId, outcome, quantity?.Trim(), why, placeId, deliveryLineId);
            var before = await Ledger.ReplayAsync(scope, commandKey, fingerprint, cancel);
            if (!before.Ok) return before.Error!;
            if (before.Value is { } first) return first;

            var row = (await OpenAsync(scope, [site], lineId, cancel)).SingleOrDefault();
            if (row is null) return Error.Conflict("aside_done");
            if (outcome == DocumentKind.WriteOff && !scope.Can(Permissions.ApproveAdjustment, site)) return new Error(ErrorKind.Forbidden, "permission_needed", Permissions.ApproveAdjustment);
            if (outcome != DocumentKind.WriteOff && !scope.Can(Permissions.Move, site)) return new Error(ErrorKind.Forbidden, "permission_needed", Permissions.Move);
            if (outcome == DocumentKind.WriteOff && !row.MayWriteOff || outcome == DocumentKind.Restock && !row.MayRestock) return Error.Conflict("other_person_decides");
            if (outcome == DocumentKind.SupplierReturn && !row.MaySendBack) return Error.Conflict("no_supplier");
            if (why.Length is 0 or > 300) return Error.Invalid("note_required", "AsideReason");
            if (await StockWork.IsCodeAsync(db, quantity?.Trim() ?? "", cancel)) return Error.Invalid("quantity_is_code", "Amount") with { Names = [quantity!.Trim()] };
            if (Numbers.Parse(quantity, scope.Settings.Locale) is not { } amount || amount == 0) return Error.Invalid("number_format", "Amount") with { Names = [scope.Settings.Locale] };
            if (!Units.Fits(amount, line.Sku.Scale)) return Error.Invalid("line_fraction", "Amount");
            if (amount > row.Left) return Error.Conflict("more_than_left", "Amount", [line.Sku.Code]);
            var origin = outcome == DocumentKind.SupplierReturn && row.Supplier is null ? row.Deliveries.SingleOrDefault(d => d.LineId == deliveryLineId) : null;
            if (outcome == DocumentKind.SupplierReturn && row.Supplier is null)
            {
                if (origin is null) return Error.Invalid("aside_delivery", "Delivery");
                // Two people could name the same delivery at once, so it is locked and read again.
                var receiptId = await db.DocumentLines.Where(l => l.Id == origin.LineId).Select(l => l.DocumentId).SingleAsync(cancel);
                await Ledger.LockChainAsync(scope, receiptId, cancel);
                if (amount > ((await Sources.StillOnShelfAsync(db, receiptId, line.LocationId, cancel)).SingleOrDefault(s => s.LineId == origin.LineId)?.Left ?? 0)) return Error.Conflict("more_than_delivered", "Amount", [origin.Number]);
            }
            Guid? shelf = outcome == DocumentKind.Restock ? await Places.ShelfAsync(db, site, placeId, cancel) : null;
            if (outcome == DocumentKind.Restock && shelf is null) return Error.Invalid("move_to", "Place");

            var quarantine = await Places.QuarantineAsync(db, site, cancel);
            var document = await Ledger.NewDocumentAsync(scope, outcome, site, Ledger.Today(scope), cancel, quarantine, shelf);
            (document.ParentId, document.Reason, document.SupplierId) = (line.DocumentId, why, outcome != DocumentKind.SupplierReturn ? null : origin is null ? await SupplierAsync(db, line.Document, cancel) : await db.DocumentLines.Where(l => l.Id == origin.LineId).Select(l => l.Document.SupplierId).SingleAsync(cancel));
            var unit = await db.Packs.Where(p => p.SkuId == line.SkuId && p.IsBase).Select(p => p.Id).SingleAsync(cancel);
            var decided = Ledger.NewLine(scope, document, 1, line.SkuId, unit, 1, quarantine, amount);
            (decided.ToLocationId, decided.SourceLineId, decided.OrderLineId) = (shelf, lineId, line.OrderLineId);
            decided.OriginLineId = origin?.LineId;
            db.DocumentLines.Add(decided);
            var posting = await Ledger.PostAsync(scope, document, commandKey, [.. WorkRules.Changes(outcome, decided)], null, cancel);
            if (!posting.Ok) return posting.Error!;
            Ledger.Remember(scope, commandKey, fingerprint, document.Id);
            scope.Audit(outcome switch { DocumentKind.Restock => "aside.restocked", DocumentKind.SupplierReturn => "aside.sent_back", _ => "aside.written_off" }, document.Number,
                [("item", line.Sku.Code), ("note", why), .. outcome == DocumentKind.WriteOff ? [("review", row.OwnWork ? "direct" : "independent")] : Array.Empty<(string, string)>()]);
            return document.Id;
        }, cancel);

    internal static bool MaySee(TenantScope scope, Guid siteId) => scope.Can(Permissions.Move, siteId) || scope.Can(Permissions.ApproveAdjustment, siteId);

    /// <summary>Everything still undecided at these sites, oldest first.</summary>
    internal static async Task<IReadOnlyList<AsideRow>> OpenAsync(TenantScope scope, IReadOnlyCollection<Guid> siteIds, Guid? lineId, CancellationToken cancel)
    {
        var db = scope.Db;
        // Goods without a decision are still in the set-aside place. Starting there keeps years of finished documents out of it.
        var here = await db.Balances.AsNoTracking().Where(b => b.OnHand > 0 && b.Location.Kind == LocationKind.Quarantine && siteIds.Contains(b.Location.SiteId)).Select(b => new { b.SkuId, b.LocationId }).ToListAsync(cancel);
        if (here.Count == 0) return [];
        var (goods, places) = (here.Select(h => h.SkuId).Distinct().ToList(), here.Select(h => h.LocationId).Distinct().ToList());
        var lines = await Sources.Standing(db).AsNoTracking()
            .Where(l => goods.Contains(l.SkuId) && (places.Contains(l.LocationId) && l.ToLocationId == null || places.Contains(l.ToLocationId!.Value)))
            .Where(l => siteIds.Contains(l.Document.SiteId) && (lineId == null || l.Id == lineId) && Arrivals.Contains(l.Document.Kind))
            .Where(l => l.Quantity > (Sources.Standing(db).Where(u => u.SourceLineId == l.Id).Sum(u => u.Quantity) ?? 0))
            .OrderBy(l => l.Id).Take(200)
            .Select(l => new { l.Id, l.SkuId, Quantity = l.Quantity!.Value, l.Document, Site = new SiteView(l.Document.SiteId, l.Document.Site.Code, l.Document.Site.Name, l.Document.Site.Active), Posted = db.Postings.Where(p => p.DocumentId == l.DocumentId).Select(p => new { p.PostedAt, p.ActorId, Name = p.Actor.DisplayName }).First() })
            .ToListAsync(cancel);
        var used = await Sources.UsedAsync(db, [.. lines.Select(l => l.Id)], cancel);
        var skus = lines.Select(l => l.SkuId).Distinct().ToList();
        var items = (await Items.RowsAsync(db.Skus.Where(s => skus.Contains(s.Id)), cancel)).ToDictionary(i => i.Id);
        var names = await db.Suppliers.AsNoTracking().ToDictionaryAsync(s => s.Id, s => s.Name, cancel);
        var origins = await DeliveriesAsync(db, siteIds, skus, cancel);
        var rows = new List<AsideRow>();
        foreach (var l in lines)
        {
            var supplier = await SupplierAsync(db, l.Document, cancel);
            var own = l.Posted.ActorId == scope.Member.Id;
            var alone = own && scope.Settings.SeparateReviewer;
            var mayMove = scope.Can(Permissions.Move, l.Site.Id);
            var deliveries = supplier is null ? origins[(l.Site.Id, l.SkuId)].ToList() : [];
            // Whoever takes a return cannot also declare it sound. Otherwise a sale could be undone by one person on paper.
            var mayRestock = mayMove && !(alone && l.Document.Kind == DocumentKind.Return);
            rows.Add(new(l.Id, items[l.SkuId], l.Quantity, l.Quantity - used.GetValueOrDefault(l.Id), l.Site, new(l.Document.Id, l.Document.Kind, l.Document.Number), l.Posted.PostedAt, l.Posted.Name, l.Document.Reason ?? l.Document.Note,
                supplier is { } id ? names[id] : null, deliveries, mayRestock, mayMove && (supplier is not null || deliveries.Count > 0), scope.Can(Permissions.ApproveAdjustment, l.Site.Id) && !alone, own));
        }
        return rows;
    }

    /// <summary>The latest deliveries of each item that still have pieces nobody sent back.</summary>
    private static async Task<ILookup<(Guid Site, Guid Sku), DeliveryChoice>> DeliveriesAsync(TenantDb db, IReadOnlyCollection<Guid> siteIds, IReadOnlyCollection<Guid> skuIds, CancellationToken cancel)
    {
        var recent = await Sources.Standing(db).AsNoTracking().Where(l => l.Document.Kind == DocumentKind.Receipt && l.Condition == Condition.Good && siteIds.Contains(l.Document.SiteId) && skuIds.Contains(l.SkuId)).OrderByDescending(l => l.Document.CreatedAt).Take(100)
            .Select(l => new { l.Id, l.SkuId, l.DocumentId, l.LocationId, l.Document.SiteId, l.Document.Number, l.Document.SlipNo, l.Document.OccurredOn, Supplier = l.Document.Supplier!.Name }).ToListAsync(cancel);
        var choices = new List<((Guid, Guid) Key, DeliveryChoice Choice)>();
        foreach (var group in recent.GroupBy(r => r.DocumentId))
        {
            var left = (await Sources.StillOnShelfAsync(db, group.Key, group.First().LocationId, cancel)).ToDictionary(s => s.LineId!.Value, s => s.Left);
            choices.AddRange(group.Where(r => left.ContainsKey(r.Id)).Select(r => ((r.SiteId, r.SkuId), new DeliveryChoice(r.Id, r.Supplier, r.Number, r.SlipNo, r.OccurredOn, left[r.Id]))));
        }
        return choices.ToLookup(c => c.Key, c => c.Choice);
    }

    /// <summary>The supplier these goods came from. Goods picked off the shelf have none, unless they were set aside from their delivery.</summary>
    private static async Task<Guid?> SupplierAsync(TenantDb db, Document document, CancellationToken cancel) => document switch
    {
        { SupplierId: { } known } => known,
        { ParentId: { } parent } => await db.Documents.Where(d => d.Id == parent).Select(d => d.SupplierId).SingleOrDefaultAsync(cancel),
        _ => null,
    };
}

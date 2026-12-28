using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Stock;

/// <summary>A sale that still has something to bring back.</summary>
public sealed record SaleRow(Guid Id, string Number, string SiteCode, string? Party, DateTimeOffset At, IReadOnlyList<HeldItem> Items);
public sealed record ExchangeRow(Guid Id, string Number, string SiteCode, string? Party, HeldItem Wanted, bool Ready);
public sealed record ReturnList(string? Text, IReadOnlyList<SaleRow> Sales, IReadOnlyList<Match> Exact, IReadOnlyList<ExchangeRow> Exchanges, WorkList Work);

/// <summary>The draft to continue with, or the reservation that already keeps the goods.</summary>
public sealed record Replacement(Guid Id, bool FromReservation);

public sealed record ExchangeView(Guid Id, string Number, SiteView Site, string? Party, DocumentLink Return, IReadOnlyList<HeldItem> CameBack, ItemRow Wanted, decimal Quantity, decimal HandedOver, decimal? Available, string StartedBy, DateTimeOffset StartedAt,
    DateTimeOffset? ClosedAt, string? Reason, IReadOnlyList<RelatedDocument> Documents, bool MayHandOver, bool MayReserve, bool MayClose)
{
    public bool Done => HandedOver >= Quantity;
}

/// <summary>
/// Goods that customers bring back. They wait aside until someone has looked at them, and never replace another
/// size or color. An exchange is a return and a separate sale that stay linked until both are finished.
/// </summary>
public sealed class Returns(TenantGate gate, StockWork work)
{
    private static readonly Needs ToReturn = new(Permissions.StartReturn, Module: Modules.Returns);

    /// <summary>Finds the sale by its number, or by an item that was on it.</summary>
    public async Task<Visit<ReturnList>> ListAsync(Caller caller, Guid tenantId, string? text, CancellationToken cancel = default)
    {
        var drafts = await work.ListAsync(caller, tenantId, DocumentKind.Return, cancel);
        if (!drafts.Result.Ok) return new(drafts.Shell, drafts.Result.Error!);
        return await gate.RunAsync<ReturnList>(caller, tenantId, ToReturn, async scope =>
        {
            var (db, sites) = (scope.Db, drafts.Result.Value.Sites.Select(s => s.Id).ToList());
            text = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
            var sales = Sources.Standing(db).Where(l => l.Document.Kind == DocumentKind.Issue && sites.Contains(l.Document.SiteId));
            IReadOnlyList<Match> exact = [];
            if (text is not null)
            {
                var number = text.ToUpperInvariant();
                exact = Ledger.LooksLikeNumber(text) ? [] : await Items.ResolveAsync(db, text, cancel);
                var skus = exact.Select(m => m.Item.Id).Distinct().ToList();
                if (skus.Count == 0 && !Ledger.LooksLikeNumber(text)) skus = await Items.Search(db, text).Select(s => s.Id).Take(50).ToListAsync(cancel);
                sales = sales.Where(l => l.Document.Number == number || skus.Contains(l.SkuId));
            }
            var ids = await sales.Select(l => new { l.DocumentId, l.Document.CreatedAt }).Distinct().OrderByDescending(d => d.CreatedAt).Take(20).Select(d => d.DocumentId).ToListAsync(cancel);
            var documents = await db.Documents.AsNoTracking().Include(d => d.Site).Where(d => ids.Contains(d.Id)).OrderByDescending(d => d.CreatedAt).ToListAsync(cancel);
            var rows = new List<SaleRow>();
            foreach (var d in documents)
            {
                var left = await Sources.ReturnableAsync(db, d.Id, d.PlaceId!.Value, cancel);
                if (left.Count == 0) continue;
                rows.Add(new(d.Id, d.Number, d.Site.Code, d.Party, d.CreatedAt, await ItemsAsync(db, left.Select(l => (l.SkuId, l.Left)), cancel)));
            }
            return new ReturnList(text, rows, exact, await OpenAsync(scope, sites, cancel), drafts.Result.Value);
        }, cancel);
    }

    /// <summary>Opens a draft with what may still come back from this sale. The amounts are left to the person at the counter.</summary>
    public Task<Visit<Guid>> StartAsync(Caller caller, Guid tenantId, Guid issueId, string? reason, CancellationToken cancel = default) =>
        gate.RunAsync<Guid>(caller, tenantId, ToReturn, async scope =>
        {
            var issue = await LockAsync(scope, issueId, DocumentKind.Issue, cancel);
            if (issue is null) return Error.NotFound;
            if (!scope.Can(Permissions.StartReturn, issue.SiteId)) return new Error(ErrorKind.Forbidden, "permission_needed", Permissions.StartReturn);
            if (await scope.Db.Documents.Where(d => d.ParentId == issueId && d.Kind == DocumentKind.Return && d.State == DocumentState.Draft).Select(d => (Guid?)d.Id).FirstOrDefaultAsync(cancel) is { } unfinished) return unfinished;
            if (Variants.Clean(reason) is not { Length: > 0 and <= 300 } why) return Error.Invalid("return_reason", "ReturnReason");
            var aside = await Places.QuarantineAsync(scope.Db, issue.SiteId, cancel);
            var left = await Sources.ReturnableAsync(scope.Db, issueId, aside, cancel);
            if (left.Count == 0) return Error.Conflict("return_done");
            var draft = await Ledger.NewDocumentAsync(scope, DocumentKind.Return, issue.SiteId, Ledger.Today(scope), cancel, aside);
            (draft.ParentId, draft.Party, draft.Reason) = (issueId, issue.Party, why);
            var sold = await scope.Db.DocumentLines.AsNoTracking().Where(l => l.DocumentId == issueId && !l.Removed).OrderBy(l => l.LineNo).ToListAsync(cancel);
            scope.Db.DocumentLines.AddRange(sold.Where(l => left.Any(s => s.LineId == l.Id)).Select((l, i) =>
            {
                var line = Ledger.NewLine(scope, draft, i + 1, l.SkuId, l.PackId, l.Factor, aside, null);
                line.SourceLineId = l.Id;
                return line;
            }));
            return draft.Id;
        }, cancel);

    /// <summary>Notes what the customer wants instead. Nothing is promised yet, so a shelf without it cannot make a sale up.</summary>
    public Task<Visit<Guid>> StartExchangeAsync(Caller caller, Guid tenantId, Guid returnId, string? code, string? amount, CancellationToken cancel = default) =>
        gate.RunAsync<Guid>(caller, tenantId, ToReturn, async scope =>
        {
            var back = await LockAsync(scope, returnId, DocumentKind.Return, cancel);
            if (back is null) return Error.NotFound;
            if (!scope.Can(Permissions.StartReturn, back.SiteId)) return new Error(ErrorKind.Forbidden, "permission_needed", Permissions.StartReturn);
            if (!await Sources.Standing(scope.Db).AnyAsync(l => l.DocumentId == returnId, cancel)) return Error.Conflict("work_closed");
            var match = await Items.ResolveAsync(scope.Db, code?.Trim() ?? "", cancel);
            if (match.Select(m => m.Item).DistinctBy(i => i.Id).ToList() is not [{ Active: true } item]) return Error.Invalid("exchange_item", "Wanted") with { Names = [code?.Trim() ?? ""] };
            if (Numbers.Parse(amount, scope.Settings.Locale) is not { } quantity || quantity == 0) return Error.Invalid("number_format", "WantedAmount") with { Names = [scope.Settings.Locale] };
            if (!Units.Fits(quantity, await scope.Db.Skus.Where(s => s.Id == item.Id).Select(s => s.Scale).SingleAsync(cancel))) return Error.Invalid("line_fraction", "WantedAmount");
            var exchange = new Exchange { TenantId = tenantId, Id = Guid.CreateVersion7(), Number = await Ledger.NextExchangeNumberAsync(scope, cancel), ReturnId = returnId, SkuId = item.Id, Quantity = quantity, CreatedById = scope.Member.Id, CreatedAt = scope.Now };
            scope.Db.Exchanges.Add(exchange);
            scope.Audit("exchange.started", exchange.Number, ("by", back.Number), ("item", item.Code));
            return exchange.Id;
        }, cancel);

    public Task<Visit<ExchangeView>> GetExchangeAsync(Caller caller, Guid tenantId, Guid exchangeId, CancellationToken cancel = default) =>
        gate.RunAsync<ExchangeView>(caller, tenantId, new(Permissions.ReadStock, Module: Modules.Returns), async scope =>
        {
            var db = scope.Db;
            var exchange = await db.Exchanges.AsNoTracking().Include(e => e.Return.Site).Include(e => e.CreatedBy).SingleOrDefaultAsync(e => e.Id == exchangeId, cancel);
            if (exchange is null || !scope.Can(Permissions.ReadStock, exchange.Return.SiteId)) return Error.NotFound;
            var site = exchange.Return.Site;
            var wanted = (await Items.RowsAsync(db.Skus.Where(s => s.Id == exchange.SkuId), cancel)).Single();
            var came = await Sources.Standing(db).AsNoTracking().Where(l => l.DocumentId == exchange.ReturnId).Select(l => new { l.SkuId, Quantity = l.Quantity ?? 0 }).ToListAsync(cancel);
            var given = await HandedOverAsync(db, [exchangeId], cancel);
            var stock = (await StockViews.AmountsAsync(scope, [exchange.SkuId], site.Id, null, cancel)).GetValueOrDefault(exchange.SkuId);
            var hidden = (await Counts.HiddenAsync(scope, site.Id, cancel)).Contains(exchange.SkuId);
            var documents = await db.Documents.AsNoTracking().Where(d => d.ExchangeId == exchangeId && d.State != DocumentState.Void).OrderBy(d => d.CreatedAt)
                .Select(d => new RelatedDocument(new(d.Id, d.Kind, d.Number), d.State, db.Postings.Any(p => db.Postings.Any(o => o.Id == p.ReversesId && o.DocumentId == d.Id)), d.CreatedAt, d.CreatedBy.DisplayName, d.Reason, d.SiteId, true)).ToListAsync(cancel);
            var open = exchange.ClosedAt is null && given.GetValueOrDefault(exchangeId) < exchange.Quantity;
            var held = await db.Holds.AnyAsync(h => h.Document.ExchangeId == exchangeId && h.Remaining > 0, cancel);
            return new ExchangeView(exchange.Id, exchange.Number, new(site.Id, site.Code, site.Name, site.Active), exchange.Return.Party, new(exchange.ReturnId, DocumentKind.Return, exchange.Return.Number), await ItemsAsync(db, came.Select(c => (c.SkuId, c.Quantity)), cancel), wanted,
                exchange.Quantity, given.GetValueOrDefault(exchangeId), hidden ? null : stock.Available, exchange.CreatedBy.DisplayName, exchange.CreatedAt, exchange.ClosedAt, exchange.Reason, documents,
                open && (held || stock.Available > 0) && scope.Can(Permissions.Issue, site.Id), open && !held && stock.Available > 0 && scope.Can(Permissions.Reserve, site.Id) && scope.Settings.Modules.Contains(Modules.Reservations), open && scope.Can(Permissions.StartReturn, site.Id));
        }, cancel);

    /// <summary>
    /// Opens the draft that hands over the replacement, or keeps it for later. It uses the same steps as any sale or
    /// reservation, so stock that is not there cannot be given away here either.
    /// </summary>
    public Task<Visit<Replacement>> ReplaceAsync(Caller caller, Guid tenantId, Guid exchangeId, bool keep, CancellationToken cancel = default) =>
        gate.RunAsync<Replacement>(caller, tenantId, new(Permissions.ReadStock, Module: Modules.Returns), async scope =>
        {
            var db = scope.Db;
            var exchange = await db.Exchanges.FromSql($"SELECT * FROM adastok.exchanges WHERE tenant_id = {tenantId} AND id = {exchangeId} FOR UPDATE").Include(e => e.Return).SingleOrDefaultAsync(cancel);
            if (exchange is null || !scope.Can(Permissions.ReadStock, exchange.Return.SiteId)) return Error.NotFound;
            var (site, kind) = (exchange.Return.SiteId, keep ? DocumentKind.Hold : DocumentKind.Issue);
            if (!scope.Can(WorkRules.Permission(kind), site)) return new Error(ErrorKind.Forbidden, "permission_needed", WorkRules.Permission(kind));
            if (!scope.Settings.Modules.Contains(WorkRules.Module(kind)!)) return new Error(ErrorKind.Forbidden, "module_off", WorkRules.Module(kind));
            var missing = exchange.Quantity - (await HandedOverAsync(db, [exchangeId], cancel)).GetValueOrDefault(exchangeId);
            if (exchange.ClosedAt is not null || missing <= 0) return Error.Conflict("exchange_done");
            if (await db.Documents.Where(d => d.ExchangeId == exchangeId && d.State == DocumentState.Draft).Select(d => (Guid?)d.Id).FirstOrDefaultAsync(cancel) is { } unfinished) return new Replacement(unfinished, false);
            if (await db.Holds.Where(h => h.Document.ExchangeId == exchangeId && h.Remaining > 0).Select(h => (Guid?)h.DocumentId).FirstOrDefaultAsync(cancel) is { } kept) return new Replacement(kept, true);
            var draft = await Ledger.NewDocumentAsync(scope, kind, site, Ledger.Today(scope), cancel);
            (draft.Party, draft.ExchangeId, draft.Reason, draft.DueOn) = (exchange.Return.Party, exchangeId, keep ? null : "sale", keep ? Ledger.Today(scope).AddDays(7) : null);
            var unit = await db.Packs.Where(p => p.SkuId == exchange.SkuId && p.IsBase).Select(p => p.Id).SingleAsync(cancel);
            db.DocumentLines.Add(Ledger.NewLine(scope, draft, 1, exchange.SkuId, unit, 1, draft.PlaceId!.Value, missing));
            return new Replacement(draft.Id, false);
        }, cancel);

    public Task<Visit<bool>> CloseAsync(Caller caller, Guid tenantId, Guid exchangeId, string? reason, CancellationToken cancel = default) =>
        gate.RunAsync<bool>(caller, tenantId, ToReturn, async scope =>
        {
            var exchange = await scope.Db.Exchanges.FromSql($"SELECT * FROM adastok.exchanges WHERE tenant_id = {tenantId} AND id = {exchangeId} FOR UPDATE").Include(e => e.Return).SingleOrDefaultAsync(cancel);
            if (exchange is null || !scope.Can(Permissions.StartReturn, exchange.Return.SiteId)) return Error.NotFound;
            if (exchange.ClosedAt is not null) return true;
            if (Variants.Clean(reason) is not { Length: > 0 and <= 300 } why) return Error.Invalid("note_required", "CloseReason");
            if (await scope.Db.Documents.Where(d => d.ExchangeId == exchangeId && (d.State == DocumentState.Draft || scope.Db.Holds.Any(h => h.DocumentId == d.Id && h.Remaining > 0))).OrderBy(d => d.Number).Select(d => d.Number).Take(5).ToListAsync(cancel) is { Count: > 0 } open) return Error.Conflict("exchange_open", names: open);
            (exchange.ClosedAt, exchange.Reason) = (scope.Now, why);
            scope.Audit("exchange.closed", exchange.Number, ("note", why));
            return true;
        }, cancel);

    /// <summary>Exchanges whose replacement was not handed over in full. Ready means it is on the shelf or already kept.</summary>
    internal static async Task<IReadOnlyList<ExchangeRow>> OpenAsync(TenantScope scope, IReadOnlyCollection<Guid> siteIds, CancellationToken cancel)
    {
        var db = scope.Db;
        var rows = await db.Exchanges.AsNoTracking().Where(e => e.ClosedAt == null && siteIds.Contains(e.Return.SiteId)).OrderBy(e => e.CreatedAt).Take(100)
            .Select(e => new { e.Id, e.Number, e.SkuId, e.Quantity, e.Return.SiteId, Site = e.Return.Site.Code, e.Return.Party, Held = db.Holds.Any(h => h.Document.ExchangeId == e.Id && h.Remaining > 0) }).ToListAsync(cancel);
        var given = await HandedOverAsync(db, [.. rows.Select(r => r.Id)], cancel);
        var open = rows.Where(r => given.GetValueOrDefault(r.Id) < r.Quantity).ToList();
        var skus = open.Select(r => r.SkuId).Distinct().ToList();
        var items = (await Items.RowsAsync(db.Skus.Where(s => skus.Contains(s.Id)), cancel)).ToDictionary(i => i.Id);
        var result = new List<ExchangeRow>();
        foreach (var site in open.GroupBy(r => r.SiteId))
        {
            var stock = await StockViews.AmountsAsync(scope, skus, site.Key, null, cancel);
            var hidden = await Counts.HiddenAsync(scope, site.Key, cancel);
            result.AddRange(site.Select(r => new ExchangeRow(r.Id, r.Number, r.Site, r.Party, new(items[r.SkuId], r.Quantity - given.GetValueOrDefault(r.Id)), !hidden.Contains(r.SkuId) && (r.Held || stock.GetValueOrDefault(r.SkuId).Available > 0))));
        }
        return result;
    }

    private static async Task<Dictionary<Guid, decimal>> HandedOverAsync(TenantDb db, IReadOnlyCollection<Guid> exchangeIds, CancellationToken cancel) =>
        await Sources.Standing(db).Where(l => l.Document.Kind == DocumentKind.Issue && l.Document.ExchangeId != null && exchangeIds.Contains(l.Document.ExchangeId.Value) && db.Exchanges.Any(e => e.Id == l.Document.ExchangeId && e.SkuId == l.SkuId))
            .GroupBy(l => l.Document.ExchangeId!.Value).Select(g => new { g.Key, Sum = g.Sum(l => l.Quantity ?? 0) }).ToDictionaryAsync(g => g.Key, g => g.Sum, cancel);

    private static async Task<IReadOnlyList<HeldItem>> ItemsAsync(TenantDb db, IEnumerable<(Guid Sku, decimal Amount)> amounts, CancellationToken cancel)
    {
        var sums = amounts.GroupBy(a => a.Sku).ToDictionary(g => g.Key, g => g.Sum(a => a.Amount));
        return [.. (await Items.RowsAsync(db.Skus.Where(s => sums.Keys.Contains(s.Id)), cancel)).OrderBy(i => i.Code, StringComparer.Ordinal).Select(i => new HeldItem(i, sums[i.Id]))];
    }

    private static async Task<Document?> LockAsync(TenantScope scope, Guid documentId, DocumentKind kind, CancellationToken cancel)
    {
        var document = await scope.Db.Documents.FromSql($"SELECT * FROM adastok.documents WHERE tenant_id = {scope.TenantId} AND id = {documentId} FOR UPDATE").AsNoTracking().SingleOrDefaultAsync(cancel);
        return document is { State: DocumentState.Posted } && document.Kind == kind && scope.Can(Permissions.ReadStock, document.SiteId) ? document : null;
    }
}

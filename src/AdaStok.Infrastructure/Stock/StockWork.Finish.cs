using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Purchasing;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Stock;

/// <summary>Making a draft real, and undoing it when it was wrong.</summary>
public sealed partial class StockWork
{
    /// <summary>
    /// Makes the draft real. The version must be the one the person reviewed. The same form sent twice returns the
    /// first result, and a new form for a finished document changes nothing.
    /// </summary>
    public Task<Visit<Guid>> ConfirmAsync(Caller caller, Guid tenantId, Guid documentId, int version, Guid commandKey, string? separateReason = null, CancellationToken cancel = default) =>
        gate.RunAsync<Guid>(caller, tenantId, Needs.Membership, async scope =>
        {
            var document = await LockDocumentAsync(scope, documentId, cancel);
            if (Refuse(scope, document) is { } refused) return refused;
            var fingerprint = Ledger.Fingerprint("confirm", documentId, version, Variants.Clean(separateReason));
            var before = await Ledger.ReplayAsync(scope, commandKey, fingerprint, cancel);
            if (!before.Ok) return before.Error!;
            if (before.Value is { } first) return first;
            if (document!.State != DocumentState.Draft) return Error.Conflict("work_closed");
            if (document.AssignedToId != scope.Member.Id) return Error.Conflict("work_held", names: [document.AssignedTo.DisplayName]);
            if (document.Version != version) return Error.Conflict("work_changed");

            var lines = await scope.Db.DocumentLines.Where(l => l.DocumentId == documentId && !l.Removed).OrderBy(l => l.LineNo).ToListAsync(cancel);
            if (lines.Count == 0) return Error.Conflict("work_empty");
            if (WorkRules.StartsFilled(document))
            {
                // Left empty means it did not come yet, so it is no part of this document.
                lines.Where(l => l.Quantity is null or 0).ToList().ForEach(l => l.Removed = true);
                lines.RemoveAll(l => l.Removed);
            }
            if (lines.Count == 0 || lines.Any(l => l.Quantity is null or 0)) return Error.Conflict("work_blank");
            // Moving an item while counting it blind would reveal its stock, and would spoil the count as well.
            var counting = await Counts.HiddenAsync(scope, document.SiteId, cancel);
            if (lines.Where(l => counting.Contains(l.SkuId)).Select(l => l.SkuId).ToList() is { Count: > 0 } busy)
                return Error.Conflict("counting_now", names: await Ledger.CodesAsync(scope, busy, cancel));
            var alike = await LooksLikeAsync(scope, document, lines, cancel);
            if (alike.Count > 0)
            {
                if (Variants.Clean(separateReason) is not { Length: > 0 and <= 300 } why) return Error.Conflict("looks_received", "SeparateReason", [.. alike.Select(a => a.Number)]);
                document.SeparateReason = why;
            }
            await Ledger.LockChainAsync(scope, document.ParentId, cancel);
            if (document.OrderId is { } orderId)
            {
                if (await Orders.LockAsync(scope, orderId, cancel) is not { State: OrderState.Sent }) return Error.Conflict("order_not_sent", names: [await scope.Db.PurchaseOrders.Where(o => o.Id == orderId).Select(o => o.Number).SingleAsync(cancel)]);
                // Read now, not when the draft began, so an item that the buyer added in the meantime is accepted.
                var ordered = await scope.Db.PurchaseLines.AsNoTracking().Where(l => l.OrderId == orderId && !l.Removed).ToDictionaryAsync(l => l.SkuId, l => l.Id, cancel);
                if (lines.Where(l => !ordered.ContainsKey(l.SkuId)).Select(l => l.SkuId).ToList() is { Count: > 0 } strange) return Error.Conflict("not_on_order", names: await Ledger.CodesAsync(scope, strange, cancel));
                lines.ForEach(l => l.OrderLineId = ordered[l.SkuId]);
            }
            if (await Sources.OfAsync(scope, document, cancel) is { } sources && lines.Where(l => l.Condition != Condition.Refused).GroupBy(l => (l.SkuId, l.HoldId, l.SourceLineId)).Where(g => g.Sum(l => l.Quantity!.Value) > (sources.SingleOrDefault(s => WorkRules.IsFor(s, g.First()))?.Left ?? 0)).Select(g => g.Key.SkuId).ToList() is { Count: > 0 } over)
                return Error.Conflict(document.OrderId is not null ? "over_order" : lines[0].HoldId is null ? "more_than_left" : "hold_changed", names: await Ledger.CodesAsync(scope, over, cancel));
            if (document.Kind == DocumentKind.Hold && document.DueOn < Ledger.Today(scope)) return Error.Conflict("hold_date");
            if (document.Kind == DocumentKind.Hold) scope.Db.Holds.AddRange(lines.Select(l => Reservations.NewHold(document.Id, l, Ledger.EndOf(scope, document.DueOn!.Value))));
            var posting = await Ledger.PostAsync(scope, document, commandKey, [.. lines.SelectMany(l => WorkRules.Changes(document.Kind, l))], null, cancel);
            if (!posting.Ok) return posting.Error!;
            document.Version++;
            Ledger.Remember(scope, commandKey, fingerprint, documentId);
            scope.Audit(WorkRules.AuditAction(document.Kind), document.Number, ("rows", $"{lines.Count}"));
            return documentId;
        }, cancel);

    /// <summary>
    /// Cancels a saved document with an opposite posting. Both stay visible. It fails when the goods are no longer
    /// there or a later document builds on it, and under separate review the person who saved it cannot cancel it alone.
    /// </summary>
    public Task<Visit<Guid>> CancelAsync(Caller caller, Guid tenantId, Guid documentId, string? reason, Guid commandKey, CancellationToken cancel = default) =>
        gate.RunAsync<Guid>(caller, tenantId, Needs.Membership, async scope =>
        {
            var original = await LockDocumentAsync(scope, documentId, cancel);
            if (original is null || !scope.Can(Permissions.ReadStock, original.SiteId)) return Error.NotFound;
            if (!scope.Can(Permissions.ApproveAdjustment, original.SiteId)) return new Error(ErrorKind.Forbidden, "permission_needed", Permissions.ApproveAdjustment);
            var why = Variants.Clean(reason);
            if (why.Length is 0 or > 300) return Error.Invalid("note_required", "CancelReason");
            var fingerprint = Ledger.Fingerprint("cancel", documentId, why);
            var before = await Ledger.ReplayAsync(scope, commandKey, fingerprint, cancel);
            if (!before.Ok) return before.Error!;
            if (before.Value is { } first) return first;
            if (original.State != DocumentState.Posted || !WorkRules.Reversible.Contains(original.Kind)) return Error.Conflict("cannot_cancel");
            var posting = await scope.Db.Postings.SingleAsync(p => p.DocumentId == documentId, cancel);
            if (await scope.Db.Postings.AnyAsync(p => p.ReversesId == posting.Id, cancel)) return Error.Conflict("already_cancelled");
            if (scope.Settings.SeparateReviewer && posting.ActorId == scope.Member.Id) return Error.Conflict("other_person_needed");

            await Ledger.LockChainAsync(scope, original.ParentId, cancel);
            var later = await Sources.Standing(scope.Db).Where(l => l.Document.ParentId == documentId || scope.Db.DocumentLines.Any(s => s.Id == l.SourceLineId && s.DocumentId == documentId)).Select(l => l.Document.Number).Distinct().OrderBy(n => n).Take(5).ToListAsync(cancel);
            if (later.Count > 0) return Error.Conflict("later_documents", names: later);

            var moved = await scope.Db.Movements.AsNoTracking().Where(m => m.PostingId == posting.Id).ToListAsync(cancel);
            var lines = await scope.Db.DocumentLines.AsNoTracking().Where(l => l.DocumentId == documentId && !l.Removed).OrderBy(l => l.LineNo).ToListAsync(cancel);
            if (original.Kind is DocumentKind.SupplierReturn or DocumentKind.WriteOff && lines[0].OrderLineId is { } orderLine)
            {
                // The order asked for these pieces again. Once their replacement came, they cannot come back as well.
                var ordered = await scope.Db.PurchaseLines.AsNoTracking().SingleAsync(l => l.Id == orderLine, cancel);
                await Orders.LockAsync(scope, ordered.OrderId, cancel);
                if ((await Orders.ProgressAsync(scope.Db, [ordered.OrderId], cancel)).GetValueOrDefault(orderLine).DueOf(ordered) < lines[0].Quantity) return Error.Conflict("replacement_came");
            }
            var opposite = await Ledger.NewDocumentAsync(scope, DocumentKind.Reversal, original.SiteId, Ledger.Today(scope), cancel, original.PlaceId, original.ToPlaceId);
            opposite.Reason = why;
            var copies = lines.Select((l, i) => (Old: l.Id, New: Ledger.CopyLine(scope, opposite, i + 1, l))).ToDictionary(c => c.Old, c => c.New);
            var changes = moved.Select(m => new StockChange(copies[m.LineId], -m.Delta, -m.ReservedDelta, m.HoldId, m.LocationId)).ToList();
            scope.Db.DocumentLines.AddRange(copies.Values);
            var undone = await Ledger.PostAsync(scope, opposite, commandKey, changes, posting.Id, cancel);
            if (!undone.Ok) return undone.Error is { Code: "not_enough" or "only_reserved_left" } gone ? gone with { Code = "goods_gone" } : undone.Error!;
            await ReleaseSlipAsync(scope, documentId, cancel);
            Ledger.Remember(scope, commandKey, fingerprint, opposite.Id);
            scope.Audit("stock.cancelled", original.Number, ("note", why), ("by", opposite.Number));
            return opposite.Id;
        }, cancel);

    /// <summary>Opens a draft with the cancelled document's lines, for entering it correctly. A delivery keeps its slip.</summary>
    public Task<Visit<Guid>> ReplaceAsync(Caller caller, Guid tenantId, Guid documentId, CancellationToken cancel = default) =>
        gate.RunAsync<Guid>(caller, tenantId, Needs.Membership, async scope =>
        {
            var original = await LockDocumentAsync(scope, documentId, cancel);
            if (Refuse(scope, original) is { } refused) return refused;
            if (original!.ParentId is not null || !await scope.Db.Postings.AnyAsync(p => scope.Db.Postings.Any(o => o.Id == p.ReversesId && o.DocumentId == documentId), cancel)) return Error.Conflict("cannot_replace");
            if (await scope.Db.Documents.Where(d => d.ReplacesId == documentId && d.State != DocumentState.Void).Select(d => (Guid?)d.Id).SingleOrDefaultAsync(cancel) is { } existing) return existing;
            if (original.SlipNo is { } slip && await ClaimedAsync(scope, original.SupplierId!.Value, slip, cancel) is { } other) return Error.Conflict("slip_taken", names: [other.Number]);
            var draft = await Ledger.NewDocumentAsync(scope, original.Kind, original.SiteId, original.OccurredOn, cancel, original.PlaceId, original.ToPlaceId);
            draft.OrderId = original.OrderId;
            (draft.ReplacesId, draft.SupplierId, draft.SlipNo, draft.Reason, draft.Note) = (documentId, original.SupplierId, original.SlipNo, original.Reason, original.Note);
            Claim(scope, draft);
            var lines = await scope.Db.DocumentLines.AsNoTracking().Where(l => l.DocumentId == documentId && !l.Removed).OrderBy(l => l.LineNo).ToListAsync(cancel);
            scope.Db.DocumentLines.AddRange(lines.Select((l, i) => Ledger.CopyLine(scope, draft, i + 1, l)));
            return draft.Id;
        }, cancel);

    /// <summary>Recent deliveries without a slip that hold exactly the same goods. A person decides whether this is another one.</summary>
    private static async Task<IReadOnlyList<DocumentLink>> LooksLikeAsync(TenantScope scope, Document document, IReadOnlyList<DocumentLine> lines, CancellationToken cancel)
    {
        if (document.Kind != DocumentKind.Receipt || document.SlipNo is not null || lines.Count == 0 || lines.Any(l => l.Quantity is null)) return [];
        var since = scope.Now - LooksLikeWindow;
        var recent = await scope.Db.Postings.AsNoTracking()
            .Where(p => p.Document.Kind == DocumentKind.Receipt && p.Document.SiteId == document.SiteId && p.Document.SupplierId == document.SupplierId && p.DocumentId != document.ReplacesId && p.PostedAt > since
                && !scope.Db.Postings.Any(r => r.ReversesId == p.Id))
            .OrderByDescending(p => p.PostedAt).Take(50).Select(p => new DocumentLink(p.DocumentId, p.Document.Kind, p.Document.Number)).ToListAsync(cancel);
        if (recent.Count == 0) return [];
        var ids = recent.Select(r => r.Id).ToList();
        var goods = (await scope.Db.DocumentLines.AsNoTracking().Where(l => ids.Contains(l.DocumentId) && !l.Removed).Select(l => new { l.DocumentId, l.SkuId, l.Quantity }).ToListAsync(cancel)).ToLookup(l => l.DocumentId);
        static string Contents(IEnumerable<(Guid Sku, decimal Amount)> rows) => string.Join('|', rows.GroupBy(r => r.Sku).OrderBy(g => g.Key).Select(g => $"{g.Key}:{Items.Exact(g.Sum(r => r.Amount))}"));
        var mine = Contents(lines.Select(l => (l.SkuId, l.Quantity!.Value)));
        return [.. recent.Where(r => Contents(goods[r.Id].Select(g => (g.SkuId, g.Quantity ?? 0))) == mine)];
    }
}

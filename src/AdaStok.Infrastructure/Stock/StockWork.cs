using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Purchasing;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Stock;

public sealed record StartWork(DocumentKind Kind, Guid SiteId, DateOnly? OccurredOn, string? Supplier = null, string? SlipNo = null, bool WithoutSlip = false, string? Reason = null, string? Note = null,
    string? Party = null, DateOnly? DueOn = null, Guid? PlaceId = null, Guid? ToPlaceId = null, bool Aside = false, Guid? ToSiteId = null, Guid? OrderId = null);
public sealed record Started(Guid DocumentId, DocumentState State, bool SeenBefore);

public sealed record WorkRow(Guid Id, DocumentKind Kind, string Number, DocumentState State, string SiteCode, string? Supplier, string? SlipNo, string? Reason, string? Party, string AssignedTo, bool Mine, DateTimeOffset CreatedAt, bool Cancelled, PlaceView? From, PlaceView? To, SiteView? ToSite);
/// <summary>An order that a delivery can be booked on.</summary>
public sealed record OrderChoice(Guid Id, string Number, string Supplier, SiteView Site, DateOnly Due);

public sealed record WorkList(DocumentKind Kind, IReadOnlyList<SiteView> Sites, IReadOnlyList<PlaceView> Places, IReadOnlyList<WorkRow> Drafts, IReadOnlyList<WorkRow> Recent, IReadOnlyList<string> Suppliers, IReadOnlyList<OrderChoice> Orders, bool MayBuyDirect, DateOnly Today);

/// <summary>
/// What is on the shelf, how much of it is promised to customers, and what was set aside and cannot be sold. Stopped is
/// free by the records, but a count found less than was promised, so nobody may count on it.
/// </summary>
public readonly record struct Figures(decimal OnHand, decimal Reserved, decimal SetAside = 0, decimal Stopped = 0)
{
    public decimal Available => OnHand - Reserved - Stopped;
}

/// <summary>
/// Before and After are the stock at the place the draft works at. They are empty while this person is counting the
/// item without being shown the expected amount.
/// Left is the most this line may hold when it continues another document, such as a reservation.
/// </summary>
public sealed record DraftLine(Guid Id, int LineNo, ItemRow Item, PackView Pack, decimal? Entered, decimal? Quantity, Condition Condition, PlaceView? At, Figures? Before, Figures? After, decimal? Left, Guid? HoldId = null, Guid? SourceLineId = null);
public sealed record DraftView(Guid Id, DocumentKind Kind, string Number, SiteView Site, PlaceView Place, PlaceView? To, SiteView? ToSite, bool ManyPlaces, string AssignedTo, bool Mine, int Version, DateOnly OccurredOn, string? Supplier, string? SlipNo, string? Reason, string? Note,
    string? Party, DateOnly? DueOn, DocumentLink? Parent, (Guid Id, string Number)? Order, Guid? ExchangeId, bool ScanAddsOne, IReadOnlyList<DraftLine> Lines, IReadOnlyList<DocumentLink> LooksLike, DocumentLink? Replaces, bool NotEnough, bool TooMuch, bool BlankIsLater);

public enum ScanOutcome { Added, AlreadyThere, AddedOne, Repeated, Choose, Unknown }
public sealed record ScanResult(ScanOutcome Outcome, Guid? LineId, string Text, IReadOnlyList<Match> Choices, IReadOnlyList<Match> Similar, Condition Condition = Condition.Good);

/// <summary>
/// Deliveries, goods going out, reservations and moves. All are drafts on the server until a person confirms them, so a shared device,
/// a lost connection or a closed tab never loses or repeats the work.
/// </summary>
public sealed partial class StockWork(TenantGate gate)
{
    public static readonly IReadOnlyList<string> IssueReasons = ["sale", "own_use", "sample", "other"];
    /// <summary>Words people type when there is no slip. As a slip number they would make unrelated deliveries look like one.</summary>
    private static readonly HashSet<string> Placeholders = ["", "-", "--", "0", "N/A", "NA", "NONE", "NO", "NIL", "TANPA", "TIDAK ADA", "TDK ADA", "KOSONG", "X", "XX", "XXX", "?"];
    private static readonly TimeSpan LooksLikeWindow = TimeSpan.FromDays(3);
    private const int MostLines = 200;

    private static Needs NeedsFor(DocumentKind kind, Guid? site = null) => new(WorkRules.Permission(kind), site is null ? Reach.AnySite : Reach.Site, site, Module: kind == DocumentKind.Receipt ? null : WorkRules.Module(kind));

    /// <summary>A delivery needs one of two features: buying on orders, or receiving without one.</summary>
    private static Error? ModuleOff(TenantScope scope, DocumentKind kind, bool onOrder) =>
        WorkRules.Module(kind, onOrder) is not { } module || scope.Settings.Modules.Contains(module) ? null : new Error(ErrorKind.Forbidden, "module_off", module);

    public Task<Visit<WorkList>> ListAsync(Caller caller, Guid tenantId, DocumentKind kind, CancellationToken cancel = default, params DocumentKind[] also) =>
        gate.RunAsync<WorkList>(caller, tenantId, NeedsFor(kind), async scope =>
        {
            var (direct, orders) = (scope.Settings.Modules.Contains(Modules.DirectReceipt), scope.Settings.Modules.Contains(Modules.Purchasing));
            if (kind == DocumentKind.Receipt && !direct && !orders) return new Error(ErrorKind.Forbidden, "module_off", Modules.DirectReceipt);
            var sites = await StockViews.SitesAsync(scope, WorkRules.Permission(kind), cancel);
            var ids = sites.Select(s => s.Id).ToList();
            DocumentKind[] kinds = [kind, .. also];
            async Task<List<WorkRow>> Rows(DocumentState state, int take) => await scope.Db.Documents.AsNoTracking().Where(d => kinds.Contains(d.Kind) && d.State == state && ids.Contains(d.SiteId))
                .OrderByDescending(d => d.CreatedAt).Take(take).Select(d => new WorkRow(d.Id, d.Kind, d.Number, d.State, d.Site.Code, d.Supplier!.Name, d.SlipNo, d.Reason, d.Party, d.AssignedTo.DisplayName, d.AssignedToId == scope.Member.Id, d.CreatedAt,
                    scope.Db.Postings.Any(p => scope.Db.Postings.Any(o => o.Id == p.ReversesId && o.DocumentId == d.Id)),
                    scope.Db.Locations.Where(l => l.Id == d.PlaceId).Select(l => new PlaceView(l.Id, l.SiteId, l.Code, l.Name, l.Kind, l.IsMain, l.Active)).FirstOrDefault(), scope.Db.Locations.Where(l => l.Id == d.ToPlaceId).Select(l => new PlaceView(l.Id, l.SiteId, l.Code, l.Name, l.Kind, l.IsMain, l.Active)).FirstOrDefault(),
                    d.ToSite == null ? null : new SiteView(d.ToSite.Id, d.ToSite.Code, d.ToSite.Name, d.ToSite.Active))).ToListAsync(cancel);
            var suppliers = kind == DocumentKind.Receipt ? await scope.Db.Suppliers.AsNoTracking().OrderBy(s => s.NameKey).Select(s => s.Name).Take(200).ToListAsync(cancel) : [];
            return new WorkList(kind, sites, await Places.OfAsync(scope.Db, ids, cancel), await Rows(DocumentState.Draft, 50), await Rows(DocumentState.Posted, 15), suppliers,
                kind == DocumentKind.Receipt && orders ? [.. (await Orders.OpenAsync(scope, null, cancel)).Where(o => ids.Contains(o.Site.Id)).Select(o => new OrderChoice(o.Id, o.Number, o.Supplier, o.Site, o.Due))] : [], direct, Ledger.Today(scope));
        }, cancel);

    /// <summary>Opens a draft. A slip that was already entered for this supplier leads to that delivery instead of a second one.</summary>
    public Task<Visit<Started>> StartAsync(Caller caller, Guid tenantId, StartWork form, CancellationToken cancel = default) =>
        gate.RunAsync<Started>(caller, tenantId, NeedsFor(form.Kind, form.SiteId), async scope =>
        {
            var today = Ledger.Today(scope);
            // A reservation starts now. The others may be entered some days after they happened.
            if ((form.Kind == DocumentKind.Hold ? today : form.OccurredOn) is not { } day || day > today || day < today.AddDays(-60)) return Error.Invalid("work_date", "OccurredOn");
            var note = Variants.Clean(form.Note);
            if (note.Length > 300) return Error.Invalid("note_long", "Note");
            if (await Places.ShelfAsync(scope.Db, form.SiteId, form.PlaceId, cancel) is not { } place) return Error.Invalid("site_required", "Site");
            if (form.Kind == DocumentKind.Move)
            {
                if (form is { Aside: false, ToPlaceId: null } && form.ToSiteId == form.SiteId) return Error.Invalid("move_same", "To");
                if (await scope.Db.Locations.AsNoTracking().SingleOrDefaultAsync(l => l.SiteId == form.SiteId && l.Active && (form.Aside ? l.Kind == LocationKind.Quarantine : l.Id == form.ToPlaceId && l.Kind != LocationKind.Transit), cancel) is not { } to) return Error.Invalid("move_to", "To");
                if (to.Id == place) return Error.Invalid("move_same", "To");
                // Setting goods aside takes them off sale, so the next person must be able to read why.
                if (to.Kind == LocationKind.Quarantine && note.Length == 0) return Error.Invalid("aside_note", "Note");
                var move = await Ledger.NewDocumentAsync(scope, DocumentKind.Move, form.SiteId, day, cancel, place, to.Id);
                move.Reason = note.Length > 0 ? note : null;
                return new Started(move.Id, DocumentState.Draft, false);
            }
            if (form.Kind == DocumentKind.Transfer)
            {
                if (form.ToSiteId == form.SiteId || !await scope.Db.Sites.AnyAsync(s => s.Id == form.ToSiteId && s.Active, cancel)) return Error.Invalid("move_to", "To");
                if (form.DueOn is not { } expected || expected < day || expected > today.AddDays(90)) return Error.Invalid("arrival_date", "DueOn");
                var transfer = await Ledger.NewDocumentAsync(scope, DocumentKind.Transfer, form.SiteId, day, cancel, place);
                var way = new Location { TenantId = tenantId, Id = Guid.CreateVersion7(), SiteId = form.SiteId, Code = transfer.Number, Kind = LocationKind.Transit };
                scope.Db.Locations.Add(way);
                (transfer.ToPlaceId, transfer.ToSiteId, transfer.DueOn, transfer.Note) = (way.Id, form.ToSiteId, expected, note.Length > 0 ? note : null);
                return new Started(transfer.Id, DocumentState.Draft, false);
            }
            if (form.Kind == DocumentKind.Issue)
            {
                if (!IssueReasons.Contains(form.Reason)) return Error.Invalid("issue_reason", "Reason");
                if (form.Reason == "other" && note.Length == 0) return Error.Invalid("issue_note", "Note");
                var issue = await Ledger.NewDocumentAsync(scope, DocumentKind.Issue, form.SiteId, day, cancel, place);
                (issue.Reason, issue.Note) = (form.Reason, note.Length > 0 ? note : null);
                return new Started(issue.Id, DocumentState.Draft, false);
            }
            if (form.Kind == DocumentKind.Hold)
            {
                var party = Variants.Clean(form.Party);
                if (party.Length > 100) return Error.Invalid("party_long", "Party");
                if (form.DueOn is not { } until || until < today || until > today.AddDays(365)) return Error.Invalid("hold_date", "DueOn");
                var hold = await Ledger.NewDocumentAsync(scope, DocumentKind.Hold, form.SiteId, day, cancel, place);
                (hold.Party, hold.DueOn, hold.Note) = (party.Length > 0 ? party : null, until, note.Length > 0 ? note : null);
                return new Started(hold.Id, DocumentState.Draft, false);
            }

            if (ModuleOff(scope, DocumentKind.Receipt, form.OrderId is not null) is { } off) return off;
            var order = form.OrderId is { } ordered ? await Orders.LockAsync(scope, ordered, cancel) : null;
            if (form.OrderId is not null && (order is null || order.SiteId != form.SiteId)) return Error.Invalid("order_site", "Order");
            if (order is { State: not OrderState.Sent }) return Error.Conflict("order_not_sent", "Order", [order.Number]);
            var name = Variants.Clean(form.Supplier);
            if (order is null && name.Length is 0 or > 100) return Error.Invalid("supplier_required", "Supplier");
            var slip = Variants.Clean(form.SlipNo);
            if (slip.Length > 60) return Error.Invalid("slip_long", "SlipNo");
            if (form.WithoutSlip ? slip.Length > 0 : Placeholders.Contains(slip.ToUpperInvariant())) return Error.Invalid(form.WithoutSlip ? "slip_both" : "slip_required", "SlipNo");

            var key = name.ToUpperInvariant();
            var supplier = await scope.Db.Suppliers.SingleOrDefaultAsync(s => order == null ? s.NameKey == key : s.Id == order.SupplierId, cancel);
            if (supplier is null) scope.Db.Suppliers.Add(supplier = new Supplier { TenantId = tenantId, Id = Guid.CreateVersion7(), Name = name, NameKey = key });
            if (slip.Length > 0 && await ClaimedAsync(scope, supplier.Id, slip, cancel) is { } earlier) return new Started(earlier.Id, earlier.State, true);

            var receipt = await Ledger.NewDocumentAsync(scope, DocumentKind.Receipt, form.SiteId, day, cancel, place);
            (receipt.SupplierId, receipt.SlipNo, receipt.Note) = (supplier.Id, slip.Length > 0 ? slip : null, note.Length > 0 ? note : null);
            Claim(scope, receipt);
            if (order is not null)
            {
                receipt.OrderId = order.Id;
                var due = (await Orders.DueAsync(scope.Db, order.Id, place, cancel)).Where(d => d.Left > 0).Select(d => d.OrderLineId!.Value).ToList();
                var wanted = await scope.Db.PurchaseLines.AsNoTracking().Where(l => due.Contains(l.Id)).OrderBy(l => l.LineNo).ToListAsync(cancel);
                if (wanted.Count == 0) return Error.Conflict("order_done", "Order", [order.Number]);
                scope.Db.DocumentLines.AddRange(wanted.Select((l, i) => Ledger.NewLine(scope, receipt, i + 1, l.SkuId, l.PackId, l.Factor, place, null)));
            }
            return new Started(receipt.Id, DocumentState.Draft, false);
        }, cancel);

    /// <summary>
    /// Sets part of a saved delivery aside after damage was found later. The draft accepts only what that delivery
    /// brought, so these goods can still go back to the supplier.
    /// </summary>
    public Task<Visit<Guid>> SetAsideFromAsync(Caller caller, Guid tenantId, Guid receiptId, string? reason, CancellationToken cancel = default) =>
        gate.RunAsync<Guid>(caller, tenantId, new(Permissions.Move), async scope =>
        {
            var receipt = await LockDocumentAsync(scope, receiptId, cancel);
            if (receipt is null || !scope.Can(Permissions.ReadStock, receipt.SiteId)) return Error.NotFound;
            if (!scope.Can(Permissions.Move, receipt.SiteId)) return new Error(ErrorKind.Forbidden, "permission_needed", Permissions.Move);
            if (Variants.Clean(reason) is not { Length: > 0 and <= 300 } why) return Error.Invalid("aside_note", "AsideNote");
            var draft = await Ledger.NewDocumentAsync(scope, DocumentKind.Move, receipt.SiteId, Ledger.Today(scope), cancel, receipt.PlaceId, await Places.QuarantineAsync(scope.Db, receipt.SiteId, cancel));
            (draft.ParentId, draft.Reason) = (receiptId, why);
            if (receipt.Kind != DocumentKind.Receipt || await Sources.OfAsync(scope, draft, cancel) is not { Count: > 0 }) return Error.Conflict("aside_nothing");
            return draft.Id;
        }, cancel);

    public Task<Visit<DraftView>> GetAsync(Caller caller, Guid tenantId, Guid documentId, CancellationToken cancel = default) =>
        gate.RunAsync<DraftView>(caller, tenantId, Needs.Membership, async scope =>
        {
            var document = await scope.Db.Documents.AsNoTracking().Include(d => d.Site).Include(d => d.ToSite).Include(d => d.AssignedTo).Include(d => d.Supplier).SingleOrDefaultAsync(d => d.Id == documentId, cancel);
            if (Refuse(scope, document) is { } refused) return refused;
            if (document!.State != DocumentState.Draft) return Error.Conflict("work_closed");
            var lines = await scope.Db.DocumentLines.AsNoTracking().Where(l => l.DocumentId == documentId && !l.Removed).OrderBy(l => l.LineNo).ToListAsync(cancel);
            var ids = lines.Select(l => l.SkuId).Distinct().ToList();
            var items = (await Items.RowsAsync(scope.Db.Skus.Where(s => ids.Contains(s.Id)), cancel)).ToDictionary(i => i.Id);
            var packs = await Items.PacksAsync(scope.Db, ids, cancel);
            var sources = await Sources.OfAsync(scope, document, cancel);
            var places = await scope.Db.Locations.AsNoTracking().Where(l => l.SiteId == document.SiteId && l.Kind != LocationKind.Transit || l.Id == document.PlaceId || l.Id == document.ToPlaceId).Select(l => new PlaceView(l.Id, l.SiteId, l.Code, l.Name, l.Kind, l.IsMain, l.Active)).ToDictionaryAsync(l => l.Id, cancel);
            var running = await scope.Db.Balances.AsNoTracking().Where(b => ids.Contains(b.SkuId) && places.Keys.Contains(b.LocationId)).ToDictionaryAsync(b => (b.SkuId, b.LocationId), b => new Figures(b.OnHand, b.Reserved), cancel);
            foreach (var f in await scope.Db.Freezes.AsNoTracking().Where(f => f.EndedAt == null && ids.Contains(f.SkuId) && places.Keys.Contains(f.LocationId)).ToListAsync(cancel))
                if (running.TryGetValue((f.SkuId, f.LocationId), out var stopped)) running[(f.SkuId, f.LocationId)] = stopped with { Stopped = stopped.OnHand - stopped.Reserved };
            var hidden = await Counts.HiddenAsync(scope, document.SiteId, cancel);
            var views = new List<DraftLine>();
            // Two packs of one item share one stock, so each line shows what is left after the lines above it.
            foreach (var line in lines)
            {
                var at = (line.SkuId, WatchedPlace(document, line));
                var before = running.GetValueOrDefault(at);
                foreach (var change in WorkRules.Changes(document.Kind, line))
                {
                    var here = running.GetValueOrDefault((line.SkuId, change.LocationId));
                    running[(line.SkuId, change.LocationId)] = here with { OnHand = here.OnHand + change.Delta, Reserved = here.Reserved + change.Reserved };
                }
                var seen = !hidden.Contains(line.SkuId);
                views.Add(new(line.Id, line.LineNo, items[line.SkuId], packs[line.SkuId].Single(p => p.Id == line.PackId), line.Entered, line.Quantity, line.Condition, places.GetValueOrDefault(line.LocationId), seen ? before : null, seen ? running.GetValueOrDefault(at) : null,
                    sources is null ? null : sources.SingleOrDefault(s => WorkRules.IsFor(s, line))?.Left ?? (document.OrderId is null ? null : 0), line.HoldId, line.SourceLineId));
            }
            Task<DocumentLink?> Link(Guid? id) => id is null ? Task.FromResult<DocumentLink?>(null) : scope.Db.Documents.Where(d => d.Id == id).Select(d => new DocumentLink(d.Id, d.Kind, d.Number)).SingleOrDefaultAsync(cancel);
            return new DraftView(document.Id, document.Kind, document.Number, new(document.SiteId, document.Site.Code, document.Site.Name, document.Site.Active),
                places[document.PlaceId!.Value], document.ToPlaceId is { } to ? places.GetValueOrDefault(to) : null, document.ToSite is null ? null : new(document.ToSite.Id, document.ToSite.Code, document.ToSite.Name, document.ToSite.Active), places.Values.Count(p => p is { Kind: LocationKind.Sellable, Active: true }) > 1, document.AssignedTo.DisplayName, document.AssignedToId == scope.Member.Id,
                document.Version, document.OccurredOn, document.Supplier?.Name, document.SlipNo, document.Reason, document.Note, document.Party, document.DueOn, await Link(document.ParentId), document.OrderId is { } on ? (on, await scope.Db.PurchaseOrders.Where(o => o.Id == on).Select(o => o.Number).SingleAsync(cancel)) : null, document.ExchangeId, document.ScanAddsOne, views, await LooksLikeAsync(scope, document, lines, cancel), await Link(document.ReplacesId),
                running.Any(r => r.Value.Available < 0 && places[r.Key.LocationId].Kind != LocationKind.Transit && !hidden.Contains(r.Key.SkuId)), views.Where(v => v.Left is not null && v.Condition != Condition.Refused).GroupBy(v => (v.Item.Id, v.HoldId, v.SourceLineId)).Any(g => g.Sum(v => v.Quantity ?? 0) > g.First().Left), WorkRules.StartsFilled(document));
        }, cancel);

    /// <summary>The place whose stock the person needs to see: where goods are taken from, or the shelf that they arrive on.</summary>
    private static Guid WatchedPlace(Document document, DocumentLine line) => document.Kind switch
    {
        DocumentKind.Receipt => document.PlaceId!.Value,
        DocumentKind.Arrival => document.ToPlaceId!.Value,
        DocumentKind.Return => document.PlaceId!.Value,
        _ => line.LocationId,
    };

    private Task<Visit<T>> ChangeAsync<T>(Caller caller, Guid tenantId, Guid documentId, Func<TenantScope, Document, Task<Outcome<T>>> work, CancellationToken cancel, bool anyone = false) =>
        gate.RunAsync<T>(caller, tenantId, Needs.Membership, async scope =>
        {
            var document = await LockDocumentAsync(scope, documentId, cancel);
            if (Refuse(scope, document) is { } refused) return refused;
            if (document!.State != DocumentState.Draft) return Error.Conflict("work_closed");
            if (!anyone && document.AssignedToId != scope.Member.Id) return Error.Conflict("work_held", names: [document.AssignedTo.DisplayName]);
            var outcome = await work(scope, document);
            if (outcome.Ok) document.Version++;
            return outcome;
        }, cancel);

    private static Task<Document?> LockDocumentAsync(TenantScope scope, Guid documentId, CancellationToken cancel) =>
        scope.Db.Documents.FromSql($"SELECT * FROM adastok.documents WHERE tenant_id = {scope.TenantId} AND id = {documentId} FOR UPDATE").Include(d => d.AssignedTo).SingleOrDefaultAsync(cancel);

    /// <summary>A document at a site this person cannot see does not exist for them. Otherwise say which right is missing.</summary>
    private static Error? Refuse(TenantScope scope, Document? document)
    {
        if (document is null || !WorkRules.Drafts.Contains(document.Kind) || !scope.Can(Permissions.ReadStock, document.SiteId)) return Error.NotFound;
        if (!scope.Can(WorkRules.Permission(document.Kind), document.SiteId)) return new Error(ErrorKind.Forbidden, "permission_needed", WorkRules.Permission(document.Kind));
        return ModuleOff(scope, document.Kind, document.OrderId is not null);
    }

    private static Task<Document?> ClaimedAsync(TenantScope scope, Guid supplierId, string slip, CancellationToken cancel)
    {
        var key = slip.ToUpperInvariant();
        return scope.Db.Documents.AsNoTracking().Where(d => scope.Db.SlipClaims.Any(c => c.DocumentId == d.Id && c.SupplierId == supplierId && c.SlipKey == key && c.ReleasedAt == null)).SingleOrDefaultAsync(cancel);
    }

    private static void Claim(TenantScope scope, Document receipt)
    {
        if (receipt.SlipNo is not null)
            scope.Db.SlipClaims.Add(new SlipClaim { TenantId = scope.TenantId, Id = Guid.CreateVersion7(), SupplierId = receipt.SupplierId!.Value, SlipKey = receipt.SlipNo.ToUpperInvariant(), DocumentId = receipt.Id });
    }

    private static Task ReleaseSlipAsync(TenantScope scope, Guid documentId, CancellationToken cancel) =>
        scope.Db.SlipClaims.Where(c => c.DocumentId == documentId && c.ReleasedAt == null).ExecuteUpdateAsync(u => u.SetProperty(c => c.ReleasedAt, scope.Now), cancel);

    private static Task<Outcome<T>> Done<T>(Outcome<T> outcome) => Task.FromResult(outcome);
}

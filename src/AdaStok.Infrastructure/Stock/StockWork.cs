using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Stock;

public sealed record StartWork(DocumentKind Kind, Guid SiteId, DateOnly? OccurredOn, string? Supplier = null, string? SlipNo = null, bool WithoutSlip = false, string? Reason = null, string? Note = null,
    string? Party = null, DateOnly? DueOn = null);
public sealed record Started(Guid DocumentId, DocumentState State, bool SeenBefore);

public sealed record WorkRow(Guid Id, string Number, DocumentState State, string SiteCode, string? Supplier, string? SlipNo, string? Reason, string? Party, string AssignedTo, bool Mine, DateTimeOffset CreatedAt, bool Cancelled);
public sealed record WorkList(DocumentKind Kind, IReadOnlyList<SiteView> Sites, IReadOnlyList<WorkRow> Drafts, IReadOnlyList<WorkRow> Recent, IReadOnlyList<string> Suppliers, DateOnly Today);

/// <summary>What is on the shelf, and how much of it is promised to customers.</summary>
public readonly record struct Figures(decimal OnHand, decimal Reserved)
{
    public decimal Available => OnHand - Reserved;
}

/// <summary>
/// Before and After are empty while this person is counting the item without being shown the expected amount.
/// Left is the most this line may hold when it continues another document, such as a reservation.
/// </summary>
public sealed record DraftLine(Guid Id, int LineNo, ItemRow Item, PackView Pack, decimal? Entered, decimal? Quantity, Figures? Before, Figures? After, decimal? Left);
public sealed record DraftView(Guid Id, DocumentKind Kind, string Number, SiteView Site, string AssignedTo, bool Mine, int Version, DateOnly OccurredOn, string? Supplier, string? SlipNo, string? Reason, string? Note,
    string? Party, DateOnly? DueOn, DocumentLink? Parent, bool ScanAddsOne, IReadOnlyList<DraftLine> Lines, IReadOnlyList<DocumentLink> LooksLike, DocumentLink? Replaces, bool NotEnough, bool TooMuch);

/// <summary>What a draft may take from the document it continues.</summary>
internal sealed record SourceLine(Guid SkuId, decimal Left, Guid? HoldId = null);

public enum ScanOutcome { Added, AlreadyThere, AddedOne, Repeated, Choose, Unknown }
public sealed record ScanResult(ScanOutcome Outcome, Guid? LineId, string Text, IReadOnlyList<Match> Choices, IReadOnlyList<Match> Similar);

/// <summary>
/// Deliveries, goods going out and reservations. All are drafts on the server until a person confirms them, so a shared device,
/// a lost connection or a closed tab never loses or repeats the work.
/// </summary>
public sealed partial class StockWork(TenantGate gate)
{
    public static readonly IReadOnlyList<string> IssueReasons = ["sale", "own_use", "sample", "other"];
    /// <summary>Words people type when there is no slip. As a slip number they would make unrelated deliveries look like one.</summary>
    private static readonly HashSet<string> Placeholders = ["", "-", "--", "0", "N/A", "NA", "NONE", "NO", "NIL", "TANPA", "TIDAK ADA", "TDK ADA", "KOSONG", "X", "XX", "XXX", "?"];
    private static readonly TimeSpan LooksLikeWindow = TimeSpan.FromDays(3);
    private const int MostLines = 200;

    /// <summary>The kinds a person builds up line by line. The others are made by a single action.</summary>
    internal static readonly IReadOnlyList<DocumentKind> Kinds = [DocumentKind.Receipt, DocumentKind.Issue, DocumentKind.Hold];

    internal static string PermissionFor(DocumentKind kind) => kind switch
    {
        DocumentKind.Receipt => Permissions.Receive,
        DocumentKind.Hold => Permissions.Reserve,
        _ => Permissions.Issue,
    };

    private static string ModuleFor(DocumentKind kind) => kind switch
    {
        DocumentKind.Receipt => Modules.DirectReceipt,
        DocumentKind.Hold => Modules.Reservations,
        _ => Modules.DirectIssue,
    };

    private static Needs NeedsFor(DocumentKind kind, Guid? site = null) => new(PermissionFor(kind), site is null ? Reach.AnySite : Reach.Site, site, Module: ModuleFor(kind));

    public Task<Visit<WorkList>> ListAsync(Caller caller, Guid tenantId, DocumentKind kind, CancellationToken cancel = default) =>
        gate.RunAsync<WorkList>(caller, tenantId, NeedsFor(kind), async scope =>
        {
            var sites = await StockViews.SitesAsync(scope, PermissionFor(kind), cancel);
            var ids = sites.Select(s => s.Id).ToList();
            async Task<List<WorkRow>> Rows(DocumentState state, int take) => await scope.Db.Documents.AsNoTracking().Where(d => d.Kind == kind && d.State == state && ids.Contains(d.SiteId))
                .OrderByDescending(d => d.CreatedAt).Take(take).Select(d => new WorkRow(d.Id, d.Number, d.State, d.Site.Code, d.Supplier!.Name, d.SlipNo, d.Reason, d.Party, d.AssignedTo.DisplayName, d.AssignedToId == scope.Member.Id, d.CreatedAt,
                    scope.Db.Postings.Any(p => scope.Db.Postings.Any(o => o.Id == p.ReversesId && o.DocumentId == d.Id)))).ToListAsync(cancel);
            var suppliers = kind == DocumentKind.Receipt ? await scope.Db.Suppliers.AsNoTracking().OrderBy(s => s.NameKey).Select(s => s.Name).Take(200).ToListAsync(cancel) : [];
            return new WorkList(kind, sites, await Rows(DocumentState.Draft, 50), await Rows(DocumentState.Posted, 15), suppliers, Ledger.Today(scope));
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
            if (form.Kind == DocumentKind.Issue)
            {
                if (!IssueReasons.Contains(form.Reason)) return Error.Invalid("issue_reason", "Reason");
                if (form.Reason == "other" && note.Length == 0) return Error.Invalid("issue_note", "Note");
                var issue = await Ledger.NewDocumentAsync(scope, DocumentKind.Issue, form.SiteId, day, cancel);
                (issue.Reason, issue.Note) = (form.Reason, note.Length > 0 ? note : null);
                return new Started(issue.Id, DocumentState.Draft, false);
            }
            if (form.Kind == DocumentKind.Hold)
            {
                var party = Variants.Clean(form.Party);
                if (party.Length > 100) return Error.Invalid("party_long", "Party");
                if (form.DueOn is not { } until || until < today || until > today.AddDays(365)) return Error.Invalid("hold_date", "DueOn");
                var hold = await Ledger.NewDocumentAsync(scope, DocumentKind.Hold, form.SiteId, day, cancel);
                (hold.Party, hold.DueOn, hold.Note) = (party.Length > 0 ? party : null, until, note.Length > 0 ? note : null);
                return new Started(hold.Id, DocumentState.Draft, false);
            }

            var name = Variants.Clean(form.Supplier);
            if (name.Length is 0 or > 100) return Error.Invalid("supplier_required", "Supplier");
            var slip = Variants.Clean(form.SlipNo);
            if (slip.Length > 60) return Error.Invalid("slip_long", "SlipNo");
            if (form.WithoutSlip ? slip.Length > 0 : Placeholders.Contains(slip.ToUpperInvariant())) return Error.Invalid(form.WithoutSlip ? "slip_both" : "slip_required", "SlipNo");

            var key = name.ToUpperInvariant();
            var supplier = await scope.Db.Suppliers.SingleOrDefaultAsync(s => s.NameKey == key, cancel);
            if (supplier is null) scope.Db.Suppliers.Add(supplier = new Supplier { TenantId = tenantId, Id = Guid.CreateVersion7(), Name = name, NameKey = key });
            if (slip.Length > 0 && await ClaimedAsync(scope, supplier.Id, slip, cancel) is { } earlier) return new Started(earlier.Id, earlier.State, true);

            var receipt = await Ledger.NewDocumentAsync(scope, DocumentKind.Receipt, form.SiteId, day, cancel);
            (receipt.SupplierId, receipt.SlipNo, receipt.Note) = (supplier.Id, slip.Length > 0 ? slip : null, note.Length > 0 ? note : null);
            Claim(scope, receipt);
            return new Started(receipt.Id, DocumentState.Draft, false);
        }, cancel);

    public Task<Visit<DraftView>> GetAsync(Caller caller, Guid tenantId, Guid documentId, CancellationToken cancel = default) =>
        gate.RunAsync<DraftView>(caller, tenantId, Needs.Membership, async scope =>
        {
            var document = await scope.Db.Documents.AsNoTracking().Include(d => d.Site).Include(d => d.AssignedTo).Include(d => d.Supplier).SingleOrDefaultAsync(d => d.Id == documentId, cancel);
            if (Refuse(scope, document) is { } refused) return refused;
            if (document!.State != DocumentState.Draft) return Error.Conflict("work_closed");
            var lines = await scope.Db.DocumentLines.AsNoTracking().Where(l => l.DocumentId == documentId && !l.Removed).OrderBy(l => l.LineNo).ToListAsync(cancel);
            var ids = lines.Select(l => l.SkuId).Distinct().ToList();
            var items = (await Items.RowsAsync(scope.Db.Skus.Where(s => ids.Contains(s.Id)), cancel)).ToDictionary(i => i.Id);
            var packs = await Items.PacksAsync(scope.Db, ids, cancel);
            var stock = await StockViews.AmountsAsync(scope, ids, document.SiteId, null, cancel);
            var sources = await SourcesAsync(scope, document, cancel);
            // Two packs of one item share one stock, so each line shows what is left after the lines above it.
            var hidden = await Counts.HiddenAsync(scope, document.SiteId, cancel);
            var running = ids.ToDictionary(i => i, i => stock.GetValueOrDefault(i));
            var views = new List<DraftLine>();
            foreach (var line in lines)
            {
                var before = running[line.SkuId];
                running[line.SkuId] = new(before.OnHand + Changes(document.Kind, line).Sum(c => c.Delta), before.Reserved + Changes(document.Kind, line).Sum(c => c.Reserved));
                views.Add(new(line.Id, line.LineNo, items[line.SkuId], packs[line.SkuId].Single(p => p.Id == line.PackId), line.Entered, line.Quantity, hidden.Contains(line.SkuId) ? null : before, hidden.Contains(line.SkuId) ? null : running[line.SkuId],
                    sources?.SingleOrDefault(s => IsFor(s, line))?.Left));
            }
            Task<DocumentLink?> Link(Guid? id) => id is null ? Task.FromResult<DocumentLink?>(null) : scope.Db.Documents.Where(d => d.Id == id).Select(d => new DocumentLink(d.Id, d.Kind, d.Number)).SingleOrDefaultAsync(cancel);
            return new DraftView(document.Id, document.Kind, document.Number, new(document.SiteId, document.Site.Code, document.Site.Name, document.Site.Active), document.AssignedTo.DisplayName, document.AssignedToId == scope.Member.Id,
                document.Version, document.OccurredOn, document.Supplier?.Name, document.SlipNo, document.Reason, document.Note, document.Party, document.DueOn, await Link(document.ParentId), document.ScanAddsOne, views, await LooksLikeAsync(scope, document, lines, cancel), await Link(document.ReplacesId),
                running.Any(r => r.Value.Available < 0 && !hidden.Contains(r.Key)), sources?.Any(s => lines.Where(l => IsFor(s, l)).Sum(l => l.Quantity ?? 0) > s.Left) == true);
        }, cancel);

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
    public Task<Visit<ScanResult>> AddPackAsync(Caller caller, Guid tenantId, Guid documentId, Guid packId, CancellationToken cancel = default) =>
        ChangeAsync<ScanResult>(caller, tenantId, documentId, (scope, document) => PutAsync(scope, document, packId, "", cancel), cancel);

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
            if (lines.Any(l => l.Quantity is null or 0)) return Error.Conflict("work_blank");
            // Moving an item while counting it blind would reveal its stock, and would spoil the count as well.
            var counting = await Counts.HiddenAsync(scope, document.SiteId, cancel);
            if (lines.Where(l => counting.Contains(l.SkuId)).Select(l => l.SkuId).ToList() is { Count: > 0 } busy)
                return Error.Conflict("counting_now", names: await scope.Db.Skus.Where(s => busy.Contains(s.Id)).OrderBy(s => s.CodeKey).Select(s => s.Code).ToListAsync(cancel));
            var alike = await LooksLikeAsync(scope, document, lines, cancel);
            if (alike.Count > 0)
            {
                if (Variants.Clean(separateReason) is not { Length: > 0 and <= 300 } why) return Error.Conflict("looks_received", "SeparateReason", [.. alike.Select(a => a.Number)]);
                document.SeparateReason = why;
            }
            if (document.Kind == DocumentKind.Hold && document.DueOn < Ledger.Today(scope)) return Error.Conflict("hold_date");
            if (document.Kind == DocumentKind.Hold) scope.Db.Holds.AddRange(lines.Select(l => Reservations.NewHold(document.Id, l, Ledger.EndOf(scope, document.DueOn!.Value))));
            var posting = await Ledger.PostAsync(scope, document, commandKey, [.. lines.SelectMany(l => Changes(document.Kind, l))], null, cancel);
            if (!posting.Ok) return posting.Error!;
            document.Version++;
            Ledger.Remember(scope, commandKey, fingerprint, documentId);
            scope.Audit(document.Kind switch { DocumentKind.Receipt => "stock.received", DocumentKind.Hold => "stock.reserved", _ => "stock.issued" }, document.Number, ("rows", $"{lines.Count}"));
            return documentId;
        }, cancel);

    /// <summary>
    /// Cancels a saved delivery or issue with an opposite posting. Both stay visible. It fails when the goods are no
    /// longer there, and under separate review the person who saved it cannot cancel it alone.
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
            if (original.State != DocumentState.Posted || original.Kind is not (DocumentKind.Receipt or DocumentKind.Issue)) return Error.Conflict("cannot_cancel");
            var posting = await scope.Db.Postings.SingleAsync(p => p.DocumentId == documentId, cancel);
            if (await scope.Db.Postings.AnyAsync(p => p.ReversesId == posting.Id, cancel)) return Error.Conflict("already_cancelled");
            if (scope.Settings.SeparateReviewer && posting.ActorId == scope.Member.Id) return Error.Conflict("other_person_needed");

            var moved = await scope.Db.Movements.AsNoTracking().Where(m => m.PostingId == posting.Id).ToListAsync(cancel);
            var lines = await scope.Db.DocumentLines.AsNoTracking().Where(l => l.DocumentId == documentId && !l.Removed).OrderBy(l => l.LineNo).ToListAsync(cancel);
            var opposite = await Ledger.NewDocumentAsync(scope, DocumentKind.Reversal, original.SiteId, Ledger.Today(scope), cancel);
            opposite.Reason = why;
            var copies = lines.Select((l, i) => (Old: l.Id, New: Ledger.NewLine(scope, opposite, i + 1, l.SkuId, l.PackId, l.Factor, l.LocationId, l.Entered, l.HoldId))).ToDictionary(c => c.Old, c => c.New);
            var changes = moved.Select(m => new StockChange(copies[m.LineId], -m.Delta, -m.ReservedDelta, m.HoldId, m.LocationId)).ToList();
            scope.Db.DocumentLines.AddRange(copies.Values);
            var undone = await Ledger.PostAsync(scope, opposite, commandKey, changes, posting.Id, cancel);
            if (!undone.Ok) return undone.Error is { Code: "not_enough" or "only_reserved_left" } gone ? gone with { Code = "goods_gone" } : undone.Error!;
            await ReleaseSlipAsync(scope, documentId, cancel);
            Ledger.Remember(scope, commandKey, fingerprint, opposite.Id);
            scope.Audit("stock.cancelled", original.Number, ("note", why), ("by", opposite.Number));
            return opposite.Id;
        }, cancel);

    /// <summary>Opens a draft with the cancelled document's lines, for entering it correctly under the same slip.</summary>
    public Task<Visit<Guid>> ReplaceAsync(Caller caller, Guid tenantId, Guid documentId, CancellationToken cancel = default) =>
        gate.RunAsync<Guid>(caller, tenantId, Needs.Membership, async scope =>
        {
            var original = await LockDocumentAsync(scope, documentId, cancel);
            if (Refuse(scope, original) is { } refused) return refused;
            if (original!.ParentId is not null || !await scope.Db.Postings.AnyAsync(p => scope.Db.Postings.Any(o => o.Id == p.ReversesId && o.DocumentId == documentId), cancel)) return Error.Conflict("cannot_replace");
            if (await scope.Db.Documents.Where(d => d.ReplacesId == documentId && d.State != DocumentState.Void).Select(d => (Guid?)d.Id).SingleOrDefaultAsync(cancel) is { } existing) return existing;
            if (original.SlipNo is { } slip && await ClaimedAsync(scope, original.SupplierId!.Value, slip, cancel) is { } other) return Error.Conflict("slip_taken", names: [other.Number]);
            var draft = await Ledger.NewDocumentAsync(scope, original.Kind, original.SiteId, original.OccurredOn, cancel);
            (draft.ReplacesId, draft.SupplierId, draft.SlipNo, draft.Reason, draft.Note) = (documentId, original.SupplierId, original.SlipNo, original.Reason, original.Note);
            Claim(scope, draft);
            var lines = await scope.Db.DocumentLines.AsNoTracking().Where(l => l.DocumentId == documentId && !l.Removed).OrderBy(l => l.LineNo).ToListAsync(cancel);
            scope.Db.DocumentLines.AddRange(lines.Select((l, i) => Ledger.NewLine(scope, draft, i + 1, l.SkuId, l.PackId, l.Factor, l.LocationId, l.Entered)));
            return draft.Id;
        }, cancel);

    /// <summary>What one line does to stock when its document is saved.</summary>
    private static IEnumerable<StockChange> Changes(DocumentKind kind, DocumentLine line)
    {
        var amount = line.Quantity ?? 0;
        yield return kind switch
        {
            DocumentKind.Receipt => new(line, amount),
            DocumentKind.Hold => new(line, 0, amount, line.Id),
            _ => new(line, -amount, line.HoldId is null ? 0 : -amount, line.HoldId),
        };
    }

    private static bool IsFor(SourceLine source, DocumentLine line) => source.SkuId == line.SkuId && source.HoldId == line.HoldId;

    /// <summary>Nothing when the draft stands on its own. Otherwise only the goods of the earlier document may go on it.</summary>
    private static async Task<IReadOnlyList<SourceLine>?> SourcesAsync(TenantScope scope, Document document, CancellationToken cancel)
    {
        if (document.ParentId is not { } parent) return null;
        return await scope.Db.Holds.AsNoTracking().Where(h => h.DocumentId == parent && h.Remaining > 0).OrderBy(h => h.Id).Select(h => new SourceLine(h.SkuId, h.Remaining, h.Id)).ToListAsync(cancel);
    }

    /// <summary>
    /// A scanner types into whichever field has the cursor. Without this check, scanning the next box while a quantity
    /// is open would record its barcode as the amount.
    /// </summary>
    internal static async Task<bool> IsCodeAsync(TenantDb db, string text, CancellationToken cancel) =>
        text.All(char.IsAsciiDigit) && (text.Length >= 8 || text.Length > 1 && text[0] == '0' || await db.ItemCodes.AnyAsync(c => c.Code == text && c.EndedAt == null, cancel));

    private async Task<Outcome<ScanResult>> PutAsync(TenantScope scope, Document document, Guid packId, string text, CancellationToken cancel)
    {
        var pack = await scope.Db.Packs.AsNoTracking().Include(p => p.Sku).SingleOrDefaultAsync(p => p.Id == packId, cancel);
        if (pack is null) return Error.NotFound;
        if (document.Kind == DocumentKind.Receipt && !pack.Sku.Active) return Error.Conflict("item_not_received", names: [pack.Sku.Code]);
        var source = (await SourcesAsync(scope, document, cancel))?.Where(s => s.SkuId == pack.SkuId).ToList();
        if (source is { Count: 0 }) return Error.Conflict("not_on_source", names: [pack.Sku.Code]);
        var lines = await scope.Db.DocumentLines.Where(l => l.DocumentId == document.Id).ToListAsync(cancel);
        if (lines.FirstOrDefault(l => l.PackId == packId && !l.Removed) is { } there)
        {
            if (!document.ScanAddsOne || text.Length == 0) return new ScanResult(ScanOutcome.AlreadyThere, there.Id, text, [], []);
            (there.Entered, there.Quantity) = ((there.Entered ?? 0) + 1, ((there.Entered ?? 0) + 1) * there.Factor);
            return new ScanResult(ScanOutcome.AddedOne, there.Id, text, [], []);
        }
        if (lines.Count >= MostLines) return Error.Conflict("work_full");
        var line = Ledger.NewLine(scope, document, lines.Select(l => l.LineNo).DefaultIfEmpty(0).Max() + 1, pack.SkuId, packId, pack.Factor, await Ledger.SellableAsync(scope.Db, document.SiteId, cancel), document.ScanAddsOne && text.Length > 0 ? 1 : null, source?[0].HoldId);
        scope.Db.DocumentLines.Add(line);
        return new ScanResult(document.ScanAddsOne && text.Length > 0 ? ScanOutcome.AddedOne : ScanOutcome.Added, line.Id, text, [], []);
    }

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
        if (document is null || !Kinds.Contains(document.Kind) || !scope.Can(Permissions.ReadStock, document.SiteId)) return Error.NotFound;
        if (!scope.Can(PermissionFor(document.Kind), document.SiteId)) return new Error(ErrorKind.Forbidden, "permission_needed", PermissionFor(document.Kind));
        return scope.Settings.Modules.Contains(ModuleFor(document.Kind)) ? null : new Error(ErrorKind.Forbidden, "module_off", ModuleFor(document.Kind));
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

using System.Security.Cryptography;
using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Core.Imports;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Imports;

public sealed record JobRow(Guid Id, int Number, string FileName, ImportState State, string AssignedTo, bool Mine, DateOnly CountedOn, DateTimeOffset CreatedAt);
public sealed record JobList(IReadOnlyList<JobRow> Jobs);
public sealed record Uploaded(Guid JobId, bool SeenBefore);
public sealed record JobView(JobRow Job, string? SheetName, IReadOnlyList<string> IgnoredSheets, IReadOnlyList<string> Headers, int Version, ImportMapping? Mapping,
    ImportMapping Suggested, IReadOnlyList<StagedRow> Sample, IReadOnlyList<SiteRef> Sites, Review? Review, int MissingItems, IReadOnlyList<OpeningDocument> Documents);

public sealed record OpeningDocument(Guid Id, string Number, string SiteName);

/// <summary>Undo returns a row to what the file says.</summary>
public enum RowDecision { Fix, Exclude, Undo, Confirm }
public sealed record RowChange(RowDecision Decision, Guid? PackId = null, Guid? SiteId = null, decimal? Quantity = null, string? Note = null);

/// <summary>
/// Stages an opening count from a spreadsheet. Nothing here changes stock: a saved count fixes one opening
/// quantity per item and site, ready to be posted once.
/// </summary>
public sealed class OpeningImports(TenantGate gate)
{
    private const int SampleRows = 5;
    private static readonly Needs ToImport = new(Permissions.ManageCatalog, Reach.WholeBusiness, Module: Modules.Catalog);

    public Task<Visit<JobList>> ListAsync(Caller caller, Guid tenantId, CancellationToken cancel = default) =>
        gate.RunAsync<JobList>(caller, tenantId, ToImport, async scope =>
            new JobList([.. (await scope.Db.ImportJobs.AsNoTracking().Include(j => j.AssignedTo).OrderByDescending(j => j.Number).Take(50).ToListAsync(cancel)).Select(j => ToRow(j, scope))]), cancel);

    /// <summary>The same file again leads back to its first import, unless that one was discarded.</summary>
    public async Task<Visit<Uploaded>> UploadAsync(Caller caller, Guid tenantId, byte[] file, string fileName, DateOnly? countedOn, CancellationToken cancel = default)
    {
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(file));
        Outcome<Sheet>? read = null;
        using var turn = await HeavyWork.TakeTurnAsync(cancel);
        return await gate.RunAsync<Uploaded>(caller, tenantId, ToImport, async scope =>
        {
            if (await scope.Db.ImportJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Fingerprint == fingerprint && j.State != ImportState.Discarded, cancel) is { } before)
                return new Uploaded(before.Id, true);
            var today = Ledger.Today(scope);
            if (countedOn is null || countedOn > today || countedOn < today.AddYears(-1)) return Error.Invalid("counted_on", "CountedOn");
            // Read only after the membership check, so a stranger cannot make the server unpack files.
            read ??= SheetReader.Read(file, fileName);
            if (!read.Ok) return read.Error!;

            var sheet = read.Value;
            var job = new ImportJob
            {
                TenantId = tenantId, Id = Guid.CreateVersion7(), Number = (await scope.Db.ImportJobs.MaxAsync(j => (int?)j.Number, cancel) ?? 0) + 1,
                FileName = Path.GetFileName(fileName) is { Length: > 200 } name ? name[..200] : Path.GetFileName(fileName), SheetName = sheet.Name, IgnoredSheets = [.. sheet.Ignored],
                Fingerprint = fingerprint, Headers = sheet.Headers, State = ImportState.Mapping, CountedOn = countedOn.Value, AssignedToId = scope.Member.Id, Version = 1, CreatedAt = scope.Now,
            };
            scope.Db.ImportJobs.Add(job);
            scope.Db.ImportRows.AddRange(sheet.Rows.Select(r => new ImportRow { TenantId = tenantId, JobId = job.Id, RowNo = r.RowNo, Cells = r.Cells, Kinds = r.Kinds }));
            scope.Audit("import.started", $"#{job.Number} {job.FileName}", ("rows", $"{sheet.Rows.Count}"));
            return new Uploaded(job.Id, false);
        }, cancel);
    }

    public Task<Visit<JobView>> GetAsync(Caller caller, Guid tenantId, Guid jobId, CancellationToken cancel = default) =>
        gate.RunAsync<JobView>(caller, tenantId, ToImport, async scope =>
        {
            var job = await scope.Db.ImportJobs.AsNoTracking().Include(j => j.AssignedTo).SingleOrDefaultAsync(j => j.Id == jobId, cancel);
            if (job is null) return Error.NotFound;
            var sites = await SitesAsync(scope.Db, cancel);
            var suggested = job.Mapping ?? await SuggestAsync(scope, job, sites, cancel);
            var sample = await StagedAsync(scope.Db.ImportRows.Where(r => r.JobId == jobId).OrderBy(r => r.RowNo).Take(SampleRows), cancel);
            var review = job.Mapping is null ? null : await ReviewAsync(scope.Db, job, sites, cancel);
            return new JobView(ToRow(job, scope), job.SheetName, job.IgnoredSheets, job.Headers, job.Version, job.Mapping, suggested, sample, sites, review, review is null ? 0 : Missing(review).Count,
                job.State != ImportState.Posted ? [] : await scope.Db.Documents.Where(d => d.ImportJobId == jobId).OrderBy(d => d.Number).Select(d => new OpeningDocument(d.Id, d.Number, d.Site.Name)).ToListAsync(cancel));
        }, cancel);

    public Task<Visit<bool>> MapAsync(Caller caller, Guid tenantId, Guid jobId, ImportMapping mapping, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, jobId, async (scope, job) =>
        {
            if (mapping.Check(job.Headers.Length) is { } bad) return bad;
            if (mapping.SiteForAll is { } site && !await scope.Db.Sites.AnyAsync(s => s.Id == site && s.Active, cancel)) return Error.Invalid("site_required");
            job.Mapping = mapping;
            job.State = ImportState.Review;
            return true;
        }, cancel);

    /// <summary>Records one person's decision about one row, with the evidence they give for it.</summary>
    public Task<Visit<bool>> DecideAsync(Caller caller, Guid tenantId, Guid jobId, int rowNo, RowChange change, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, jobId, async (scope, job) =>
        {
            var row = await scope.Db.ImportRows.SingleOrDefaultAsync(r => r.JobId == jobId && r.RowNo == rowNo, cancel);
            if (row is null || job.Mapping is null) return Error.NotFound;
            var note = Variants.Clean(change.Note);
            if (note.Length > 300) return Error.Invalid("note_long", "Note");
            if (change.Decision is RowDecision.Fix or RowDecision.Exclude && note.Length == 0) return Error.Invalid("note_required", "Note");
            switch (change.Decision)
            {
                case RowDecision.Exclude: (row.Excluded, row.Confirmed) = (true, false); break;
                case RowDecision.Undo:
                    (row.Excluded, row.Confirmed, note) = (false, false, "");
                    (row.SkuId, row.PackId, row.SiteId, row.Quantity) = (null, null, null, null);
                    break;
                case RowDecision.Confirm: row.Confirmed = true; break;
                default:
                    if (change is { PackId: null, SiteId: null, Quantity: null }) return Error.Invalid("fix_empty", "Note");
                    if (change.PackId is { } pack)
                    {
                        var review = await ReviewAsync(scope.Db, job, await SitesAsync(scope.Db, cancel), cancel);
                        if (review.Rows.Single(r => r.Row.RowNo == rowNo).Item is not { } item || item.Packs.All(p => p.Id != pack)) return Error.Invalid("unit_unknown", "Pack");
                        (row.SkuId, row.PackId) = (item.Id, pack);
                    }
                    if (change.SiteId is { } site)
                    {
                        if (!await scope.Db.Sites.AnyAsync(s => s.Id == site && s.Active, cancel)) return Error.Invalid("site_required", "Site");
                        row.SiteId = site;
                    }
                    if (change.Quantity is { } quantity)
                    {
                        if (quantity < 0 || quantity >= Units.Limit || !Units.Fits(quantity, Units.StoredScale)) return Error.Invalid("quantity_range", "Quantity");
                        row.Quantity = quantity;
                    }
                    break;
            }
            (row.Note, row.DecidedById, row.DecidedAt) = (note.Length > 0 ? note : null, scope.Member.Id, scope.Now);
            scope.Audit($"import.row_{change.Decision.ToString().ToLowerInvariant()}", $"#{job.Number}", [("row", $"{rowNo}"), .. note.Length > 0 ? new[] { ("note", note) } : []]);
            return true;
        }, cancel);

    /// <summary>Says once what a place name means, for every row that uses it.</summary>
    public Task<Visit<bool>> NameSiteAsync(Caller caller, Guid tenantId, Guid jobId, string? text, Guid? siteId, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, jobId, async (scope, job) =>
        {
            var key = ImportReview.Key(text);
            if (key.Length == 0) return Error.NotFound;
            if (siteId is null || !await scope.Db.Sites.AnyAsync(s => s.Id == siteId && s.Active, cancel)) return Error.Invalid("site_required");
            job.SiteNames = new(job.SiteNames) { [key] = siteId.Value.ToString() };
            return true;
        }, cancel);

    /// <summary>Adds the items the file names and the catalog lacks. They are counted in pieces, and boxes are added by hand.</summary>
    public Task<Visit<int>> AddMissingItemsAsync(Caller caller, Guid tenantId, Guid jobId, CancellationToken cancel = default) =>
        ChangeAsync<int>(caller, tenantId, jobId, async (scope, job) =>
        {
            if (job.Mapping is null) return Error.NotFound;
            var missing = Missing(await ReviewAsync(scope.Db, job, await SitesAsync(scope.Db, cancel), cancel));
            if (Items.FirstBadCode(missing.Select(m => m.Code)) is { } bad) return Error.Invalid("sku_format") with { Names = [bad] };
            foreach (var row in missing) Items.AddCountedInPieces(scope, row.Code, Variants.Clean(row.Name) is { Length: > 0 and <= 200 } name ? name : row.Code);
            return missing.Count;
        }, cancel);

    /// <summary>Leaves out the rows whose opening was already saved from another file, so the rest can go ahead.</summary>
    public Task<Visit<int>> SkipCountedAsync(Caller caller, Guid tenantId, Guid jobId, string note, CancellationToken cancel = default) =>
        ChangeAsync<int>(caller, tenantId, jobId, async (scope, job) =>
        {
            if (job.Mapping is null) return Error.NotFound;
            var review = await ReviewAsync(scope.Db, job, await SitesAsync(scope.Db, cancel), cancel);
            var numbers = review.Positions.Where(p => p.Saved is not null).SelectMany(p => p.RowNos).ToList();
            await scope.Db.ImportRows.Where(r => r.JobId == jobId && numbers.Contains(r.RowNo)).ExecuteUpdateAsync(u => u
                .SetProperty(r => r.Excluded, true).SetProperty(r => r.Note, note).SetProperty(r => r.DecidedById, scope.Member.Id).SetProperty(r => r.DecidedAt, scope.Now), cancel);
            scope.Audit("import.row_exclude", $"#{job.Number}", ("rows", $"{numbers.Count}"), ("note", note));
            return numbers.Count;
        }, cancel);

    /// <summary>
    /// Fixes the opening quantities. It needs every row resolved and the version the person reviewed. Each row keeps
    /// the item, pack, site and amount it was counted with, so a later catalog change cannot alter the evidence.
    /// </summary>
    public Task<Visit<int>> SaveAsync(Caller caller, Guid tenantId, Guid jobId, int version, CancellationToken cancel = default) =>
        ChangeAsync<int>(caller, tenantId, jobId, async (scope, job) =>
        {
            if (job.Version != version) return Error.Conflict("import_changed");
            if (job.Mapping is null) return Error.NotFound;
            var review = await ReviewAsync(scope.Db, job, await SitesAsync(scope.Db, cancel), cancel);
            if (!review.CanSave) return Error.Conflict("import_unresolved");
            scope.Db.OpeningPositions.AddRange(review.Positions.Select(p => new OpeningPosition
            {
                TenantId = tenantId, Id = Guid.CreateVersion7(), JobId = jobId, SkuId = p.Item.Id, SiteId = p.Site.Id, Quantity = p.Total, SavedAt = scope.Now,
            }));
            var rows = review.Rows.Where(r => !r.Row.Excluded).ToList();
            await scope.Db.Database.ExecuteSqlAsync($"""
                UPDATE adastok.import_rows r SET sku_id = v.sku, pack_id = v.pack, site_id = v.site, quantity = v.amount
                FROM unnest({rows.Select(r => r.Row.RowNo).ToArray()}, {rows.Select(r => r.Item!.Id).ToArray()}, {rows.Select(r => r.Pack!.Id).ToArray()}, {rows.Select(r => r.Site!.Id).ToArray()}, {rows.Select(r => r.Entered!.Value).ToArray()})
                  AS v(row_no, sku, pack, site, amount)
                WHERE r.tenant_id = {tenantId} AND r.job_id = {jobId} AND r.row_no = v.row_no
                """, cancel);
            (job.State, job.SavedAt) = (ImportState.Saved, scope.Now);
            scope.Audit("import.saved", $"#{job.Number} {job.FileName}", ("positions", $"{review.Positions.Count}"), ("rows", $"{rows.Count}"));
            return review.Positions.Count;
        }, cancel);

    /// <summary>
    /// Turns a saved count into stock, once. An item that already moved at a site keeps its own history,
    /// so it is refused here and belongs in a stock count instead.
    /// </summary>
    public Task<Visit<Guid>> PostAsync(Caller caller, Guid tenantId, Guid jobId, Guid commandKey, CancellationToken cancel = default) =>
        gate.RunAsync<Guid>(caller, tenantId, ToImport, async scope =>
        {
            var db = scope.Db;
            var job = await db.ImportJobs.FromSql($"SELECT * FROM adastok.import_jobs WHERE tenant_id = {tenantId} AND id = {jobId} FOR UPDATE").Include(j => j.AssignedTo).SingleOrDefaultAsync(cancel);
            if (job is null) return Error.NotFound;
            var fingerprint = Ledger.Fingerprint("opening", jobId);
            var before = await Ledger.ReplayAsync(scope, commandKey, fingerprint, cancel);
            if (!before.Ok) return before.Error!;
            if (before.Value is not null) return jobId;
            if (job.State != ImportState.Saved) return Error.Conflict("import_closed");
            if (job.AssignedToId != scope.Member.Id) return Error.Conflict("import_held", names: [job.AssignedTo.DisplayName]);

            var positions = await db.OpeningPositions.Where(p => p.JobId == jobId && p.ReleasedAt == null).ToListAsync(cancel);
            var siteIds = positions.Select(p => p.SiteId).Distinct().ToList();
            var locations = await db.Locations.Where(l => siteIds.Contains(l.SiteId) && l.IsMain).ToDictionaryAsync(l => l.SiteId, l => l.Id, cancel);
            await Ledger.LockAsync(scope, positions.Select(p => (p.SkuId, locations[p.SiteId])), cancel);
            var moved = await db.OpeningPositions.Where(p => p.JobId == jobId && p.ReleasedAt == null && db.Balances.Any(b => b.SkuId == p.SkuId && b.Location.SiteId == p.SiteId && b.Version > 0)).Select(p => p.SkuId).Distinct().ToListAsync(cancel);
            if (moved.Count > 0) return Error.Conflict("opening_too_late", names: await Ledger.CodesAsync(scope, moved, cancel));

            var skuIds = positions.Select(p => p.SkuId).Distinct().ToList();
            var packs = await db.Packs.AsNoTracking().Where(p => p.IsBase && skuIds.Contains(p.SkuId)).ToDictionaryAsync(p => p.SkuId, p => p.Id, cancel);
            foreach (var site in positions.GroupBy(p => p.SiteId))
            {
                var document = await Ledger.NewDocumentAsync(scope, DocumentKind.Opening, site.Key, job.CountedOn, cancel);
                (document.ImportJobId, document.Reason) = (jobId, job.FileName);
                var lines = site.Select((p, i) => Ledger.NewLine(scope, document, i + 1, p.SkuId, packs[p.SkuId], 1, locations[site.Key], p.Quantity)).ToList();
                db.DocumentLines.AddRange(lines);
                var posting = await Ledger.PostAsync(scope, document, commandKey, [.. lines.Select(l => new StockChange(l, l.Quantity!.Value))], null, cancel);
                if (!posting.Ok) return posting.Error!;
                scope.Audit("stock.opening", document.Number, ("rows", $"{lines.Count}"));
            }
            (job.State, job.Version) = (ImportState.Posted, job.Version + 1);
            Ledger.Remember(scope, commandKey, fingerprint, jobId);
            return jobId;
        }, cancel);

    /// <summary>Possible only while nothing has been posted from it.</summary>
    public Task<Visit<bool>> ReopenAsync(Caller caller, Guid tenantId, Guid jobId, string? reason, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, jobId, async (scope, job) =>
        {
            if (Variants.Clean(reason) is not { Length: > 0 and <= 300 } why) return Error.Invalid("note_required", "Reason");
            if (job.State != ImportState.Saved) return Error.Conflict("import_changed");
            await scope.Db.OpeningPositions.Where(p => p.JobId == jobId && p.ReleasedAt == null).ExecuteUpdateAsync(u => u.SetProperty(p => p.ReleasedAt, scope.Now), cancel);
            (job.State, job.SavedAt) = (ImportState.Review, null);
            scope.Audit("import.reopened", $"#{job.Number} {job.FileName}", ("note", why));
            return true;
        }, cancel, saved: true);

    public Task<Visit<bool>> DiscardAsync(Caller caller, Guid tenantId, Guid jobId, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, jobId, (scope, job) =>
        {
            job.State = ImportState.Discarded;
            scope.Audit("import.discarded", $"#{job.Number} {job.FileName}");
            return Task.FromResult<Outcome<bool>>(true);
        }, cancel);

    /// <summary>Moves a draft to the person asking, and records who had it, who has it, why and at which version.</summary>
    public Task<Visit<bool>> TakeOverAsync(Caller caller, Guid tenantId, Guid jobId, string? reason, CancellationToken cancel = default) =>
        ChangeAsync<bool>(caller, tenantId, jobId, (scope, job) =>
        {
            if (Variants.Clean(reason) is not { Length: > 0 and <= 300 } why) return Task.FromResult<Outcome<bool>>(Error.Invalid("note_required", "Reason"));
            if (job.AssignedToId == scope.Member.Id) return Task.FromResult<Outcome<bool>>(true);
            scope.Audit("import.taken_over", $"#{job.Number} {job.FileName}", ("from", job.AssignedTo.DisplayName), ("note", why), ("version", $"{job.Version}"));
            job.AssignedToId = scope.Member.Id;
            return Task.FromResult<Outcome<bool>>(true);
        }, cancel, saved: true, anyone: true);

    private Task<Visit<T>> ChangeAsync<T>(Caller caller, Guid tenantId, Guid jobId, Func<TenantScope, ImportJob, Task<Outcome<T>>> work, CancellationToken cancel, bool saved = false, bool anyone = false) =>
        gate.RunAsync<T>(caller, tenantId, ToImport, async scope =>
        {
            var job = await scope.Db.ImportJobs.FromSql($"SELECT * FROM adastok.import_jobs WHERE tenant_id = {tenantId} AND id = {jobId} FOR UPDATE").Include(j => j.AssignedTo).SingleOrDefaultAsync(cancel);
            if (job is null) return Error.NotFound;
            if (job.State is ImportState.Discarded or ImportState.Posted || job.State == ImportState.Saved && !saved) return Error.Conflict("import_closed");
            if (!anyone && job.AssignedToId != scope.Member.Id) return Error.Conflict("import_held", names: [job.AssignedTo.DisplayName]);
            var outcome = await work(scope, job);
            if (outcome.Ok) job.Version++;
            return outcome;
        }, cancel);

    private static async Task<Review> ReviewAsync(TenantDb db, ImportJob job, IReadOnlyList<SiteRef> sites, CancellationToken cancel)
    {
        var rows = await StagedAsync(db.ImportRows.Where(r => r.JobId == job.Id).OrderBy(r => r.RowNo), cancel);
        var column = job.Mapping!.Columns[Columns.Code];
        var codes = rows.Select(r => ImportReview.Key(r.Cells[column])).Where(c => c.Length > 0).Distinct().ToList();
        var ids = rows.Select(r => r.SkuId).OfType<Guid>().Distinct().ToList();
        var skus = await db.Skus.AsNoTracking().Where(s => codes.Contains(s.CodeKey) || ids.Contains(s.Id)).Select(s => new { s.Id, s.Code, s.Product.Name, s.BaseUnit, s.Scale, s.Active }).ToListAsync(cancel);
        var skuIds = skus.Select(s => s.Id).ToList();
        var packs = (await db.Packs.AsNoTracking().Where(p => skuIds.Contains(p.SkuId)).ToListAsync(cancel)).ToLookup(p => p.SkuId);
        var saved = await db.OpeningPositions.AsNoTracking().Where(p => p.ReleasedAt == null && p.JobId != job.Id && skuIds.Contains(p.SkuId)).ToDictionaryAsync(p => (p.SkuId, p.SiteId), p => p.Quantity, cancel);
        var items = skus.Select(s => new ItemRef(s.Id, s.Code, s.Name, s.BaseUnit, s.Scale, s.Active,
            [.. packs[s.Id].OrderBy(p => p.RetiredAt is not null).ThenBy(p => p.Factor).Select(p => new PackRef(p.Id, p.Label, p.IsBase, p.Factor, p.EntryScale, p.RetiredAt is not null))]));
        return ImportReview.Evaluate(rows, job.Mapping, items, sites, job.SiteNames.ToDictionary(s => s.Key, s => Guid.Parse(s.Value)), saved);
    }

    private static async Task<ImportMapping> SuggestAsync(TenantScope scope, ImportJob job, IReadOnlyList<SiteRef> sites, CancellationToken cancel)
    {
        // A file with the same headers as an earlier one starts from what was confirmed then.
        var signature = Columns.Signature(job.Headers);
        var earlier = (await scope.Db.ImportJobs.AsNoTracking().Where(j => j.Mapping != null && j.Id != job.Id).OrderByDescending(j => j.Number).Take(20).ToListAsync(cancel))
            .FirstOrDefault(j => Columns.Signature(j.Headers) == signature)?.Mapping;
        if (earlier is not null && (earlier.SiteForAll is null || sites.Any(s => s.Id == earlier.SiteForAll))) return earlier;
        var columns = Columns.Suggest(job.Headers);
        return new(columns, scope.Settings.Locale, !columns.ContainsKey(Columns.Site) && sites is [var only] ? only.Id : null, false);
    }

    /// <summary>One row per code the catalog does not know, in the order of the file.</summary>
    private static IReadOnlyList<ReviewedRow> Missing(Review review) => [.. review.Rows.Where(r => r.Problem == "item_unknown").DistinctBy(r => ImportReview.Key(r.Code))];

    private static async Task<List<StagedRow>> StagedAsync(IQueryable<ImportRow> rows, CancellationToken cancel) =>
        await rows.AsNoTracking().Select(r => new StagedRow(r.RowNo, r.Cells, r.Kinds, r.Excluded, r.Confirmed, r.SkuId, r.PackId, r.SiteId, r.Quantity, r.Note, r.DecidedBy!.DisplayName)).ToListAsync(cancel);

    private static async Task<IReadOnlyList<SiteRef>> SitesAsync(TenantDb db, CancellationToken cancel) =>
        await db.Sites.AsNoTracking().Where(s => s.Active).OrderBy(s => s.Code).Select(s => new SiteRef(s.Id, s.Code, s.Name)).ToListAsync(cancel);

    private static JobRow ToRow(ImportJob job, TenantScope scope) =>
        new(job.Id, job.Number, job.FileName, job.State, job.AssignedTo.DisplayName, job.AssignedToId == scope.Member.Id, job.CountedOn, job.CreatedAt);
}

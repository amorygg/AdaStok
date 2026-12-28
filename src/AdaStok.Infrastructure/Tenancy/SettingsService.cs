using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Purchasing;
using AdaStok.Infrastructure.Stock;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Tenancy;

public sealed record RevisionView(int Revision, string Actor, DateTimeOffset EffectiveAt, int? RestoredFrom);
public sealed record SettingsView(int Revision, BusinessSettings Current, IReadOnlyList<RevisionView> History);

/// <summary>What publishing would change. Problem is set when the choices cannot be published as they are.</summary>
public sealed record SettingsPreview(int BaseRevision, BusinessSettings Proposed, IReadOnlyList<SettingChange> Changes, IReadOnlyList<string> AffectedPeople, Error? Problem);

public sealed class SettingsService(TenantGate gate)
{
    public Task<Visit<SettingsView>> GetAsync(Caller caller, Guid tenantId, CancellationToken cancel = default) =>
        gate.RunAsync<SettingsView>(caller, tenantId, Needs.BusinessWide(Permissions.PublishSettings), async scope =>
            new SettingsView(scope.Settings.Revision, FromRow(scope.Settings), await scope.Db.SettingsVersions.AsNoTracking()
                .OrderByDescending(s => s.Revision).Take(20)
                .Select(s => new RevisionView(s.Revision, s.Actor.DisplayName, s.EffectiveAt, s.RestoredFrom)).ToListAsync(cancel)), cancel);

    public Task<Visit<SettingsPreview>> PreviewAsync(Caller caller, Guid tenantId, BusinessSettings proposed, CancellationToken cancel = default) =>
        gate.RunAsync<SettingsPreview>(caller, tenantId, Needs.BusinessWide(Permissions.PublishSettings), scope => PreviewAsync(scope, proposed, cancel), cancel);

    /// <summary>Loads an earlier revision as a proposal. Publishing it creates a new revision.</summary>
    public Task<Visit<SettingsPreview>> PreviewRestoreAsync(Caller caller, Guid tenantId, int revision, CancellationToken cancel = default) =>
        gate.RunAsync<SettingsPreview>(caller, tenantId, Needs.BusinessWide(Permissions.PublishSettings), async scope =>
        {
            var earlier = await scope.Db.SettingsVersions.AsNoTracking().SingleOrDefaultAsync(s => s.Revision == revision, cancel);
            return earlier is null ? Error.NotFound : await PreviewAsync(scope, FromRow(earlier), cancel);
        }, cancel);

    public Task<Visit<int>> PublishAsync(Caller caller, Guid tenantId, int baseRevision, BusinessSettings proposed, int? restoredFrom = null, CancellationToken cancel = default) =>
        gate.RunAsync<int>(caller, tenantId, Needs.ToChange(Permissions.PublishSettings), async scope =>
        {
            if (scope.Settings.Revision != baseRevision)
                return Error.Conflict("settings_changed");
            var current = FromRow(scope.Settings);
            var next = Keep(current, proposed);
            if (next.Validate().FirstOrDefault() is { } invalid)
                return invalid;
            if (await OpenWorkAsync(scope, current, next, cancel) is { } open)
                return open;
            if (restoredFrom is not null && !await scope.Db.SettingsVersions.AnyAsync(s => s.Revision == restoredFrom, cancel))
                return Error.NotFound;
            var changes = current.ChangesTo(next);
            if (changes.Count == 0)
                return baseRevision;

            var row = ToRow(next, tenantId, baseRevision + 1, scope.Member.Id, scope.Now);
            row.RestoredFrom = restoredFrom;
            scope.Db.SettingsVersions.Add(row);
            scope.Audit("settings.published", $"r{row.Revision}", [.. changes.Select(c => (c.Field, $"{c.Before} > {c.After}"))]);
            return row.Revision;
        }, cancel);

    private static async Task<Outcome<SettingsPreview>> PreviewAsync(TenantScope scope, BusinessSettings proposed, CancellationToken cancel)
    {
        var current = FromRow(scope.Settings);
        var next = Keep(current, proposed);
        var grants = await TenantGate.ActiveGrantsAsync(scope.Db, scope.Now, null, cancel);
        var lost = current.EnabledModules.Except(next.EnabledModules).SelectMany(m => Modules.UsedBy.GetValueOrDefault(m, [])).ToHashSet();
        var affected = grants.Where(g => g.RoleKey != Roles.Owner && g.Permissions.Any(lost.Contains)).Select(g => g.MemberName).Distinct().Order().ToList();
        var problem = next.Validate().FirstOrDefault() ?? AccessRules.Check(grants, next.SeparateReviewer) ?? await OpenWorkAsync(scope, current, next, cancel);
        return new SettingsPreview(scope.Settings.Revision, next, current.ChangesTo(next), affected, problem);
    }

    /// <summary>A feature with unfinished drafts cannot be switched off, because nobody could finish or discard them.</summary>
    private static async Task<Error?> OpenWorkAsync(TenantScope scope, BusinessSettings current, BusinessSettings next, CancellationToken cancel)
    {
        var kinds = new[] { (Module: Modules.DirectReceipt, Kind: DocumentKind.Receipt), (Module: Modules.DirectIssue, Kind: DocumentKind.Issue), (Module: Modules.Reservations, Kind: DocumentKind.Hold), (Module: Modules.Transfers, Kind: DocumentKind.Transfer), (Module: Modules.Transfers, Kind: DocumentKind.Arrival), (Module: Modules.Returns, Kind: DocumentKind.Return) }
            .Where(m => current.Has(m.Module) && !next.Has(m.Module)).Select(m => m.Kind).ToList();
        var noOrders = !next.Has(Modules.Purchasing);
        var open = await scope.Db.Documents.Where(d => d.State == DocumentState.Draft && (d.OrderId == null ? kinds.Contains(d.Kind) : noOrders)).OrderBy(d => d.Number).Select(d => d.Number).Take(5).ToListAsync(cancel);
        if (current.Has(Modules.Counts) && !next.Has(Modules.Counts))
            open.AddRange(await scope.Db.StockCounts.Where(c => c.State == CountState.Counting || c.State == CountState.Review).OrderBy(c => c.Number).Select(c => c.Number).Take(5).ToListAsync(cancel));
        if (current.Has(Modules.Reservations) && !next.Has(Modules.Reservations))
            open.AddRange(await scope.Db.Documents.Where(d => scope.Db.Holds.Any(h => h.DocumentId == d.Id && h.Remaining > 0)).OrderBy(d => d.Number).Select(d => d.Number).Take(5).ToListAsync(cancel));
        if (current.Has(Modules.Purchasing) && !next.Has(Modules.Purchasing))
        {
            open.AddRange((await Orders.OpenAsync(scope, null, cancel)).Select(o => o.Number).Take(5));
            open.AddRange(await scope.Db.PurchaseOrders.Where(o => o.State == OrderState.Draft || o.State == OrderState.Waiting || o.State == OrderState.Approved).OrderBy(o => o.Number).Select(o => o.Number).Take(5).ToListAsync(cancel));
        }
        if (current.Has(Modules.Returns) && !next.Has(Modules.Returns))
            open.AddRange((await Returns.OpenAsync(scope, await scope.Db.Sites.Select(s => s.Id).ToListAsync(cancel), cancel)).Select(e => e.Number).Take(5));
        if (current.Has(Modules.Transfers) && !next.Has(Modules.Transfers))
            open.AddRange((await Transfers.OpenAsync(scope, null, cancel)).Select(t => t.Number).Take(5));
        return open.Count > 0 ? Error.Conflict("open_work", names: open) : null;
    }

    // The template a business started from is history, not a choice on the form.
    private static BusinessSettings Keep(BusinessSettings current, BusinessSettings proposed) =>
        (proposed with { Template = current.Template, TemplateVersion = current.TemplateVersion }).Normalize();

    internal static BusinessSettings FromRow(SettingsVersion row) =>
        new(row.Template, row.TemplateVersion, row.Currency, row.TimeZone, row.Locale, row.Modules, row.SeparateReviewer);

    internal static SettingsVersion ToRow(BusinessSettings settings, Guid tenantId, int revision, Guid actorId, DateTimeOffset now) => new()
    {
        TenantId = tenantId, Revision = revision, Template = settings.Template, TemplateVersion = settings.TemplateVersion,
        Currency = settings.Currency, TimeZone = settings.TimeZone, Locale = settings.Locale, Modules = [.. settings.EnabledModules],
        SeparateReviewer = settings.SeparateReviewer, ActorId = actorId, EffectiveAt = now,
    };
}

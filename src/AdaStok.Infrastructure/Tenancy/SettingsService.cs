using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Settings;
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
        var problem = next.Validate().FirstOrDefault() ?? AccessRules.Check(grants, next.SeparateReviewer);
        return new SettingsPreview(scope.Settings.Revision, next, current.ChangesTo(next), affected, problem);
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

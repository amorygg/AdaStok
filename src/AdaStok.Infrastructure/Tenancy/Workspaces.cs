using System.Security.Cryptography;
using System.Text.RegularExpressions;
using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Purchasing;
using AdaStok.Infrastructure.Stock;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Tenancy;

public sealed record NewBusiness(Guid FormKey, string Name, string Template, string Currency, string TimeZone, string Locale, string SiteCode, string SiteName);

/// <summary>Optional tasks are suggestions. A sole owner with the right settings has nothing left to do.</summary>
public sealed record SetupTask(string Key, bool Done, bool Optional = false);

public enum WorkKind { StockWrong, CountIt, ReviewCount, Shortage, Receive, Issue, Reserve, HoldDue, Move, Decide, Arriving, LateTransfer, ApproveOrder, SendOrder, ReturnedOrder, DeliveryDue, DeliveryLate, Return, Exchange, LowStock }
public sealed record WorkItem(WorkKind Kind, Guid Id, string Number, string SiteCode, string? Detail);

public sealed record Today(IReadOnlyList<string> Roles, IReadOnlyList<SetupTask> Setup, IReadOnlyList<WorkItem> Work, SiteView? Site, IReadOnlyList<string> Managers, DateTimeOffset RefreshedAt);

public sealed class Workspaces(TenantGate gate, TimeProvider clock)
{
    private const int MostBusinesses = 20;

    /// <summary>Names appear in emails to people who are not members yet, so they must not carry an address to click.</summary>
    public static bool HasLink(string name) => name.Contains("://") || name.Contains("www.", StringComparison.OrdinalIgnoreCase);

    public async Task<Outcome<Guid>> CreateAsync(Guid userId, string memberName, string email, NewBusiness form, CancellationToken cancel = default)
    {
        if (BusinessTemplate.Find(form.Template) is not { } template)
            return Error.Invalid("unknown_template", nameof(form.Template));
        form = form with { Name = Variants.Clean(form.Name), SiteName = Variants.Clean(form.SiteName) };
        if (form.Name.Length is 0 or > 100)
            return Error.Invalid("name_required", nameof(form.Name));
        if (HasLink(form.Name))
            return Error.Invalid("name_link", nameof(form.Name));
        if (Sites.CheckCode(form.SiteCode) is { } badCode)
            return badCode with { Field = nameof(form.SiteCode) };
        if (form.SiteName.Length is 0 or > 100)
            return Error.Invalid("name_required", nameof(form.SiteName));
        var settings = template.Start(form.Currency, form.TimeZone, form.Locale);
        if (settings.Validate().FirstOrDefault() is { } invalid)
            return invalid;

        // Derived from the account, so a repeated submit finds its own business and a forged key cannot name someone else's.
        var tenantId = new Guid(SHA256.HashData([.. userId.ToByteArray(), .. form.FormKey.ToByteArray()]).AsSpan(0, 16));
        var mine = await gate.WorkspacesAsync(userId, cancel);
        if (mine.Any(w => w.TenantId == tenantId))
            return tenantId;
        if (mine.Count >= MostBusinesses)
            return Error.Conflict("business_many", nameof(form.Name));

        try
        {
            return await gate.CreateBusinessAsync<Guid>(tenantId, async db =>
            {
                var now = clock.GetUtcNow();
                var member = new Membership { TenantId = tenantId, Id = Guid.CreateVersion7(), IdentityUserId = userId, DisplayName = memberName, Email = email, JoinedAt = now };
                db.Businesses.Add(new Business { TenantId = tenantId, DisplayName = form.Name.Trim(), CreatedAt = now });
                await db.SaveChangesAsync(cancel);

                db.Memberships.Add(member);
                var site = new Site { TenantId = tenantId, Id = Guid.CreateVersion7(), Code = Sites.CleanCode(form.SiteCode), Name = form.SiteName.Trim() };
                db.Sites.Add(site);
                db.Locations.AddRange(Places.ForNewSite(tenantId, site.Id));
                foreach (var definition in Roles.Defaults)
                {
                    var role = new Role { TenantId = tenantId, Id = Guid.CreateVersion7(), Key = definition.Key };
                    role.Permissions.AddRange(definition.Permissions.Select(p => new RolePermission { TenantId = tenantId, RoleId = role.Id, Permission = p }));
                    db.Roles.Add(role);
                    if (definition.Key == Roles.Owner)
                        db.Assignments.Add(new Assignment { TenantId = tenantId, Id = Guid.CreateVersion7(), MemberId = member.Id, RoleId = role.Id, StartsAt = now });
                }
                db.SettingsVersions.Add(SettingsService.ToRow(settings, tenantId, 1, member.Id, now));
                db.AuditEvents.Add(new AuditEvent
                {
                    TenantId = tenantId, ActorId = member.Id, Action = "business.created", Subject = form.Name.Trim(),
                    Details = new() { ["template"] = template.Key }, RequestId = Guid.NewGuid(),
                });
                return tenantId;
            }, cancel);
        }
        catch (DbUpdateException e) when (e.IsUniqueViolation())
        {
            // The same form was submitted twice at once. The other request created it.
            return (await gate.WorkspacesAsync(userId, cancel)).Any(w => w.TenantId == tenantId) ? tenantId : Error.Conflict("try_again");
        }
    }

    public Task<Visit<Today>> TodayAsync(Caller caller, Guid tenantId, Guid? siteId, CancellationToken cancel = default) =>
        gate.RunAsync<Today>(caller, tenantId, Needs.Membership, async scope =>
        {
            var sites = await scope.Db.Sites.AsNoTracking().Where(s => s.Active).OrderBy(s => s.Code)
                .Select(s => new SiteView(s.Id, s.Code, s.Name, s.Active)).ToListAsync(cancel);
            var visible = sites.Where(s => scope.Grants.Any(g => g.SiteId is null || g.SiteId == s.Id)).ToList();
            var site = siteId is null ? visible.FirstOrDefault() : visible.FirstOrDefault(s => s.Id == siteId);
            if (siteId is not null && site is null)
                return Error.NotFound;

            var everyone = await TenantGate.ActiveGrantsAsync(scope.Db, scope.Now, null, cancel);
            var setup = new List<SetupTask>();
            if (scope.Grants.Any(g => g.RoleKey == Roles.Owner))
            {
                if (scope.Settings.Modules.Contains(Modules.Catalog))
                {
                    setup.Add(new("add_items", await scope.Db.Skus.AnyAsync(cancel)));
                    setup.Add(new("opening_count", await scope.Db.Movements.AnyAsync(cancel)));
                }
                var needsReviewer = BusinessTemplate.Find(scope.Settings.Template) is { SuggestSeparateReviewer: true };
                setup.Add(new("invite_staff", everyone.Select(g => g.MemberId).Distinct().Count() > 1, Optional: !needsReviewer));
                if (scope.Settings.Modules.Contains(Modules.Transfers))
                    setup.Add(new("second_site", sites.Count > 1));
                if (needsReviewer)
                    setup.Add(new("separate_reviewer", scope.Settings.SeparateReviewer));
                setup.Add(new("review_settings", scope.Settings.Revision > 1, Optional: true));
            }
            var managers = everyone.Where(g => g.Permissions.Contains(Permissions.ManageMembers)).Select(g => g.MemberName).Distinct().Order().ToList();
            return new Today([.. scope.Grants.Select(g => g.RoleKey).Distinct()], setup, await WorkAsync(scope, cancel), site, managers, scope.Now);
        }, cancel);

    /// <summary>Counts and drafts that wait for this person.</summary>
    private static async Task<IReadOnlyList<WorkItem>> WorkAsync(TenantScope scope, CancellationToken cancel)
    {
        var (db, me) = (scope.Db, scope.Member.Id);
        var counts = await db.StockCounts.AsNoTracking().Where(c => c.State == CountState.Counting && c.CounterId == me || c.State == CountState.Review).OrderBy(c => c.CreatedAt).Take(50)
            .Select(c => new { c.Id, c.Number, c.State, c.SiteId, Site = c.Site.Code, Counter = c.Counter.DisplayName, Short = db.Freezes.Any(f => f.CountId == c.Id && f.EndedAt == null) }).ToListAsync(cancel);
        var drafts = await db.Documents.AsNoTracking().Where(d => d.State == DocumentState.Draft && d.AssignedToId == me).OrderBy(d => d.CreatedAt).Take(50)
            .Select(d => new { d.Id, d.Number, d.Kind, d.SiteId, Site = d.Site.Code, Supplier = d.Supplier!.Name, d.Party }).ToListAsync(cancel);
        var today = Ledger.EndOf(scope, Ledger.Today(scope));
        var transfers = scope.Settings.Modules.Contains(Modules.Transfers) ? await Transfers.OpenAsync(scope, null, cancel) : [];
        var due = scope.Settings.Modules.Contains(Modules.Reservations)
            ? await db.Documents.AsNoTracking().Where(d => db.Holds.Any(h => h.DocumentId == d.Id && h.Remaining > 0 && h.ExpiresAt <= today)).OrderBy(d => d.Number).Take(50).Select(d => new { d.Id, d.Number, d.SiteId, Site = d.Site.Code, d.Party }).ToListAsync(cancel) : [];
        var aside = (await StockViews.SitesAsync(scope, Permissions.ReadStock, cancel)).Where(s => SetAside.MaySee(scope, s.Id)).ToList();
        var decide = aside.Count == 0 ? [] : (await SetAside.OpenAsync(scope, [.. aside.Select(s => s.Id)], null, cancel)).Where(r => r.MayRestock || r.MaySendBack || r.MayWriteOff).GroupBy(r => r.Site).ToList();
        var orders = new List<WorkItem>();
        if (scope.Settings.Modules.Contains(Modules.Purchasing))
        {
            foreach (var o in await db.PurchaseOrders.AsNoTracking().Include(o => o.Supplier).Include(o => o.Site).Where(o => o.State == OrderState.Waiting || o.State == OrderState.Approved || o.State == OrderState.Draft && o.Reason != null).OrderBy(o => o.Number).Take(50).ToListAsync(cancel))
            {
                var buys = scope.Can(Permissions.ManagePurchasing, o.SiteId);
                if (o.State == OrderState.Waiting && scope.Can(Permissions.ApproveAdjustment, o.SiteId) && !(scope.Settings.SeparateReviewer && o.Editors.Contains(me))) orders.Add(new(WorkKind.ApproveOrder, o.Id, o.Number, o.Site.Code, o.Supplier.Name));
                if (o.State == OrderState.Approved && buys) orders.Add(new(WorkKind.SendOrder, o.Id, o.Number, o.Site.Code, o.Supplier.Name));
                if (o.State == OrderState.Draft && buys && o.Editors.Contains(me)) orders.Add(new(WorkKind.ReturnedOrder, o.Id, o.Number, o.Site.Code, o.Supplier.Name));
            }
            var day = Ledger.Today(scope);
            orders.AddRange((await Orders.OpenAsync(scope, null, cancel)).Where(o => o.Due <= day && (scope.Can(Permissions.Receive, o.Site.Id) || o.Late && scope.Can(Permissions.ManagePurchasing, o.Site.Id)))
                .Select(o => new WorkItem(o.Late ? WorkKind.DeliveryLate : WorkKind.DeliveryDue, o.Id, o.Number, o.Site.Code, o.Supplier)));
        }
        var low = scope.Settings.Modules.Contains(Modules.Reorder) && scope.Grants.Any(g => g.Permissions.Contains(Permissions.ManagePurchasing)) ? await Reorder.OpenSitesAsync(scope, cancel) : [];
        var returning = scope.Settings.Modules.Contains(Modules.Returns) ? (await StockViews.SitesAsync(scope, Permissions.StartReturn, cancel)).Select(s => s.Id).ToList() : [];
        var exchanges = returning.Count == 0 ? [] : await Returns.OpenAsync(scope, returning, cancel);
        var disputed = scope.Can(Permissions.ReadAudit, null) ? await Checkups.DisputedAsync(db, cancel) : [];
        return
        [
            .. disputed.Count == 0 ? Array.Empty<WorkItem>() : [new(WorkKind.StockWrong, Guid.Empty, "", "!", string.Join(", ", await Ledger.CodesAsync(scope, disputed, cancel)))],
            .. orders,
            .. low.Select(l => new WorkItem(WorkKind.LowStock, l.Site.Id, "", l.Site.Code, $"{l.Items}")),
            // Only the ones that can be finished now. The others wait on the returns page.
            .. exchanges.Where(e => e.Ready).Select(e => new WorkItem(WorkKind.Exchange, e.Id, e.Number, e.SiteCode, e.Party ?? e.Wanted.Item.Name)),
            .. transfers.Where(t => scope.Can(Permissions.Move, t.To.Id)).Select(t => new WorkItem(WorkKind.Arriving, t.Id, t.Number, t.To.Code, t.From.Name)),
            .. transfers.Where(t => t.Late && !scope.Can(Permissions.Move, t.To.Id) && scope.Can(Permissions.Move, t.From.Id)).Select(t => new WorkItem(WorkKind.LateTransfer, t.Id, t.Number, t.From.Code, t.To.Name)),
            .. decide.Select(g => new WorkItem(WorkKind.Decide, g.Key.Id, "", g.Key.Code, $"{g.Count()}")),
            .. due.Where(d => scope.Can(Permissions.Reserve, d.SiteId)).Select(d => new WorkItem(WorkKind.HoldDue, d.Id, d.Number, d.Site, d.Party)),
            .. counts.Where(c => c.State == CountState.Counting && scope.Can(Permissions.SubmitCount, c.SiteId)).Select(c => new WorkItem(WorkKind.CountIt, c.Id, c.Number, c.Site, null)),
            .. counts.Where(c => c.State == CountState.Review && scope.Can(Permissions.ApproveAdjustment, c.SiteId)).Select(c => new WorkItem(c.Short ? WorkKind.Shortage : WorkKind.ReviewCount, c.Id, c.Number, c.Site, c.Counter)),
            .. drafts.Where(d => scope.Can(WorkRules.Permission(d.Kind), d.SiteId)).Select(d => new WorkItem(d.Kind switch { DocumentKind.Receipt => WorkKind.Receive, DocumentKind.Hold => WorkKind.Reserve, DocumentKind.Move or DocumentKind.Transfer or DocumentKind.Arrival => WorkKind.Move, DocumentKind.Return => WorkKind.Return, _ => WorkKind.Issue }, d.Id, d.Number, d.Site, d.Supplier ?? d.Party)),
        ];
    }
}

public sealed record SitesView(IReadOnlyList<SiteView> Sites, IReadOnlyList<PlaceView> Places);

public sealed partial class Sites(TenantGate gate)
{
    [GeneratedRegex("^[A-Z0-9-]{1,12}$")]
    private static partial Regex CodeFormat();

    internal static string CleanCode(string? code) => (code ?? "").Trim().ToUpperInvariant();
    internal static Error? CheckCode(string? code) => CodeFormat().IsMatch(CleanCode(code)) ? null : Error.Invalid("site_code_format", "Code");

    public Task<Visit<SitesView>> ListAsync(Caller caller, Guid tenantId, CancellationToken cancel = default) =>
        gate.RunAsync<SitesView>(caller, tenantId, Needs.BusinessWide(Permissions.ManageSites), async scope =>
            new SitesView(await scope.Db.Sites.AsNoTracking().OrderByDescending(s => s.Active).ThenBy(s => s.Code)
                .Select(s => new SiteView(s.Id, s.Code, s.Name, s.Active)).ToListAsync(cancel),
                await scope.Db.Locations.AsNoTracking().Where(l => l.Kind == LocationKind.Sellable && !l.IsMain).OrderByDescending(l => l.Active).ThenBy(l => l.Code).Select(l => new PlaceView(l.Id, l.SiteId, l.Code, l.Name, l.Kind, l.IsMain, l.Active)).ToListAsync(cancel)), cancel);

    public Task<Visit<Guid>> AddAsync(Caller caller, Guid tenantId, string? code, string? name, CancellationToken cancel = default) =>
        gate.RunAsync<Guid>(caller, tenantId, Needs.ToChange(Permissions.ManageSites), async scope =>
        {
            if (CheckCode(code) is { } bad) return bad;
            if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 100) return Error.Invalid("name_required", "Name");
            var clean = CleanCode(code);
            if (await scope.Db.Sites.AnyAsync(s => s.Code == clean, cancel)) return Error.Conflict("site_code_taken", "Code");
            var site = new Site { TenantId = tenantId, Id = Guid.CreateVersion7(), Code = clean, Name = name.Trim() };
            scope.Db.Sites.Add(site);
            scope.Db.Locations.AddRange(Places.ForNewSite(tenantId, site.Id));
            scope.Audit("site.added", clean, ("name", site.Name));
            return site.Id;
        }, cancel);

    public Task<Visit<bool>> SetActiveAsync(Caller caller, Guid tenantId, Guid siteId, bool active, CancellationToken cancel = default) =>
        gate.RunAsync<bool>(caller, tenantId, Needs.ToChange(Permissions.ManageSites), async scope =>
        {
            var site = await scope.Db.Sites.SingleOrDefaultAsync(s => s.Id == siteId, cancel);
            if (site is null) return Error.NotFound;
            if (site.Active == active) return true;
            if (!active && await scope.Db.Balances.AnyAsync(b => b.Location.SiteId == siteId && b.OnHand > 0, cancel)) return Error.Conflict("site_has_stock");
            if (!active && await Places.OpenWorkAsync(scope.Db, d => d.SiteId == siteId || d.ToSiteId == siteId, c => c.SiteId == siteId, cancel) is { Count: > 0 } unfinished)
                return Error.Conflict("site_has_work", names: unfinished);
            if (!active && (await Transfers.OpenAsync(scope, null, cancel)).Where(t => t.To.Id == siteId).Select(t => t.Number).Take(5).ToList() is { Count: > 0 } arriving) return Error.Conflict("site_expects", names: arriving);
            if (!active && await scope.Db.PurchaseOrders.Where(o => o.SiteId == siteId && o.State != OrderState.Cancelled && o.State != OrderState.Sent).Select(o => o.Number).ToListAsync(cancel) is var planned && (await Orders.OpenAsync(scope, null, cancel)).Where(o => o.Site.Id == siteId).Select(o => o.Number).Concat(planned).Order(StringComparer.Ordinal).Take(5).ToList() is { Count: > 0 } ordered) return Error.Conflict("site_expects", names: ordered);
            if (!active && !await scope.Db.Sites.AnyAsync(s => s.Active && s.Id != siteId, cancel)) return Error.Conflict("last_site");
            site.Active = active;
            scope.Audit(active ? "site.reopened" : "site.closed", site.Code);
            return true;
        }, cancel);
}

internal static class DbErrors
{
    public static bool IsUniqueViolation(this DbUpdateException e) =>
        e.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation };
}

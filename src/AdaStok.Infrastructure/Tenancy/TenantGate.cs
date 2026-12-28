using System.Data;
using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Stock;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AdaStok.Infrastructure.Tenancy;

/// <summary>The signed-in account and whether this session passed two-step sign-in.</summary>
public sealed record Caller(Guid UserId, bool SecondStep);

public enum Reach { AnySite, Site, WholeBusiness }

/// <summary>
/// What an operation needs. AccessChange serializes changes to people, roles, sites and settings. Snapshot reads everything
/// as of one moment, for files that must add up while others keep working. WhilePaused marks the few changes that a paused
/// business still allows.
/// </summary>
public sealed record Needs(string? Permission = null, Reach Reach = Reach.AnySite, Guid? SiteId = null, bool AccessChange = false, string? Module = null, bool Snapshot = false, bool WhilePaused = false)
{
    public static readonly Needs Membership = new();
    public static Needs BusinessWide(string permission) => new(permission, Reach.WholeBusiness);
    public static Needs ToChange(string permission) => new(permission, Reach.WholeBusiness, AccessChange: true);
}

public sealed record SiteView(Guid Id, string Code, string Name, bool Active);

/// <summary>What every business page shows around its content.</summary>
public sealed record Shell(Guid TenantId, string BusinessName, string MemberName, string TimeZone, string Locale, IReadOnlySet<string> Permissions, IReadOnlyList<SiteView> Sites, IReadOnlySet<string> Modules, bool ManyPlaces, bool Paused);

public sealed record Visit<T>(Shell? Shell, Outcome<T> Result);

/// <summary>One authorized operation inside one business and one transaction.</summary>
public sealed class TenantScope
{
    internal TenantScope(TenantDb db, Business business, Membership member, IReadOnlyList<Grant> grants, SettingsVersion settings, DateTimeOffset now) =>
        (Db, Business, Member, Grants, Settings, Now) = (db, business, member, grants, settings, now);

    public TenantDb Db { get; }
    public Business Business { get; }
    public Membership Member { get; }
    public IReadOnlyList<Grant> Grants { get; }
    public SettingsVersion Settings { get; }
    public DateTimeOffset Now { get; }
    public Guid TenantId => Business.TenantId;
    public Guid RequestId { get; } = Guid.NewGuid();

    public bool Can(string permission, Guid? siteId) =>
        Grants.Any(g => g.Permissions.Contains(permission) && (g.SiteId is null || g.SiteId == siteId));

    /// <summary>Adds to the same transaction, so a change and its record commit or fail together.</summary>
    public void Audit(string action, string subject, params (string Key, string Value)[] details) =>
        Db.AuditEvents.Add(new AuditEvent
        {
            TenantId = TenantId, ActorId = Member.Id, Action = action, Subject = subject,
            Details = details.ToDictionary(d => d.Key, d => d.Value), RequestId = RequestId,
        });
}

/// <summary>
/// The only way into business data. Each call opens a fresh context, binds the business to that transaction,
/// then re-reads membership, status and grants. Nothing is cached, so a suspension applies to the next operation.
/// </summary>
public sealed class TenantGate(IDbContextFactory<TenantDb> contexts, TimeProvider clock)
{
    private const int Attempts = 3;

    public async Task<Visit<T>> RunAsync<T>(Caller caller, Guid tenantId, Needs needs, Func<TenantScope, Task<Outcome<T>>> work, CancellationToken cancel = default)
    {
        Shell? shell = null;
        var result = await InBusinessAsync<T>(tenantId, needs.AccessChange, async (db, business) =>
        {
            shell = null;
            // The share lock makes a concurrent suspension wait for this operation, or this operation see the suspension.
            var member = await db.Memberships
                .FromSql($"SELECT * FROM adastok.memberships WHERE tenant_id = {tenantId} AND identity_user_id = {caller.UserId} AND active FOR SHARE")
                .AsNoTracking().SingleOrDefaultAsync(cancel);
            if (member is null)
                return Error.NotFound;

            var now = clock.GetUtcNow();
            var grants = await ActiveGrantsAsync(db, now, member.Id, cancel);
            // Every owner session needs the second step, even to read. Nothing about the business is shown first.
            if (grants.Any(g => g.RoleKey == Roles.Owner) && !caller.SecondStep)
                return new Error(ErrorKind.SecondStepRequired, "second_step_required");

            var settings = await CurrentSettingsAsync(db, cancel);
            var scope = new TenantScope(db, business, member, grants, settings, now);
            shell = await ShellAsync(scope, cancel);

            if (business.Status is BusinessStatus.Suspended or BusinessStatus.Closed)
                return new Error(ErrorKind.Forbidden, "business_closed");
            if (needs.Permission is { } permission)
            {
                var allowed = needs.Reach switch
                {
                    Reach.WholeBusiness => scope.Can(permission, null),
                    Reach.Site => shell.Sites.Any(s => s.Id == needs.SiteId) && scope.Can(permission, needs.SiteId),
                    _ => grants.Any(g => g.Permissions.Contains(permission)),
                };
                if (await RefuseAsync(scope, permission, allowed, caller, cancel) is { } refused)
                    return refused;
            }

            if (needs.Module is { } module && !settings.Modules.Contains(module))
                return new Error(ErrorKind.Forbidden, "module_off", module, await ManagersAsync(db, now, cancel));

            // The database itself refuses every change from here on, so no feature can forget to ask.
            if (business.Status == BusinessStatus.Paused && !needs.WhilePaused)
                await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", cancel);

            var outcome = await work(scope);
            if (!outcome.Ok || !needs.AccessChange)
                return outcome;

            await db.SaveChangesAsync(cancel);
            return await CheckAccessAsync(db, now, cancel) is { } broken ? broken : outcome;
        }, cancel, needs.Snapshot);
        return new(shell, result);
    }

    /// <summary>For a second permission that depends on what the operation found, such as downloading a report of one site.</summary>
    internal Task<Error?> RefuseAsync(TenantScope scope, string permission, Guid? siteId, Caller caller, CancellationToken cancel) => RefuseAsync(scope, permission, scope.Can(permission, siteId), caller, cancel);

    private static async Task<Error?> RefuseAsync(TenantScope scope, string permission, bool allowed, Caller caller, CancellationToken cancel) =>
        !allowed ? new Error(ErrorKind.Forbidden, "permission_needed", permission, await ManagersAsync(scope.Db, scope.Now, cancel))
        : Permissions.Privileged.Contains(permission) && !caller.SecondStep ? new Error(ErrorKind.SecondStepRequired, "second_step_required") : null;

    /// <summary>Runs work bound to one business without a membership check. Callers must prove their right another way.</summary>
    internal async Task<Outcome<T>> InBusinessAsync<T>(Guid tenantId, bool lockBusiness, Func<TenantDb, Business, Task<Outcome<T>>> work, CancellationToken cancel, bool snapshot = false)
    {
        return await RetryAsync(async db =>
        {
            await BindAsync(db, tenantId, cancel);
            // Taken before any membership row, so two access changes queue here instead of deadlocking.
            var query = lockBusiness
                ? db.Businesses.FromSql($"SELECT * FROM adastok.businesses WHERE tenant_id = {tenantId} FOR NO KEY UPDATE")
                : db.Businesses.Where(b => b.TenantId == tenantId);
            var business = await query.AsNoTracking().SingleOrDefaultAsync(cancel);
            return business is null ? Error.NotFound : await work(db, business);
        }, cancel, snapshot);
    }

    /// <summary>
    /// Work that runs on time without a person. It acts as AdaStok itself, which holds no role and cannot sign in, so
    /// the history never blames a member for something they did not do.
    /// </summary>
    internal Task<Outcome<T>> AutomaticallyAsync<T>(Guid tenantId, Func<TenantScope, Task<Outcome<T>>> work, CancellationToken cancel) =>
        InBusinessAsync<T>(tenantId, false, async (db, business) =>
        {
            if (business.Status is BusinessStatus.Paused or BusinessStatus.Suspended or BusinessStatus.Closed) return Error.NotFound;
            var now = clock.GetUtcNow();
            var self = await db.Memberships.SingleOrDefaultAsync(m => m.Automatic, cancel);
            if (self is null)
            {
                db.Memberships.Add(self = new Membership { TenantId = tenantId, Id = Guid.CreateVersion7(), DisplayName = "AdaStok", Email = "", Active = false, Automatic = true, JoinedAt = now });
                await db.SaveChangesAsync(cancel);
            }
            return await work(new TenantScope(db, business, self, [], await CurrentSettingsAsync(db, cancel), now));
        }, cancel);

    internal async Task<IReadOnlyList<Guid>> WithExpiredHoldsAsync(CancellationToken cancel)
    {
        await using var db = await contexts.CreateDbContextAsync(cancel);
        return await db.Database.SqlQuery<Guid>($"SELECT adastok.businesses_with_expired_holds({clock.GetUtcNow()}) AS \"Value\"").ToListAsync(cancel);
    }

    /// <summary>The IDs of all businesses and nothing else, for work that visits them one after the other.</summary>
    internal async Task<IReadOnlyList<Guid>> BusinessesAsync(CancellationToken cancel)
    {
        await using var db = await contexts.CreateDbContextAsync(cancel);
        return await db.Database.SqlQuery<Guid>($"SELECT adastok.business_ids() AS \"Value\"").ToListAsync(cancel);
    }

    internal async Task<Outcome<T>> CreateBusinessAsync<T>(Guid tenantId, Func<TenantDb, Task<Outcome<T>>> work, CancellationToken cancel) =>
        await RetryAsync(async db =>
        {
            await BindAsync(db, tenantId, cancel);
            return await work(db);
        }, cancel);

    /// <summary>Lists the active workspaces of one account. The row policy exposes only that account's own memberships.</summary>
    public async Task<IReadOnlyList<(Guid TenantId, string Name)>> WorkspacesAsync(Guid userId, CancellationToken cancel = default)
    {
        await using var db = await contexts.CreateDbContextAsync(cancel);
        await using var transaction = await db.Database.BeginTransactionAsync(cancel);
        await db.Database.ExecuteSqlAsync($"SELECT set_config('adastok.lookup_user', {userId.ToString()}, true)", cancel);
        // No business is bound here. The row policy alone decides, and it shows only this person's own.
        var rows = await db.Businesses.IgnoreQueryFilters().AsNoTracking().OrderBy(b => b.DisplayName).ThenBy(b => b.TenantId)
            .Select(b => new { b.TenantId, b.DisplayName }).ToListAsync(cancel);
        return [.. rows.Select(r => (r.TenantId, r.DisplayName))];
    }

    internal static async Task<Error?> CheckAccessAsync(TenantDb db, DateTimeOffset now, CancellationToken cancel) =>
        AccessRules.Check(await ActiveGrantsAsync(db, now, null, cancel), (await CurrentSettingsAsync(db, cancel)).SeparateReviewer);

    internal static Task<SettingsVersion> CurrentSettingsAsync(TenantDb db, CancellationToken cancel) =>
        db.SettingsVersions.AsNoTracking().OrderByDescending(s => s.Revision).FirstAsync(cancel);

    internal static async Task<IReadOnlyList<Grant>> ActiveGrantsAsync(TenantDb db, DateTimeOffset now, Guid? memberId, CancellationToken cancel)
    {
        var rows = await db.Assignments.AsNoTracking()
            .Where(a => a.StartsAt <= now && (a.EndsAt == null || a.EndsAt > now) && a.Member.Active)
            .Where(a => memberId == null || a.MemberId == memberId)
            .Where(a => a.SiteId == null || db.Sites.Any(s => s.Id == a.SiteId && s.Active))
            .Select(a => new { a.MemberId, a.Member.DisplayName, a.Role.Key, a.SiteId, Permissions = a.Role.Permissions.Select(p => p.Permission).ToList() })
            .ToListAsync(cancel);
        return [.. rows.Select(r => new Grant(r.MemberId, r.DisplayName, r.Key, r.SiteId, r.Permissions))];
    }

    private static async Task<IReadOnlyList<string>> ManagersAsync(TenantDb db, DateTimeOffset now, CancellationToken cancel) =>
        [.. (await ActiveGrantsAsync(db, now, null, cancel)).Where(g => g.Permissions.Contains(Permissions.ManageMembers)).Select(g => g.MemberName).Distinct().Order()];

    private static async Task<Shell> ShellAsync(TenantScope scope, CancellationToken cancel)
    {
        var everywhere = scope.Grants.Any(g => g.SiteId is null);
        var ids = scope.Grants.Select(g => g.SiteId).OfType<Guid>().ToList();
        var sites = await scope.Db.Sites.AsNoTracking().Where(s => s.Active && (everywhere || ids.Contains(s.Id)))
            .OrderBy(s => s.Code).Select(s => new SiteView(s.Id, s.Code, s.Name, s.Active)).ToListAsync(cancel);
        return new(scope.TenantId, scope.Business.DisplayName, scope.Member.DisplayName, scope.Settings.TimeZone, scope.Settings.Locale,
            scope.Grants.SelectMany(g => g.Permissions).ToHashSet(), sites, scope.Settings.Modules.ToHashSet(),
            await scope.Db.Locations.AnyAsync(l => l.Active && !l.IsMain && l.Kind == LocationKind.Sellable, cancel), scope.Business.Status == BusinessStatus.Paused);
    }

    private static Task BindAsync(TenantDb db, Guid tenantId, CancellationToken cancel)
    {
        db.Bound = tenantId;
        return db.Database.ExecuteSqlAsync($"SELECT set_config('adastok.tenant_id', {tenantId.ToString()}, true)", cancel);
    }

    private async Task<Outcome<T>> RetryAsync<T>(Func<TenantDb, Task<Outcome<T>>> work, CancellationToken cancel, bool snapshot = false)
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var db = await contexts.CreateDbContextAsync(cancel);
            await using var transaction = await db.Database.BeginTransactionAsync(snapshot ? IsolationLevel.RepeatableRead : IsolationLevel.ReadCommitted, cancel);
            try
            {
                var outcome = await work(db);
                if (!outcome.Ok)
                    return outcome;
                await db.SaveChangesAsync(cancel);
                await transaction.CommitAsync(cancel);
                return outcome;
            }
            catch (Exception e) when (IsState(e, PostgresErrorCodes.ReadOnlySqlTransaction))
            {
                return new Error(ErrorKind.Forbidden, "business_paused");
            }
            catch (Exception e) when (attempt < Attempts && IsTransient(e))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20 * attempt), cancel);
            }
        }
    }

    private static bool IsState(Exception e, string state) => (e as PostgresException ?? e.InnerException as PostgresException)?.SqlState == state;

    private static bool IsTransient(Exception e) =>
        (e as PostgresException ?? e.InnerException as PostgresException)?.SqlState
            is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure
            // Someone else saved the same code a moment earlier. The next attempt sees it and explains the conflict.
            or PostgresErrorCodes.UniqueViolation;
}

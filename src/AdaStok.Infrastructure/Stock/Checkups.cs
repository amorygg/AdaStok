using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Stock;

/// <summary>One comparison of all stock with its history. Disputed names the items that did not agree.</summary>
public sealed class LedgerCheckup : TenantRow
{
    public Guid Id { get; set; }
    public DateTimeOffset CheckedAt { get; set; }
    public int Positions { get; set; }
    public Guid[] Disputed { get; set; } = [];
}

/// <summary>Totals for the person who runs the server, for example after a backup was restored.</summary>
public sealed record ServerCheck(int Businesses, long Documents, long Movements, long Positions, IReadOnlyList<Guid> Wrong);

/// <summary>
/// Rebuilds every balance from its movements once a night. Items that do not agree stop moving until a later check finds
/// them right again, so a fault cannot grow while nobody looks.
/// </summary>
public sealed class Checkups(TenantGate gate)
{
    private const int NightStarts = 1, NightEnds = 5;

    /// <summary>Checks businesses where it is night, or that missed a night because the server was off.</summary>
    public async Task RunDueAsync(CancellationToken cancel = default)
    {
        foreach (var tenantId in await gate.BusinessesAsync(cancel)) await RunDueAsync(tenantId, cancel);
    }

    /// <summary>False when it was not time yet.</summary>
    internal Task<Outcome<bool>> RunDueAsync(Guid tenantId, CancellationToken cancel = default) =>
        gate.AutomaticallyAsync<bool>(tenantId, async scope =>
        {
            var last = await scope.Db.LedgerCheckups.MaxAsync(c => (DateTimeOffset?)c.CheckedAt, cancel);
            var night = TimeZoneInfo.ConvertTime(scope.Now, Ledger.Zone(scope)).Hour is >= NightStarts and < NightEnds;
            if (scope.Now - last < TimeSpan.FromHours(night ? 12 : 30)) return false;
            await RunAsync(scope, cancel);
            return true;
        }, cancel);

    /// <summary>Checks now. An owner uses it after a fault was repaired, to let the items move again.</summary>
    public Task<Visit<int>> RunAsync(Caller caller, Guid tenantId, CancellationToken cancel = default) =>
        gate.RunAsync<int>(caller, tenantId, Needs.BusinessWide(Permissions.ReadAudit), async scope => await RunAsync(scope, cancel), cancel);

    /// <summary>Checks every business and changes nothing.</summary>
    public async Task<ServerCheck> CountAsync(CancellationToken cancel = default)
    {
        var (businesses, documents, movements, positions, wrong) = (0, 0L, 0L, 0L, new List<Guid>());
        foreach (var tenantId in await gate.BusinessesAsync(cancel))
        {
            var one = await gate.InBusinessAsync<(long, long, long, bool)>(tenantId, false, async (db, _) =>
                (await db.Documents.LongCountAsync(cancel), await db.Movements.LongCountAsync(cancel), await db.Balances.LongCountAsync(cancel), await db.LedgerMismatches.AnyAsync(cancel)), cancel);
            if (!one.Ok) continue;
            businesses++;
            documents += one.Value.Item1;
            movements += one.Value.Item2;
            positions += one.Value.Item3;
            if (one.Value.Item4) wrong.Add(tenantId);
        }
        return new(businesses, documents, movements, positions, wrong);
    }

    /// <summary>What the last check found wrong. Empty when it found nothing or there was none yet.</summary>
    internal static async Task<IReadOnlyList<Guid>> DisputedAsync(TenantDb db, CancellationToken cancel) =>
        await db.LedgerCheckups.AsNoTracking().OrderByDescending(c => c.CheckedAt).Select(c => c.Disputed).FirstOrDefaultAsync(cancel) ?? [];

    private static async Task<int> RunAsync(TenantScope scope, CancellationToken cancel)
    {
        var before = await DisputedAsync(scope.Db, cancel);
        var now = await scope.Db.LedgerMismatches.Select(m => m.SkuId).Distinct().OrderBy(s => s).Take(1000).ToArrayAsync(cancel);
        scope.Db.LedgerCheckups.Add(new LedgerCheckup { TenantId = scope.TenantId, Id = Guid.CreateVersion7(), CheckedAt = scope.Now, Positions = await scope.Db.Balances.CountAsync(cancel), Disputed = now });
        // A clean check is routine. Only a change is worth a line in the history.
        if (!before.Order().SequenceEqual(now)) scope.Audit(now.Length > 0 ? "ledger.disputed" : "ledger.settled", string.Join(", ", await Ledger.CodesAsync(scope, now.Length > 0 ? now : before, cancel)), ("rows", $"{(now.Length > 0 ? now.Length : before.Count)}"));
        return now.Length;
    }
}

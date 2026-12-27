using AdaStok.Core.Access;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Tenancy;

public sealed record AuditView(long Id, DateTimeOffset At, string Actor, string Action, string Subject, IReadOnlyDictionary<string, string> Details);
public sealed record HistoryView(IReadOnlyList<AuditView> Events, long? NextBefore);

public sealed class History(TenantGate gate)
{
    public const int PageSize = 50;

    public Task<Visit<HistoryView>> ListAsync(Caller caller, Guid tenantId, long? before, CancellationToken cancel = default) =>
        gate.RunAsync<HistoryView>(caller, tenantId, Needs.BusinessWide(Permissions.ReadAudit), async scope =>
        {
            var rows = await scope.Db.AuditEvents.AsNoTracking().Where(e => before == null || e.Id < before)
                .OrderByDescending(e => e.Id).Take(PageSize + 1)
                .Select(e => new AuditView(e.Id, e.RecordedAt, e.Actor.DisplayName, e.Action, e.Subject, e.Details)).ToListAsync(cancel);
            var page = rows.Take(PageSize).ToList();
            return new HistoryView(page, rows.Count > PageSize ? page[^1].Id : null);
        }, cancel);
}

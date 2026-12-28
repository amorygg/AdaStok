using AdaStok.Core.Access;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Imports;
using AdaStok.Infrastructure.Purchasing;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AdaStok.Infrastructure.Reports;

public enum ExceptionKind { StockWrong, SalesStopped, TransferLate, DeliveryLate, CountWaiting, CountUnfinished, AsideWaiting, ExchangeWaiting, OrderWaiting, ImportOpen, DraftOld }

/// <summary>Something that did not finish the way it should. Since is the day it started waiting, or was due.</summary>
public sealed record ExceptionRow(ExceptionKind Kind, Guid Id, string Number, string? SiteCode, string? Detail, DateOnly Since, int Days, bool MayOpen);
public sealed record ExceptionList(IReadOnlyList<ExceptionRow> Rows, DateTimeOffset CheckedAt);

/// <summary>
/// Everything in the business that waits too long, whoever has to do it. The Today page shows a person their own work.
/// This one shows what nobody did.
/// </summary>
public sealed class Exceptions(TenantGate gate)
{
    /// <summary>Unfinished work is normal for a day or two. Goods that wait for a decision get a week.</summary>
    private const int WorkDays = 2, GoodsDays = 7;

    public Task<Visit<ExceptionList>> ListAsync(Caller caller, Guid tenantId, CancellationToken cancel = default) =>
        gate.RunAsync<ExceptionList>(caller, tenantId, new(Permissions.ReadStock), async scope =>
        {
            var (db, today, zone) = (scope.Db, Ledger.Today(scope), Ledger.Zone(scope));
            var sites = await StockViews.SitesAsync(scope, Permissions.ReadStock, cancel);
            var ids = sites.Select(s => s.Id).ToList();
            var (oldWork, oldGoods) = (scope.Now.AddDays(-WorkDays), scope.Now.AddDays(-GoodsDays));
            var rows = new List<ExceptionRow>();
            DateOnly Day(DateTimeOffset time) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time, zone).DateTime);
            void Add(ExceptionKind kind, Guid id, string number, string? site, string? detail, DateOnly since, bool mayOpen = true) => rows.Add(new(kind, id, number, site, detail, since, today.DayNumber - since.DayNumber, mayOpen));

            if (await db.LedgerCheckups.AsNoTracking().OrderByDescending(c => c.CheckedAt).FirstOrDefaultAsync(cancel) is { Disputed.Length: > 0 } check)
                Add(ExceptionKind.StockWrong, check.Id, "", null, string.Join(", ", await Ledger.CodesAsync(scope, check.Disputed, cancel)), Day(check.CheckedAt), scope.Can(Permissions.ReadAudit, null));

            foreach (var f in await db.Freezes.AsNoTracking().Where(f => f.EndedAt == null && ids.Contains(f.Location.SiteId)).OrderBy(f => f.StartedAt).Take(100)
                .Select(f => new { f.CountId, f.Count.Number, f.Location.SiteId, Site = db.Sites.Where(s => s.Id == f.Location.SiteId).Select(s => s.Code).First(), Item = db.Skus.Where(s => s.Id == f.SkuId).Select(s => s.Code).First(), f.StartedAt }).ToListAsync(cancel))
                Add(ExceptionKind.SalesStopped, f.CountId, f.Number, f.Site, f.Item, Day(f.StartedAt), scope.Can(Permissions.ApproveAdjustment, f.SiteId));

            foreach (var t in (await Transfers.OpenAsync(scope, null, cancel)).Where(t => t.Late && (ids.Contains(t.From.Id) || ids.Contains(t.To.Id))))
                Add(ExceptionKind.TransferLate, t.Id, t.Number, t.From.Code, t.To.Code, t.Due, scope.Settings.Modules.Contains(Modules.Transfers));

            foreach (var o in (await Orders.OpenAsync(scope, null, cancel)).Where(o => o.Late && Orders.MaySee(scope, o.Site.Id)))
                Add(ExceptionKind.DeliveryLate, o.Id, o.Number, o.Site.Code, o.Supplier, o.Due);
            foreach (var o in await db.PurchaseOrders.AsNoTracking().Where(o => (o.State == OrderState.Waiting || o.State == OrderState.Approved) && o.CreatedAt < oldWork).OrderBy(o => o.CreatedAt).Take(100).Select(o => new { o.Id, o.Number, o.SiteId, Site = o.Site.Code, o.Supplier.Name, o.CreatedAt }).ToListAsync(cancel))
                if (Orders.MaySee(scope, o.SiteId)) Add(ExceptionKind.OrderWaiting, o.Id, o.Number, o.Site, o.Name, Day(o.CreatedAt));

            foreach (var c in await db.StockCounts.AsNoTracking().Where(c => ids.Contains(c.SiteId) && (c.State == CountState.Review || c.State == CountState.Counting) && (c.SubmittedAt ?? c.CreatedAt) < oldWork && !db.Freezes.Any(f => f.CountId == c.Id && f.EndedAt == null))
                .OrderBy(c => c.CreatedAt).Take(100).Select(c => new { c.Id, c.Number, c.State, c.SiteId, Site = c.Site.Code, Counter = c.Counter.DisplayName, Since = c.SubmittedAt ?? c.CreatedAt }).ToListAsync(cancel))
                Add(c.State == CountState.Review ? ExceptionKind.CountWaiting : ExceptionKind.CountUnfinished, c.Id, c.Number, c.Site, c.Counter, Day(c.Since), c.State == CountState.Review && scope.Can(Permissions.ApproveAdjustment, c.SiteId));

            var aside = sites.Where(s => SetAside.MaySee(scope, s.Id)).Select(s => s.Id).ToList();
            if (aside.Count > 0)
                foreach (var g in (await SetAside.OpenAsync(scope, aside, null, cancel)).Where(r => r.Since < oldGoods).GroupBy(r => r.Site))
                    Add(ExceptionKind.AsideWaiting, g.Key.Id, "", g.Key.Code, $"{g.Count()}", Day(g.Min(r => r.Since)));

            var returning = sites.Where(s => scope.Can(Permissions.StartReturn, s.Id)).Select(s => s.Id).ToList();
            if (returning.Count > 0 && scope.Settings.Modules.Contains(Modules.Returns))
            {
                var open = (await Returns.OpenAsync(scope, returning, cancel)).ToDictionary(e => e.Id);
                foreach (var e in await db.Exchanges.AsNoTracking().Where(e => open.Keys.Contains(e.Id) && e.CreatedAt < oldGoods).Select(e => new { e.Id, e.CreatedAt }).ToListAsync(cancel))
                    Add(ExceptionKind.ExchangeWaiting, e.Id, open[e.Id].Number, open[e.Id].SiteCode, open[e.Id].Wanted.Item.Code, Day(e.CreatedAt));
            }

            if (scope.Can(Permissions.ManageCatalog, null))
                foreach (var j in await db.ImportJobs.AsNoTracking().Where(j => j.State != ImportState.Posted && j.State != ImportState.Discarded && j.CreatedAt < oldWork).OrderBy(j => j.Number).Take(50).Select(j => new { j.Id, j.Number, j.FileName, j.CreatedAt }).ToListAsync(cancel))
                    Add(ExceptionKind.ImportOpen, j.Id, $"#{j.Number}", null, j.FileName, Day(j.CreatedAt));

            foreach (var d in await db.Documents.AsNoTracking().Where(d => d.State == DocumentState.Draft && ids.Contains(d.SiteId) && d.CreatedAt < oldWork).OrderBy(d => d.CreatedAt).Take(100).Select(d => new { d.Id, d.Number, d.Kind, d.SiteId, Site = d.Site.Code, By = d.AssignedTo.DisplayName, d.CreatedAt }).ToListAsync(cancel))
                Add(ExceptionKind.DraftOld, d.Id, d.Number, d.Site, d.By, Day(d.CreatedAt), scope.Can(WorkRules.Permission(d.Kind), d.SiteId));

            return new ExceptionList([.. rows.OrderBy(r => r.Kind).ThenBy(r => r.Since).ThenBy(r => r.Number, StringComparer.Ordinal)], scope.Now);
        }, cancel);
}

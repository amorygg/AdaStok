using AdaStok.Core.Catalog;
using AdaStok.Infrastructure.Reports;
using AdaStok.Infrastructure.Tenancy;
using AdaStok.Web.Pages;
using Microsoft.AspNetCore.Components;

namespace AdaStok.Web.Endpoints;

/// <summary>Reports on screen, and the same rows as a spreadsheet.</summary>
internal static class ReportPages
{
    /// <summary>One download at a time for each business, so a large file never slows down the counter of another.</summary>
    public const string DownloadLimit = "downloads";
    private const string Spreadsheet = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    public static void MapReports(this WebApplication app)
    {
        var pages = app.MapGroup("/b/{tenant:guid}/reports").RequireAuthorization();
        var downloads = app.MapPosts().MapGroup("/b/{tenant:guid}/reports").RequireAuthorization().RequireRateLimiting(DownloadLimit);

        pages.MapGet("", async (Guid tenant, HttpContext http, TenantGate gate, CancellationToken cancel) =>
        {
            var visit = await gate.RunAsync<bool>(http.User.Caller(), tenant, new(Core.Access.Permissions.ReadStock), _ => Task.FromResult<Core.Outcome<bool>>(true), cancel);
            return Reply.Show(http, visit, _ => Reply.Page<ReportsPage>(new { visit.Shell }));
        });
        pages.MapGet("/" + ReportText.Exceptions, async (Guid tenant, HttpContext http, Exceptions exceptions, CancellationToken cancel) =>
        {
            var visit = await exceptions.ListAsync(http.User.Caller(), tenant, cancel);
            return Reply.Show(http, visit, view => Reply.Page<ExceptionsPage>(new { visit.Shell, View = view }));
        });

        void Map<T, TPage>(Report<T> report, Func<ReportCover, IReadOnlyList<ExtraField>, string, SheetLayout<T>> layout) where TPage : IComponent
        {
            pages.MapGet("/" + report.Key, async (Guid tenant, HttpContext http, ReportService reports, CancellationToken cancel) =>
            {
                var filter = Read(name => http.Request.Query[name]);
                var visit = await reports.PageAsync(http.User.Caller(), tenant, report, filter, cancel);
                // The changes of one item start and end with its line on the statement, so the reader can add them up.
                var total = report.Key == ReportService.Changes.Key && filter.ItemId is not null && visit.Result.Ok ? (await reports.PageAsync(http.User.Caller(), tenant, ReportService.Statement, filter with { After = null }, cancel)).Result : null;
                return Reply.Show(http, visit, view => total is { Ok: true } ? Reply.Page<TPage>(new { visit.Shell, View = view, Total = total.Value.Rows.SingleOrDefault() }) : Reply.Page<TPage>(new { visit.Shell, View = view }));
            });
            downloads.MapPost($"/{report.Key}/download", async (Guid tenant, IFormCollection form, HttpContext http, ReportService reports, CancellationToken cancel) =>
            {
                var name = "";
                var visit = await reports.DownloadAsync(http.User.Caller(), tenant, report, Read(field => form[field]), (cover, fields) => { name = ReportText.FileName(report.Key, cover); return layout(cover, fields, cover.TimeZone); }, cancel);
                http.Response.Headers.CacheControl = "no-store";
                return Reply.Show(http, visit, file => Results.File(file, Spreadsheet, name));
            });
        }

        Map<PlaceRow, StockReportPage>(ReportService.Stock, ReportText.Stock);
        Map<StatementRow, StatementPage>(ReportService.Statement, ReportText.Statement);
        Map<ChangeRow, ChangesPage>(ReportService.Changes, ReportText.Changes);
        Map<SlowRow, SlowPage>(ReportService.Slow, ReportText.Slow);
        Map<DeliveryRow, DeliveriesPage>(ReportService.Deliveries, ReportText.Deliveries);
        Map<CorrectionRow, CorrectionsPage>(ReportService.Corrections, ReportText.Corrections);
    }

    /// <summary>An unreadable value counts as not given. The page then says what it shows instead.</summary>
    private static ReportFilter Read(Func<string, string?> value)
    {
        Guid? Id(string name) => Guid.TryParse(value(name), out var id) ? id : null;
        DateOnly? Day(string name) => DateOnly.TryParseExact(value(name), "yyyy-MM-dd", out var day) ? day : null;
        return new(Id("site"), Day("from"), Day("to"), value("find"), int.TryParse(value("days"), out var days) ? days : null, Id("item"), value("after") is { Length: > 0 and <= 60 } after ? after : null);
    }
}

using AdaStok.Core;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using AdaStok.Web.Pages;

namespace AdaStok.Web.Endpoints;

/// <summary>Looking stock up and following a number back to the documents behind it.</summary>
internal static class StockPages
{
    public static void MapStock(this WebApplication app)
    {
        var pages = app.MapGroup("/b/{tenant:guid}").RequireAuthorization();

        pages.MapGet("/stock", async (Guid tenant, Guid? site, string? find, string? after, string? day, HttpContext http, StockViews stock, CancellationToken cancel) =>
        {
            DateOnly? asOf = DateOnly.TryParseExact(day, "yyyy-MM-dd", out var typed) ? typed : null;
            var visit = await stock.ListAsync(http.User.Caller(), tenant, site, find, after, asOf, cancel);
            return Reply.Show(http, visit, view => view switch
            {
                { Document: { } document } => Results.LocalRedirect($"/b/{tenant}/documents/{document}"),
                { Exact: [var only] } => Results.LocalRedirect($"/b/{tenant}/stock/{only.Item.Id}?site={view.Site.Id}&pack={only.Pack.Id}"),
                _ => Reply.Page<StockPage>(new { visit.Shell, View = view }),
            });
        });
        pages.MapGet("/stock/check", async (Guid tenant, HttpContext http, StockViews stock, CancellationToken cancel) =>
        {
            var visit = await stock.CheckAsync(http.User.Caller(), tenant, cancel);
            return Reply.Show(http, visit, view => Reply.Page<LedgerCheckPage>(new { visit.Shell, View = view }));
        });
        app.MapPosts().RequireAuthorization().MapPost("/b/{tenant:guid}/stock/check", async (Guid tenant, HttpContext http, Checkups checkups, CancellationToken cancel) =>
            Reply.Show(http, await checkups.RunAsync(http.User.Caller(), tenant, cancel), _ => Results.LocalRedirect($"/b/{tenant}/stock/check")));
        pages.MapGet("/stock/{item:guid}", (Guid tenant, Guid item, Guid? site, Guid? place, long? before, Guid? pack, string? done, HttpContext http, StockViews stock, CancellationToken cancel) => ItemAsync(tenant, item, site, http, stock, cancel, before, pack, place, done: done));
        pages.MapGet("/documents/{document:guid}", (Guid tenant, Guid document, string? done, HttpContext http, StockViews stock, CancellationToken cancel) => DocumentAsync(tenant, document, http, stock, cancel, done));
    }

    internal static async Task<IResult> ItemAsync(Guid tenant, Guid item, Guid? site, HttpContext http, StockViews stock, CancellationToken cancel, long? before = null, Guid? pack = null, Guid? place = null, Error? error = null, (string?, string?) typed = default, string? done = null, (string?, string?) limits = default)
    {
        var visit = await stock.ItemAsync(http.User.Caller(), tenant, item, site, before, place, cancel);
        return Reply.Show(http, visit, view => Reply.Page<StockItemPage>(new { visit.Shell, View = view, Older = before is not null, Pack = pack, Error = error, Counted = typed.Item1, Reason = typed.Item2, Done = done, Limits = limits }, error is null ? 200 : Reply.StatusOf(error)));
    }

    internal static async Task<IResult> DocumentAsync(Guid tenant, Guid document, HttpContext http, StockViews stock, CancellationToken cancel, string? done = null, Error? error = null)
    {
        var visit = await stock.DocumentAsync(http.User.Caller(), tenant, document, cancel);
        // A reservation keeps changing after it is saved, so it has a page of its own that every link leads to.
        if (error is null && visit is { Shell: { } shell, Result: { Ok: true, Value: { Kind: DocumentKind.Hold, State: DocumentState.Posted } } } && shell.Modules.Contains(Modules.Reservations))
            return Results.LocalRedirect($"/b/{tenant}/reservations/{document}{(done is null ? "" : $"?done={(done == "work_saved" ? "hold_saved" : done)}")}");
        if (error is null && done != "stay" && visit is { Shell: { } on, Result: { Ok: true, Value: { Kind: DocumentKind.Transfer, State: DocumentState.Posted } } } && on.Modules.Contains(Modules.Transfers))
            return Results.LocalRedirect($"/b/{tenant}/transfers/{document}{(done is null ? "" : $"?done={(done == "work_saved" ? "transfer_sent" : done)}")}");
        return Reply.Show(http, visit, view => Reply.Page<DocumentPage>(new { visit.Shell, View = view, Done = done, Error = error }, error is null ? 200 : Reply.StatusOf(error)));
    }
}

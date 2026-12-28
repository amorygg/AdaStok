using AdaStok.Core;
using AdaStok.Infrastructure.Purchasing;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using AdaStok.Web.Pages;

namespace AdaStok.Web.Endpoints;

/// <summary>What is running low, and what to do about it.</summary>
internal static class ReorderPages
{
    public static void MapReorder(this WebApplication app)
    {
        var pages = app.MapGroup("/b/{tenant:guid}").RequireAuthorization();
        var changes = app.MapPosts().MapGroup("/b/{tenant:guid}").RequireAuthorization();

        pages.MapGet("/reorder", (Guid tenant, string? done, HttpContext http, Reorder reorder, CancellationToken cancel) => ListAsync(tenant, http, reorder, cancel, done));
        changes.MapPost("/reorder/{rule:guid}/order", async (Guid tenant, Guid rule, HttpContext http, Reorder reorder, CancellationToken cancel) =>
            await NextAsync(await reorder.OrderAsync(http.User.Caller(), tenant, rule, cancel), tenant, rule, http, reorder, id => $"orders/{id}?done=reorder_added", cancel));
        changes.MapPost("/reorder/{rule:guid}/move", async (Guid tenant, Guid rule, IFormCollection form, HttpContext http, Reorder reorder, CancellationToken cancel) =>
            await NextAsync(await reorder.MoveAsync(http.User.Caller(), tenant, rule, form.Id("From"), cancel), tenant, rule, http, reorder, id => $"drafts/{id}", cancel));
        changes.MapPost("/reorder/{rule:guid}/wait", async (Guid tenant, Guid rule, IFormCollection form, HttpContext http, Reorder reorder, CancellationToken cancel) =>
            await NextAsync(await reorder.WaitAsync(http.User.Caller(), tenant, rule, form["WaitReason"], cancel), tenant, rule, http, reorder, _ => "reorder?done=reorder_waits", cancel));
        changes.MapPost("/stock/{item:guid}/limits", async (Guid tenant, Guid item, IFormCollection form, HttpContext http, Reorder reorder, StockViews stock, CancellationToken cancel) =>
        {
            var site = form.Id("Site");
            var visit = await reorder.SetRuleAsync(http.User.Caller(), tenant, item, site, form["Minimum"], form["Target"], form.Id("Pack"), Guid.TryParse(form["Supplier"], out var supplier) ? supplier : null, cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await StockPages.ItemAsync(tenant, item, site, http, stock, cancel, error: visit.Result.Error, limits: (form["Minimum"], form["Target"]))
                : Reply.Show(http, visit, _ => Results.LocalRedirect($"/b/{tenant}/stock/{item}?site={site}&done=limits_saved"));
        });
    }

    private static async Task<IResult> NextAsync<T>(Visit<T> visit, Guid tenant, Guid rule, HttpContext http, Reorder reorder, Func<T, string> next, CancellationToken cancel) =>
        Reply.CanCorrect(visit.Result.Error) ? await ListAsync(tenant, http, reorder, cancel, error: visit.Result.Error, at: rule)
            : Reply.Show(http, visit, value => Results.LocalRedirect($"/b/{tenant}/{next(value)}"));

    private static async Task<IResult> ListAsync(Guid tenant, HttpContext http, Reorder reorder, CancellationToken cancel, string? done = null, Error? error = null, Guid? at = null)
    {
        var visit = await reorder.ListAsync(http.User.Caller(), tenant, cancel);
        return Reply.Show(http, visit, view => Reply.Page<ReorderPage>(new { visit.Shell, View = view, Done = done, Error = error, At = at }, error is null ? 200 : Reply.StatusOf(error)));
    }
}

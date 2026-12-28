using AdaStok.Core;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using AdaStok.Web.Pages;

namespace AdaStok.Web.Endpoints;

/// <summary>Taking goods back from a customer and exchanging them.</summary>
internal static class ReturnPages
{
    public static void MapReturns(this WebApplication app)
    {
        var pages = app.MapGroup("/b/{tenant:guid}").RequireAuthorization();
        var changes = app.MapPosts().MapGroup("/b/{tenant:guid}").RequireAuthorization();

        pages.MapGet("/returns", async (Guid tenant, string? find, HttpContext http, Returns returns, CancellationToken cancel) =>
        {
            var visit = await returns.ListAsync(http.User.Caller(), tenant, find, cancel);
            return Reply.Show(http, visit, view => Reply.Page<ReturnsPage>(new { visit.Shell, View = view }));
        });
        changes.MapPost("/documents/{document:guid}/return", async (Guid tenant, Guid document, IFormCollection form, HttpContext http, Returns returns, StockViews stock, CancellationToken cancel) =>
        {
            var visit = await returns.StartAsync(http.User.Caller(), tenant, document, form["ReturnReason"], cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await StockPages.DocumentAsync(tenant, document, http, stock, cancel, error: visit.Result.Error)
                : Reply.Show(http, visit, draft => Results.LocalRedirect($"/b/{tenant}/drafts/{draft}"));
        });
        changes.MapPost("/documents/{document:guid}/exchange", async (Guid tenant, Guid document, IFormCollection form, HttpContext http, Returns returns, StockViews stock, CancellationToken cancel) =>
        {
            var visit = await returns.StartExchangeAsync(http.User.Caller(), tenant, document, form["Wanted"], form["WantedAmount"], cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await StockPages.DocumentAsync(tenant, document, http, stock, cancel, error: visit.Result.Error)
                : Reply.Show(http, visit, id => Results.LocalRedirect($"/b/{tenant}/exchanges/{id}"));
        });

        pages.MapGet("/exchanges/{exchange:guid}", (Guid tenant, Guid exchange, string? done, HttpContext http, Returns returns, CancellationToken cancel) => ExchangeAsync(tenant, exchange, http, returns, cancel, done));
        changes.MapPost("/exchanges/{exchange:guid}/{step:regex(^(hand-over|keep)$)}", async (Guid tenant, Guid exchange, string step, HttpContext http, Returns returns, Reservations reservations, CancellationToken cancel) =>
        {
            var visit = await returns.ReplaceAsync(http.User.Caller(), tenant, exchange, step == "keep", cancel);
            // Goods that were kept for this customer leave through their reservation, or they would be promised twice.
            if (visit.Result is { Ok: true, Value: { FromReservation: true } kept }) visit = (await reservations.HandOverAsync(http.User.Caller(), tenant, kept.Id, cancel)) is var handed && handed.Result.Ok ? new(handed.Shell, new Replacement(handed.Result.Value, false)) : new(handed.Shell, handed.Result.Error!);
            return Reply.CanCorrect(visit.Result.Error) ? await ExchangeAsync(tenant, exchange, http, returns, cancel, error: visit.Result.Error)
                : Reply.Show(http, visit, draft => Results.LocalRedirect($"/b/{tenant}/drafts/{draft.Id}"));
        });
        changes.MapPost("/exchanges/{exchange:guid}/close", async (Guid tenant, Guid exchange, IFormCollection form, HttpContext http, Returns returns, CancellationToken cancel) =>
        {
            var visit = await returns.CloseAsync(http.User.Caller(), tenant, exchange, form["CloseReason"], cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await ExchangeAsync(tenant, exchange, http, returns, cancel, error: visit.Result.Error)
                : Reply.Show(http, visit, _ => Results.LocalRedirect($"/b/{tenant}/exchanges/{exchange}?done=exchange_closed"));
        });
    }

    private static async Task<IResult> ExchangeAsync(Guid tenant, Guid exchange, HttpContext http, Returns returns, CancellationToken cancel, string? done = null, Error? error = null)
    {
        var visit = await returns.GetExchangeAsync(http.User.Caller(), tenant, exchange, cancel);
        return Reply.Show(http, visit, view => Reply.Page<ExchangePage>(new { visit.Shell, View = view, Done = done, Error = error }, error is null ? 200 : Reply.StatusOf(error)));
    }
}

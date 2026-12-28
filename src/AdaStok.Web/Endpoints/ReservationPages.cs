using AdaStok.Core;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using AdaStok.Web.Pages;

namespace AdaStok.Web.Endpoints;

/// <summary>Keeping goods for a customer, handing them over and giving them back.</summary>
internal static class ReservationPages
{
    public static void MapReservations(this WebApplication app)
    {
        var pages = app.MapGroup("/b/{tenant:guid}").RequireAuthorization();
        var changes = app.MapPosts().MapGroup("/b/{tenant:guid}").RequireAuthorization();

        pages.MapGet("/reservations", (Guid tenant, HttpContext http, Reservations reservations, CancellationToken cancel) => ListAsync(tenant, http, reservations, cancel));
        changes.MapPost("/reservations", async (Guid tenant, IFormCollection form, HttpContext http, StockWork work, Reservations reservations, CancellationToken cancel) =>
        {
            var (site, place) = form.Where("Site");
            var start = new StartWork(DocumentKind.Hold, site, null, Party: form["Party"], DueOn: form.Day("DueOn"), PlaceId: place);
            var visit = await work.StartAsync(http.User.Caller(), tenant, start, cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await ListAsync(tenant, http, reservations, cancel, visit.Result.Error, start)
                : Reply.Show(http, visit, s => Results.LocalRedirect($"/b/{tenant}/drafts/{s.DocumentId}"));
        });
        pages.MapGet("/reservations/{hold:guid}", (Guid tenant, Guid hold, string? done, HttpContext http, Reservations reservations, CancellationToken cancel) => GetAsync(tenant, hold, http, reservations, cancel, done));
        changes.MapPost("/reservations/{hold:guid}/hand-over", async (Guid tenant, Guid hold, HttpContext http, Reservations reservations, CancellationToken cancel) =>
        {
            var visit = await reservations.HandOverAsync(http.User.Caller(), tenant, hold, cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await GetAsync(tenant, hold, http, reservations, cancel, error: visit.Result.Error)
                : Reply.Show(http, visit, draft => Results.LocalRedirect($"/b/{tenant}/drafts/{draft}"));
        });
        changes.MapPost("/reservations/{hold:guid}/release", async (Guid tenant, Guid hold, IFormCollection form, HttpContext http, Reservations reservations, CancellationToken cancel) =>
        {
            var typed = form.Quantities();
            var visit = await reservations.ReleaseAsync(http.User.Caller(), tenant, hold, typed, form["ReleaseReason"], form.Id("CommandKey"), cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await GetAsync(tenant, hold, http, reservations, cancel, error: visit.Result.Error, typed: typed)
                : Reply.Show(http, visit, _ => Results.LocalRedirect($"/b/{tenant}/reservations/{hold}?done=hold_released"));
        });
        changes.MapPost("/reservations/{hold:guid}/move", async (Guid tenant, Guid hold, IFormCollection form, HttpContext http, Reservations reservations, CancellationToken cancel) =>
        {
            var visit = await reservations.MoveAsync(http.User.Caller(), tenant, hold, form.Id("Kept"), form.Id("Place"), form.Id("CommandKey"), cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await GetAsync(tenant, hold, http, reservations, cancel, error: visit.Result.Error)
                : Reply.Show(http, visit, _ => Results.LocalRedirect($"/b/{tenant}/reservations/{hold}?done=hold_moved"));
        });
        changes.MapPost("/reservations/{hold:guid}/extend", async (Guid tenant, Guid hold, IFormCollection form, HttpContext http, Reservations reservations, CancellationToken cancel) =>
        {
            var visit = await reservations.ExtendAsync(http.User.Caller(), tenant, hold, form.Day("Until"), cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await GetAsync(tenant, hold, http, reservations, cancel, error: visit.Result.Error)
                : Reply.Show(http, visit, _ => Results.LocalRedirect($"/b/{tenant}/reservations/{hold}?done=hold_extended"));
        });
    }

    private static async Task<IResult> ListAsync(Guid tenant, HttpContext http, Reservations reservations, CancellationToken cancel, Error? error = null, StartWork? typed = null)
    {
        var visit = await reservations.ListAsync(http.User.Caller(), tenant, cancel);
        return Reply.Show(http, visit, view => Reply.Page<ReservationsPage>(new { visit.Shell, View = view, Error = error, Typed = typed }, error is null ? 200 : Reply.StatusOf(error)));
    }

    private static async Task<IResult> GetAsync(Guid tenant, Guid hold, HttpContext http, Reservations reservations, CancellationToken cancel, string? done = null, Error? error = null, IReadOnlyDictionary<Guid, string>? typed = null)
    {
        var visit = await reservations.GetAsync(http.User.Caller(), tenant, hold, cancel);
        return Reply.Show(http, visit, view => Reply.Page<ReservationPage>(new { visit.Shell, View = view, Done = done, Error = error, Typed = typed }, error is null ? 200 : Reply.StatusOf(error)));
    }
}

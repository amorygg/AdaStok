using AdaStok.Core;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using AdaStok.Web.Pages;

namespace AdaStok.Web.Endpoints;

/// <summary>Moving goods, and deciding about the ones that were set aside.</summary>
internal static class MovePages
{
    public static void MapMoves(this WebApplication app)
    {
        var pages = app.MapGroup("/b/{tenant:guid}").RequireAuthorization();
        var changes = app.MapPosts().MapGroup("/b/{tenant:guid}").RequireAuthorization();

        pages.MapGet("/moves", (Guid tenant, HttpContext http, Transfers transfers, CancellationToken cancel) => ListAsync(tenant, http, transfers, cancel));
        changes.MapPost("/moves", async (Guid tenant, IFormCollection form, HttpContext http, StockWork work, Transfers transfers, CancellationToken cancel) =>
        {
            var ((site, place), to) = (form.Where("Site"), form.Where("To"));
            // Another site has to confirm that the goods arrived, so that is a transfer. Inside one site they are there at once.
            var away = to.Site != Guid.Empty && to.Site != site;
            var start = new StartWork(away ? DocumentKind.Transfer : DocumentKind.Move, site, form.Day("OccurredOn"), Note: form["Note"], PlaceId: place, ToPlaceId: to.Place, Aside: form["To"] == "aside", ToSiteId: to.Site == Guid.Empty ? null : to.Site, DueOn: form.Day("DueOn"));
            var visit = await work.StartAsync(http.User.Caller(), tenant, start, cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await ListAsync(tenant, http, transfers, cancel, visit.Result.Error, start)
                : Reply.Show(http, visit, s => Results.LocalRedirect($"/b/{tenant}/drafts/{s.DocumentId}"));
        });
        changes.MapPost("/documents/{document:guid}/set-aside", async (Guid tenant, Guid document, IFormCollection form, HttpContext http, StockWork work, StockViews stock, CancellationToken cancel) =>
        {
            var visit = await work.SetAsideFromAsync(http.User.Caller(), tenant, document, form["AsideNote"], cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await StockPages.DocumentAsync(tenant, document, http, stock, cancel, error: visit.Result.Error)
                : Reply.Show(http, visit, draft => Results.LocalRedirect($"/b/{tenant}/drafts/{draft}"));
        });

        pages.MapGet("/transfers/{transfer:guid}", (Guid tenant, Guid transfer, string? done, HttpContext http, Transfers transfers, CancellationToken cancel) => TransferAsync(tenant, transfer, http, transfers, cancel, done));
        changes.MapPost("/transfers/{transfer:guid}/receive", async (Guid tenant, Guid transfer, IFormCollection form, HttpContext http, Transfers transfers, CancellationToken cancel) =>
        {
            var (site, place) = form.Where("At");
            var visit = await transfers.ReceiveAsync(http.User.Caller(), tenant, transfer, site, place, cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await TransferAsync(tenant, transfer, http, transfers, cancel, error: visit.Result.Error)
                : Reply.Show(http, visit, draft => Results.LocalRedirect($"/b/{tenant}/drafts/{draft}"));
        });
        changes.MapPost("/transfers/{transfer:guid}/write-off", async (Guid tenant, Guid transfer, IFormCollection form, HttpContext http, Transfers transfers, CancellationToken cancel) =>
        {
            var visit = await transfers.WriteOffAsync(http.User.Caller(), tenant, transfer, form["LossReason"], form.Id("CommandKey"), cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await TransferAsync(tenant, transfer, http, transfers, cancel, error: visit.Result.Error)
                : Reply.Show(http, visit, _ => Results.LocalRedirect($"/b/{tenant}/transfers/{transfer}?done=transfer_lost"));
        });

        pages.MapGet("/set-aside", (Guid tenant, string? done, HttpContext http, SetAside aside, CancellationToken cancel) => AsideAsync(tenant, http, aside, cancel, done));
        changes.MapPost("/set-aside/{line:guid}", async (Guid tenant, Guid line, IFormCollection form, HttpContext http, SetAside aside, CancellationToken cancel) =>
        {
            DocumentKind? outcome = Enum.TryParse<DocumentKind>(form["Outcome"], out var chosen) ? chosen : null;
            var visit = await aside.DecideAsync(http.User.Caller(), tenant, line, outcome ?? DocumentKind.Opening, form["Amount"], form["AsideReason"], Guid.TryParse(form["Place"], out var place) ? place : null, form.Id("CommandKey"), Guid.TryParse(form["Delivery"], out var delivery) ? delivery : null, cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await AsideAsync(tenant, http, aside, cancel, error: visit.Result.Error, line: line, typed: (outcome, form["Amount"], form["AsideReason"]))
                : Reply.Show(http, visit, _ => Results.LocalRedirect($"/b/{tenant}/set-aside?done={outcome switch { DocumentKind.Restock => "aside_restocked", DocumentKind.SupplierReturn => "aside_sent_back", _ => "aside_written_off" }}"));
        });
    }

    private static async Task<IResult> ListAsync(Guid tenant, HttpContext http, Transfers transfers, CancellationToken cancel, Error? error = null, StartWork? typed = null)
    {
        var visit = await transfers.ListAsync(http.User.Caller(), tenant, cancel);
        return Reply.Show(http, visit, view => Reply.Page<MovesPage>(new { visit.Shell, View = view, Error = error, Typed = typed }, error is null ? 200 : Reply.StatusOf(error)));
    }

    private static async Task<IResult> TransferAsync(Guid tenant, Guid transfer, HttpContext http, Transfers transfers, CancellationToken cancel, string? done = null, Error? error = null)
    {
        var visit = await transfers.GetAsync(http.User.Caller(), tenant, transfer, cancel);
        return Reply.Show(http, visit, view => Reply.Page<TransferPage>(new { visit.Shell, View = view, Done = done, Error = error }, error is null ? 200 : Reply.StatusOf(error)));
    }

    private static async Task<IResult> AsideAsync(Guid tenant, HttpContext http, SetAside aside, CancellationToken cancel, string? done = null, Error? error = null, Guid? line = null, (DocumentKind?, string?, string?) typed = default)
    {
        var visit = await aside.ListAsync(http.User.Caller(), tenant, cancel);
        return Reply.Show(http, visit, view => Reply.Page<SetAsidePage>(new { visit.Shell, View = view, Done = done, Error = error, Line = line, Typed = typed }, error is null ? 200 : Reply.StatusOf(error)));
    }
}

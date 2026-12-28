using AdaStok.Core;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using AdaStok.Web.Pages;

namespace AdaStok.Web.Endpoints;

/// <summary>Receiving deliveries and issuing goods: start, scan, type quantities, review, confirm.</summary>
internal static class WorkPages
{
    public static void MapWork(this WebApplication app)
    {
        var pages = app.MapGroup("/b/{tenant:guid}").RequireAuthorization();
        var changes = app.MapPosts().MapGroup("/b/{tenant:guid}").RequireAuthorization();

        foreach (var (path, kind) in new[] { ("receive", DocumentKind.Receipt), ("issue", DocumentKind.Issue) })
        {
            pages.MapGet("/" + path, (Guid tenant, Guid? order, HttpContext http, StockWork work, CancellationToken cancel) => ListAsync(tenant, kind, http, work, cancel, order: order));
            changes.MapPost("/" + path, async (Guid tenant, IFormCollection form, HttpContext http, StockWork work, CancellationToken cancel) =>
            {
                var (site, place) = form.Where("Site");
                var start = new StartWork(kind, site, form.Day("OccurredOn"), form["Supplier"], form["SlipNo"], form["WithoutSlip"] == "on", form["Reason"], form["Note"], PlaceId: place, OrderId: Guid.TryParse(form["Order"], out var order) ? order : null);
                var started = await work.StartAsync(http.User.Caller(), tenant, start, cancel);
                return Reply.CanCorrect(started.Result.Error) ? await ListAsync(tenant, kind, http, work, cancel, started.Result.Error, start, start.OrderId)
                    : Reply.Show(http, started, s => Results.LocalRedirect(s.State == DocumentState.Draft ? $"/b/{tenant}/drafts/{s.DocumentId}{(s.SeenBefore ? "?done=slip_open" : "")}" : $"/b/{tenant}/documents/{s.DocumentId}?done=slip_seen"));
            });
        }

        pages.MapGet("/drafts/{draft:guid}", (Guid tenant, Guid draft, string? done, Guid? line, HttpContext http, StockWork work, CancellationToken cancel) => DraftAsync(tenant, draft, http, work, cancel, done, line));
        pages.MapGet("/drafts/{draft:guid}/review", (Guid tenant, Guid draft, HttpContext http, StockWork work, CancellationToken cancel) => ReviewAsync(tenant, draft, http, work, null, cancel));

        void Change<T>(string route, Func<Step, Task<Visit<T>>> change, Func<Step, T, string> next) =>
            changes.MapPost("/drafts/{draft:guid}/" + route, async (Guid tenant, Guid draft, IFormCollection form, HttpContext http, StockWork work, CancellationToken cancel) =>
            {
                var step = new Step(work, http.User.Caller(), tenant, draft, Guid.TryParse(http.Request.RouteValues["line"]?.ToString(), out var line) ? line : Guid.Empty, form, cancel);
                var visit = await change(step);
                // A draft that was finished meanwhile shows its saved result, which answers whether the work got through.
                if (visit.Result.Error is { Code: "work_closed" }) return Results.LocalRedirect($"/b/{tenant}/documents/{draft}?done=already_saved");
                return Reply.CanCorrect(visit.Result.Error) ? await DraftAsync(tenant, draft, http, work, cancel, error: visit.Result.Error, typed: form.Quantities())
                    : Reply.Show(http, visit, value => Results.LocalRedirect($"/b/{tenant}/{next(step, value)}"));
            });

        // Remove, damaged and refused are buttons of the quantity form, so what was typed on the other lines is saved first.
        changes.MapPost("/drafts/{draft:guid}/quantities", async (Guid tenant, Guid draft, IFormCollection form, HttpContext http, StockWork work, CancellationToken cancel) =>
        {
            var (caller, typed) = (http.User.Caller(), form.Quantities());
            var (act, line) = form["Act"].ToString().Split('/') is [var name, var id] && Guid.TryParse(id, out var at) ? (name, at) : ("", Guid.Empty);
            if (act == "remove") typed.Remove(line);
            var saved = await work.SetQuantitiesAsync(caller, tenant, draft, typed, cancel);
            if (saved.Result.Error is { Code: "work_closed" }) return Results.LocalRedirect($"/b/{tenant}/documents/{draft}?done=already_saved");
            if (Reply.CanCorrect(saved.Result.Error)) return await DraftAsync(tenant, draft, http, work, cancel, error: saved.Result.Error, typed: typed);
            if (!saved.Result.Ok) return Reply.Refuse(http, saved.Shell, saved.Result.Error!);
            if (act == "remove") return Reply.Show(http, await work.RemoveLineAsync(caller, tenant, draft, line, cancel), _ => Results.LocalRedirect($"/b/{tenant}/drafts/{draft}?done=line_removed"));
            if (!Enum.TryParse<Condition>(act, out var condition)) return Results.LocalRedirect(form["Next"] == "review" ? $"/b/{tenant}/drafts/{draft}/review" : $"/b/{tenant}/drafts/{draft}?done=quantities_saved");
            var split = await work.SplitAsync(caller, tenant, draft, line, condition, cancel);
            if (Reply.CanCorrect(split.Result.Error)) return await DraftAsync(tenant, draft, http, work, cancel, error: split.Result.Error);
            if (split.Result is not { Ok: true, Value: { } part }) return Reply.Refuse(http, split.Shell, split.Result.Error!);
            return part.LineId is { } added ? Results.LocalRedirect($"/b/{tenant}/drafts/{draft}?done=line_added&line={added}") : await DraftAsync(tenant, draft, http, work, cancel, scan: part);
        });
        changes.MapPost("/drafts/{draft:guid}/scan", async (Guid tenant, Guid draft, IFormCollection form, HttpContext http, StockWork work, CancellationToken cancel) =>
        {
            var visit = await work.ScanAsync(http.User.Caller(), tenant, draft, form["Text"], Guid.TryParse(form["ScanKey"], out var key) ? key : Guid.NewGuid(), cancel);
            if (visit.Result.Error is { Code: "work_closed" }) return Results.LocalRedirect($"/b/{tenant}/documents/{draft}?done=already_saved");
            if (Reply.CanCorrect(visit.Result.Error)) return await DraftAsync(tenant, draft, http, work, cancel, error: visit.Result.Error);
            if (visit.Result is not { Ok: true, Value: { } scan }) return Reply.Refuse(http, visit.Shell, visit.Result.Error!);
            return scan.Outcome switch
            {
                ScanOutcome.Added => Results.LocalRedirect($"/b/{tenant}/drafts/{draft}?done=line_added&line={scan.LineId}"),
                ScanOutcome.AlreadyThere => Results.LocalRedirect($"/b/{tenant}/drafts/{draft}?done=line_there&line={scan.LineId}"),
                ScanOutcome.AddedOne => Results.LocalRedirect($"/b/{tenant}/drafts/{draft}?done=added_one&line={scan.LineId}"),
                ScanOutcome.Repeated => Results.LocalRedirect($"/b/{tenant}/drafts/{draft}"),
                _ when scan.Text.Length == 0 => Results.LocalRedirect($"/b/{tenant}/drafts/{draft}"),
                _ => await DraftAsync(tenant, draft, http, work, cancel, scan: scan),
            };
        });
        Change("lines", s => s.Work.AddPackAsync(s.Caller, s.Tenant, s.Draft, s.Form.Id("Pack"), Part(s.Form), s.Cancel), (s, r) => $"drafts/{s.Draft}?done=line_added&line={r.LineId}");
        Change("lines/{line:guid}/undo", s => s.Work.UndoScanAsync(s.Caller, s.Tenant, s.Draft, s.Line, s.Cancel), (s, _) => $"drafts/{s.Draft}?done=scan_undone");
        Change("mode", s => s.Work.SetScanModeAsync(s.Caller, s.Tenant, s.Draft, s["AddsOne"] == "on", s.Cancel), (s, _) => $"drafts/{s.Draft}");
        Change("take-over", s => s.Work.TakeOverAsync(s.Caller, s.Tenant, s.Draft, s["TakeOverReason"], s.Cancel), (s, _) => $"drafts/{s.Draft}?done=taken_over_work");
        Change("discard", s => s.Work.DiscardAsync(s.Caller, s.Tenant, s.Draft, s.Cancel), (_, kind) => WorkText.Path(kind));

        changes.MapPost("/drafts/{draft:guid}/confirm", async (Guid tenant, Guid draft, IFormCollection form, HttpContext http, StockWork work, CancellationToken cancel) =>
        {
            var visit = await work.ConfirmAsync(http.User.Caller(), tenant, draft, form.Number("Version"), form.Id("CommandKey"), form["SeparateReason"], cancel);
            if (visit.Result.Error is { Code: "work_closed" }) return Results.LocalRedirect($"/b/{tenant}/documents/{draft}?done=already_saved");
            return Reply.CanCorrect(visit.Result.Error) ? await ReviewAsync(tenant, draft, http, work, visit.Result.Error, cancel)
                : Reply.Show(http, visit, id => Results.LocalRedirect($"/b/{tenant}/documents/{id}?done=work_saved"));
        });
        changes.MapPost("/documents/{document:guid}/cancel", async (Guid tenant, Guid document, IFormCollection form, HttpContext http, StockWork work, StockViews stock, CancellationToken cancel) =>
        {
            var visit = await work.CancelAsync(http.User.Caller(), tenant, document, form["CancelReason"], form.Id("CommandKey"), cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await StockPages.DocumentAsync(tenant, document, http, stock, cancel, error: visit.Result.Error)
                : Reply.Show(http, visit, _ => Results.LocalRedirect($"/b/{tenant}/documents/{document}?done=work_cancelled"));
        });
        changes.MapPost("/documents/{document:guid}/replace", async (Guid tenant, Guid document, HttpContext http, StockWork work, StockViews stock, CancellationToken cancel) =>
        {
            var visit = await work.ReplaceAsync(http.User.Caller(), tenant, document, cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await StockPages.DocumentAsync(tenant, document, http, stock, cancel, error: visit.Result.Error)
                : Reply.Show(http, visit, id => Results.LocalRedirect($"/b/{tenant}/drafts/{id}?done=copied"));
        });
    }

    private static Condition Part(IFormCollection form) => Enum.TryParse<Condition>(form["Condition"], out var condition) ? condition : Condition.Good;

    private sealed record Step(StockWork Work, Caller Caller, Guid Tenant, Guid Draft, Guid Line, IFormCollection Form, CancellationToken Cancel)
    {
        public string? this[string name] => Form[name];
    }

    private static async Task<IResult> ListAsync(Guid tenant, DocumentKind kind, HttpContext http, StockWork work, CancellationToken cancel, Error? error = null, StartWork? typed = null, Guid? order = null)
    {
        var visit = await work.ListAsync(http.User.Caller(), tenant, kind, cancel);
        return Reply.Show(http, visit, view => Reply.Page<WorkPage>(new { visit.Shell, View = view, Error = error, Typed = typed, Order = view.Orders.FirstOrDefault(o => o.Id == order) }, error is null ? 200 : Reply.StatusOf(error)));
    }

    private static async Task<IResult> DraftAsync(Guid tenant, Guid draft, HttpContext http, StockWork work, CancellationToken cancel, string? done = null, Guid? line = null, Error? error = null, ScanResult? scan = null, IReadOnlyDictionary<Guid, string>? typed = null)
    {
        var visit = await work.GetAsync(http.User.Caller(), tenant, draft, cancel);
        if (visit.Result.Error is { Code: "work_closed" }) return Results.LocalRedirect($"/b/{tenant}/documents/{draft}");
        return Reply.Show(http, visit, view => Reply.Page<DraftPage>(new { visit.Shell, View = view, Done = done, Line = line, Error = error, Scan = scan, Typed = typed }, error is null ? 200 : Reply.StatusOf(error)));
    }

    private static async Task<IResult> ReviewAsync(Guid tenant, Guid draft, HttpContext http, StockWork work, Error? error, CancellationToken cancel)
    {
        var visit = await work.GetAsync(http.User.Caller(), tenant, draft, cancel);
        if (visit.Result.Error is { Code: "work_closed" }) return Results.LocalRedirect($"/b/{tenant}/documents/{draft}?done=already_saved");
        return Reply.Show(http, visit, view => !view.Mine || view.Lines.Count == 0 ? Results.LocalRedirect($"/b/{tenant}/drafts/{draft}")
            : Reply.Page<ReviewPage>(new { visit.Shell, View = view, Error = error }, error is null ? 200 : Reply.StatusOf(error)));
    }
}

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
            pages.MapGet("/" + path, (Guid tenant, HttpContext http, StockWork work, CancellationToken cancel) => ListAsync(tenant, kind, http, work, cancel));
            changes.MapPost("/" + path, async (Guid tenant, IFormCollection form, HttpContext http, StockWork work, CancellationToken cancel) =>
            {
                var start = new StartWork(kind, Guid.TryParse(form["Site"], out var site) ? site : Guid.Empty, DateOnly.TryParseExact(form["OccurredOn"], "yyyy-MM-dd", out var day) ? day : null,
                    form["Supplier"], form["SlipNo"], form["WithoutSlip"] == "on", form["Reason"], form["Note"]);
                var started = await work.StartAsync(http.User.Caller(), tenant, start, cancel);
                return Reply.CanCorrect(started.Result.Error) ? await ListAsync(tenant, kind, http, work, cancel, started.Result.Error, start)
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
                return Reply.CanCorrect(visit.Result.Error) ? await DraftAsync(tenant, draft, http, work, cancel, error: visit.Result.Error, typed: step.Quantities())
                    : Reply.Show(http, visit, value => Results.LocalRedirect($"/b/{tenant}/{next(step, value)}"));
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
        Change("lines", s => s.Work.AddPackAsync(s.Caller, s.Tenant, s.Draft, Guid.TryParse(s["Pack"], out var pack) ? pack : Guid.Empty, s.Cancel), (s, r) => $"drafts/{s.Draft}?done=line_added&line={r.LineId}");
        Change("quantities", s => s.Work.SetQuantitiesAsync(s.Caller, s.Tenant, s.Draft, s.Quantities(), s.Cancel), (s, _) => s["Next"] == "review" ? $"drafts/{s.Draft}/review" : $"drafts/{s.Draft}?done=quantities_saved");
        Change("lines/{line:guid}/remove", s => s.Work.RemoveLineAsync(s.Caller, s.Tenant, s.Draft, s.Line, s.Cancel), (s, _) => $"drafts/{s.Draft}?done=line_removed");
        Change("lines/{line:guid}/undo", s => s.Work.UndoScanAsync(s.Caller, s.Tenant, s.Draft, s.Line, s.Cancel), (s, _) => $"drafts/{s.Draft}?done=scan_undone");
        Change("mode", s => s.Work.SetScanModeAsync(s.Caller, s.Tenant, s.Draft, s["AddsOne"] == "on", s.Cancel), (s, _) => $"drafts/{s.Draft}");
        Change("take-over", s => s.Work.TakeOverAsync(s.Caller, s.Tenant, s.Draft, s["TakeOverReason"], s.Cancel), (s, _) => $"drafts/{s.Draft}?done=taken_over_work");
        Change("discard", s => s.Work.DiscardAsync(s.Caller, s.Tenant, s.Draft, s.Cancel), (_, kind) => kind == DocumentKind.Receipt ? "receive" : "issue");

        changes.MapPost("/drafts/{draft:guid}/confirm", async (Guid tenant, Guid draft, IFormCollection form, HttpContext http, StockWork work, CancellationToken cancel) =>
        {
            var visit = await work.ConfirmAsync(http.User.Caller(), tenant, draft, int.TryParse(form["Version"], out var version) ? version : 0, Guid.TryParse(form["CommandKey"], out var key) ? key : Guid.Empty, form["SeparateReason"], cancel);
            if (visit.Result.Error is { Code: "work_closed" }) return Results.LocalRedirect($"/b/{tenant}/documents/{draft}?done=already_saved");
            return Reply.CanCorrect(visit.Result.Error) ? await ReviewAsync(tenant, draft, http, work, visit.Result.Error, cancel)
                : Reply.Show(http, visit, id => Results.LocalRedirect($"/b/{tenant}/documents/{id}?done=work_saved"));
        });
        changes.MapPost("/documents/{document:guid}/cancel", async (Guid tenant, Guid document, IFormCollection form, HttpContext http, StockWork work, StockViews stock, CancellationToken cancel) =>
        {
            var visit = await work.CancelAsync(http.User.Caller(), tenant, document, form["CancelReason"], Guid.TryParse(form["CommandKey"], out var key) ? key : Guid.Empty, cancel);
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

    private sealed record Step(StockWork Work, Caller Caller, Guid Tenant, Guid Draft, Guid Line, IFormCollection Form, CancellationToken Cancel)
    {
        public string? this[string name] => Form[name];
        public Dictionary<Guid, string> Quantities() => Form.Where(f => f.Key.StartsWith("q-") && Guid.TryParse(f.Key[2..], out _)).ToDictionary(f => Guid.Parse(f.Key[2..]), f => f.Value.ToString());
    }

    private static async Task<IResult> ListAsync(Guid tenant, DocumentKind kind, HttpContext http, StockWork work, CancellationToken cancel, Error? error = null, StartWork? typed = null)
    {
        var visit = await work.ListAsync(http.User.Caller(), tenant, kind, cancel);
        return Reply.Show(http, visit, view => Reply.Page<WorkPage>(new { visit.Shell, View = view, Error = error, Typed = typed }, error is null ? 200 : Reply.StatusOf(error)));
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

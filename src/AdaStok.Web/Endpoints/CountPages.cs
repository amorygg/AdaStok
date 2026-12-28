using AdaStok.Core;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using AdaStok.Web.Pages;

namespace AdaStok.Web.Endpoints;

/// <summary>Physical counts: choose what to count, count without seeing the expected amount, review the difference.</summary>
internal static class CountPages
{
    public static void MapCounts(this WebApplication app)
    {
        var pages = app.MapGroup("/b/{tenant:guid}").RequireAuthorization();
        var changes = app.MapPosts().MapGroup("/b/{tenant:guid}").RequireAuthorization();

        pages.MapGet("/counts", (Guid tenant, HttpContext http, Counts counts, CancellationToken cancel) => ListAsync(tenant, http, counts, cancel));
        changes.MapPost("/counts", async (Guid tenant, IFormCollection form, HttpContext http, Counts counts, CancellationToken cancel) =>
        {
            var (site, place) = form.Where("Site");
            var start = new StartCount(site, Guid.TryParse(form["Counter"], out var counter) ? counter : null,
                Enum.TryParse<CountWhat>(form["What"], out var what) ? what : CountWhat.InStock, form["Category"], form["Strict"] == "on", place);
            var visit = await counts.StartAsync(http.User.Caller(), tenant, start, cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await ListAsync(tenant, http, counts, cancel, visit.Result.Error, start)
                : Reply.Show(http, visit, id => Results.LocalRedirect($"/b/{tenant}/counts/{id}"));
        });
        pages.MapGet("/counts/{count:guid}", (Guid tenant, Guid count, string? done, int? again, Guid? line, HttpContext http, Counts counts, CancellationToken cancel) => SheetAsync(tenant, count, http, counts, cancel, done, again, line));
        pages.MapGet("/counts/{count:guid}/review", (Guid tenant, Guid count, string? done, HttpContext http, Counts counts, CancellationToken cancel) => ReviewAsync(tenant, count, http, counts, cancel, done));

        void Change<T>(string route, Func<Step, Task<Visit<T>>> change, Func<Step, T, string> next) =>
            changes.MapPost("/counts/{count:guid}/" + route, async (Guid tenant, Guid count, IFormCollection form, HttpContext http, Counts counts, CancellationToken cancel) =>
            {
                var step = new Step(counts, http.User.Caller(), tenant, count, form, cancel);
                var visit = await change(step);
                if (visit.Result.Error is { Code: "count_closed" }) return Results.LocalRedirect($"/b/{tenant}/counts/{count}?done=count_moved_on");
                return Reply.CanCorrect(visit.Result.Error) ? await SheetAsync(tenant, count, http, counts, cancel, error: visit.Result.Error, typed: step.Amounts())
                    : Reply.Show(http, visit, value => Results.LocalRedirect($"/b/{tenant}/{next(step, value)}"));
            });

        changes.MapPost("/counts/{count:guid}/scan", async (Guid tenant, Guid count, IFormCollection form, HttpContext http, Counts counts, CancellationToken cancel) =>
        {
            var visit = await counts.ScanAsync(http.User.Caller(), tenant, count, form["Text"], cancel);
            if (visit.Result.Error is { Code: "count_closed" }) return Results.LocalRedirect($"/b/{tenant}/counts/{count}?done=count_moved_on");
            if (Reply.CanCorrect(visit.Result.Error)) return await SheetAsync(tenant, count, http, counts, cancel, error: visit.Result.Error);
            return Reply.Show(http, visit, scan => scan.LineId is { } found ? Results.LocalRedirect($"/b/{tenant}/counts/{count}?done={(scan.Outcome == ScanOutcome.Added ? "item_added_here" : "item_found")}&line={found}") : null!)
                ?? await SheetAsync(tenant, count, http, counts, cancel, scan: visit.Result.Value);
        });
        Change("items", s => s.Counts.AddItemAsync(s.Caller, s.Tenant, s.Count, Guid.TryParse(s["Item"], out var item) ? item : Guid.Empty, s.Cancel), (s, r) => $"counts/{s.Count}?done=item_found&line={r.LineId}");
        Change("amounts", async s => s["Next"] == "submit" ? await s.Counts.SubmitAsync(s.Caller, s.Tenant, s.Count, s.Amounts(), s.Cancel)
                : await s.Counts.SaveAsync(s.Caller, s.Tenant, s.Count, s.Amounts(), s.Cancel) is var saved && saved.Result.Ok ? new(saved.Shell, new CountResult(CountState.Counting, 0, null)) : new(saved.Shell, saved.Result.Error!),
            (s, r) => r switch
            {
                { State: CountState.Counting, Recount: > 0 } => $"counts/{s.Count}?done=count_again&again={r.Recount}",
                { State: CountState.Counting, Missing: > 0 } => $"counts/{s.Count}?done=count_unfinished&again={r.Missing}",
                { State: CountState.Counting } => $"counts/{s.Count}?done=progress_saved",
                { State: CountState.Agreed } => $"counts/{s.Count}/review?done=count_agreed",
                _ => $"counts/{s.Count}?done=count_handed_in",
            });
        Change("take-over", s => s.Counts.TakeOverAsync(s.Caller, s.Tenant, s.Count, s["TakeOverReason"], s.Cancel), (s, _) => $"counts/{s.Count}?done=taken_over_count");
        Change("discard", s => s.Counts.DiscardAsync(s.Caller, s.Tenant, s.Count, s.Cancel), (_, _) => "counts");

        changes.MapPost("/counts/{count:guid}/approve", async (Guid tenant, Guid count, IFormCollection form, HttpContext http, Counts counts, CancellationToken cancel) =>
        {
            var visit = await counts.ApproveAsync(http.User.Caller(), tenant, count, int.TryParse(form["Version"], out var version) ? version : 0, form["Reason"], Guid.TryParse(form["CommandKey"], out var key) ? key : Guid.Empty, cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await ReviewAsync(tenant, count, http, counts, cancel, error: visit.Result.Error)
                : Reply.Show(http, visit, r => Results.LocalRedirect(r.State == CountState.Posted ? $"/b/{tenant}/counts/{count}/review?done=count_approved" : $"/b/{tenant}/counts/{count}?done=count_again&again={r.Recount}"));
        });
        changes.MapPost("/counts/{count:guid}/again", async (Guid tenant, Guid count, HttpContext http, Counts counts, CancellationToken cancel) =>
        {
            var visit = await counts.CountChangedAgainAsync(http.User.Caller(), tenant, count, cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await ReviewAsync(tenant, count, http, counts, cancel, error: visit.Result.Error)
                : Reply.Show(http, visit, moved => Results.LocalRedirect(moved > 0 ? $"/b/{tenant}/counts/{count}?done=count_again&again={moved}" : $"/b/{tenant}/counts/{count}/review"));
        });
        changes.MapPost("/counts/{count:guid}/send-back", async (Guid tenant, Guid count, IFormCollection form, HttpContext http, Counts counts, CancellationToken cancel) =>
        {
            var visit = await counts.SendBackAsync(http.User.Caller(), tenant, count, form["BackReason"], cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await ReviewAsync(tenant, count, http, counts, cancel, error: visit.Result.Error)
                : Reply.Show(http, visit, _ => Results.LocalRedirect($"/b/{tenant}/counts/{count}?done=sent_back"));
        });
        changes.MapPost("/stock/{item:guid}/correct", async (Guid tenant, Guid item, IFormCollection form, HttpContext http, Counts counts, StockViews stock, CancellationToken cancel) =>
        {
            var (site, place) = form.Where("Site");
            var visit = await counts.CorrectAsync(http.User.Caller(), tenant, item, site, form["Counted"], form["Reason"], long.TryParse(form["StockVersion"], out var version) ? version : -1, form.Id("CommandKey"), place, cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await StockPages.ItemAsync(tenant, item, site, http, stock, cancel, place: place, error: visit.Result.Error, typed: (form["Counted"], form["Reason"]))
                : Reply.Show(http, visit, document => Results.LocalRedirect($"/b/{tenant}/documents/{document}?done=work_saved"));
        });
    }

    private sealed record Step(Counts Counts, Caller Caller, Guid Tenant, Guid Count, IFormCollection Form, CancellationToken Cancel)
    {
        public string? this[string name] => Form[name];

        /// <summary>Fields are named c-{line}-{pack}. Both are fixed-length IDs.</summary>
        public Dictionary<(Guid Line, Guid Pack), string> Amounts() => Form.Where(f => f.Key.Length == 75 && f.Key.StartsWith("c-") && Guid.TryParse(f.Key.AsSpan(2, 36), out _) && Guid.TryParse(f.Key.AsSpan(39), out _))
            .ToDictionary(f => (Guid.Parse(f.Key.AsSpan(2, 36)), Guid.Parse(f.Key.AsSpan(39))), f => f.Value.ToString());
    }

    private static async Task<IResult> ListAsync(Guid tenant, HttpContext http, Counts counts, CancellationToken cancel, Error? error = null, StartCount? typed = null)
    {
        var visit = await counts.ListAsync(http.User.Caller(), tenant, cancel);
        return Reply.Show(http, visit, view => Reply.Page<CountsPage>(new { visit.Shell, View = view, Error = error, Typed = typed }, error is null ? 200 : Reply.StatusOf(error)));
    }

    private static async Task<IResult> SheetAsync(Guid tenant, Guid count, HttpContext http, Counts counts, CancellationToken cancel, string? done = null, int? again = null, Guid? line = null, Error? error = null, ScanResult? scan = null, IReadOnlyDictionary<(Guid, Guid), string>? typed = null)
    {
        var visit = await counts.SheetAsync(http.User.Caller(), tenant, count, cancel);
        return Reply.Show(http, visit, view => view.State is CountState.Posted or CountState.Agreed || view.State == CountState.Review && view.MayReview
            ? Results.LocalRedirect($"/b/{tenant}/counts/{count}/review{(done is null ? "" : $"?done={done}")}")
            : Reply.Page<CountSheetPage>(new { visit.Shell, View = view, Done = done, Again = again ?? 0, Line = line, Error = error, Scan = scan, Typed = typed }, error is null ? 200 : Reply.StatusOf(error)));
    }

    private static async Task<IResult> ReviewAsync(Guid tenant, Guid count, HttpContext http, Counts counts, CancellationToken cancel, string? done = null, Error? error = null)
    {
        var visit = await counts.ReviewAsync(http.User.Caller(), tenant, count, cancel);
        return Reply.Show(http, visit, view => Reply.Page<CountReviewPage>(new { visit.Shell, View = view, Done = done, Error = error }, error is null ? 200 : Reply.StatusOf(error)));
    }
}

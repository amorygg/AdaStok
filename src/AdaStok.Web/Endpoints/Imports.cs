using System.Text;
using AdaStok.Core;
using AdaStok.Core.Imports;
using AdaStok.Infrastructure.Imports;
using AdaStok.Infrastructure.Tenancy;
using AdaStok.Web.Pages;
using Microsoft.AspNetCore.Mvc;

namespace AdaStok.Web.Endpoints;

/// <summary>Opening counts from a spreadsheet: upload, name the columns, resolve rows, save.</summary>
internal static class Imports
{
    public static void MapImports(this WebApplication app)
    {
        var pages = app.MapGroup("/b/{tenant:guid}/imports").RequireAuthorization();
        var changes = app.MapPosts().MapGroup("/b/{tenant:guid}/imports").RequireAuthorization();

        pages.MapGet("", async (Guid tenant, HttpContext http, OpeningImports imports, CancellationToken cancel) =>
        {
            var visit = await imports.ListAsync(http.User.Caller(), tenant, cancel);
            return Reply.Show(http, visit, view => Reply.Page<ImportsPage>(new { visit.Shell, View = view }));
        });
        pages.MapGet("/new", (Guid tenant, HttpContext http, OpeningImports imports, CancellationToken cancel) => UploadPageAsync(tenant, http, imports, null, cancel));
        changes.MapPost("/new", async (Guid tenant, IFormFile? file, [FromForm] string? countedOn, HttpContext http, OpeningImports imports, CancellationToken cancel) =>
        {
            if (file is null) return await UploadPageAsync(tenant, http, imports, Error.Invalid("file_empty", "File"), cancel);
            // One byte over the limit is enough to know the file is too large. The server accepts up to 30 MB, because
            // cutting an upload off earlier shows the person a browser error instead of the reason.
            var bytes = new byte[Math.Min(file.Length, SheetReader.MostBytes + 1)];
            await using (var stream = file.OpenReadStream()) await stream.ReadExactlyAsync(bytes, cancel);
            var visit = await imports.UploadAsync(http.User.Caller(), tenant, bytes, file.FileName, DateOnly.TryParseExact(countedOn, "yyyy-MM-dd", out var day) ? day : null, cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await UploadPageAsync(tenant, http, imports, visit.Result.Error, cancel, countedOn)
                : Reply.Show(http, visit, done => Results.LocalRedirect($"/b/{tenant}/imports/{done.JobId}{(done.SeenBefore ? "?done=seen_before" : "")}"));
        }).RequireRateLimiting(ReportPages.HeavyLimit);

        pages.MapGet("/{job:guid}", (Guid tenant, Guid job, string? done, HttpContext http, OpeningImports imports, CancellationToken cancel) => JobAsync(tenant, job, http, imports, cancel, done));
        pages.MapGet("/{job:guid}/columns", (Guid tenant, Guid job, HttpContext http, OpeningImports imports, CancellationToken cancel) => JobAsync(tenant, job, http, imports, cancel, columns: true));
        changes.MapPost("/{job:guid}/columns", async (Guid tenant, Guid job, IFormCollection form, HttpContext http, OpeningImports imports, CancellationToken cancel) =>
        {
            var chosen = Columns.All.Select(c => (Column: c, Text: form[$"col_{c}"].ToString())).Where(c => int.TryParse(c.Text, out _)).ToDictionary(c => c.Column, c => int.Parse(c.Text));
            var mapping = new ImportMapping(chosen, form["Locale"].ToString(), Guid.TryParse(form["SiteForAll"], out var site) && !chosen.ContainsKey(Columns.Site) ? site : null, form["AllInBase"] == "on");
            var visit = await imports.MapAsync(http.User.Caller(), tenant, job, mapping, cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await JobAsync(tenant, job, http, imports, cancel, error: visit.Result.Error, columns: true, typed: mapping)
                : Reply.Show(http, visit, _ => Results.LocalRedirect($"/b/{tenant}/imports/{job}"));
        });

        void Change<T>(string route, string done, Func<Step, Task<Visit<T>>> change) =>
            changes.MapPost("/{job:guid}/" + route, async (Guid tenant, Guid job, IFormCollection form, HttpContext http, OpeningImports imports, CancellationToken cancel) =>
            {
                var row = int.TryParse(http.Request.RouteValues["row"]?.ToString(), out var number) ? number : 0;
                var visit = await change(new(imports, http.User.Caller(), tenant, job, row, form, cancel));
                return Reply.CanCorrect(visit.Result.Error) ? await JobAsync(tenant, job, http, imports, cancel, error: visit.Result.Error, row: row)
                    : Reply.Show(http, visit, _ => Results.LocalRedirect($"/b/{tenant}/imports/{job}?done={done}"));
            });

        Change("rows/{row:int}", "row_decided", DecideAsync);
        Change("sites", "site_named", s => s.Imports.NameSiteAsync(s.Caller, s.Tenant, s.Job, s["Text"], Guid.TryParse(s["Site"], out var site) ? site : null, s.Cancel));
        Change("items", "items_created", s => s.Imports.AddMissingItemsAsync(s.Caller, s.Tenant, s.Job, s.Cancel));
        Change("skip-counted", "counted_skipped", s => s.Imports.SkipCountedAsync(s.Caller, s.Tenant, s.Job, Lang.L("Opening already saved from another file", "Stok awal sudah tersimpan dari berkas lain"), s.Cancel));
        Change("save", "count_saved", s => s.Imports.SaveAsync(s.Caller, s.Tenant, s.Job, int.TryParse(s["Version"], out var version) ? version : 0, s.Cancel));
        Change("post", "count_posted", s => s.Imports.PostAsync(s.Caller, s.Tenant, s.Job, Guid.TryParse(s["CommandKey"], out var key) ? key : Guid.Empty, s.Cancel));
        Change("reopen", "count_reopened", s => s.Imports.ReopenAsync(s.Caller, s.Tenant, s.Job, s["Reason"], s.Cancel));
        Change("take-over", "taken_over", s => s.Imports.TakeOverAsync(s.Caller, s.Tenant, s.Job, s["Reason"], s.Cancel));
        changes.MapPost("/{job:guid}/discard", async (Guid tenant, Guid job, HttpContext http, OpeningImports imports, CancellationToken cancel) =>
        {
            var visit = await imports.DiscardAsync(http.User.Caller(), tenant, job, cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await JobAsync(tenant, job, http, imports, cancel, error: visit.Result.Error)
                : Reply.Show(http, visit, _ => Results.LocalRedirect($"/b/{tenant}/imports"));
        });

        pages.MapGet("/{job:guid}/problems.csv", async (Guid tenant, Guid job, HttpContext http, OpeningImports imports, CancellationToken cancel) =>
        {
            var visit = await imports.GetAsync(http.User.Caller(), tenant, job, cancel);
            return Reply.Show(http, visit, view =>
            {
                var csv = new StringBuilder("\uFEFF").AppendLine(Line([Lang.L("Row", "Baris"), .. view.Headers, Lang.L("What to fix", "Yang perlu diperbaiki")]));
                foreach (var blocked in view.Review?.Blocked ?? []) csv.AppendLine(Line([$"{blocked.Row.RowNo}", .. blocked.Row.Cells, Lang.RowProblem(blocked)]));
                return Results.File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", $"import-{view.Job.Number}-problems.csv");
            });
        });
    }

    private sealed record Step(OpeningImports Imports, Caller Caller, Guid Tenant, Guid Job, int Row, IFormCollection Form, CancellationToken Cancel)
    {
        public string? this[string name] => Form[name];
    }

    private static async Task<Visit<bool>> DecideAsync(Step step)
    {
        if (!Enum.TryParse<RowDecision>(step["Decision"], true, out var decision)) decision = RowDecision.Fix;
        decimal? quantity = null;
        if (decision == RowDecision.Fix && !string.IsNullOrWhiteSpace(step["Quantity"]))
        {
            var visit = await step.Imports.GetAsync(step.Caller, step.Tenant, step.Job, step.Cancel);
            if (!visit.Result.Ok) return new(visit.Shell, visit.Result.Error!);
            // A correction is typed on this page, so it uses the format of the business and not of the file.
            quantity = Numbers.Parse(step["Quantity"], visit.Shell!.Locale);
            if (quantity is null) return new(visit.Shell, Error.Invalid("number_format", "Quantity") with { Names = [visit.Shell.Locale] });
        }
        return await step.Imports.DecideAsync(step.Caller, step.Tenant, step.Job, step.Row, new(decision,
            Guid.TryParse(step["Pack"], out var pack) ? pack : null, Guid.TryParse(step["Site"], out var site) ? site : null, quantity, step["Note"]), step.Cancel);
    }

    private static async Task<IResult> UploadPageAsync(Guid tenant, HttpContext http, OpeningImports imports, Error? error, CancellationToken cancel, string? countedOn = null)
    {
        var visit = await imports.ListAsync(http.User.Caller(), tenant, cancel);
        return Reply.Show(http, visit, _ => Reply.Page<ImportUploadPage>(new { visit.Shell, Error = error, CountedOn = countedOn }, error is null ? 200 : Reply.StatusOf(error)));
    }

    private static async Task<IResult> JobAsync(Guid tenant, Guid job, HttpContext http, OpeningImports imports, CancellationToken cancel, string? done = null, Error? error = null, bool columns = false, ImportMapping? typed = null, int row = 0)
    {
        var visit = await imports.GetAsync(http.User.Caller(), tenant, job, cancel);
        var status = error is null ? 200 : Reply.StatusOf(error);
        return Reply.Show(http, visit, view => view.Job.State == ImportState.Mapping || columns && view.Job.State == ImportState.Review
            ? Reply.Page<ImportColumnsPage>(new { visit.Shell, View = view, Mapping = typed ?? view.Suggested, Error = error }, status)
            : Reply.Page<ImportPage>(new { visit.Shell, View = view, Done = done, Error = error, ErrorRow = row }, status));
    }

    /// <summary>A cell that starts like a formula gets an apostrophe, so opening this file never runs what a client's file contained.</summary>
    private static string Line(IEnumerable<string> cells) => string.Join(',', cells.Select(c =>
        $"\"{(c.Length > 0 && "=+-@\t".Contains(c[0]) ? "'" : "")}{c.Replace("\"", "\"\"")}\""));
}

using AdaStok.Core;
using AdaStok.Core.Catalog;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Tenancy;
using AdaStok.Web.Pages;

namespace AdaStok.Web.Endpoints;

/// <summary>Extra fields a business defines for its items.</summary>
internal static class FieldPages
{
    public static void MapFields(this WebApplication app)
    {
        var pages = app.MapGroup("/b/{tenant:guid}/fields").RequireAuthorization();
        var changes = app.MapPosts().MapGroup("/b/{tenant:guid}/fields").RequireAuthorization();

        pages.MapGet("", (Guid tenant, string? done, HttpContext http, Fields fields, CancellationToken cancel) => ListAsync(tenant, http, fields, cancel, done: done));
        changes.MapPost("", async (Guid tenant, IFormCollection form, HttpContext http, Fields fields, CancellationToken cancel) =>
        {
            Guid? field = form["Id"].ToString().Length == 0 ? null : form.Id("Id");
            var typed = new FieldForm(form["NameId"], form["NameEn"], Enum.TryParse<FieldType>(form["Type"], out var type) && Enum.IsDefined(type) ? type : FieldType.Text, form["Required"] == "on", form["Choices"]);
            var saved = await fields.SaveAsync(http.User.Caller(), tenant, field, typed, cancel);
            return Reply.CanCorrect(saved.Result.Error) ? await ListAsync(tenant, http, fields, cancel, error: saved.Result.Error, at: field, typed: typed)
                : Reply.Show(http, saved, _ => Results.LocalRedirect($"/b/{tenant}/fields?done=field_saved"));
        });
        changes.MapPost("/{field:guid}/{change:regex(^(hide|show)$)}", async (Guid tenant, Guid field, string change, HttpContext http, Fields fields, CancellationToken cancel) =>
        {
            var changed = await fields.SetActiveAsync(http.User.Caller(), tenant, field, change == "show", cancel);
            return Reply.CanCorrect(changed.Result.Error) ? await ListAsync(tenant, http, fields, cancel, error: changed.Result.Error)
                : Reply.Show(http, changed, _ => Results.LocalRedirect($"/b/{tenant}/fields?done=field_{change}"));
        });

        pages.MapGet("/{field:guid}/fill", (Guid tenant, Guid field, string? done, HttpContext http, Fields fields, CancellationToken cancel) => FillAsync(tenant, field, http, fields, cancel, done: done));
        changes.MapPost("/{field:guid}/fill", async (Guid tenant, Guid field, IFormCollection form, HttpContext http, Fields fields, CancellationToken cancel) =>
        {
            var typed = form.Where(f => f.Key.StartsWith("v-") && Guid.TryParse(f.Key[2..], out _)).ToDictionary(f => Guid.Parse(f.Key[2..]), f => f.Value.ToString());
            var saved = await fields.FillAsync(http.User.Caller(), tenant, field, typed, cancel);
            return Reply.CanCorrect(saved.Result.Error) ? await FillAsync(tenant, field, http, fields, cancel, error: saved.Result.Error, typed: typed)
                : Reply.Show(http, saved, _ => Results.LocalRedirect($"/b/{tenant}/fields/{field}/fill?done=extras_saved"));
        });
    }

    /// <summary>What was typed into the extra fields of an item form, by field key.</summary>
    public static Dictionary<string, string> Extras(this IReadOnlyDictionary<string, string> typed) =>
        typed.Where(t => t.Key.StartsWith(ExtraFields.Prefix)).ToDictionary(t => t.Key[ExtraFields.Prefix.Length..], t => t.Value);

    private static async Task<IResult> ListAsync(Guid tenant, HttpContext http, Fields fields, CancellationToken cancel, string? done = null, Error? error = null, Guid? at = null, FieldForm? typed = null)
    {
        var visit = await fields.ListAsync(http.User.Caller(), tenant, cancel);
        return Reply.Show(http, visit, view => Reply.Page<FieldsPage>(new { visit.Shell, View = view, Done = done, Error = error, At = at, Typed = typed }, error is null ? 200 : Reply.StatusOf(error)));
    }

    private static async Task<IResult> FillAsync(Guid tenant, Guid field, HttpContext http, Fields fields, CancellationToken cancel, string? done = null, Error? error = null, Dictionary<Guid, string>? typed = null)
    {
        var visit = await fields.ToFillAsync(http.User.Caller(), tenant, field, cancel);
        return Reply.Show(http, visit, view => Reply.Page<FillPage>(new { visit.Shell, View = view, Done = done, Error = error, Typed = typed ?? [] }, error is null ? 200 : Reply.StatusOf(error)));
    }
}

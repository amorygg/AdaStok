using AdaStok.Core;
using AdaStok.Core.Catalog;
using AdaStok.Infrastructure.Catalog;
using AdaStok.Infrastructure.Tenancy;
using AdaStok.Web.Pages;

namespace AdaStok.Web.Endpoints;

public sealed record ItemDraft(string Form, Guid? Pack, IReadOnlyDictionary<string, string> Values);

/// <summary>Items, packs and codes.</summary>
internal static class Catalog
{
    public static void MapCatalog(this WebApplication app)
    {
        var pages = app.MapGroup("/b/{tenant:guid}").RequireAuthorization();
        var changes = app.MapPosts().MapGroup("/b/{tenant:guid}/catalog").RequireAuthorization();

        pages.MapGet("/more", async (Guid tenant, HttpContext http, Workspaces workspaces, CancellationToken cancel) =>
        {
            var visit = await workspaces.TodayAsync(http.User.Caller(), tenant, null, cancel);
            return Reply.Show(http, visit, _ => Reply.Page<MorePage>(new { visit.Shell }));
        });
        pages.MapGet("/catalog", async (Guid tenant, string? find, string? after, HttpContext http, Items items, CancellationToken cancel) =>
        {
            var visit = await items.FindAsync(http.User.Caller(), tenant, find, after, cancel);
            return Reply.Show(http, visit, view => view.Exact is [var only]
                ? Results.LocalRedirect($"/b/{tenant}/catalog/{only.Item.Id}?scan={Uri.EscapeDataString(view.Text!)}&pack={only.Pack.Id}")
                : Reply.Page<CatalogPage>(new { visit.Shell, View = view }));
        });
        pages.MapGet("/catalog/new", async (Guid tenant, string? code, HttpContext http, Items items, CancellationToken cancel) =>
            // An unknown scan was read from a pack, so it belongs in the barcode field.
            await NewItemAsync(tenant, http, items, new() { ["PackCode"] = code ?? "" }, null, cancel));
        changes.MapPost("/new", async (Guid tenant, IFormCollection form, HttpContext http, Items items, CancellationToken cancel) =>
        {
            var typed = Values(form);
            var shell = (await items.ToAddAsync(http.User.Caller(), tenant, cancel)).Shell;
            var factor = Read(typed, "PackFactor", shell);
            if (factor.Error is not null) return await NewItemAsync(tenant, http, items, typed, factor.Error, cancel);
            var added = await items.AddAsync(http.User.Caller(), tenant, new(typed.GetValueOrDefault("Name"), typed.GetValueOrDefault("Category"), typed.GetValueOrDefault("Code"),
                typed.GetValueOrDefault("BaseUnit"), int.TryParse(typed.GetValueOrDefault("Scale"), out var scale) ? scale : 0,
                Axes.All.ToDictionary(a => a, a => typed.GetValueOrDefault(a) ?? ""), typed.GetValueOrDefault("PackLabel"), factor.Value, typed.GetValueOrDefault("PackCode"), typed.Extras()), cancel);
            return Reply.CanCorrect(added.Result.Error) ? await NewItemAsync(tenant, http, items, typed, added.Result.Error, cancel)
                : Reply.Show(http, added, id => Results.LocalRedirect($"/b/{tenant}/catalog/{id}?done=item_added"));
        });
        pages.MapGet("/catalog/{item:guid}", async (Guid tenant, Guid item, string? scan, Guid? pack, string? done, HttpContext http, Items items, CancellationToken cancel) =>
            await ItemAsync(tenant, item, http, items, cancel, scan, pack, done));

        pages.MapGet("/catalog/{item:guid}/packs/{pack:guid}/labels", async (Guid tenant, Guid item, Guid pack, string? copies, string? size, HttpContext http, Items items, CancellationToken cancel) =>
        {
            var visit = await items.LabelAsync(http.User.Caller(), tenant, item, pack, cancel);
            var count = int.TryParse(copies, out var typed) ? Math.Clamp(typed, 1, LabelsPage.MostCopies) : 1;
            return Reply.Show(http, visit, view => Reply.Page<LabelsPage>(new { visit.Shell, View = view, Copies = count, Size = LabelsPage.Sizes.Contains(size) ? size : LabelsPage.Sizes[0] }));
        });

        void Edit<T>(string route, string done, Func<Edit, Task<Visit<T>>> change) =>
            changes.MapPost("/{item:guid}/" + route, async (Guid tenant, Guid item, IFormCollection form, HttpContext http, Items items, CancellationToken cancel) =>
            {
                Guid? part = Guid.TryParse(http.Request.RouteValues["pack"]?.ToString() ?? http.Request.RouteValues["code"]?.ToString(), out var id) ? id : null;
                var typed = Values(form);
                var visit = await change(new(items, http.User.Caller(), tenant, item, part ?? Guid.Empty, typed, cancel));
                var name = route.Split('/')[^1];
                return Reply.CanCorrect(visit.Result.Error)
                    ? await ItemAsync(tenant, item, http, items, cancel, error: visit.Result.Error, draft: new(name, http.Request.RouteValues.ContainsKey("pack") ? part : null, typed))
                    : Reply.Show(http, visit, _ => Results.LocalRedirect($"/b/{tenant}/catalog/{item}?done={done}"));
            });

        Edit("details", "details_saved", e => e.Items.RenameAsync(e.Caller, e.Tenant, e.Sku, e["Name"], e["Category"], e["Code"], e.Cancel));
        Edit("extras", "extras_saved", e => e.Items.DescribeAsync(e.Caller, e.Tenant, e.Sku, e.Typed.Extras(), e.Cancel));
        Edit("archive", "archived", e => e.Items.SetActiveAsync(e.Caller, e.Tenant, e.Sku, false, e.Cancel));
        Edit("restore", "item_restored", e => e.Items.SetActiveAsync(e.Caller, e.Tenant, e.Sku, true, e.Cancel));
        Edit("variants", "variants_added", e => e.Items.AddVariantsAsync(e.Caller, e.Tenant, e.Sku, e["Code"], Axes.All.ToDictionary(a => a, a => e[a] ?? ""), e.Cancel));
        Edit("packs", "pack_added", e => e.WithNumberAsync("PackFactor", size => e.Items.AddPackAsync(e.Caller, e.Tenant, e.Sku, e["PackLabel"], size, int.TryParse(e["EntryScale"], out var scale) ? scale : 0, e["PackCode"], e.Cancel)));
        Edit("packs/{pack:guid}/resize", "resized", e => e.WithNumberAsync("Factor", size => e.Items.ResizeAsync(e.Caller, e.Tenant, e.Sku, e.Part, size, e["SameCodes"] == "on", e.Cancel)));
        Edit("packs/{pack:guid}/retire", "retired", e => e.Items.RetirePackAsync(e.Caller, e.Tenant, e.Sku, e.Part, e.Cancel));
        Edit("packs/{pack:guid}/codes", "code_added", e => e.Items.AddCodeAsync(e.Caller, e.Tenant, e.Sku, e.Part, e["Code"], e["Shared"] == "on", e.Cancel));
        Edit("packs/{pack:guid}/label", "code_issued", e => e.Items.IssueCodeAsync(e.Caller, e.Tenant, e.Sku, e.Part, e.Cancel));
        Edit("codes/{code:guid}/end", "code_ended", e => e.Items.EndCodeAsync(e.Caller, e.Tenant, e.Sku, e.Part, e.Cancel));
    }

    private sealed record Edit(Items Items, Caller Caller, Guid Tenant, Guid Sku, Guid Part, IReadOnlyDictionary<string, string> Typed, CancellationToken Cancel)
    {
        public string? this[string name] => Typed.GetValueOrDefault(name);

        /// <summary>Numbers are read in the format of the business, which is known only after the membership check.</summary>
        public async Task<Visit<Guid>> WithNumberAsync(string field, Func<decimal, Task<Visit<Guid>>> change)
        {
            var visit = await Items.ToAddAsync(Caller, Tenant, Cancel);
            if (!visit.Result.Ok) return new(visit.Shell, visit.Result.Error!);
            return Read(Typed, field, visit.Shell) switch
            {
                { Error: { } error } => new(visit.Shell, error),
                { Value: { } value } => await change(value),
                _ => new(visit.Shell, Error.Invalid("factor_range", field)),
            };
        }
    }

    private static (decimal? Value, Error? Error) Read(IReadOnlyDictionary<string, string> typed, string field, Shell? shell)
    {
        var text = typed.GetValueOrDefault(field);
        if (string.IsNullOrWhiteSpace(text)) return (null, null);
        return Numbers.Parse(text, shell?.Locale ?? "id-ID") is { } value ? (value, null) : (null, Error.Invalid("number_format", field) with { Names = [shell?.Locale ?? "id-ID"] });
    }

    private static Dictionary<string, string> Values(IFormCollection form) => form.Where(f => !f.Key.StartsWith("__")).ToDictionary(f => f.Key, f => f.Value.ToString());

    private static async Task<IResult> NewItemAsync(Guid tenant, HttpContext http, Items items, Dictionary<string, string> typed, Error? error, CancellationToken cancel)
    {
        var visit = await items.ToAddAsync(http.User.Caller(), tenant, cancel);
        return Reply.Show(http, visit, view => Reply.Page<NewItemPage>(new { visit.Shell, view.Fields, Typed = typed, Error = error }, error is null ? 200 : Reply.StatusOf(error)));
    }

    private static async Task<IResult> ItemAsync(Guid tenant, Guid item, HttpContext http, Items items, CancellationToken cancel, string? scan = null, Guid? pack = null, string? done = null, Error? error = null, ItemDraft? draft = null)
    {
        var visit = await items.GetAsync(http.User.Caller(), tenant, item, cancel);
        return Reply.Show(http, visit, view => Reply.Page<ItemPage>(new { visit.Shell, View = view, Scan = scan, Pack = pack, Done = done, Error = error, Draft = draft }, error is null ? 200 : Reply.StatusOf(error)));
    }
}

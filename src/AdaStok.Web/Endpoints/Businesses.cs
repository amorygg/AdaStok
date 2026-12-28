using System.Security.Claims;
using AdaStok.Core;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Identity;
using AdaStok.Infrastructure.Mail;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using AdaStok.Web.Pages;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using static AdaStok.Web.Lang;

namespace AdaStok.Web.Endpoints;

/// <summary>Business pages. The business ID is in every address, so each open tab stays with its own business.</summary>
internal static class Businesses
{
    public static void MapBusinesses(this WebApplication app)
    {
        var pages = app.MapGroup("").RequireAuthorization();
        var posts = app.MapPosts().RequireAuthorization();

        pages.MapGet("/businesses", async (ClaimsPrincipal user, TenantGate gate, CancellationToken cancel) =>
            Reply.Page<BusinessesPage>(new { Items = await gate.WorkspacesAsync(user.Caller().UserId, cancel) }));
        pages.MapGet("/businesses/new", () => Reply.Page<NewBusinessPage>(new { Form = new NewBusiness(Guid.NewGuid(), "", "", "IDR", "Asia/Jakarta", "id-ID", "", "") }));
        posts.MapPost("/businesses/new", async (ClaimsPrincipal user, UserManager<AppUser> users, Workspaces workspaces, CancellationToken cancel,
            [FromForm] Guid formKey, [FromForm] string? name, [FromForm] string? template, [FromForm] string? currency, [FromForm] string? timeZone,
            [FromForm] string? locale, [FromForm] string? siteCode, [FromForm] string? siteName) =>
        {
            if (await users.GetUserAsync(user) is not { } account) return Results.LocalRedirect("/sign-in");
            var form = new NewBusiness(formKey, name ?? "", template ?? "", currency ?? "", timeZone ?? "", locale ?? "", siteCode ?? "", siteName ?? "");
            var created = await workspaces.CreateAsync(account.Id, account.DisplayName, account.Email!, form, cancel);
            return created.Ok ? Results.LocalRedirect($"/b/{created.Value}/today") : Reply.Page<NewBusinessPage>(new { Form = form, created.Error }, Reply.StatusOf(created.Error!));
        });

        // Opening an invitation needs no account. Joining does.
        app.MapGet("/invite/{token}", async (string token, HttpContext http, People people, UserManager<AppUser> users, CancellationToken cancel) =>
            await InvitationAsync(token, http, people, users, null, cancel));
        posts.MapPost("/invite/{token}", async (string token, HttpContext http, People people, UserManager<AppUser> users, CancellationToken cancel) =>
        {
            if (await users.GetUserAsync(http.User) is not { EmailConfirmed: true } user) return Results.LocalRedirect("/sign-in");
            var joined = await people.AcceptAsync(token, user.Id, user.DisplayName, user.Email!, cancel);
            return joined.Ok ? Results.LocalRedirect($"/b/{joined.Value}/today") : await InvitationAsync(token, http, people, users, joined.Error, cancel);
        });

        var business = pages.MapGroup("/b/{tenant:guid}");
        var changes = posts.MapGroup("/b/{tenant:guid}");

        business.MapGet("", (Guid tenant) => Results.LocalRedirect($"/b/{tenant}/today"));
        business.MapGet("/today", async (Guid tenant, Guid? site, HttpContext http, Workspaces workspaces, CancellationToken cancel) =>
        {
            var visit = await workspaces.TodayAsync(http.User.Caller(), tenant, site, cancel);
            return Reply.Show(http, visit, today => Reply.Page<TodayPage>(new { visit.Shell, View = today }));
        });

        business.MapGet("/sites", async (Guid tenant, string? done, HttpContext http, Sites sites, CancellationToken cancel) =>
            await SitesAsync(tenant, http, sites, cancel, done: done));
        changes.MapPost("/sites", async (Guid tenant, [FromForm] string? code, [FromForm] string? name, HttpContext http, Sites sites, CancellationToken cancel) =>
        {
            var added = await sites.AddAsync(http.User.Caller(), tenant, code, name, cancel);
            return Reply.CanCorrect(added.Result.Error) ? await SitesAsync(tenant, http, sites, cancel, added.Result.Error, code, name)
                : Reply.Show(http, added, _ => Results.LocalRedirect($"/b/{tenant}/sites?done=added"));
        });
        changes.MapPost("/sites/{site:guid}/places", async (Guid tenant, Guid site, IFormCollection form, HttpContext http, Sites sites, Places places, CancellationToken cancel) =>
        {
            var added = await places.AddAsync(http.User.Caller(), tenant, site, form["PlaceCode"], form["PlaceName"], cancel);
            return Reply.CanCorrect(added.Result.Error) ? await SitesAsync(tenant, http, sites, cancel, added.Result.Error, form["PlaceCode"], form["PlaceName"], at: site)
                : Reply.Show(http, added, _ => Results.LocalRedirect($"/b/{tenant}/sites?done=place_added"));
        });
        changes.MapPost("/places/{place:guid}/{change:regex(^(close|reopen)$)}", async (Guid tenant, Guid place, string change, HttpContext http, Sites sites, Places places, CancellationToken cancel) =>
        {
            var changed = await places.SetActiveAsync(http.User.Caller(), tenant, place, change == "reopen", cancel);
            return Reply.CanCorrect(changed.Result.Error) ? await SitesAsync(tenant, http, sites, cancel, changed.Result.Error)
                : Reply.Show(http, changed, _ => Results.LocalRedirect($"/b/{tenant}/sites?done=place_{change}"));
        });
        changes.MapPost("/sites/{site:guid}/{change:regex(^(close|reopen)$)}", async (Guid tenant, Guid site, string change, HttpContext http, Sites sites, CancellationToken cancel) =>
        {
            var changed = await sites.SetActiveAsync(http.User.Caller(), tenant, site, change == "reopen", cancel);
            return Reply.CanCorrect(changed.Result.Error) ? await SitesAsync(tenant, http, sites, cancel, changed.Result.Error)
                : Reply.Show(http, changed, _ => Results.LocalRedirect($"/b/{tenant}/sites?done={change}"));
        });

        business.MapGet("/people", async (Guid tenant, string? done, HttpContext http, People people, CancellationToken cancel) =>
            await PeopleAsync(tenant, http, people, cancel, done: done));
        changes.MapPost("/people/invite", async (Guid tenant, [FromForm] string? email, [FromForm] string? role, [FromForm] string? site,
            HttpContext http, People people, IMailer mail, PublicAddress address, CancellationToken cancel) =>
        {
            var (roleId, siteId, invalid) = ReadTarget(role, site);
            var invited = invalid is null ? await people.InviteAsync(http.User.Caller(), tenant, email, roleId, siteId, cancel) : null;
            if ((invalid ?? invited!.Result.Error) is { } error && Reply.CanCorrect(error))
                return await PeopleAsync(tenant, http, people, cancel, error, email: email, role: role, site: site);
            if (!invited!.Result.Ok) return Reply.Refuse(http, invited.Shell, invited.Result.Error!);

            var link = $"{address.Of(http)}/invite/{invited.Result.Value}";
            var name = invited.Shell!.BusinessName;
            await mail.SendAsync(email!.Trim(), L($"Join {name} on AdaStok", $"Bergabung dengan {name} di AdaStok"),
                L($"{invited.Shell.MemberName} invited you to join {name} on AdaStok. Open this link within 7 days:\n{link}",
                  $"{invited.Shell.MemberName} mengundang Anda bergabung dengan {name} di AdaStok. Buka tautan ini dalam 7 hari:\n{link}"), cancel);
            return await PeopleAsync(tenant, http, people, cancel, link: link, invitedEmail: email.Trim());
        });
        changes.MapPost("/people/invitations/{invitation:guid}/withdraw", async (Guid tenant, Guid invitation, HttpContext http, People people, CancellationToken cancel) =>
            await AfterPeopleChangeAsync(tenant, http, people, await people.RevokeInvitationAsync(http.User.Caller(), tenant, invitation, cancel), "withdrawn", cancel));
        changes.MapPost("/people/{member:guid}/{change:regex(^(suspend|restore)$)}", async (Guid tenant, Guid member, string change, HttpContext http, People people, CancellationToken cancel) =>
            await AfterPeopleChangeAsync(tenant, http, people, await people.SetActiveAsync(http.User.Caller(), tenant, member, change == "restore", cancel), change, cancel));
        changes.MapPost("/people/{member:guid}/roles", async (Guid tenant, Guid member, [FromForm] string? role, [FromForm] string? site, HttpContext http, People people, CancellationToken cancel) =>
        {
            var (roleId, siteId, invalid) = ReadTarget(role, site);
            return invalid is not null ? await PeopleAsync(tenant, http, people, cancel, invalid with { Field = null })
                : await AfterPeopleChangeAsync(tenant, http, people, await people.AssignAsync(http.User.Caller(), tenant, member, roleId, siteId, cancel), "role_added", cancel);
        });
        changes.MapPost("/people/roles/{assignment:guid}/end", async (Guid tenant, Guid assignment, HttpContext http, People people, CancellationToken cancel) =>
            await AfterPeopleChangeAsync(tenant, http, people, await people.EndAssignmentAsync(http.User.Caller(), tenant, assignment, cancel), "role_ended", cancel));

        business.MapGet("/settings", async (Guid tenant, string? done, HttpContext http, SettingsService settings, CancellationToken cancel) =>
            await SettingsAsync(tenant, http, settings, cancel, done: done));
        changes.MapPost("/settings/preview", async (Guid tenant, IFormCollection form, HttpContext http, SettingsService settings, CancellationToken cancel) =>
        {
            var proposed = ReadSettings(form);
            var visit = await settings.PreviewAsync(http.User.Caller(), tenant, proposed, cancel);
            if (visit.Result is not { Ok: true, Value: { } preview }) return Reply.Refuse(http, visit.Shell, visit.Result.Error!);
            // The person edited an older revision. Show what is current instead of quietly overwriting it.
            var stale = !int.TryParse(form["BaseRevision"], out var from) || from != preview.BaseRevision ? Error.Conflict("settings_changed") : null;
            if (stale is not null) return await SettingsAsync(tenant, http, settings, cancel, stale);
            if (preview.Problem is not null) return await SettingsAsync(tenant, http, settings, cancel, preview.Problem, preview.Proposed);
            return preview.Changes.Count == 0 ? Results.LocalRedirect($"/b/{tenant}/settings?done=unchanged")
                : Reply.Page<SettingsPreviewPage>(new { visit.Shell, Preview = preview });
        });
        business.MapGet("/settings/restore/{revision:int}", async (Guid tenant, int revision, HttpContext http, SettingsService settings, CancellationToken cancel) =>
        {
            var visit = await settings.PreviewRestoreAsync(http.User.Caller(), tenant, revision, cancel);
            return Reply.Show(http, visit, preview => preview.Changes.Count == 0 ? Results.LocalRedirect($"/b/{tenant}/settings?done=unchanged")
                : Reply.Page<SettingsPreviewPage>(new { visit.Shell, Preview = preview, RestoredFrom = (int?)revision, Error = preview.Problem }));
        });
        changes.MapPost("/settings/publish", async (Guid tenant, IFormCollection form, HttpContext http, SettingsService settings, CancellationToken cancel) =>
        {
            var proposed = ReadSettings(form);
            var published = await settings.PublishAsync(http.User.Caller(), tenant, int.TryParse(form["BaseRevision"], out var from) ? from : 0, proposed,
                int.TryParse(form["RestoredFrom"], out var restored) ? restored : null, cancel);
            return Reply.CanCorrect(published.Result.Error) ? await SettingsAsync(tenant, http, settings, cancel, published.Result.Error)
                : Reply.Show(http, published, _ => Results.LocalRedirect($"/b/{tenant}/settings?done=published"));
        });

        business.MapGet("/guide", async (Guid tenant, HttpContext http, TenantGate gate, CancellationToken cancel) =>
        {
            var visit = await gate.RunAsync<bool>(http.User.Caller(), tenant, Needs.Membership, _ => Task.FromResult<Outcome<bool>>(true), cancel);
            return Reply.Show(http, visit, _ => Reply.Page<GuidePage>(new { visit.Shell }));
        });
        business.MapGet("/history", async (Guid tenant, long? before, HttpContext http, History history, CancellationToken cancel) =>
        {
            var visit = await history.ListAsync(http.User.Caller(), tenant, before, cancel);
            return Reply.Show(http, visit, view => Reply.Page<HistoryPage>(new { visit.Shell, View = view, Older = before is not null }));
        });
    }

    private static async Task<IResult> InvitationAsync(string token, HttpContext http, People people, UserManager<AppUser> users, Error? error, CancellationToken cancel)
    {
        var offer = await people.OpenAsync(token, cancel);
        var user = await users.GetUserAsync(http.User);
        error ??= offer.Error;
        return Reply.Page<InvitePage>(new { Token = token, Offer = offer.Ok ? offer.Value : null, SignedInAs = user?.Email, Error = error },
            error is null ? 200 : error.Kind == ErrorKind.NotFound ? 404 : 403);
    }

    private static async Task<IResult> SitesAsync(Guid tenant, HttpContext http, Sites sites, CancellationToken cancel, Error? error = null, string? code = null, string? name = null, string? done = null, Guid? at = null)
    {
        var visit = await sites.ListAsync(http.User.Caller(), tenant, cancel);
        return Reply.Show(http, visit, view => Reply.Page<SitesPage>(new { visit.Shell, View = view, Error = error, Code = code, Name = name, At = at, Done = done }, error is null ? 200 : Reply.StatusOf(error)));
    }

    private static async Task<IResult> PeopleAsync(Guid tenant, HttpContext http, People people, CancellationToken cancel, Error? error = null,
        string? email = null, string? role = null, string? site = null, string? link = null, string? invitedEmail = null, string? done = null)
    {
        var visit = await people.ListAsync(http.User.Caller(), tenant, cancel);
        return Reply.Show(http, visit, view => Reply.Page<PeoplePage>(new
        {
            visit.Shell, View = view, Error = error, Email = email, Role = role, Site = site, Link = link, InvitedEmail = invitedEmail, Done = done,
        }, error is null ? 200 : Reply.StatusOf(error)));
    }

    private static async Task<IResult> AfterPeopleChangeAsync(Guid tenant, HttpContext http, People people, Visit<bool> changed, string done, CancellationToken cancel) =>
        Reply.CanCorrect(changed.Result.Error) ? await PeopleAsync(tenant, http, people, cancel, changed.Result.Error! with { Field = null })
            : Reply.Show(http, changed, _ => Results.LocalRedirect($"/b/{tenant}/people?done={done}"));

    private static async Task<IResult> SettingsAsync(Guid tenant, HttpContext http, SettingsService settings, CancellationToken cancel, Error? error = null, BusinessSettings? draft = null, string? done = null)
    {
        var visit = await settings.GetAsync(http.User.Caller(), tenant, cancel);
        return Reply.Show(http, visit, view => Reply.Page<SettingsPage>(new { visit.Shell, View = view, Draft = draft ?? view.Current, Error = error, Done = done }, error is null ? 200 : Reply.StatusOf(error)));
    }

    /// <summary>A missing site is an error. The whole business is chosen explicitly, never by leaving a field empty.</summary>
    private static (Guid Role, Guid? Site, Error? Error) ReadTarget(string? role, string? site)
    {
        if (!Guid.TryParse(role, out var roleId)) return (default, null, Error.Invalid("role_required", "Role"));
        if (site == "all") return (roleId, null, null);
        return Guid.TryParse(site, out var siteId) ? (roleId, siteId, null) : (default, null, Error.Invalid("site_required", "Site"));
    }

    private static BusinessSettings ReadSettings(IFormCollection form) =>
        new("", 0, form["Currency"].ToString(), form["TimeZone"].ToString(), form["Locale"].ToString(),
            [.. form["Module"].OfType<string>()], form["SeparateReviewer"] == "on");
}

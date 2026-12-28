using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace AdaStok.Tests;

public sealed class SignInTests(TestDatabase db)
{
    private readonly TestApp app = db.App;

    [Fact]
    public async Task An_owner_must_turn_on_two_step_sign_in_before_seeing_the_business()
    {
        var ani = await app.SignedUpAsync("Ani");
        Assert.Equal("Choose a business", ani.Heading);
        await ani.GoAsync("/businesses/new");
        await ani.SubmitAsync("/businesses/new", ("Name", "Toko \"Ani\" <b>1</b>"), ("template", "retail"), ("SiteName", "Main shop"), ("SiteCode", "jkt"));
        Assert.Equal("Two-step sign-in", ani.Heading);
        Assert.DoesNotContain("Toko", ani.Text);

        await ani.SubmitAsync("/account/two-step", ("Code", "000000"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, ani.Status);
        Assert.Contains("That code is not correct", ani.Text);

        await ani.TurnOnTwoStepAsync();
        await ani.ClickAsync("I saved the codes. Continue");
        Assert.Equal("Today", ani.Heading);
        Assert.Equal("Toko \"Ani\" <b>1</b>", ani.Page.QuerySelector(".station strong")!.TextContent);
        Assert.Contains("JKT · Main shop", ani.Text);
        // A single shop can be run by its owner alone, so nothing here is left as unfinished work.
        Assert.Contains("Add what you sell", ani.Page.QuerySelector(".tray")!.TextContent);
        Assert.Equal(["To do", "To do", "Optional", "Optional"], ani.Page.QuerySelectorAll(".tasks .state").Select(s => s.TextContent));
    }

    [Fact]
    public async Task Signing_in_again_needs_the_code_and_a_recovery_code_works_once()
    {
        var (ani, business) = await app.OwnerAsync("Ani", "Toko Kode");
        await ani.GoAsync("/account/two-step");
        await ani.SubmitAsync("/account/two-step/recovery-codes", ("Password", TestApp.Password));
        var recovery = ani.Page.QuerySelector(".codes code")!.TextContent;

        async Task<Browser> AtCodeStep()
        {
            var next = app.Open();
            next.Email = ani.Email;
            await next.GoAsync(business + "/today");
            await next.SignInAsync();
            Assert.Equal("Enter your 6-digit code", next.Heading);
            return next;
        }

        var phone = await AtCodeStep();
        await phone.GoAsync(business + "/today");
        Assert.Equal("Sign in", phone.Heading);

        foreach (var (attempt, works) in new[] { (1, true), (2, false) })
        {
            var lost = await AtCodeStep();
            await lost.ClickAsync("I do not have my phone. Use a recovery code");
            await lost.SubmitAsync("/sign-in/code", ("Code", recovery));
            Assert.Equal(works ? "Today" : "Enter a recovery code", lost.Heading);
        }
    }

    [Fact]
    public async Task Setting_up_a_different_phone_needs_the_password_and_closes_the_business_until_it_is_done()
    {
        var (ani, business) = await app.OwnerAsync("Ani", "Toko Ponsel");
        var oldKey = ani.Key;
        await ani.GoAsync("/account/two-step");
        await ani.SubmitAsync("/account/two-step/replace", ("Password", "a wrong password"));
        Assert.Contains("The password is wrong.", ani.Text);
        await ani.SubmitAsync("/account/two-step/replace", ("Password", TestApp.Password));

        await ani.GoAsync(business + "/today");
        Assert.Equal("Two-step sign-in", ani.Heading);
        await ani.TurnOnTwoStepAsync();
        Assert.NotEqual(oldKey, ani.Key);
        await ani.ClickAsync("I saved the codes. Continue");
        Assert.Equal("Today", ani.Heading);
    }

    [Fact]
    public async Task Unknown_unconfirmed_and_wrong_sign_ins_read_the_same_and_five_misses_lock_the_account()
    {
        var waiting = app.Open();
        waiting.Email = $"waiting-{Guid.NewGuid():N}@example.test";
        await waiting.GoAsync("/register");
        await waiting.SubmitAsync("/register", ("Name", "Eko"), ("Email", waiting.Email), ("Password", TestApp.Password));
        Assert.Equal("Check your email", waiting.Heading);
        await waiting.SignInAsync();
        var unconfirmed = waiting.Page.QuerySelector(".problem")!.TextContent;

        var unknown = app.Open();
        unknown.Email = $"nobody-{Guid.NewGuid():N}@example.test";
        await unknown.SignInAsync();
        Assert.Equal(unconfirmed, unknown.Page.QuerySelector(".problem")!.TextContent);

        var citra = await app.SignedUpAsync("Citra");
        var thief = app.Open();
        thief.Email = citra.Email;
        for (var i = 0; i < 5; i++) await thief.SignInAsync("a wrong password");
        // The right password does not help now, and the answer still does not tell that this account exists.
        await thief.SignInAsync();
        Assert.Equal(unconfirmed, thief.Page.QuerySelector(".problem")!.TextContent);
        await thief.GoAsync("/businesses");
        Assert.StartsWith("/sign-in", thief.Path);
    }

    [Fact]
    public async Task Registering_a_known_address_tells_only_its_inbox()
    {
        var citra = await app.SignedUpAsync("Citra");
        var other = app.Open();
        await other.GoAsync("/register");
        await other.SubmitAsync("/register", ("Name", "Someone"), ("Email", citra.Email), ("Password", "another long password"));
        Assert.Equal("Check your email", other.Heading);
        Assert.Equal("You already have an AdaStok account", app.Mail.LastFor(citra.Email).Subject);
    }

    [Fact]
    public async Task A_password_reset_ends_sessions_that_are_already_open()
    {
        var citra = await app.SignedUpAsync("Citra");
        var elsewhere = app.Open();
        await elsewhere.GoAsync("/forgot-password");
        await elsewhere.SubmitAsync("/forgot-password", ("Email", citra.Email));
        var link = app.Mail.LinkFor(citra.Email);
        await elsewhere.GoAsync(link);
        await elsewhere.SubmitAsync("/reset-password", ("Password", "short"));
        Assert.Contains("at least 10 characters", elsewhere.Text);
        await elsewhere.SubmitAsync("/reset-password", ("Password", "kata sandi yang baru"));
        Assert.Equal("Sign in", elsewhere.Heading);

        await citra.GoAsync("/businesses");
        Assert.Equal("Sign in", citra.Heading);
        await citra.SignInAsync("kata sandi yang baru");
        Assert.Equal("Choose a business", citra.Heading);

        await elsewhere.GoAsync(link);
        await elsewhere.SubmitAsync("/reset-password", ("Password", "kata sandi ketiga"));
        Assert.Contains("expired or was already used", elsewhere.Text);
    }

    [Theory]
    [InlineData("//evil.example")]
    [InlineData("/\\evil.example")]
    [InlineData("https://evil.example")]
    [InlineData("javascript:alert(1)")]
    public async Task Sign_in_never_redirects_to_another_site(string target)
    {
        var citra = await app.SignedUpAsync("Citra");
        await citra.SubmitAsync("/sign-out");
        await citra.GoAsync("/sign-in?returnUrl=" + Uri.EscapeDataString(target));
        await citra.SignInAsync();
        Assert.Equal("localhost", citra.Response.RequestMessage!.RequestUri!.Host);
        Assert.Equal("Choose a business", citra.Heading);
    }
}

public sealed class WorkspaceTests(TestDatabase db)
{
    private readonly TestApp app = db.App;

    [Fact]
    public async Task Switching_business_shows_nothing_from_the_other_one()
    {
        var (ani, first) = await app.OwnerAsync("Ani", "Toko Melati");
        await ani.GoAsync("/businesses/new");
        await ani.SubmitAsync("/businesses/new", ("Name", "Gudang Kenanga"), ("template", "wholesale"), ("SiteName", "Gudang utama"), ("SiteCode", "GDG"));
        var second = ani.Path[..^"/today".Length];

        await ani.GoAsync("/businesses");
        Assert.Equal(["Gudang Kenanga", "Toko Melati"], ani.Page.QuerySelectorAll(".shelf strong").Select(e => e.TextContent));
        foreach (var page in new[] { "/today", "/stock", "/stock/check", "/issue", "/counts", "/catalog", "/catalog/new", "/more", "/people", "/sites", "/settings", "/history" })
        {
            await ani.GoAsync(first + page);
            Assert.Equal(HttpStatusCode.OK, ani.Status);
            Assert.DoesNotContain("Kenanga", ani.Page.DocumentElement.OuterHtml);
            Assert.Equal("no-store", ani.Response.Headers.CacheControl!.ToString());
            await ani.GoAsync(second + page);
            Assert.DoesNotContain("Melati", ani.Page.DocumentElement.OuterHtml);
        }
    }

    [Fact]
    public async Task Staff_join_by_invitation_see_only_their_work_and_lose_an_open_tab_when_suspended()
    {
        var (ani, business) = await app.OwnerAsync("Ani", "Toko Undangan");
        var citra = await app.SignedUpAsync("Citra");
        await ani.GoAsync(business + "/people");
        var clerk = ani.Page.QuerySelectorAll("#Role option").Single(o => o.TextContent == "Stock clerk").GetAttribute("value")!;

        await ani.SubmitAsync(business + "/people/invite", ("Email", citra.Email), ("Role", clerk));
        Assert.Contains("Choose a site, or choose all sites.", ani.Text);
        Assert.Equal(citra.Email, ani.Page.QuerySelector("#Email")!.GetAttribute("value"));

        await ani.SubmitAsync(business + "/people/invite", ("Email", citra.Email), ("Role", clerk), ("Site", "all"));
        var link = new Uri(ani.Page.QuerySelector("#link")!.GetAttribute("value")!).PathAndQuery;
        Assert.Equal(link, app.Mail.LinkFor(citra.Email));

        await citra.GoAsync(link);
        await citra.SubmitAsync(link);
        Assert.Equal(business + "/today", citra.Path);
        Assert.Equal(["Today", "Stock", "Receive", "Set aside", "Count", "Items", "More"], citra.Page.QuerySelectorAll(".tabs a").Select(a => a.TextContent));
        Assert.Contains("Counts and unfinished deliveries appear here", citra.Text);

        await citra.GoAsync(business + "/people");
        Assert.Equal(HttpStatusCode.Forbidden, citra.Status);
        Assert.Contains("These people can change your role: Ani", citra.Text);

        await citra.GoAsync(business + "/today");
        await ani.GoAsync(business + "/people");
        await ani.SubmitAsync(ani.Page.QuerySelectorAll("form").Select(f => f.GetAttribute("action")!).Single(a => a.EndsWith("/suspend") && ani.Page.QuerySelector($"form[action='{a}']")!.TextContent.Contains("Citra")));
        Assert.Contains("Person suspended", ani.Text);
        await citra.GoAsync(business + "/today");
        Assert.Equal(HttpStatusCode.NotFound, citra.Status);
        Assert.DoesNotContain("Toko Undangan", citra.Text);
    }

    [Fact]
    public async Task Every_button_on_people_and_sites_does_its_job()
    {
        var (ani, business) = await app.OwnerAsync("Ani", "Toko Tombol");
        string Action(string ending) => ani.Page.QuerySelectorAll("form").Select(f => f.GetAttribute("action")!).Last(a => a.EndsWith(ending));
        string Option(string select, string text) => ani.Page.QuerySelectorAll(select + " option").Single(o => o.TextContent == text).GetAttribute("value")!;

        await ani.GoAsync(business + "/sites");
        await ani.SubmitAsync(business + "/sites", ("Code", "bdg"), ("Name", "Bandung"));
        Assert.Contains("Site added.", ani.Text);
        await ani.SubmitAsync(Action("/close"));
        Assert.Contains("Site closed.", ani.Text);
        await ani.SubmitAsync(Action("/reopen"));
        Assert.Contains("Site reopened.", ani.Text);

        await ani.GoAsync(business + "/people");
        await ani.SubmitAsync(business + "/people/invite", ("Email", "late@example.test"), ("Role", Option("#Role", "Buyer")), ("Site", "all"));
        await ani.SubmitAsync(Action("/withdraw"));
        Assert.Contains("Invitation withdrawn.", ani.Text);
        Assert.DoesNotContain("late@example.test", ani.Text);

        var citra = await app.SignedUpAsync("Citra");
        await ani.SubmitAsync(business + "/people/invite", ("Email", citra.Email), ("Role", Option("#Role", "Stock clerk")), ("Site", "all"));
        await citra.GoAsync(app.Mail.LinkFor(citra.Email));
        await citra.SubmitAsync(citra.Path);

        // People are listed by name, so the last forms belong to Citra.
        await ani.GoAsync(business + "/people");
        await ani.SubmitAsync(Action("/roles"), ("Role", Option("#Role-1", "Buyer")), ("Site", Option("#Site-1", "BDG · Bandung")));
        Assert.Contains("Role added.", ani.Text);
        await citra.GoAsync(business + "/today");
        Assert.Contains("Manages suppliers", citra.Text);
        await ani.SubmitAsync(Action("/end"));
        Assert.Contains("Role removed.", ani.Text);
        await citra.GoAsync(business + "/today");
        Assert.DoesNotContain("Manages suppliers", citra.Text);

        await ani.SubmitAsync(Action("/suspend"));
        await citra.GoAsync(business + "/today");
        Assert.Equal(HttpStatusCode.NotFound, citra.Status);
        await ani.SubmitAsync(Action("/restore"));
        Assert.Contains("Access restored.", ani.Text);
        await citra.GoAsync(business + "/today");
        Assert.Equal("Today", citra.Heading);
    }

    [Fact]
    public async Task Locking_a_station_ends_the_session_and_hides_the_person()
    {
        var (ani, business) = await app.OwnerAsync("Anindita", "Toko Kunci");
        await ani.SubmitAsync("/lock");
        Assert.Equal("Station locked", ani.Heading);
        Assert.Contains("Toko Kunci", ani.Text);
        Assert.Contains("Main shop", ani.Text);
        Assert.DoesNotContain("Anindita", ani.Page.DocumentElement.OuterHtml);
        Assert.DoesNotContain(ani.Email, ani.Page.DocumentElement.OuterHtml);

        await ani.GoAsync(business + "/people");
        Assert.Equal("Station locked", ani.Heading);
        await ani.SubmitAsync("/station/clear");
        Assert.Equal("Sign in", ani.Heading);
        Assert.DoesNotContain("Toko Kunci", ani.Text);
    }

    [Fact]
    public async Task Settings_are_reviewed_then_published_and_a_stale_review_is_refused()
    {
        var (ani, business) = await app.OwnerAsync("Ani", "Toko Aturan");
        await ani.GoAsync(business + "/settings");
        await ani.SubmitAsync(business + "/settings/preview", ("TimeZone", "Asia/Makassar"));
        Assert.Equal("Review changes", ani.Heading);
        Assert.Contains("Jakarta (WIB)", ani.Text);
        var review = ani.Page.QuerySelector($"form[action='{business}/settings/publish']")!.QuerySelectorAll("input")
            .Select(i => new KeyValuePair<string, string>(i.GetAttribute("name")!, i.GetAttribute("value") ?? "")).ToList();
        await ani.SubmitAsync(business + "/settings/publish");
        Assert.Contains("Settings published.", ani.Text);
        Assert.Contains("Revision 2", ani.Text);
        Assert.Contains("WITA", ani.Text);

        await ani.PostAsync(business + "/settings/publish", review);
        Assert.Equal(HttpStatusCode.Conflict, ani.Status);
        Assert.Contains("Someone published other settings", ani.Text);

        await ani.GoAsync(business + "/settings/restore/1");
        await ani.SubmitAsync(business + "/settings/publish");
        Assert.Contains("Restored from revision 1", ani.Text);

        await ani.GoAsync(business + "/history");
        Assert.Contains("Published settings: r3", ani.Text);
        Assert.Contains("Time zone: Makassar (WITA) to Jakarta (WIB)", ani.Text);
    }

    [Fact]
    public async Task A_refused_change_keeps_what_was_typed_and_says_how_to_fix_it()
    {
        var (ani, business) = await app.OwnerAsync("Ani", "Toko Salah");
        await ani.GoAsync(business + "/sites");
        await ani.SubmitAsync(business + "/sites", ("Code", "JKT"), ("Name", "Cabang dua"));
        Assert.Equal(HttpStatusCode.Conflict, ani.Status);
        Assert.Equal("#Code", ani.Page.QuerySelector(".problem a")!.GetAttribute("href"));
        Assert.Equal("true", ani.Page.QuerySelector("#Code")!.GetAttribute("aria-invalid"));
        Assert.Equal("Cabang dua", ani.Page.QuerySelector("#Name")!.GetAttribute("value"));

        var close = ani.Page.QuerySelectorAll("form").Select(f => f.GetAttribute("action")!).Single(a => a.EndsWith("/close"));
        await ani.SubmitAsync(close);
        Assert.Contains("This is the only open site", ani.Text);
    }

    [Fact]
    public async Task The_language_follows_the_person_across_devices()
    {
        var browser = await app.SignedUpAsync("Dewi", "id");
        Assert.Equal(("id", "Pilih usaha"), (browser.Page.DocumentElement.GetAttribute("lang"), browser.Heading));
        await browser.SubmitAsync("/preferences", ("language", "en"));
        Assert.Equal(("en", "Choose a business"), (browser.Page.DocumentElement.GetAttribute("lang"), browser.Heading));

        var phone = app.Open("id");
        phone.Email = browser.Email;
        await phone.SignInAsync();
        Assert.Equal("Choose a business", phone.Heading);
    }
}

public sealed class SurfaceTests(TestDatabase db)
{
    private readonly TestApp app = db.App;

    [Fact]
    public async Task Every_post_needs_the_form_token()
    {
        var (ani, business) = await app.OwnerAsync("Ani", "Toko Token");
        var routes = app.Services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("POST") == true)
            .Select(e => "/" + e.RoutePattern.RawText!.Trim('/')).Distinct().ToList();
        Assert.True(routes.Count >= 20, $"Found {routes.Count} post routes");

        foreach (var route in routes)
        {
            var path = Regex.Replace(Regex.Replace(route.Replace("{tenant:guid}", business[3..]), @"\{\w+:regex\(\^\(([\w-]+)\|[^)]*\)\$\)\}", "$1"),
                @"\{\w+:guid\}", Guid.NewGuid().ToString()).Replace("{row:int}", "2").Replace("{token}", "x.y");
            // The page left over from the last answer has no form for this address, so no token is sent.
            if (path.EndsWith("/imports/new")) await ani.UploadAsync(path, "a.csv", "Kode,Qty\nA,1", ("CountedOn", "2026-01-01"));
            else await ani.PostAsync(path, [new("Name", "x"), new("formKey", Guid.NewGuid().ToString()), new("tenant", business[3..])]);
            Assert.True(ani.Status == HttpStatusCode.BadRequest, $"{route} answered {(int)ani.Status}");
            Assert.Equal("This form is out of date", ani.Heading);
        }
        await ani.GoAsync(business + "/today");
        Assert.Equal("Today", ani.Heading);
    }

    [Fact]
    public async Task Every_page_behind_sign_in_asks_a_stranger_to_sign_in()
    {
        var stranger = app.Open();
        var tenant = Guid.NewGuid();
        foreach (var path in new[] { "/businesses", "/businesses/new", "/account", "/account/two-step", $"/b/{tenant}", $"/b/{tenant}/today", $"/b/{tenant}/people", $"/b/{tenant}/sites", $"/b/{tenant}/settings", $"/b/{tenant}/settings/restore/1", $"/b/{tenant}/history", $"/b/{tenant}/catalog", $"/b/{tenant}/imports", $"/b/{tenant}/stock", $"/b/{tenant}/stock/{tenant}", $"/b/{tenant}/documents/{tenant}", $"/b/{tenant}/receive", $"/b/{tenant}/issue", $"/b/{tenant}/drafts/{tenant}", $"/b/{tenant}/drafts/{tenant}/review", $"/b/{tenant}/counts", $"/b/{tenant}/counts/{tenant}", $"/b/{tenant}/counts/{tenant}/review", $"/b/{tenant}/imports/{tenant}/problems.csv" })
        {
            await stranger.GoAsync(path);
            Assert.Equal("Sign in", stranger.Heading);
        }
    }

    [Fact]
    public async Task Unknown_addresses_and_broken_links_get_a_page_with_a_way_out()
    {
        var stranger = app.Open();
        foreach (var path in new[] { "/nothing-here", "/b/not-an-id/today", "/invite/broken" })
        {
            await stranger.GoAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, stranger.Status);
            Assert.NotNull(stranger.Page.QuerySelector("main a, header a[href='/']"));
        }
        // Mail programs cut long links off.
        foreach (var path in new[] { "/confirm-email", "/confirm-email?user=0194&token=abc", $"/confirm-email?user={Guid.NewGuid()}&token=***" })
        {
            await stranger.GoAsync(path);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, stranger.Status);
        }
        await stranger.GoAsync("/reset-password?user=0194&token=abc");
        await stranger.SubmitAsync("/reset-password", ("Password", TestApp.Password));
        Assert.Contains("This link has expired or was already used.", stranger.Text);
    }

    [Fact]
    public async Task Pages_carry_protective_headers_and_assets_load()
    {
        var stranger = app.Open();
        await stranger.GoAsync("/sign-in");
        Assert.Contains("frame-ancestors 'none'", stranger.Response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", stranger.Response.Headers.GetValues("X-Content-Type-Options").Single());
        foreach (var asset in stranger.Page.QuerySelectorAll("link[href], img[src]").Select(e => e.GetAttribute("href") ?? e.GetAttribute("src")!).Distinct().ToList())
        {
            await stranger.GoAsync(asset);
            Assert.Equal(HttpStatusCode.OK, stranger.Status);
        }
        await stranger.GoAsync("/health");
        Assert.Equal(HttpStatusCode.OK, stranger.Status);
    }
}

public sealed class CatalogPageTests(TestDatabase db)
{
    private readonly TestApp app = db.App;

    [Fact]
    public async Task The_sample_shop_can_add_a_battery_scan_its_box_and_handle_a_smaller_box()
    {
        var (ani, business) = await app.OwnerAsync("Ani", "Toko Contoh");
        await ani.GoAsync(business + "/catalog?find=001200");
        Assert.Equal("No item uses 001200", ani.Page.QuerySelector(".tray h2")!.TextContent);
        await ani.ClickAsync("Add a new item");
        Assert.Equal("001200", ani.Page.QuerySelector("#PackCode")!.GetAttribute("value"));

        // 12.5 is not a number in this business's format, and the rest of the form survives the refusal.
        await ani.SubmitAsync(business + "/catalog/new", ("Name", "Baterai AA"), ("Code", "AA-01"), ("PackLabel", "Dus"), ("PackFactor", "12.5"));
        Assert.Contains("uses a comma for decimals", ani.Text);
        Assert.Equal("Baterai AA", ani.Page.QuerySelector("#Name")!.GetAttribute("value"));
        await ani.SubmitAsync(business + "/catalog/new", ("PackFactor", "12"));
        Assert.Contains("Item added.", ani.Text);
        Assert.Contains("1 Dus = 12 pieces", ani.Text);
        var item = ani.Path.Split('?')[0];

        await ani.GoAsync(business + "/catalog?find=001200");
        Assert.Equal("1 Dus = 12 pieces", ani.Page.QuerySelector(".tray h2")!.TextContent);
        await ani.GoAsync(business + "/catalog?find=aa-01");
        Assert.Equal("1 piece, the counting unit", ani.Page.QuerySelector(".tray h2")!.TextContent);

        string Form(string ending) => ani.Page.QuerySelectorAll("form").Select(f => f.GetAttribute("action") ?? "").Last(a => a.EndsWith(ending));
        await ani.SubmitAsync(Form("/resize"), ("Factor", "10"), ("SameCodes", "on"));
        Assert.Contains("New contents saved.", ani.Text);
        await ani.GoAsync(business + "/catalog?find=001200");
        Assert.Equal("001200 is printed on more than one pack", ani.Page.QuerySelector(".tray h2")!.TextContent);
        Assert.Equal(["1 Dus = 10 pieces", "1 Dus = 12 pieces"], ani.Page.QuerySelectorAll(".shelf strong").Select(s => s.TextContent));
        await ani.GoAsync(ani.Page.QuerySelectorAll(".shelf a").Last().GetAttribute("href")!);
        Assert.Contains("This is an earlier size.", ani.Text);

        await ani.SubmitAsync(Form("/end"));
        await ani.GoAsync(business + "/catalog?find=001200");
        Assert.Equal("1 Dus = 10 pieces", ani.Page.QuerySelector(".tray h2")!.TextContent);

        await ani.SubmitAsync(Form("/retire"));
        Assert.Contains("no longer bought", ani.Text);
        await ani.SubmitAsync(item + "/packs", ("PackLabel", "Karton"), ("PackFactor", "1.200"));
        Assert.Contains("1 Karton = 1.200 pieces", ani.Text);
        await ani.SubmitAsync(Form("/label"));
        Assert.Contains("own label", ani.Text);
        await ani.SubmitAsync(item + "/details", ("Name", "Baterai AA alkaline"));
        Assert.Equal("Baterai AA alkaline", ani.Heading);
        await ani.SubmitAsync(item + "/archive");
        Assert.Contains("Archived", ani.Text);
        await ani.SubmitAsync(item + "/restore");
        Assert.Contains("Item restored.", ani.Text);
        await ani.GoAsync(business + "/history");
        Assert.Contains("Changed a pack size: AA-01 Dus", ani.Text);
        Assert.Contains("Contents: 12 to 10", ani.Text);
    }

    [Fact]
    public async Task A_shared_code_is_only_added_after_ticking_the_box_and_the_form_reopens_with_what_was_typed()
    {
        var (ani, business) = await app.OwnerAsync("Ani", "Toko Bersama");
        await ani.GoAsync(business + "/catalog/new");
        await ani.SubmitAsync(business + "/catalog/new", ("Name", "Baterai"), ("Code", "A"), ("PackLabel", "Dus"), ("PackFactor", "12"), ("PackCode", "777"));
        await ani.GoAsync(business + "/catalog/new");
        await ani.SubmitAsync(business + "/catalog/new", ("Name", "Kabel"), ("Code", "B"));
        var add = ani.Page.QuerySelectorAll("form").Select(f => f.GetAttribute("action") ?? "").Single(a => a.EndsWith("/codes"));
        await ani.SubmitAsync(add, ("Code", "777"));
        Assert.Contains("This code already belongs to: A Dus (12)", ani.Text);
        Assert.True(ani.Page.QuerySelector("details[open]")!.QuerySelector("input[name=Code]")!.GetAttribute("value") == "777");
        await ani.SubmitAsync(add, ("Shared", "on"));
        Assert.Contains("Shared, staff choose", ani.Text);
    }

    [Fact]
    public async Task A_clothing_shop_adds_every_size_and_color_and_finds_one_by_words()
    {
        var (ani, business) = await app.OwnerAsync("Ani", "Toko Baju", "clothing");
        await ani.GoAsync(business + "/catalog/new");
        await ani.SubmitAsync(business + "/catalog/new", ("Name", "Kaos polos"), ("Code", "KAOS"), ("size", "M, L"), ("color", "Merah, Biru"));
        Assert.Equal(3, ani.Page.QuerySelectorAll(".items li").Length);
        await ani.SubmitAsync(ani.Path.Split('?')[0] + "/variants", ("size", "XL"), ("color", "Biru"));
        Assert.Contains("Sizes and colors added.", ani.Text);
        await ani.GoAsync(business + "/catalog?find=kaos+biru+xl");
        Assert.Equal(["Kaos polos, size XL, color Biru"], ani.Page.QuerySelectorAll(".items a").Select(a => a.TextContent));
        Assert.Contains("No exact match", ani.Text);
    }

    [Fact]
    public async Task A_clerk_prints_labels_once_the_owner_has_made_a_code()
    {
        var (ani, business) = await app.OwnerAsync("Ani", "Toko Label", "clothing");
        await ani.GoAsync(business + "/catalog/new");
        await ani.SubmitAsync(business + "/catalog/new", ("Name", "Kaos"), ("Code", "K"), ("size", "M"), ("PackLabel", "Lusin"), ("PackFactor", "12"));
        var make = ani.Page.QuerySelectorAll("form").Select(f => f.GetAttribute("action") ?? "").Last(x => x.EndsWith("/label"));
        await ani.GoAsync(make + "s");
        Assert.Contains("This pack has no label code yet", ani.Text);
        await ani.GoAsync(make[..make.IndexOf("/packs")]);
        await ani.SubmitAsync(make);

        await ani.GoAsync(business + "/people");
        var citra = await app.SignedUpAsync("Citra");
        await ani.SubmitAsync(business + "/people/invite", ("Email", citra.Email), ("Role", ani.Page.QuerySelectorAll("#Role option").Single(o => o.TextContent == "Stock clerk").GetAttribute("value")!), ("Site", "all"));
        await citra.GoAsync(app.Mail.LinkFor(citra.Email));
        await citra.SubmitAsync(citra.Path);
        await citra.GoAsync(make + "s?copies=24&size=sheet");
        Assert.Equal(24, citra.Page.QuerySelectorAll(".sheet .label").Length);
        Assert.Contains("1 Lusin = 12 pieces", citra.Page.QuerySelector(".label")!.TextContent);
        Assert.Equal("size M", citra.Page.QuerySelector(".label .variant")!.TextContent);
        var printed = citra.Page.QuerySelector(".digits")!.TextContent.Split(' ')[0];
        await citra.GoAsync(business + "/catalog?find=" + printed);
        Assert.Equal("1 Lusin = 12 pieces", citra.Page.QuerySelector(".tray h2")!.TextContent);

        await citra.GoAsync(make + "s?copies=99999&size=wall");
        Assert.Equal(200, citra.Page.QuerySelectorAll(".small .label").Length);
    }

    [Fact]
    public async Task An_owner_adds_a_route_field_fills_the_list_and_staff_read_it_at_the_shelf()
    {
        var (ani, business) = await app.OwnerAsync("Ani", "Toko Contoh");
        string Facts() => string.Join(" | ", ani.Page.QuerySelectorAll(".facts > div").Select(f => string.Join(": ", f.Children.Select(c => c.TextContent.Trim()))));
        async Task AddItemAsync(string code, params (string, string)[] more)
        {
            await ani.GoAsync(business + "/catalog/new");
            await ani.SubmitAsync(business + "/catalog/new", [("Name", "Barang " + code), ("Code", code), .. more]);
        }
        await AddItemAsync("AA-01");
        await AddItemAsync("AA-02");
        await ani.GoAsync(business + "/more");
        await ani.ClickAsync("Extra fields");

        await ani.SubmitAsync(business + "/fields", ("NameId", "Rute kirim"), ("Type", "Choice"), ("Choices", "Utara"));
        Assert.Contains("Enter 2 to 50 choices", ani.Text);
        await ani.SubmitAsync(business + "/fields", ("NameEn", "Route group"), ("Choices", "Utara, Selatan"), ("Required", "on"));
        Assert.Contains("Field saved.", ani.Text);
        Assert.Contains("Choice from a list: Utara, Selatan · must be filled in", ani.Text);
        Assert.Contains("Fill it in for 2 items: Route group", ani.Text);
        await ani.GoAsync(business + "/fields");
        // The first form on the page changes the field above, so this one says that it adds.
        await ani.SubmitAsync(business + "/fields", ("Id", ""), ("NameId", "Berat dus"), ("NameEn", "Box weight"), ("Type", "Number"), ("Choices", ""), ("Required", ""));

        // A new item asks for both, and a refusal keeps what was typed.
        await AddItemAsync("AA-03", ("x-berat_dus", "2.5"), ("x-rute_kirim", "Utara"));
        Assert.Contains("uses a comma for decimals", ani.Text);
        Assert.Equal("2.5", ani.Page.QuerySelector("#x-berat_dus")!.GetAttribute("value"));
        await ani.SubmitAsync(business + "/catalog/new", ("x-berat_dus", "2,5"), ("x-rute_kirim", ""));
        Assert.Contains("Fill in Route group.", ani.Text);
        await ani.SubmitAsync(business + "/catalog/new", ("x-rute_kirim", "Utara"));
        Assert.Equal("Route group: Utara | Box weight: 2,5", Facts());
        var item = ani.Path.Split('?')[0];

        await ani.SubmitAsync(item + "/extras", ("x-rute_kirim", "Selatan"));
        Assert.Contains("Extra details saved.", ani.Text);
        Assert.Equal("Route group: Selatan | Box weight: 2,5", Facts());

        await ani.GoAsync(business + "/fields");
        await ani.GoAsync(ani.Page.QuerySelectorAll("a").First(a => a.TextContent.Contains("Route group")).GetAttribute("href")!);
        Assert.Contains("2 items do not have this yet.", ani.Text);
        var rows = ani.Page.QuerySelectorAll("select[name^='v-']").Select(s => s.GetAttribute("name")!).ToList();
        await ani.SubmitAsync(ani.Path, (rows[0], "Utara"));
        Assert.Contains("1 item does not have this yet.", ani.Text);
        Assert.Contains("AA-02", ani.Text);

        await ani.GoAsync(business + "/history");
        Assert.Contains("Changed extra details: AA-03 Barang AA-03", ani.Text);
        Assert.Contains("Rute kirim: Utara to Selatan", ani.Text);
        Assert.Contains("Added an extra field: Rute kirim", ani.Text);

        await ani.GoAsync(business + "/stock?find=selatan");
        await ani.ClickAsync("Barang AA-03");
        Assert.Equal("Route group: Selatan | Box weight: 2,5", Facts());
        await ani.GoAsync(business + "/fields");
        await ani.SubmitAsync(ani.Page.QuerySelectorAll("form").Select(f => f.GetAttribute("action")!).First(a => a.EndsWith("/hide")));
        Assert.Contains("Field hidden. Its values are kept.", ani.Text);
        await ani.GoAsync(item);
        Assert.DoesNotContain("Selatan", ani.Text);
    }

    [Fact]
    public async Task Staff_can_look_up_but_see_no_edit_controls()
    {
        var (ani, business) = await app.OwnerAsync("Ani", "Toko Staf");
        await ani.GoAsync(business + "/catalog/new");
        await ani.SubmitAsync(business + "/catalog/new", ("Name", "Baterai"), ("Code", "AA-01"));
        var item = ani.Path.Split('?')[0];
        await ani.GoAsync(business + "/people");
        var citra = await app.SignedUpAsync("Citra");
        await ani.SubmitAsync(business + "/people/invite", ("Email", citra.Email), ("Role", ani.Page.QuerySelectorAll("#Role option").Single(o => o.TextContent == "Counter staff").GetAttribute("value")!), ("Site", "all"));
        await citra.GoAsync(app.Mail.LinkFor(citra.Email));
        await citra.SubmitAsync(citra.Path);
        await citra.GoAsync(item);
        Assert.Equal("Baterai", citra.Heading);
        Assert.DoesNotContain(citra.Page.QuerySelectorAll("main form"), f => f.GetAttribute("method") == "post");
        await citra.GoAsync(business + "/catalog/new");
        Assert.Equal(HttpStatusCode.Forbidden, citra.Status);
        await citra.GoAsync(business + "/more");
        Assert.Equal(["Items", "Reports", "Short guide to print", "Your account and language", "Switch business"], citra.Page.QuerySelectorAll("main .links a").Select(a => a.TextContent));
        // The guide holds the work of this role and nothing else.
        await citra.ClickAsync("Short guide to print");
        Assert.Equal(["If something goes wrong", "When you leave the counter", "Look something up", "Sell or take goods out"], citra.Page.QuerySelectorAll(".guide h2").Select(h => h.TextContent));
    }
}

public sealed class ImportPageTests(TestDatabase db)
{
    private readonly TestApp app = db.App;

    [Fact]
    public async Task The_sample_file_is_resolved_and_saved_through_the_pages()
    {
        var (ani, business) = await app.OwnerAsync("Ani", "Toko Impor");
        foreach (var (code, name, pack) in new[] { ("AA-01", "Baterai AA", "12"), ("USB-01", "Kabel USB", ""), ("NOTE-01", "Buku catatan", "10") })
        {
            await ani.GoAsync(business + "/catalog/new");
            await ani.SubmitAsync(business + "/catalog/new", ("Name", name), ("Code", code), ("PackLabel", pack == "" ? "" : "Box"), ("PackFactor", pack));
        }
        const string file = "SourceLine,Kode,Nama Barang,Gudang,Qty,Satuan\nA-01,AA-01,Baterai AA,JKT,10,\nA-02,USB-01,Kabel USB,JKT,8,pcs\nA-02,USB-01,Kabel USB,JKT,8,pcs\nA-03,NOTE-01,Buku catatan,JKT,3,box";
        await ani.GoAsync(business + "/imports/new");
        var day = ani.Page.QuerySelector("#CountedOn")!.GetAttribute("value")!;
        await ani.UploadAsync(business + "/imports/new", "notes.pdf", file, ("CountedOn", day));
        Assert.Contains("Choose a .csv or .xlsx file", ani.Text);
        await ani.UploadAsync(business + "/imports/new", "opening-review.csv", file, ("CountedOn", day));
        Assert.Equal("What is in each column?", ani.Heading);
        var job = ani.Path;

        await ani.SubmitAsync(job + "/columns", ("col_quantity", ""));
        Assert.Contains("Choose the column that holds the quantity.", ani.Text);
        await ani.SubmitAsync(job + "/columns", ("col_quantity", "4"));
        Assert.Contains("4 rows: 1 ready, 0 left out, 3 to fix.", ani.Text);
        Assert.Contains("The unit is missing. Choose what was counted.", ani.Text);
        Assert.Null(ani.Page.QuerySelector($"form[action='{job}/save']"));

        await ani.GoAsync(job + "/problems.csv");
        Assert.Equal("text/csv", ani.Response.Content.Headers.ContentType!.MediaType);
        Assert.Contains("Line A-02 appears more than once", ani.Text);

        await ani.GoAsync(job);
        var box = ani.Page.QuerySelectorAll("#pack-2 option").Single(o => o.TextContent.Contains("12")).GetAttribute("value")!;
        await ani.SubmitAsync(job + "/rows/2", ("Decision", "Fix"), ("Pack", box), ("Note", " "));
        Assert.Contains("Row 2 not saved", ani.Text);
        await ani.SubmitAsync(job + "/rows/2", ("Decision", "Fix"), ("Pack", box), ("Note", "Counted again"));
        await ani.SubmitAsync(job + "/rows/4", ("Decision", "Exclude"), ("Note", "Exported twice"));
        Assert.Contains("4 rows: 3 ready, 1 left out, 0 to fix.", ani.Text);
        Assert.Equal(["120 pieces", "30 pieces", "8 pieces"], ani.Page.QuerySelectorAll("tbody strong").Select(t => t.TextContent));

        await ani.SubmitAsync(job + "/save");
        Assert.Contains("Opening count saved.", ani.Text);
        await ani.GoAsync(business + "/imports/new");
        await ani.UploadAsync(business + "/imports/new", "copy.csv", file, ("CountedOn", day));
        Assert.StartsWith(job, ani.Path);
        Assert.Contains("This file was uploaded before.", ani.Text);
        await ani.SubmitAsync(job + "/reopen", ("Reason", "Wrong shelf"));
        Assert.Contains("Count reopened.", ani.Text);
        await ani.SubmitAsync(job + "/rows/4", ("Decision", "Undo"));
        Assert.Contains("2 to fix", ani.Text);
        await ani.SubmitAsync(job + "/discard");
        Assert.Contains("Discarded", ani.Text);
    }

    [Fact]
    public async Task A_saved_count_goes_into_stock_and_every_number_leads_back_to_it()
    {
        var (ani, business) = await app.OwnerAsync("Ani", "Toko Stok");
        await ani.GoAsync(business + "/imports/new");
        await ani.UploadAsync(business + "/imports/new", "stok.csv", "Kode,Nama,Qty,Satuan\nAA-01,Baterai AA,1.250,pcs", ("CountedOn", ani.Page.QuerySelector("#CountedOn")!.GetAttribute("value")!));
        var job = ani.Path;
        await ani.SubmitAsync(job + "/columns");
        await ani.SubmitAsync(job + "/items");
        await ani.SubmitAsync(job + "/save");
        await ani.SubmitAsync(job + "/post");
        Assert.Contains("Opening count added to stock.", ani.Text);
        await ani.ClickAsync("Opening count OPN-0001");
        Assert.Contains("+1.250 pieces", ani.Text);
        await ani.GoAsync(business + "/stock?find=aa-01");
        Assert.Equal("1.250 pieces available", ani.Page.QuerySelector(".tray h2")!.TextContent);
        await ani.ClickAsync("Opening count OPN-0001");
        await ani.GoAsync(business + "/stock?find=opn-0001");
        Assert.Equal("Opening count OPN-0001", ani.Heading);
        await ani.GoAsync(business + "/stock?find=baterai");
        Assert.Equal(["1.250 pieces"], ani.Page.QuerySelectorAll(".stock strong").Select(t => t.TextContent));
        await ani.GoAsync(business + "/stock?day=2026-01-01");
        Assert.Equal(["0 pieces"], ani.Page.QuerySelectorAll(".stock strong").Select(t => t.TextContent));
        await ani.GoAsync(business + "/stock/check");
        Assert.Contains("All 1 item positions agree.", ani.Text);
    }

    [Fact]
    public async Task Unknown_items_and_places_are_added_from_the_page_and_a_formula_cannot_escape_into_the_download()
    {
        var (ani, business) = await app.OwnerAsync("Ani", "Toko Baru");
        await ani.GoAsync(business + "/imports/new");
        await ani.UploadAsync(business + "/imports/new", "stok.csv", "Kode;Nama;Lokasi;Jumlah;Satuan\nX-1;Sabun;Rak depan;1.250;pcs\nX-2;=HYPERLINK(1);Rak depan;5;pcs",
            ("CountedOn", ani.Page.QuerySelector("#CountedOn")!.GetAttribute("value")!));
        var job = ani.Path;
        await ani.SubmitAsync(job + "/columns");
        await ani.GoAsync(job + "/problems.csv");
        Assert.Contains("\"'=HYPERLINK(1)\"", await ani.Response.Content.ReadAsStringAsync());
        await ani.GoAsync(job);
        await ani.SubmitAsync(job + "/items");
        Assert.Contains("Items added.", ani.Text);
        await ani.SubmitAsync(job + "/sites", ("Site", ani.Page.QuerySelectorAll("#place-0 option").Last().GetAttribute("value")!));
        Assert.Contains("1.250 pieces", ani.Text);
        Assert.Contains("Every row is accounted for", ani.Text);
    }

    [Fact]
    public async Task A_second_owner_reads_the_draft_and_takes_it_over()
    {
        var (ani, business) = await app.OwnerAsync("Ani", "Toko Serah");
        var budi = await app.SignedUpAsync("Budi");
        await ani.GoAsync(business + "/people");
        await ani.SubmitAsync(business + "/people/invite", ("Email", budi.Email), ("Role", ani.Page.QuerySelectorAll("#Role option").Single(o => o.TextContent == "Owner").GetAttribute("value")!), ("Site", "all"));
        await budi.GoAsync(app.Mail.LinkFor(budi.Email));
        await budi.SubmitAsync(budi.Path);
        await budi.TurnOnTwoStepAsync();
        await ani.GoAsync(business + "/imports/new");
        await ani.UploadAsync(business + "/imports/new", "a.csv", "Kode,Qty,Satuan\nX,1,pcs", ("CountedOn", ani.Page.QuerySelector("#CountedOn")!.GetAttribute("value")!));
        var job = ani.Path;
        await ani.SubmitAsync(job + "/columns");

        await budi.GoAsync(job);
        Assert.Contains("Ani is working on this", budi.Text);
        Assert.Null(budi.Page.QuerySelector($"form[action='{job}/discard']"));
        await budi.SubmitAsync(job + "/take-over", ("Reason", "Ani went home"));
        Assert.Contains("This import is yours now.", budi.Text);
        await ani.GoAsync(job);
        Assert.Contains("Budi is working on this", ani.Text);
    }
}

public sealed class WorkPageTests(TestDatabase db)
{
    private readonly TestApp app = db.App;

    [Fact]
    public async Task Receive_three_boxes_sell_five_pieces_and_find_31()
    {
        var (ani, business) = await ShopAsync("Toko Kerja");
        await ani.GoAsync(business + "/receive");
        await ani.SubmitAsync(business + "/receive", ("Supplier", "Toko Sumber"), ("SlipNo", "none"));
        Assert.Contains("Copy the number from the slip", ani.Text);
        Assert.Equal("Toko Sumber", ani.Page.QuerySelector("#Supplier")!.GetAttribute("value"));
        await ani.SubmitAsync(business + "/receive", ("SlipNo", "SJ-77"));
        var draft = ani.Path;

        await ani.SubmitAsync(draft + "/scan", ("Text", "001200"));
        Assert.Contains("Added AA-01. Enter how many.", ani.Text);
        var field = ani.Page.QuerySelector(".lines input")!;
        Assert.True(field.HasAttribute("autofocus"));
        // Enter in the quantity presses the first button that belongs to the form. It must save, not remove the line.
        Assert.Equal("Save quantities", ani.Page.QuerySelectorAll($"form[action='{draft.Split('?')[0]}/quantities'] button").First(b => !b.HasAttribute("form")).TextContent);
        await ani.SubmitAsync(draft.Split('?')[0] + "/quantities", (field.GetAttribute("name")!, "tiga"), ("Next", "review"));
        Assert.Equal("tiga", ani.Page.QuerySelector(".lines input")!.GetAttribute("value"));
        await ani.SubmitAsync(draft + "/quantities", (field.GetAttribute("name")!, "3"), ("Next", "review"));
        Assert.Equal("Review the delivery", ani.Heading);
        Assert.Contains("3 Dus × 12", ani.Text);
        Assert.Contains("0 to 36", ani.Text);
        Assert.Equal("Receive 36 pieces", ani.Page.QuerySelector("main button.primary")!.TextContent);

        // The same confirmation twice, as after a lost connection.
        var confirm = ani.Page.QuerySelector($"form[action='{draft}/confirm']")!.QuerySelectorAll("input").Select(i => new KeyValuePair<string, string>(i.GetAttribute("name")!, i.GetAttribute("value")!)).ToList();
        await ani.PostAsync(draft + "/confirm", confirm);
        Assert.Contains("Saved. Stock is up to date.", ani.Text);
        var receipt = ani.Path.Split('?')[0];
        await ani.PostAsync(draft + "/confirm", confirm);
        Assert.StartsWith(receipt, ani.Path);
        await ani.GoAsync(draft);
        Assert.StartsWith(receipt, ani.Path);

        await ani.GoAsync(business + "/issue");
        await ani.SubmitAsync(business + "/issue", ("Reason", "sale"));
        var issue = ani.Path;
        await ani.SubmitAsync(issue + "/scan", ("Text", "aa-01"));
        Assert.Contains("Which pack is it?", ani.Text);
        await ani.SubmitAsync(issue + "/lines", ("Pack", ani.Page.QuerySelector(".offers button")!.GetAttribute("value")!));
        await ani.SubmitAsync(issue + "/quantities", (ani.Page.QuerySelector(".lines input")!.GetAttribute("name")!, "37"), ("Next", "review"));
        Assert.Contains("There is not enough stock", ani.Text);
        Assert.Null(ani.Page.QuerySelector($"form[action='{issue}/confirm']"));
        await ani.ClickAsync("Edit quantities");
        await ani.SubmitAsync(issue + "/quantities", (ani.Page.QuerySelector(".lines input")!.GetAttribute("name")!, "5"), ("Next", "review"));
        await ani.SubmitAsync(issue + "/confirm");
        await ani.GoAsync(business + "/stock?find=001200");
        Assert.Equal("31 pieces available", ani.Page.QuerySelector(".tray h2")!.TextContent);
        Assert.Contains("2 Dus (12 pieces) and 7 pieces", ani.Text);

        // The slip leads back to the first delivery.
        await ani.GoAsync(business + "/receive");
        await ani.SubmitAsync(business + "/receive", ("Supplier", "toko sumber"), ("SlipNo", "sj-77"));
        Assert.StartsWith(receipt, ani.Path);
        Assert.Contains("This slip was already received.", ani.Text);
        await ani.SubmitAsync(receipt + "/cancel", ("CancelReason", "Wrong slip"));
        Assert.Contains("Part of these goods already left: AA-01", ani.Text);
    }

    [Fact]
    public async Task A_wrong_delivery_is_cancelled_and_entered_again_from_its_page()
    {
        var (ani, business) = await ShopAsync("Toko Batal");
        await ani.GoAsync(business + "/receive");
        await ani.SubmitAsync(business + "/receive", ("Supplier", "Toko Sumber"), ("SlipNo", "SJ-1"));
        var draft = ani.Path;
        await ani.SubmitAsync(draft + "/mode", ("AddsOne", "on"));
        for (var i = 0; i < 3; i++) await ani.SubmitAsync(draft + "/scan", ("Text", "001200"));
        Assert.Contains("AA-01: 3 Dus now.", ani.Text);
        await ani.SubmitAsync(ani.Page.QuerySelector(".done form")!.GetAttribute("action")!);
        Assert.Contains("Last scan undone.", ani.Text);
        await ani.GoAsync(draft + "/review");
        await ani.SubmitAsync(draft + "/confirm");
        var receipt = ani.Path.Split('?')[0];
        await ani.SubmitAsync(receipt + "/cancel", ("CancelReason", "Three boxes, not two"));
        Assert.Contains("This was cancelled", ani.Text);
        await ani.SubmitAsync(receipt + "/replace");
        Assert.Contains("Copied from the cancelled document.", ani.Text);
        var again = ani.Path.Split('?')[0];
        await ani.SubmitAsync(again + "/quantities", ("Act", ani.Page.QuerySelector("button[value^='remove/']")!.GetAttribute("value")!));
        Assert.Contains("Removed from the list.", ani.Text);
        await ani.SubmitAsync(again + "/scan", ("Text", "nothing-like-this"));
        Assert.Contains("No item uses nothing-like-this", ani.Text);
        await ani.SubmitAsync(again + "/discard");
        Assert.Equal("Receive a delivery", ani.Heading);
        Assert.Contains("Cancelled", ani.Text);
    }

    [Fact]
    public async Task A_clerk_counts_blind_and_the_owner_approves_the_difference()
    {
        var (ani, business) = await ShopAsync("Toko Hitung");
        await ani.GoAsync(business + "/receive");
        await ani.SubmitAsync(business + "/receive", ("Supplier", "Toko Sumber"), ("SlipNo", "SJ-1"));
        var draft = ani.Path;
        await ani.SubmitAsync(draft + "/scan", ("Text", "001200"));
        await ani.SubmitAsync(draft.Split('?')[0] + "/quantities", (ani.Page.QuerySelector(".lines input")!.GetAttribute("name")!, "5"), ("Next", "review"));
        await ani.SubmitAsync(draft + "/confirm");

        var citra = await app.SignedUpAsync("Citra");
        await ani.GoAsync(business + "/people");
        await ani.SubmitAsync(business + "/people/invite", ("Email", citra.Email), ("Role", ani.Page.QuerySelectorAll("#Role option").Single(o => o.TextContent == "Stock clerk").GetAttribute("value")!), ("Site", "all"));
        await citra.GoAsync(app.Mail.LinkFor(citra.Email));
        await citra.SubmitAsync(citra.Path);
        await ani.GoAsync(business + "/counts");
        await ani.SubmitAsync(business + "/counts", ("Counter", ani.Page.QuerySelectorAll("#Counter option").Single(o => o.TextContent == "Citra").GetAttribute("value")!));
        Assert.Contains("Citra is counting", ani.Text);
        var count = ani.Path;

        await citra.GoAsync(business + "/today");
        await citra.ClickAsync("Finish counting");
        Assert.DoesNotContain("60", citra.Page.QuerySelector("main")!.TextContent);
        await citra.GoAsync(business + "/stock");
        Assert.Contains("Hidden while you count it", citra.Text);
        await citra.GoAsync(count + "/review");
        Assert.Equal(HttpStatusCode.NotFound, citra.Status);

        await citra.GoAsync(count);
        Assert.Equal("Save progress", citra.Page.QuerySelectorAll($"form[action='{count}/amounts'] button")[0].TextContent);
        await citra.SubmitAsync(count + "/amounts", ("Next", "submit"));
        Assert.Contains("1 items have none", citra.Text);
        var fields = citra.Page.QuerySelectorAll(".amounts input").Select(i => i.GetAttribute("name")!).ToList();
        await citra.SubmitAsync(count + "/amounts", (fields[0], "4"), (fields[1], "11"), ("Next", "submit"));
        Assert.Contains("Handed in", citra.Text);

        await ani.GoAsync(business + "/today");
        await ani.ClickAsync("Check the count by Citra");
        Assert.Contains("60 pieces", ani.Text);
        Assert.Contains("59 pieces", ani.Text);
        await ani.SubmitAsync(count + "/approve");
        Assert.Contains("Write how you checked this", ani.Text);
        await ani.SubmitAsync(count + "/approve", ("Reason", "One broken"));
        Assert.Contains("Approved by someone who did not count.", ani.Text);
        await ani.ClickAsync("Correction ADJ-0001");
        Assert.Contains("−1 piece", ani.Text);
        await ani.ClickAsync("See the count");
        Assert.Equal("Count CNT-0001", ani.Heading);
    }

    [Fact]
    public async Task An_owner_corrects_stock_alone_and_the_document_says_so()
    {
        var (ani, business) = await ShopAsync("Toko Sendiri");
        await ani.GoAsync(business + "/stock?find=001200");
        var item = ani.Path.Split('?')[0];
        await ani.SubmitAsync(item + "/correct", ("Counted", "7"), ("Reason", ""));
        Assert.Equal("7", ani.Page.QuerySelector("#Counted")!.GetAttribute("value"));
        await ani.SubmitAsync(item + "/correct", ("Counted", "7"), ("Reason", "Found behind the shelf"));
        Assert.Contains("Direct owner correction. Nobody else checked it.", ani.Text);
        Assert.Contains("+7 pieces", ani.Text);
    }

    [Fact]
    public async Task Goods_are_kept_for_a_customer_handed_over_in_part_and_given_back()
    {
        var (ani, business) = await ShopAsync("Toko Pesanan");
        await TurnOnAsync(ani, business, "reservations");
        await ani.GoAsync(business + "/stock?find=001200");
        await ani.SubmitAsync(ani.Path.Split('?')[0] + "/correct", ("Counted", "10"), ("Reason", "Opening"));

        await ani.GoAsync(business + "/reservations");
        await ani.SubmitAsync(business + "/reservations", ("Party", "Bu Rina"));
        var draft = ani.Path;
        await ani.SubmitAsync(draft + "/scan", ("Text", "aa-01"));
        await ani.SubmitAsync(draft + "/lines", ("Pack", ani.Page.QuerySelector(".offers button")!.GetAttribute("value")!));
        await ani.SubmitAsync(draft + "/quantities", (ani.Page.QuerySelector(".lines input")!.GetAttribute("name")!, "6"), ("Next", "review"));
        Assert.Contains("6 pieces reserved", ani.Text);
        Assert.Contains("10 to 4", ani.Text);
        Assert.Equal("Reserve 6 pieces", ani.Page.QuerySelector("main button.primary")!.TextContent);
        await ani.SubmitAsync(draft + "/confirm");
        Assert.Equal("Bu Rina", ani.Page.QuerySelector(".tray h2")!.TextContent);
        var hold = ani.Path.Split('?')[0];

        await ani.GoAsync(business + "/stock");
        Assert.Equal("4 pieces", ani.Page.QuerySelector(".stock td strong")!.TextContent);
        Assert.Contains("10 pieces on the shelf, 6 reserved", ani.Text);
        await ani.ClickAsync("Baterai AA");
        Assert.Equal("4 pieces available", ani.Page.QuerySelector(".tray h2")!.TextContent);
        await ani.ClickAsync("Bu Rina");
        Assert.Equal(hold, ani.Path);

        await ani.SubmitAsync(hold + "/hand-over");
        Assert.Contains("6 pieces left on the reservation", ani.Text);
        var handOver = ani.Path;
        await ani.SubmitAsync(handOver + "/quantities", (ani.Page.QuerySelector(".lines input")!.GetAttribute("name")!, "7"), ("Next", "review"));
        Assert.Contains("This is more than is left", ani.Text);
        await ani.ClickAsync("Edit quantities");
        await ani.SubmitAsync(handOver + "/quantities", (ani.Page.QuerySelector(".lines input")!.GetAttribute("name")!, "2"), ("Next", "review"));
        await ani.SubmitAsync(handOver + "/confirm");
        await ani.ClickAsync("Reservation RSV-0001");

        var amount = ani.Page.QuerySelector($"form[action='{hold}/release'] input[name^='q-']")!;
        Assert.Equal("4", amount.GetAttribute("value"));
        await ani.SubmitAsync(hold + "/release", (amount.GetAttribute("name")!, "satu"), ("ReleaseReason", "Changed her mind"));
        Assert.Contains("Write the number as", ani.Text);
        await ani.SubmitAsync(hold + "/release", (amount.GetAttribute("name")!, "4"), ("ReleaseReason", "Changed her mind"));
        Assert.Contains("These goods are available again.", ani.Text);
        Assert.Contains("Nothing is kept anymore.", ani.Text);
        Assert.Null(ani.Page.QuerySelector($"form[action='{hold}/hand-over']"));
        await ani.GoAsync(business + "/stock/check");
        Assert.Contains("item positions agree", ani.Text);
    }

    [Fact]
    public async Task Damaged_pieces_of_a_delivery_are_set_aside_and_decided_about()
    {
        var (ani, business) = await ShopAsync("Toko Rusak");
        await ani.GoAsync(business + "/receive");
        await ani.SubmitAsync(business + "/receive", ("Supplier", "Toko Sumber"), ("SlipNo", "SJ-1"));
        var draft = ani.Path;
        await ani.SubmitAsync(draft + "/scan", ("Text", "001200"));
        var good = ani.Page.QuerySelector(".lines input")!.GetAttribute("name")!;
        await ani.SubmitAsync(draft + "/quantities", (good, "2"), ("Act", ani.Page.QuerySelector("button[value^='Damaged/']")!.GetAttribute("value")!));
        Assert.Contains("Which pack is it?", ani.Text);
        await ani.SubmitAsync(draft + "/lines", ("Pack", ani.Page.QuerySelector(".offers button")!.GetAttribute("value")!));
        Assert.Contains("How many pieces are damaged?", ani.Text);
        // What was typed on the good line survived the button on it.
        Assert.Equal("2", ani.Page.QuerySelector($"input[name='{good}']")!.GetAttribute("value"));
        var broken = ani.Page.QuerySelectorAll(".lines input").Select(i => i.GetAttribute("name")!).Single(n => n != good);
        await ani.SubmitAsync(draft + "/quantities", (good, "2"), (broken, "3"), ("Next", "review"));
        Assert.Contains("3 pieces set aside", ani.Text);
        Assert.Equal("Receive 27 pieces", ani.Page.QuerySelector("main button.primary")!.TextContent);
        Assert.Contains("0 to 24", ani.Text);
        await ani.SubmitAsync(draft + "/confirm");
        var receipt = ani.Path.Split('?')[0];

        await ani.GoAsync(business + "/today");
        await ani.ClickAsync("Decide about 1 goods set aside");
        Assert.Contains("3 pieces, Baterai AA", ani.Text);
        var decide = ani.Page.QuerySelectorAll("form").Select(f => f.GetAttribute("action") ?? "").Single(a => a.Contains("/set-aside/"));
        await ani.SubmitAsync(decide, ("Outcome", "Restock"), ("Amount", "9"), ("AsideReason", "Only the box was dirty"));
        Assert.Contains("That is more than is left", ani.Text);
        Assert.Equal("Only the box was dirty", ani.Page.QuerySelector("input[name=AsideReason]")!.GetAttribute("value"));
        await ani.SubmitAsync(decide, ("Outcome", "Restock"), ("Amount", "1"), ("AsideReason", "Only the box was dirty"));
        Assert.Contains("Back on the shelf and available again.", ani.Text);
        await ani.SubmitAsync(decide, ("Outcome", "SupplierReturn"), ("AsideReason", "Broken"));
        Assert.Contains("Nothing is set aside", ani.Text);
        await ani.GoAsync(receipt);
        Assert.Contains("Back on sale BTS-0001", ani.Text);
        Assert.Contains("Sent back to supplier SUP-0001", ani.Text);
        await ani.SubmitAsync(receipt + "/set-aside", ("AsideNote", "Leaking"));
        Assert.Contains("Main shelf to Set aside", ani.Text);
        Assert.Contains("Leaking", ani.Text);
    }

    [Fact]
    public async Task A_back_room_appears_in_every_choice_once_it_exists()
    {
        var (ani, business) = await ShopAsync("Toko Dua Rak");
        await ani.GoAsync(business + "/issue");
        Assert.Null(ani.Page.QuerySelector("select#Site"));
        await ani.GoAsync(business + "/sites");
        var add = ani.Page.QuerySelectorAll("form").Select(f => f.GetAttribute("action") ?? "").Single(a => a.EndsWith("/places"));
        await ani.SubmitAsync(add, ("PlaceCode", "back room"), ("PlaceName", "Back room"));
        Assert.Contains("Use 1 to 12 letters", ani.Text);
        await ani.SubmitAsync(add, ("PlaceCode", "back"), ("PlaceName", "Back room"));
        Assert.Contains("Storage place added.", ani.Text);

        await ani.GoAsync(business + "/stock?find=001200");
        await ani.SubmitAsync(ani.Path.Split('?')[0] + "/correct", ("Counted", "20"), ("Reason", "Opening"));
        await ani.GoAsync(business + "/moves");
        string To(string select, string text) => ani.Page.QuerySelectorAll($"{select} option").Single(o => o.TextContent.EndsWith(text)).GetAttribute("value")!;
        await ani.SubmitAsync(business + "/moves", ("Site", To("#Site", "Main shelf")), ("To", To("#To", "Main shelf")));
        Assert.Contains("Choose a different place.", ani.Text);
        await ani.SubmitAsync(business + "/moves", ("Site", To("#Site", "Main shelf")), ("To", To("#To", "Back room")));
        var draft = ani.Path;
        await ani.SubmitAsync(draft + "/scan", ("Text", "001200"));
        await ani.SubmitAsync(draft + "/quantities", (ani.Page.QuerySelector(".lines input")!.GetAttribute("name")!, "1"), ("Next", "review"));
        Assert.Contains("12 pieces to Back room", ani.Text);
        Assert.Contains("Available at Main shelf before and after", ani.Page.QuerySelector("thead")!.TextContent);
        await ani.SubmitAsync(draft + "/confirm");
        Assert.Contains("Main shelf to Back room", ani.Text);
        await ani.GoAsync(business + "/stock?find=001200");
        Assert.Equal("20 pieces available", ani.Page.QuerySelector(".tray h2")!.TextContent);
        await ani.ClickAsync("Back room");
        Assert.Contains("What changed: Back room", ani.Text);
        Assert.Contains("+12", ani.Text);
        await ani.GoAsync(business + "/issue");
        Assert.NotNull(ani.Page.QuerySelector("select#Site"));
        Assert.Contains("JKT · Back room", ani.Text);
    }

    [Fact]
    public async Task Goods_travel_to_another_site_and_the_receiver_counts_them()
    {
        var (ani, business) = await ShopAsync("Toko Kirim");
        await TurnOnAsync(ani, business, "transfers");
        await ani.GoAsync(business + "/stock?find=001200");
        await ani.SubmitAsync(ani.Path.Split('?')[0] + "/correct", ("Counted", "50"), ("Reason", "Opening"));
        await ani.GoAsync(business + "/sites");
        await ani.SubmitAsync(business + "/sites", ("Code", "BDG"), ("Name", "Bandung"));

        await ani.GoAsync(business + "/moves");
        string Value(string select, string text) => ani.Page.QuerySelectorAll($"{select} option").Single(o => o.TextContent.Contains(text)).GetAttribute("value")!;
        await ani.SubmitAsync(business + "/moves", ("Site", Value("#Site", "Main shop")), ("To", Value("#To", "Bandung, another site")));
        Assert.Equal("What are you sending?", ani.Heading);
        var draft = ani.Path;
        await ani.SubmitAsync(draft + "/scan", ("Text", "001200"));
        await ani.SubmitAsync(draft + "/quantities", (ani.Page.QuerySelector(".lines input")!.GetAttribute("name")!, "2"), ("Next", "review"));
        Assert.Contains("24 pieces on the way to Bandung", ani.Text);
        await ani.SubmitAsync(draft + "/confirm");
        Assert.Contains("Sent. The goods left your shelf", ani.Text);
        var transfer = ani.Path.Split('?')[0];

        await ani.GoAsync(business + "/today");
        await ani.ClickAsync("Receive the goods from Main shop");
        await ani.SubmitAsync(transfer + "/receive");
        var arrival = ani.Path;
        Assert.Contains("24 pieces still on the way", ani.Text);
        Assert.Equal("", ani.Page.QuerySelector(".lines input")!.GetAttribute("value") ?? "");
        await ani.SubmitAsync(arrival + "/quantities", (ani.Page.QuerySelector(".lines input")!.GetAttribute("name")!, "1"), ("Next", "review"));
        await ani.SubmitAsync(arrival + "/confirm");
        await ani.ClickAsync("Transfer TRF-0001");
        Assert.Contains("Arrival ARR-0001", ani.Text);
        await ani.SubmitAsync(transfer + "/write-off", ("LossReason", ""));
        Assert.Contains("Write how you checked this", ani.Text);
        await ani.SubmitAsync(transfer + "/write-off", ("LossReason", "Fell off the truck"));
        Assert.Contains("Finished. Every piece is accounted for.", ani.Text);
        Assert.Contains("12 written off", ani.Text);
        await ani.GoAsync(business + "/stock/check");
        Assert.Contains("item positions agree", ani.Text);
    }

    [Fact]
    public async Task An_order_is_sent_received_in_part_and_closed_short()
    {
        var (ani, business) = await ShopAsync("Toko Pesan");
        await TurnOnAsync(ani, business, "purchasing");
        await ani.GoAsync(business + "/orders");
        await ani.SubmitAsync(business + "/orders", ("Supplier", "Toko Sumber"));
        var order = ani.Path;
        await ani.SubmitAsync(order + "/scan", ("Text", "001200"));
        Assert.Contains("Added. Enter how many.", ani.Text);
        string Field(string start) => ani.Page.QuerySelector($".lines input[name^='{start}']")!.GetAttribute("name")!;
        await ani.SubmitAsync(order + "/save", (Field("q-"), "10"), (Field("p-"), "36.000x"), ("Next", "send"));
        Assert.Contains("Write the number as", ani.Text);
        Assert.Equal("36.000x", ani.Page.QuerySelector($"input[name='{Field("p-")}']")!.GetAttribute("value"));
        await ani.SubmitAsync(order + "/save", (Field("p-"), "36.000"), ("Next", "send"));
        Assert.Contains("Marked as sent.", ani.Text);
        Assert.Contains("IDR 360.000", ani.Text);
        await ani.ClickAsync("Print or save for the supplier");
        Assert.Equal("Purchase order PO-0001", ani.Heading);
        Assert.Contains("10 Dus × 12", ani.Text);

        await ani.GoAsync(business + "/receive");
        await ani.ClickAsync("Toko Sumber");
        Assert.Null(ani.Page.QuerySelector("#Supplier"));
        await ani.SubmitAsync(business + "/receive", ("SlipNo", ""));
        Assert.Contains("Copy the number from the slip", ani.Text);
        Assert.Contains("PO-0001", ani.Text);
        await ani.SubmitAsync(business + "/receive", ("SlipNo", "SJ-1"));
        var draft = ani.Path;
        Assert.Contains("120 pieces still due on the order", ani.Text);
        await ani.SubmitAsync(draft + "/quantities", (Field("q-"), "11"), ("Next", "review"));
        Assert.Contains("This is more than is left", ani.Text);
        await ani.ClickAsync("Edit quantities");
        await ani.SubmitAsync(draft + "/quantities", (Field("q-"), "8"), ("Next", "review"));
        await ani.SubmitAsync(draft + "/confirm");
        await ani.ClickAsync("Order PO-0001");
        Assert.Contains("24 pieces", ani.Text);
        await ani.SubmitAsync(order + "/close-short", ("Short", "24"), ("ShortReason", "Out of production"));
        Assert.Contains("Everything was delivered or closed.", ani.Text);
        Assert.Contains("24 will not come", ani.Text);
        await ani.GoAsync(business + "/suppliers");
        Assert.Contains("Toko Sumber", ani.Text);
    }

    [Fact]
    public async Task A_shirt_comes_back_and_is_exchanged_for_another_size()
    {
        var (ani, business) = await app.OwnerAsync("Ani", "Toko Baju", "clothing");
        await ani.GoAsync(business + "/catalog/new");
        await ani.SubmitAsync(business + "/catalog/new", ("Name", "Kaos polos"), ("Code", "KAOS"), ("size", "M, L"), ("color", "Merah"));
        foreach (var size in new[] { "M", "L" })
        {
            await ani.GoAsync($"{business}/stock?find=KAOS-{size}-MERAH");
            await ani.SubmitAsync(ani.Path.Split('?')[0] + "/correct", ("Counted", "5"), ("Reason", "Opening"));
        }
        const string medium = "KAOS-M-MERAH", large = "KAOS-L-MERAH";

        await ani.GoAsync(business + "/issue");
        await ani.SubmitAsync(business + "/issue", ("Reason", "sale"));
        var issue = ani.Path;
        await ani.SubmitAsync(issue + "/scan", ("Text", medium));
        await ani.SubmitAsync(issue.Split('?')[0] + "/quantities", (ani.Page.QuerySelector(".lines input")!.GetAttribute("name")!, "2"), ("Next", "review"));
        await ani.SubmitAsync(issue.Split('?')[0] + "/confirm");

        await ani.GoAsync(business + "/returns?find=" + medium);
        Assert.Contains("Kaos polos, size M, color Merah", ani.Text);
        await ani.ClickAsync("OUT-0001");
        var sale = ani.Path.Split('?')[0].Split('#')[0];
        await ani.SubmitAsync(sale + "/return", ("ReturnReason", ""));
        Assert.Contains("Write why the customer brought it back", ani.Text);
        await ani.SubmitAsync(sale + "/return", ("ReturnReason", "Too small"));
        Assert.Contains("2 pieces of this sale can come back", ani.Text);
        var draft = ani.Path;
        await ani.SubmitAsync(draft + "/quantities", (ani.Page.QuerySelector(".lines input")!.GetAttribute("name")!, "1"), ("Next", "review"));
        Assert.Contains("1 piece set aside to be checked", ani.Text);
        await ani.SubmitAsync(draft + "/confirm");
        var back = ani.Path.Split('?')[0];
        await ani.SubmitAsync(back + "/exchange", ("Wanted", "kaos"));
        Assert.Contains("No active item is called kaos", ani.Text);
        await ani.SubmitAsync(back + "/exchange", ("Wanted", large));
        Assert.Contains("The replacement is here", ani.Text);
        Assert.Contains("size L", ani.Text);
        var exchange = ani.Path;
        await ani.SubmitAsync(exchange + "/hand-over");
        var handOver = ani.Path;
        await ani.GoAsync(handOver + "/review");
        await ani.SubmitAsync(handOver + "/confirm");
        await ani.ClickAsync("exchange EXC-0001");
        Assert.Contains("Finished", ani.Text);
        await ani.GoAsync(business + "/set-aside");
        Assert.Contains("1 piece, Kaos polos, size M, color Merah", ani.Text);
    }

    [Fact]
    public async Task A_count_below_a_promise_is_settled_page_by_page()
    {
        var (ani, business) = await ShopAsync("Toko Kurang");
        await TurnOnAsync(ani, business, "reservations");
        await ani.GoAsync(business + "/stock?find=001200");
        var item = ani.Path.Split('?')[0];
        await ani.SubmitAsync(item + "/correct", ("Counted", "10"), ("Reason", "Opening"));
        await ani.GoAsync(business + "/reservations");
        await ani.SubmitAsync(business + "/reservations", ("Party", "Bu Rina"));
        var draft = ani.Path;
        await ani.SubmitAsync(draft + "/scan", ("Text", "aa-01"));
        await ani.SubmitAsync(draft + "/lines", ("Pack", ani.Page.QuerySelector(".offers button")!.GetAttribute("value")!));
        await ani.SubmitAsync(draft + "/quantities", (ani.Page.QuerySelector(".lines input")!.GetAttribute("name")!, "6"), ("Next", "review"));
        await ani.SubmitAsync(draft + "/confirm");
        var hold = ani.Path.Split('?')[0];

        await ani.GoAsync(business + "/counts");
        await ani.SubmitAsync(business + "/counts");
        var count = ani.Path.Split('?')[0];
        async Task CountAsync(string pieces)
        {
            var fields = ani.Page.QuerySelectorAll(".amounts input").Select(i => i.GetAttribute("name")!).ToList();
            await ani.SubmitAsync(count + "/amounts", (fields[0], ""), (fields[1], pieces), ("Next", "submit"));
        }
        await CountAsync("4");
        Assert.Contains("Fewer goods than were promised", ani.Text);
        Assert.Contains("4 found, 6 promised, 2 at risk", ani.Text);
        Assert.Null(ani.Page.QuerySelector($"form[action='{count}/approve']"));
        await ani.GoAsync(item);
        Assert.Contains("Sales are stopped here", ani.Text);
        Assert.Equal("0 pieces available", ani.Page.QuerySelector(".tray h2")!.TextContent);
        await ani.ClickAsync("Settle it");
        await ani.ClickAsync("Bu Rina");
        await ani.SubmitAsync(hold + "/release", (ani.Page.QuerySelector($"form[action='{hold}/release'] input[name^='q-']")!.GetAttribute("name")!, "2"), ("ReleaseReason", "Shelf has only four"));
        await ani.GoAsync(count + "/review");
        Assert.Contains("Count again before you correct", ani.Text);
        await ani.SubmitAsync(count + "/again");
        Assert.Contains("Count 1 items again.", ani.Text);
        await CountAsync("4");
        await ani.SubmitAsync(count + "/approve", ("Reason", "Six are missing"));
        Assert.Contains("Stock was corrected", ani.Text);
        await ani.GoAsync(item);
        Assert.DoesNotContain("Sales are stopped here", ani.Text);
        Assert.Contains("4 pieces on the shelf, 4 reserved", ani.Text);
    }

    [Fact]
    public async Task A_low_item_becomes_a_line_on_a_draft_order()
    {
        var (ani, business) = await ShopAsync("Toko Menipis");
        await TurnOnAsync(ani, business, "purchasing");
        await ani.GoAsync(business + "/reorder");
        Assert.Contains("No limits are set yet", ani.Text);
        await ani.GoAsync(business + "/suppliers");
        await ani.SubmitAsync(business + "/suppliers", ("SupplierName", "Toko Sumber"), ("LeadDays", "2"));
        Assert.Contains("delivers in about 2 days", ani.Text);
        await ani.GoAsync(business + "/stock?find=001200");
        var item = ani.Path.Split('?')[0];
        await ani.SubmitAsync(item + "/correct", ("Counted", "22"), ("Reason", "Opening"));
        await ani.GoAsync(item);
        await ani.SubmitAsync(item + "/limits", ("Minimum", "25"), ("Target", "20"));
        Assert.Contains("not below the limit", ani.Text);
        Assert.Equal("20", ani.Page.QuerySelector("#Target")!.GetAttribute("value"));
        await ani.SubmitAsync(item + "/limits", ("Minimum", "25"), ("Target", "60"), ("Supplier", ani.Page.QuerySelectorAll("#limit-supplier option").Single(o => o.TextContent == "Toko Sumber").GetAttribute("value")!));
        Assert.Contains("Low-stock limits: 25 to 60", ani.Text);

        await ani.GoAsync(business + "/today");
        await ani.ClickAsync("1 items are running low");
        Assert.Contains("Buy 4 Dus (48 pieces) from Toko Sumber", ani.Text);
        Assert.Contains("10 pieces more than your target of 60", ani.Text);
        await ani.SubmitAsync(ani.Page.QuerySelectorAll("form").Select(f => f.GetAttribute("action") ?? "").Single(a => a.EndsWith("/order")));
        Assert.Equal("Order PO-0001", ani.Heading);
        Assert.Equal("4", ani.Page.QuerySelector(".lines input[name^='q-']")!.GetAttribute("value"));
        await ani.GoAsync(business + "/reorder");
        Assert.Contains("On an order that is not sent yet:", ani.Text);
        await ani.ClickAsync("PO-0001");
        Assert.Equal("Order PO-0001", ani.Heading);
    }

    [Fact]
    public async Task A_number_is_followed_through_the_reports_and_taken_along_as_a_file()
    {
        var (ani, business) = await ShopAsync("Toko Laporan");
        await ani.GoAsync(business + "/receive");
        await ani.SubmitAsync(business + "/receive", ("Supplier", "Toko Sumber"), ("SlipNo", "SJ-1"));
        await ani.SubmitAsync(ani.Path + "/scan", ("Text", "001200"));
        await ani.SubmitAsync(ani.Path.Split('?')[0] + "/quantities", (ani.Page.QuerySelector(".lines input[name^='q-']")!.GetAttribute("name")!, "3"), ("Next", "review"));
        await ani.SubmitAsync(ani.Page.QuerySelectorAll("form").Select(f => f.GetAttribute("action") ?? "").First(a => a.EndsWith("/confirm")));
        await ani.GoAsync(business + "/more");
        await ani.ClickAsync("Reports");
        await ani.ClickAsync("Stock statement");
        Assert.Equal("36 pieces", ani.Page.QuerySelector("tbody tr td:last-child")!.TextContent);
        await ani.ClickAsync("Baterai AA");
        Assert.Equal("Changes: Baterai AA", ani.Heading);
        Assert.Contains("0 pieces at the start, 36 pieces at the end.", ani.Text);
        Assert.Contains("+36 pieces", ani.Text);
        await ani.SubmitAsync(ani.Path.Split('?')[0] + "/download");
        Assert.Equal((HttpStatusCode.OK, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", true), (ani.Status, ani.Response.Content.Headers.ContentType!.MediaType, ani.Response.Headers.CacheControl!.NoStore));
        Assert.Matches("^every-change-jkt-.*xlsx$", ani.Response.Content.Headers.ContentDisposition!.FileNameStar);
        await ani.GoAsync(business + "/history");
        Assert.Contains("Downloaded a report: Every change", ani.Text);
        Assert.Contains("Item: AA-01", ani.Text);

        // An unreadable filter shows the usual period and says so. Nothing found is said in words.
        await ani.GoAsync(business + "/reports/statement?from=kemarin&find=tidakada");
        Assert.Contains("Only tidakada.", ani.Text);
        Assert.Contains("Nothing matches these filters.", ani.Text);
        foreach (var report in new[] { "stock", "slow", "deliveries", "corrections", "changes", "exceptions" })
        {
            await ani.GoAsync($"{business}/reports/{report}");
            Assert.Equal(HttpStatusCode.OK, ani.Status);
        }

        var sari = await app.SignedUpAsync("Sari");
        await ani.GoAsync(business + "/people");
        await ani.SubmitAsync(business + "/people/invite", ("Email", sari.Email), ("Role", ani.Page.QuerySelectorAll("#Role option").Single(o => o.TextContent == "Stock clerk").GetAttribute("value")!), ("Site", "all"));
        await sari.GoAsync(app.Mail.LinkFor(sari.Email));
        await sari.SubmitAsync(sari.Path);
        await sari.GoAsync(business + "/reports/stock");
        Assert.Contains("36 pieces", sari.Text);
        Assert.DoesNotContain("Download", sari.Text);
        var token = sari.Page.QuerySelector("input[name=__RequestVerificationToken]")!.GetAttribute("value")!;
        await sari.PostAsync(business + "/reports/stock/download", [new("__RequestVerificationToken", token)]);
        Assert.Equal(HttpStatusCode.Forbidden, sari.Status);
    }

    [Fact]
    public async Task An_owner_pauses_the_shop_takes_the_data_along_and_resumes()
    {
        var (ani, business) = await ShopAsync("Toko Jeda");
        await ani.GoAsync(business + "/settings");
        await ani.ClickAsync("Pause the business, or take all data along");
        await ani.SubmitAsync(business + "/leaving/pause");
        Assert.Contains("Paused. Nobody can change anything until you resume.", ani.Text);
        await ani.GoAsync(business + "/today");
        Assert.Contains("You can look at everything, but nobody can change anything. Resume the business", ani.Text);
        await ani.GoAsync(business + "/receive");
        await ani.SubmitAsync(business + "/receive", ("Supplier", "Toko Sumber"), ("SlipNo", "SJ-1"));
        Assert.Equal(("Not saved", HttpStatusCode.Forbidden), (ani.Heading, ani.Status));
        Assert.Contains("What you typed was not saved.", ani.Text);
        await ani.ClickAsync("Resume the business");
        await ani.SubmitAsync(business + "/leaving/download");
        Assert.Equal((HttpStatusCode.OK, "application/zip", true), (ani.Status, ani.Response.Content.Headers.ContentType!.MediaType, ani.Response.Headers.CacheControl!.NoStore));
        await ani.GoAsync(business + "/leaving");
        await ani.SubmitAsync(business + "/leaving/resume");
        Assert.Contains("Resumed. Everybody can work again.", ani.Text);
        await ani.GoAsync(business + "/today");
        Assert.DoesNotContain("Paused", ani.Text);
    }

    [Fact]
    public async Task On_a_shared_station_the_next_operator_sees_no_prices_and_inherits_no_draft()
    {
        var (ani, business) = await ShopAsync("Toko Bergantian");
        await TurnOnAsync(ani, business, "purchasing", "reservations");
        await ani.GoAsync(business + "/orders");
        await ani.SubmitAsync(business + "/orders", ("Supplier", "Toko Sumber"));
        var order = ani.Path;
        await ani.SubmitAsync(order + "/scan", ("Text", "001200"));
        await ani.SubmitAsync(order + "/save", (ani.Page.QuerySelector(".lines input[name^='q-']")!.GetAttribute("name")!, "10"), (ani.Page.QuerySelector(".lines input[name^='p-']")!.GetAttribute("name")!, "36.000"), ("Next", "send"));
        Assert.Contains("36.000", ani.Text);
        await ani.GoAsync(business + "/receive?order=" + order.Split('/')[^1].Split('?')[0]);
        await ani.SubmitAsync(business + "/receive", ("SlipNo", "SJ-1"));
        var draft = ani.Path;

        var citra = await app.SignedUpAsync("Citra");
        await ani.GoAsync(business + "/people");
        await ani.SubmitAsync(business + "/people/invite", ("Email", citra.Email), ("Role", ani.Page.QuerySelectorAll("#Role option").Single(o => o.TextContent == "Stock clerk").GetAttribute("value")!), ("Site", "all"));
        await citra.GoAsync(app.Mail.LinkFor(citra.Email));
        await citra.SubmitAsync(citra.Path);

        // Ani locks the station. Citra signs in on the same browser and opens the addresses that are still in its history.
        await ani.GoAsync(business + "/today");
        await ani.SubmitAsync("/lock");
        await ani.GoAsync(order);
        Assert.StartsWith("/sign-in", ani.Path);
        ani.Email = citra.Email;
        await ani.SignInAsync();
        await ani.GoAsync(order);
        Assert.Contains("10 Dus × 12", ani.Text);
        Assert.DoesNotContain("36.000", ani.Page.DocumentElement.OuterHtml);
        await ani.GoAsync(order + "/paper");
        Assert.DoesNotContain("IDR", ani.Page.DocumentElement.OuterHtml);
        await ani.GoAsync(draft);
        Assert.Contains("Ani is working on this", ani.Text);
        Assert.Null(ani.Page.QuerySelector($"form[action='{draft}/quantities']"));
        await ani.SubmitAsync(draft + "/take-over", ("TakeOverReason", "Ani went home"));
        Assert.Contains("This draft is yours now.", ani.Text);
        await ani.GoAsync(business + "/reservations");
        Assert.Equal(HttpStatusCode.Forbidden, ani.Status);
        await ani.GoAsync(business + "/reorder");
        Assert.Equal(HttpStatusCode.Forbidden, ani.Status);
    }

    private static async Task TurnOnAsync(Browser browser, string business, params string[] modules)
    {
        await browser.GoAsync(business + "/settings");
        var on = browser.Page.QuerySelectorAll("input[name=Module]").Where(i => i.HasAttribute("checked")).Select(i => i.GetAttribute("value")!).Union(modules);
        await browser.SubmitAsync(business + "/settings/preview", [.. on.Select(m => ("Module", m))]);
        await browser.SubmitAsync(business + "/settings/publish");
        Assert.Contains("Settings published.", browser.Text);
    }

    private async Task<(Browser, string)> ShopAsync(string name)
    {
        var (ani, business) = await app.OwnerAsync("Ani", name);
        await ani.GoAsync(business + "/catalog/new");
        await ani.SubmitAsync(business + "/catalog/new", ("Name", "Baterai AA"), ("Code", "AA-01"), ("PackLabel", "Dus"), ("PackFactor", "12"), ("PackCode", "001200"));
        return (ani, business);
    }
}

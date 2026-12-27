using AdaStok.Core.Access;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Tenancy;

namespace AdaStok.Tests;

public sealed class AccessTests(TestDatabase db)
{
    [Fact]
    public async Task Suspending_a_person_blocks_their_next_operation()
    {
        var ani = await db.NewPersonAsync("Ani");
        var a = await db.NewBusinessAsync(ani);
        var citra = await db.JoinAsync(ani, a, "Citra", Roles.Clerk);
        Assert.True((await db.Workspaces.TodayAsync(citra.Caller, a, null)).Result.Ok);

        Assert.True((await db.People.SetActiveAsync(ani.Caller, a, await db.MemberIdAsync(ani, a, citra), false)).Result.Ok);

        Expect.Fails(await db.Workspaces.TodayAsync(citra.Caller, a, null), "not_found");
        Assert.Empty(await db.Gate.WorkspacesAsync(citra.Caller.UserId));
    }

    [Fact]
    public async Task Suspension_waits_for_the_persons_running_operation()
    {
        var ani = await db.NewPersonAsync("Ani");
        var a = await db.NewBusinessAsync(ani);
        var citra = await db.JoinAsync(ani, a, "Citra", Roles.Clerk);
        var member = await db.MemberIdAsync(ani, a, citra);
        var (inside, finish) = (new TaskCompletionSource(), new TaskCompletionSource());

        var running = db.Gate.RunAsync<bool>(citra.Caller, a, Needs.Membership, async scope =>
        {
            inside.SetResult();
            await finish.Task;
            scope.Audit("test.finished", "running");
            return true;
        });
        await inside.Task;
        var suspension = db.People.SetActiveAsync(ani.Caller, a, member, false);
        Assert.NotSame(suspension, await Task.WhenAny(suspension, Task.Delay(300)));
        finish.SetResult();

        Assert.True((await running).Result.Ok);
        Assert.True((await suspension).Result.Ok);
        Expect.Fails(await db.Workspaces.TodayAsync(citra.Caller, a, null), "not_found");
    }

    [Fact]
    public async Task Staff_get_a_refusal_that_names_who_can_help_and_an_owner_role_needs_two_step_sign_in()
    {
        var ani = await db.NewPersonAsync("Ani");
        var a = await db.NewBusinessAsync(ani);
        var citra = await db.JoinAsync(ani, a, "Citra", Roles.Clerk);

        var refused = await db.People.ListAsync(citra.Caller, a);
        Expect.Fails(refused, "permission_needed");
        Assert.Equal(["Ani"], refused.Result.Error!.Names);
        Assert.NotNull(refused.Shell);

        var oneStep = await db.Workspaces.TodayAsync(ani.Caller with { SecondStep = false }, a, null);
        Expect.Fails(oneStep, "second_step_required");
        Assert.Null(oneStep.Shell);
    }

    [Fact]
    public async Task A_person_sees_only_their_assigned_sites()
    {
        var ani = await db.NewPersonAsync("Ani");
        var a = await db.NewBusinessAsync(ani);
        var bandung = (await db.Sites.AddAsync(ani.Caller, a, "BDG", "Bandung")).Result.Value;
        var jakarta = (await db.Sites.ListAsync(ani.Caller, a)).Result.Value.Sites.Single(s => s.Code == "JKT").Id;
        var citra = await db.JoinAsync(ani, a, "Citra", Roles.Clerk, bandung);

        var today = await db.Workspaces.TodayAsync(citra.Caller, a, null);
        Assert.Equal("BDG", Assert.Single(today.Shell!.Sites).Code);
        Assert.Equal("BDG", today.Result.Value.Site!.Code);
        Expect.Fails(await db.Workspaces.TodayAsync(citra.Caller, a, jakarta), "not_found");

        async Task<bool> MayReceive(Guid site) => (await db.Gate.RunAsync<bool>(citra.Caller, a, new(Permissions.Receive, Reach.Site, site), _ => Task.FromResult<Core.Outcome<bool>>(true))).Result.Ok;
        Assert.True(await MayReceive(bandung));
        Assert.False(await MayReceive(jakarta));

        // Closing a site ends the access it carried.
        Assert.True((await db.Sites.SetActiveAsync(ani.Caller, a, bandung, false)).Result.Ok);
        Assert.False(await MayReceive(bandung));
        Assert.Empty((await db.Workspaces.TodayAsync(citra.Caller, a, null)).Result.Value.Roles);
    }

    [Fact]
    public async Task The_last_active_owner_cannot_be_removed()
    {
        var ani = await db.NewPersonAsync("Ani");
        var a = await db.NewBusinessAsync(ani);
        var self = (await db.People.ListAsync(ani.Caller, a)).Result.Value.People.Single();

        Expect.Fails(await db.People.SetActiveAsync(ani.Caller, a, self.Id, false), "last_owner");
        Expect.Fails(await db.People.EndAssignmentAsync(ani.Caller, a, self.Assignments[0].Id), "last_owner");
        Assert.True((await db.People.ListAsync(ani.Caller, a)).Result.Value.People.Single().Active);
    }

    [Fact]
    public async Task Two_owners_suspending_each_other_at_once_leaves_one()
    {
        for (var round = 0; round < 5; round++)
        {
            var ani = await db.NewPersonAsync("Ani");
            var a = await db.NewBusinessAsync(ani);
            var budi = await db.JoinAsync(ani, a, "Budi", Roles.Owner);
            var (aniId, budiId) = (await db.MemberIdAsync(ani, a, ani), await db.MemberIdAsync(ani, a, budi));

            var results = await Task.WhenAll(
                db.People.SetActiveAsync(ani.Caller, a, budiId, false),
                db.People.SetActiveAsync(budi.Caller, a, aniId, false));

            Assert.Equal(1, results.Count(r => r.Result.Ok));
            Assert.Equal("not_found", results.Single(r => !r.Result.Ok).Result.Error!.Code);
        }
    }

    [Fact]
    public async Task Separate_review_needs_two_reviewers_and_keeps_counting_apart()
    {
        var ani = await db.NewPersonAsync("Ani");
        var a = await db.NewBusinessAsync(ani, template: "wholesale");
        var settings = (await db.Settings.GetAsync(ani.Caller, a)).Result.Value;
        var review = settings.Current with { SeparateReviewer = true };
        Expect.Fails(await db.Settings.PublishAsync(ani.Caller, a, 1, review), "reviewers_needed");

        var dewi = await db.JoinAsync(ani, a, "Dewi", Roles.Manager);
        Assert.Equal(2, (await db.Settings.PublishAsync(ani.Caller, a, 1, review)).Result.Value);

        var dewiId = await db.MemberIdAsync(ani, a, dewi);
        Expect.Fails(await db.People.SetActiveAsync(ani.Caller, a, dewiId, false), "reviewers_needed");
        var both = await db.People.AssignAsync(ani.Caller, a, dewiId, await db.RoleAsync(ani, a, Roles.Clerk), null);
        Expect.Fails(both, "incompatible_duties");
        Assert.Equal(["Dewi"], both.Result.Error!.Names);
    }

    [Fact]
    public async Task An_owner_role_cannot_be_limited_to_one_site()
    {
        var ani = await db.NewPersonAsync("Ani");
        var a = await db.NewBusinessAsync(ani);
        var site = (await db.Sites.ListAsync(ani.Caller, a)).Result.Value.Sites[0].Id;
        Expect.Fails(await db.People.InviteAsync(ani.Caller, a, "x@example.test", await db.RoleAsync(ani, a, Roles.Owner), site), "role_needs_all_sites");
    }

    [Fact]
    public async Task Submitting_the_new_business_form_twice_creates_one()
    {
        var ani = await db.NewPersonAsync("Ani");
        var form = new NewBusiness(Guid.NewGuid(), "Toko Dua Klik", "retail", "IDR", "Asia/Jakarta", "id-ID", "JKT", "Jakarta");
        var ids = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => db.Workspaces.CreateAsync(ani.Caller.UserId, ani.Name, ani.Email, form)));
        Assert.Single(ids.Select(i => i.Value).Distinct());
        Assert.Single(await db.Gate.WorkspacesAsync(ani.Caller.UserId));

        // The same form key from another account cannot reach the first business.
        var budi = await db.NewPersonAsync("Budi");
        Assert.NotEqual(ids[0].Value, (await db.Workspaces.CreateAsync(budi.Caller.UserId, budi.Name, budi.Email, form)).Value);
    }
}

public sealed class InvitationTests(TestDatabase db)
{
    [Fact]
    public async Task An_invitation_works_once_and_only_for_the_invited_address()
    {
        var (ani, budi, eko) = (await db.NewPersonAsync("Ani"), await db.NewPersonAsync("Budi"), await db.NewPersonAsync("Eko"));
        var a = await db.NewBusinessAsync(ani, "Toko Undang");
        var token = (await db.People.InviteAsync(ani.Caller, a, budi.Email.ToUpperInvariant(), await db.RoleAsync(ani, a, Roles.Clerk), null)).Result.Value;

        Assert.Equal("Toko Undang", (await db.People.OpenAsync(token)).Value.BusinessName);
        Expect.Fails(await db.People.AcceptAsync(token, eko.Caller.UserId, eko.Name, eko.Email), "invitation_other_email");
        Assert.Equal(a, (await db.People.AcceptAsync(token, budi.Caller.UserId, budi.Name, budi.Email)).Value);
        Expect.Fails(await db.People.AcceptAsync(token, budi.Caller.UserId, budi.Name, budi.Email), "invitation_gone");
    }

    [Fact]
    public async Task Accepting_twice_at_once_joins_once()
    {
        var (ani, budi) = (await db.NewPersonAsync("Ani"), await db.NewPersonAsync("Budi"));
        var a = await db.NewBusinessAsync(ani);
        var token = (await db.People.InviteAsync(ani.Caller, a, budi.Email, await db.RoleAsync(ani, a, Roles.Clerk), null)).Result.Value;
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => db.People.AcceptAsync(token, budi.Caller.UserId, budi.Name, budi.Email)));
        Assert.Equal(1, results.Count(r => r.Ok));
        Assert.Single((await db.People.ListAsync(ani.Caller, a)).Result.Value.People, p => p.Email == budi.Email && p.Assignments.Count == 1);
    }

    [Fact]
    public async Task Replaced_revoked_altered_and_expired_links_stop_working()
    {
        var (ani, budi) = (await db.NewPersonAsync("Ani"), await db.NewPersonAsync("Budi"));
        var a = await db.NewBusinessAsync(ani);
        var role = await db.RoleAsync(ani, a, Roles.Clerk);
        var first = (await db.People.InviteAsync(ani.Caller, a, budi.Email, role, null)).Result.Value;
        var second = (await db.People.InviteAsync(ani.Caller, a, budi.Email, role, null)).Result.Value;
        Expect.Fails(await db.People.OpenAsync(first), "invitation_gone");
        Expect.Fails(await db.People.OpenAsync(second[..^4] + "AAAA"), "invitation_gone");
        Expect.Fails(await db.People.OpenAsync($"{Guid.NewGuid():N}.{second.Split('.')[1]}"), "invitation_gone");
        Expect.Fails(await db.People.OpenAsync("not-a-link"), "invitation_gone");
        Expect.Fails(await db.People.OpenAsync(null), "invitation_gone");

        using (db.Clock.AheadBy(TimeSpan.FromDays(8)))
            Expect.Fails(await db.People.OpenAsync(second), "invitation_gone");

        var invitation = Assert.Single((await db.People.ListAsync(ani.Caller, a)).Result.Value.Invitations);
        Assert.True((await db.People.RevokeInvitationAsync(ani.Caller, a, invitation.Id)).Result.Ok);
        Expect.Fails(await db.People.OpenAsync(second), "invitation_gone");
    }

    [Fact]
    public async Task A_suspended_person_cannot_return_through_an_old_invitation()
    {
        var ani = await db.NewPersonAsync("Ani");
        var a = await db.NewBusinessAsync(ani);
        var citra = await db.JoinAsync(ani, a, "Citra", Roles.Clerk);
        var token = (await db.People.InviteAsync(ani.Caller, a, citra.Email, await db.RoleAsync(ani, a, Roles.Counter), null)).Result.Value;
        await db.People.SetActiveAsync(ani.Caller, a, await db.MemberIdAsync(ani, a, citra), false);
        Expect.Fails(await db.People.AcceptAsync(token, citra.Caller.UserId, citra.Name, citra.Email), "membership_suspended");
    }
}

public sealed class SettingsTests(TestDatabase db)
{
    [Fact]
    public async Task Publishing_adds_a_revision_and_restoring_adds_another()
    {
        var ani = await db.NewPersonAsync("Ani");
        var a = await db.NewBusinessAsync(ani);
        var original = (await db.Settings.GetAsync(ani.Caller, a)).Result.Value.Current;

        Assert.Equal(2, (await db.Settings.PublishAsync(ani.Caller, a, 1, original with { TimeZone = "Asia/Makassar" })).Result.Value);
        var restore = (await db.Settings.PreviewRestoreAsync(ani.Caller, a, 1)).Result.Value;
        Assert.Equal(new SettingChange("TimeZone", "Asia/Makassar", "Asia/Jakarta"), Assert.Single(restore.Changes));
        Assert.Equal(3, (await db.Settings.PublishAsync(ani.Caller, a, 2, restore.Proposed, restoredFrom: 1)).Result.Value);

        var view = (await db.Settings.GetAsync(ani.Caller, a)).Result.Value;
        Assert.Equal("Asia/Jakarta", view.Current.TimeZone);
        Assert.Equal([3, 2, 1], view.History.Select(h => h.Revision));
        Assert.Equal(1, view.History[0].RestoredFrom);
    }

    [Fact]
    public async Task Only_one_of_two_edits_from_the_same_revision_is_published()
    {
        var ani = await db.NewPersonAsync("Ani");
        var a = await db.NewBusinessAsync(ani);
        var current = (await db.Settings.GetAsync(ani.Caller, a)).Result.Value.Current;
        var results = await Task.WhenAll(new[] { "Asia/Makassar", "Asia/Jayapura", "Asia/Singapore" }
            .Select(zone => db.Settings.PublishAsync(ani.Caller, a, 1, current with { TimeZone = zone })));
        Assert.Equal(1, results.Count(r => r.Result.Ok));
        Assert.All(results.Where(r => !r.Result.Ok), r => Expect.Fails(r, "settings_changed"));
    }

    [Fact]
    public async Task Unsafe_combinations_are_refused_and_change_nothing()
    {
        var ani = await db.NewPersonAsync("Ani");
        var a = await db.NewBusinessAsync(ani, template: "wholesale");
        var current = (await db.Settings.GetAsync(ani.Caller, a)).Result.Value.Current;
        BusinessSettings Without(string module) => current with { EnabledModules = [.. current.EnabledModules.Where(m => m != module)] };

        Expect.Fails(await db.Settings.PublishAsync(ani.Caller, a, 1, Without(Modules.DirectIssue)), "reservations_need_issue");
        Expect.Fails(await db.Settings.PublishAsync(ani.Caller, a, 1, Without(Modules.Catalog)), "catalog_required");
        Expect.Fails(await db.Settings.PublishAsync(ani.Caller, a, 1, current with { Currency = "XXX" }), "unknown_currency");
        Expect.Fails(await db.Settings.PublishAsync(ani.Caller, a, 1, current with { EnabledModules = [.. current.EnabledModules, "payroll"] }), "unknown_module");
        Assert.Equal(1, (await db.Settings.GetAsync(ani.Caller, a)).Result.Value.Revision);
    }

    [Fact]
    public async Task The_preview_names_the_people_whose_work_disappears_and_the_template_stays_fixed()
    {
        var ani = await db.NewPersonAsync("Ani");
        var a = await db.NewBusinessAsync(ani, template: "wholesale");
        await db.JoinAsync(ani, a, "Rina", Roles.Buyer);
        await db.JoinAsync(ani, a, "Citra", Roles.Counter);
        var current = (await db.Settings.GetAsync(ani.Caller, a)).Result.Value.Current;

        var preview = (await db.Settings.PreviewAsync(ani.Caller, a, current with { Template = "retail", EnabledModules = [.. current.EnabledModules.Where(m => m != Modules.Purchasing)] })).Result.Value;
        Assert.Equal(["Rina"], preview.AffectedPeople);
        Assert.Equal("wholesale", preview.Proposed.Template);
        Assert.Equal("module:purchasing", Assert.Single(preview.Changes).Field);
        Assert.Null(preview.Problem);
    }
}

public sealed class HistoryTests(TestDatabase db)
{
    [Fact]
    public async Task Changes_are_recorded_with_their_actor_and_refused_changes_are_not()
    {
        var ani = await db.NewPersonAsync("Ani");
        var a = await db.NewBusinessAsync(ani);
        await db.Sites.AddAsync(ani.Caller, a, "BDG", "Bandung");
        await db.Sites.AddAsync(ani.Caller, a, "BDG", "Again");
        var citra = await db.JoinAsync(ani, a, "Citra", Roles.Clerk);

        var events = (await db.History.ListAsync(ani.Caller, a, null)).Result.Value.Events;
        Assert.Equal(["person.joined", "person.invited", "site.added", "business.created"], events.Select(e => e.Action));
        Assert.Equal(("Citra", "clerk"), (events[0].Actor, events[0].Details["role"]));
        Expect.Fails(await db.History.ListAsync(citra.Caller, a, null), "permission_needed");
    }

    [Fact]
    public async Task Long_histories_are_paged_without_gaps()
    {
        var ani = await db.NewPersonAsync("Ani");
        var a = await db.NewBusinessAsync(ani);
        await db.Gate.RunAsync<bool>(ani.Caller, a, Needs.Membership, scope =>
        {
            for (var i = 0; i < 60; i++) scope.Audit("test.event", $"{i}");
            return Task.FromResult<Core.Outcome<bool>>(true);
        });
        var first = (await db.History.ListAsync(ani.Caller, a, null)).Result.Value;
        var second = (await db.History.ListAsync(ani.Caller, a, first.NextBefore)).Result.Value;
        Assert.Equal((50, 11), (first.Events.Count, second.Events.Count));
        Assert.Null(second.NextBefore);
        Assert.Equal(61, first.Events.Concat(second.Events).Select(e => e.Id).Distinct().Count());
    }
}

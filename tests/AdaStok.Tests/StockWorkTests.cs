using AdaStok.Core.Access;
using AdaStok.Core.Settings;
using AdaStok.Infrastructure.Stock;
using Npgsql;

namespace AdaStok.Tests;

public sealed class StockWorkTests(TestDatabase db)
{
    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7));

    [Fact]
    public async Task Three_boxes_in_and_five_pieces_out_leave_31_and_both_can_be_traced()
    {
        var shop = await ShopAsync(0);
        var receipt = await ReceiveAsync(shop, "S-1", ("AA-01", 12, "3"));
        var issue = await IssueAsync(shop, ("AA-01", 1, "5"));
        var stock = await shop.StockAsync("AA-01");
        Assert.Equal(31, stock.Stock!.Value.OnHand);
        Assert.Equal([(-5m, 31m, issue), (36m, 36m, receipt)], stock.Movements.Select(m => (m.Change, m.After, m.DocumentId)));
        var document = (await db.Stock.DocumentAsync(shop.Owner.Caller, shop.Id, receipt)).Result.Value;
        Assert.Equal(("Toko Sumber", "S-1", 3m, 12m, 36m), (document.Supplier, document.SlipNo, document.Lines[0].Entered, document.Lines[0].Factor, document.Lines[0].Change));
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task Sending_the_same_confirmation_again_has_one_effect_and_changing_it_is_refused()
    {
        var shop = await ShopAsync(30);
        var draft = await DraftAsync(shop, "S-1", ("AA-01", 12, "10"));
        var version = (await ViewAsync(shop, draft)).Version;
        var key = Guid.NewGuid();
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => db.Work.ConfirmAsync(shop.Owner.Caller, shop.Id, draft, version, key)));
        Assert.All(results, r => Assert.Equal(draft, r.Result.Value));
        Assert.Equal(150, await shop.OnHandAsync("AA-01"));

        Expect.Fails(await db.Work.ConfirmAsync(shop.Owner.Caller, shop.Id, draft, version + 1, key), "command_reused");
        Expect.Fails(await db.Work.ConfirmAsync(shop.Owner.Caller, shop.Id, draft, version, Guid.NewGuid()), "work_closed");
        // The same slip from the same supplier, written differently, leads back to the finished delivery.
        var again = (await db.Work.StartAsync(shop.Owner.Caller, shop.Id, new(DocumentKind.Receipt, shop.Site, Today, " toko  SUMBER ", " s-1 "))).Result.Value;
        Assert.Equal(new Started(draft, DocumentState.Posted, true), again);
        Assert.Equal(150, await shop.OnHandAsync("AA-01"));
    }

    [Fact]
    public async Task Two_people_starting_the_same_slip_work_on_one_draft()
    {
        var shop = await ShopAsync(0);
        var budi = await db.JoinAsync(shop.Owner, shop.Id, "Budi", Roles.Clerk);
        var started = await Task.WhenAll(new[] { shop.Owner, budi }.Select(p => db.Work.StartAsync(p.Caller, shop.Id, new(DocumentKind.Receipt, shop.Site, Today, "Toko Sumber", "S-9"))));
        Assert.Single(started.Select(s => s.Result.Value.DocumentId).Distinct());
        Assert.Equal(1, started.Count(s => s.Result.Value.SeenBefore));
    }

    [Fact]
    public async Task What_was_reviewed_is_what_gets_saved()
    {
        var shop = await ShopAsync(0);
        var draft = await DraftAsync(shop, "S-1", ("AA-01", 12, "3"));
        var reviewed = await ViewAsync(shop, draft);
        Assert.Equal((0m, 36m), (reviewed.Lines[0].Before!.Value.OnHand, reviewed.Lines[0].After!.Value.OnHand));
        await OkAsync(db.Work.SetQuantitiesAsync(shop.Owner.Caller, shop.Id, draft, new Dictionary<Guid, string> { [reviewed.Lines[0].Id] = "4" }));
        Expect.Fails(await db.Work.ConfirmAsync(shop.Owner.Caller, shop.Id, draft, reviewed.Version, Guid.NewGuid()), "work_changed");
        Assert.Equal(0, await shop.OnHandAsync("AA-01"));
    }

    [Fact]
    public async Task Rights_are_checked_again_when_a_confirmation_is_repeated()
    {
        var shop = await ShopAsync(0);
        var budi = await db.JoinAsync(shop.Owner, shop.Id, "Budi", Roles.Clerk);
        var draft = await DraftAsync(shop, "S-1", budi, ("AA-01", 12, "1"));
        var (version, key) = ((await db.Work.GetAsync(budi.Caller, shop.Id, draft)).Result.Value.Version, Guid.NewGuid());
        await OkAsync(db.Work.ConfirmAsync(budi.Caller, shop.Id, draft, version, key));
        await OkAsync(db.People.SetActiveAsync(shop.Owner.Caller, shop.Id, await db.MemberIdAsync(shop.Owner, shop.Id, budi), false));
        Expect.Fails(await db.Work.ConfirmAsync(budi.Caller, shop.Id, draft, version, key), "not_found");
        // Another person cannot replay someone else's key.
        Expect.Fails(await db.Work.ConfirmAsync(shop.Owner.Caller, shop.Id, draft, version, key), "command_reused");
    }

    [Fact]
    public async Task Goods_out_never_exceed_stock_even_across_two_packs_of_one_item()
    {
        var shop = await ShopAsync(20);
        var draft = await DraftIssueAsync(shop, ("AA-01", 12, "1"), ("AA-01", 1, "9"));
        var view = await ViewAsync(shop, draft);
        Assert.Equal([(20m, 8m), (8m, -1m)], view.Lines.Select(l => (l.Before!.Value.OnHand, l.After!.Value.OnHand)));
        Assert.True(view.NotEnough);
        var refused = await db.Work.ConfirmAsync(shop.Owner.Caller, shop.Id, draft, view.Version, Guid.NewGuid());
        Expect.Fails(refused, "not_enough");
        Assert.Equal(["AA-01"], refused.Result.Error!.Names);
        Assert.Equal(20, await shop.OnHandAsync("AA-01"));
    }

    [Fact]
    public async Task A_scan_never_guesses_repeats_or_confirms()
    {
        var shop = await ShopAsync(0);
        var draft = (await db.Work.StartAsync(shop.Owner.Caller, shop.Id, new(DocumentKind.Receipt, shop.Site, Today, "Toko Sumber", "S-1"))).Result.Value.DocumentId;
        async Task<ScanResult> Scan(string text, Guid? key = null) => (await db.Work.ScanAsync(shop.Owner.Caller, shop.Id, draft, text, key ?? Guid.NewGuid())).Result.Value;

        Assert.Equal(ScanOutcome.Added, (await Scan("C-AA-01")).Outcome);
        Assert.Equal(ScanOutcome.AlreadyThere, (await Scan("C-AA-01")).Outcome);
        Assert.Null(Assert.Single((await ViewAsync(shop, draft)).Lines).Entered);
        // The item code does not say whether boxes or pieces arrived.
        Assert.Equal([1m, 12m], (await Scan("aa-01")).Choices.Select(c => c.Pack.Factor));
        Assert.Equal((ScanOutcome.Unknown, 1), ((await Scan("usb")).Outcome, (await Scan("usb")).Similar.Count));

        await OkAsync(db.Work.SetScanModeAsync(shop.Owner.Caller, shop.Id, draft, true));
        var signal = Guid.NewGuid();
        Assert.Equal(ScanOutcome.AddedOne, (await Scan("C-AA-01", signal)).Outcome);
        Assert.Equal(ScanOutcome.Repeated, (await Scan("C-AA-01", signal)).Outcome);
        Assert.Equal(ScanOutcome.AddedOne, (await Scan("C-AA-01")).Outcome);
        var line = Assert.Single((await ViewAsync(shop, draft)).Lines);
        Assert.Equal((2m, 24m), (line.Entered, line.Quantity));
        await OkAsync(db.Work.UndoScanAsync(shop.Owner.Caller, shop.Id, draft, line.Id));
        await OkAsync(db.Work.UndoScanAsync(shop.Owner.Caller, shop.Id, draft, line.Id));
        Assert.Empty((await ViewAsync(shop, draft)).Lines);
        Assert.Equal(0, await shop.OnHandAsync("AA-01"));
    }

    [Fact]
    public async Task A_mistyped_delivery_is_cancelled_and_entered_again_under_the_same_slip()
    {
        var shop = await ShopAsync(0);
        var wrong = await ReceiveAsync(shop, "S-1", ("AA-01", 1, "10"));
        Expect.Fails(await db.Work.ReplaceAsync(shop.Owner.Caller, shop.Id, wrong), "cannot_replace");
        var key = Guid.NewGuid();
        var undone = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => db.Work.CancelAsync(shop.Owner.Caller, shop.Id, wrong, "Tertulis buah, seharusnya dus", key)));
        Assert.Single(undone.Select(u => u.Result.Value).Distinct());
        Expect.Fails(await db.Work.CancelAsync(shop.Owner.Caller, shop.Id, wrong, "lagi", Guid.NewGuid()), "already_cancelled");
        Assert.Equal(0, await shop.OnHandAsync("AA-01"));

        var right = (await db.Work.ReplaceAsync(shop.Owner.Caller, shop.Id, wrong)).Result.Value;
        Assert.Equal(right, (await db.Work.ReplaceAsync(shop.Owner.Caller, shop.Id, wrong)).Result.Value);
        await OkAsync(db.Work.RemoveLineAsync(shop.Owner.Caller, shop.Id, right, (await ViewAsync(shop, right)).Lines[0].Id));
        await FillAsync(shop, right, shop.Owner, ("AA-01", 12, "10"));
        await ConfirmAsync(shop, right);
        Assert.Equal(120, await shop.OnHandAsync("AA-01"));

        var view = (await db.Stock.DocumentAsync(shop.Owner.Caller, shop.Id, wrong)).Result.Value;
        Assert.Equal((undone[0].Result.Value, right), (view.CancelledBy!.Id, view.ReplacedBy!.Id));
        Assert.Equal(right, (await db.Work.StartAsync(shop.Owner.Caller, shop.Id, new(DocumentKind.Receipt, shop.Site, Today, "Toko Sumber", "S-1"))).Result.Value.DocumentId);
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task A_delivery_whose_goods_were_sold_cannot_be_cancelled()
    {
        var shop = await ShopAsync(0);
        var receipt = await ReceiveAsync(shop, "S-1", ("AA-01", 12, "1"));
        var issue = await IssueAsync(shop, ("AA-01", 1, "5"));
        Expect.Fails(await db.Work.CancelAsync(shop.Owner.Caller, shop.Id, receipt, "salah", Guid.NewGuid()), "goods_gone");
        // Undoing the later step first makes the earlier one possible.
        await OkAsync(db.Work.CancelAsync(shop.Owner.Caller, shop.Id, issue, "batal", Guid.NewGuid()));
        await OkAsync(db.Work.CancelAsync(shop.Owner.Caller, shop.Id, receipt, "salah", Guid.NewGuid()));
        Assert.Equal(0, await shop.OnHandAsync("AA-01"));
        await shop.HealthyAsync();
    }

    [Fact]
    public async Task Under_separate_review_nobody_cancels_their_own_document()
    {
        var shop = await ShopAsync(0);
        var dewi = await db.JoinAsync(shop.Owner, shop.Id, "Dewi", Roles.Owner);
        var settings = (await db.Settings.GetAsync(shop.Owner.Caller, shop.Id)).Result.Value;
        await OkAsync(db.Settings.PublishAsync(shop.Owner.Caller, shop.Id, settings.Revision, settings.Current with { SeparateReviewer = true }));
        var receipt = await ReceiveAsync(shop, "S-1", ("AA-01", 12, "1"));
        Expect.Fails(await db.Work.CancelAsync(shop.Owner.Caller, shop.Id, receipt, "salah", Guid.NewGuid()), "other_person_needed");
        await OkAsync(db.Work.CancelAsync(dewi.Caller, shop.Id, receipt, "salah", Guid.NewGuid()));
    }

    [Fact]
    public async Task A_delivery_without_a_slip_that_looks_the_same_needs_a_reason()
    {
        var shop = await ShopAsync(0);
        async Task<Guid> WithoutSlip(string boxes)
        {
            var draft = (await db.Work.StartAsync(shop.Owner.Caller, shop.Id, new(DocumentKind.Receipt, shop.Site, Today, "Toko Sumber", null, WithoutSlip: true))).Result.Value.DocumentId;
            await FillAsync(shop, draft, shop.Owner, ("AA-01", 12, boxes));
            return draft;
        }
        await ConfirmAsync(shop, await WithoutSlip("2"));
        await ConfirmAsync(shop, await WithoutSlip("3"));
        var twin = await WithoutSlip("2");
        var view = await ViewAsync(shop, twin);
        Assert.Equal(["IN-0001"], view.LooksLike.Select(l => l.Number));
        Expect.Fails(await db.Work.ConfirmAsync(shop.Owner.Caller, shop.Id, twin, view.Version, Guid.NewGuid()), "looks_received");
        await OkAsync(db.Work.ConfirmAsync(shop.Owner.Caller, shop.Id, twin, view.Version, Guid.NewGuid(), "Kiriman kedua hari ini"));
        Assert.Equal(84, await shop.OnHandAsync("AA-01"));
    }

    [Theory]
    [InlineData("Toko", "none", false, "slip_required")]
    [InlineData("Toko", "Tidak  ada", false, "slip_required")]
    [InlineData("Toko", "", false, "slip_required")]
    [InlineData("Toko", "S-1", true, "slip_both")]
    [InlineData(" ", "S-1", false, "supplier_required")]
    public async Task A_delivery_needs_a_supplier_and_a_real_slip_or_a_clear_statement_that_there_is_none(string supplier, string slip, bool without, string code)
    {
        var shop = await ShopAsync(0);
        Expect.Fails(await db.Work.StartAsync(shop.Owner.Caller, shop.Id, new(DocumentKind.Receipt, shop.Site, Today, supplier, slip, without)), code);
        Expect.Fails(await db.Work.StartAsync(shop.Owner.Caller, shop.Id, new(DocumentKind.Receipt, shop.Site, Today.AddDays(1), "Toko", "S-1")), "work_date");
        Expect.Fails(await db.Work.StartAsync(shop.Owner.Caller, shop.Id, new(DocumentKind.Issue, shop.Site, Today, Reason: "lost")), "issue_reason");
        Expect.Fails(await db.Work.StartAsync(shop.Owner.Caller, shop.Id, new(DocumentKind.Issue, shop.Site, Today, Reason: "other")), "issue_note");
    }

    [Fact]
    public async Task Unreadable_and_fractional_quantities_save_nothing()
    {
        var shop = await ShopAsync(0);
        var draft = await DraftAsync(shop, "S-1", ("AA-01", 12, "1"), ("USB-01", 1, "2"));
        var lines = (await ViewAsync(shop, draft)).Lines;
        foreach (var (typed, code) in new[] { ("satu", "number_format"), ("1.5", "number_format"), ("0,5", "line_fraction"), ("-1", "number_format"), ("001200", "quantity_is_code"), ("8991234567890", "quantity_is_code") })
        {
            var refused = await db.Work.SetQuantitiesAsync(shop.Owner.Caller, shop.Id, draft, new Dictionary<Guid, string> { [lines[1].Id] = "9", [lines[0].Id] = typed });
            Expect.Fails(refused, code);
            Assert.Equal(lines[0].Id.ToString(), refused.Result.Error!.Field);
        }
        Assert.Equal([1m, 2m], (await ViewAsync(shop, draft)).Lines.Select(l => l.Entered!.Value));
        await OkAsync(db.Work.SetQuantitiesAsync(shop.Owner.Caller, shop.Id, draft, new Dictionary<Guid, string> { [lines[0].Id] = "" }));
        Expect.Fails(await db.Work.ConfirmAsync(shop.Owner.Caller, shop.Id, draft, (await ViewAsync(shop, draft)).Version, Guid.NewGuid()), "work_blank");
    }

    [Fact]
    public async Task People_work_only_at_their_sites_on_their_own_drafts_and_take_over_with_a_reason()
    {
        var shop = await ShopAsync(5);
        var bandung = (await db.Sites.AddAsync(shop.Owner.Caller, shop.Id, "BDG", "Bandung")).Result.Value;
        var far = await db.JoinAsync(shop.Owner, shop.Id, "Citra", Roles.Clerk, bandung);
        var near = await db.JoinAsync(shop.Owner, shop.Id, "Budi", Roles.Clerk, shop.Site);
        var counter = await db.JoinAsync(shop.Owner, shop.Id, "Eko", Roles.Counter, shop.Site);
        var draft = await DraftAsync(shop, "S-1", ("AA-01", 12, "1"));

        Expect.Fails(await db.Work.GetAsync(far.Caller, shop.Id, draft), "not_found");
        Expect.Fails(await db.Work.StartAsync(far.Caller, shop.Id, new(DocumentKind.Receipt, shop.Site, Today, "Toko", "S-2")), "permission_needed");
        Expect.Fails(await db.Work.GetAsync(counter.Caller, shop.Id, draft), "permission_needed");
        Expect.Fails(await db.Work.ConfirmAsync(near.Caller, shop.Id, draft, 1, Guid.NewGuid()), "work_held");
        await OkAsync(db.Work.TakeOverAsync(near.Caller, shop.Id, draft, "Ani istirahat"));
        await OkAsync(db.Work.ConfirmAsync(near.Caller, shop.Id, draft, (await db.Work.GetAsync(near.Caller, shop.Id, draft)).Result.Value.Version, Guid.NewGuid()));
        Expect.Fails(await db.Work.CancelAsync(near.Caller, shop.Id, draft, "x", Guid.NewGuid()), "permission_needed");
        Assert.Equal((17, 0), (await shop.OnHandAsync("AA-01"), await shop.OnHandAsync("AA-01", bandung)));
    }

    [Fact]
    public async Task A_discarded_draft_frees_its_slip_and_a_feature_with_open_drafts_stays_on()
    {
        var shop = await ShopAsync(0);
        var draft = await DraftAsync(shop, "S-1", ("AA-01", 12, "1"));
        var settings = (await db.Settings.GetAsync(shop.Owner.Caller, shop.Id)).Result.Value;
        var off = settings.Current with { EnabledModules = [.. settings.Current.EnabledModules.Where(m => m != Modules.DirectReceipt)] };
        var refused = await db.Settings.PublishAsync(shop.Owner.Caller, shop.Id, settings.Revision, off);
        Expect.Fails(refused, "open_work");
        Assert.Equal(["IN-0001"], refused.Result.Error!.Names);

        await OkAsync(db.Work.DiscardAsync(shop.Owner.Caller, shop.Id, draft));
        Assert.False((await db.Work.StartAsync(shop.Owner.Caller, shop.Id, new(DocumentKind.Receipt, shop.Site, Today, "Toko Sumber", "S-1"))).Result.Value.SeenBefore);
    }

    [Fact]
    public async Task A_finished_document_cannot_be_edited_even_in_the_database()
    {
        var shop = await ShopAsync(0);
        var receipt = await ReceiveAsync(shop, "S-1", ("AA-01", 12, "1"));
        foreach (var sql in new[] { $"UPDATE adastok.documents SET reason = 'x' WHERE id = '{receipt}'", $"UPDATE adastok.document_lines SET removed = true WHERE document_id = '{receipt}'" })
        {
            await using var connection = await db.OpenAsync(db.AppConnection);
            await using var transaction = await connection.BeginTransactionAsync();
            await new NpgsqlCommand($"SELECT set_config('adastok.tenant_id', '{shop.Id}', true)", connection).ExecuteNonQueryAsync();
            Assert.Equal("55000", (await Assert.ThrowsAsync<PostgresException>(() => new NpgsqlCommand(sql, connection).ExecuteNonQueryAsync())).SqlState);
        }
    }

    [Fact]
    public async Task Twenty_five_people_receiving_and_issuing_at_once_keep_every_number_right()
    {
        var shop = await ShopAsync(1000);
        var drafts = new List<(Guid Id, int Version)>();
        for (var i = 0; i < 25; i++)
        {
            var draft = i % 2 == 0 ? await DraftAsync(shop, $"S-{i}", ("AA-01", 12, "2"), ("USB-01", 1, "1")) : await DraftIssueAsync(shop, ("USB-01", 1, "1"), ("AA-01", 1, "7"));
            drafts.Add((draft, (await ViewAsync(shop, draft)).Version));
        }
        var results = await Task.WhenAll(drafts.Select(d => db.Work.ConfirmAsync(shop.Owner.Caller, shop.Id, d.Id, d.Version, Guid.NewGuid())));
        Assert.All(results, r => Assert.Null(r.Result.Error));
        Assert.Equal((1000 + 13 * 24 - 12 * 7, 1000 + 13 - 12), (await shop.OnHandAsync("AA-01"), await shop.OnHandAsync("USB-01")));
        await shop.HealthyAsync();
    }

    private Task<Shop> ShopAsync(decimal opening) => Shop.OpenAsync(db, items: [("AA-01", "Dus", 12, opening), ("USB-01", null, 0, opening)]);
    private async Task<DraftView> ViewAsync(Shop shop, Guid draft) => (await db.Work.GetAsync(shop.Owner.Caller, shop.Id, draft)).Result.Value;

    private Task<Guid> DraftAsync(Shop shop, string slip, params (string Code, decimal Pack, string Amount)[] lines) => DraftAsync(shop, slip, shop.Owner, lines);

    private async Task<Guid> DraftAsync(Shop shop, string slip, Person person, params (string Code, decimal Pack, string Amount)[] lines)
    {
        var draft = (await db.Work.StartAsync(person.Caller, shop.Id, new(DocumentKind.Receipt, shop.Site, Today, "Toko Sumber", slip))).Result.Value.DocumentId;
        await FillAsync(shop, draft, person, lines);
        return draft;
    }

    private async Task<Guid> DraftIssueAsync(Shop shop, params (string Code, decimal Pack, string Amount)[] lines)
    {
        var draft = (await db.Work.StartAsync(shop.Owner.Caller, shop.Id, new(DocumentKind.Issue, shop.Site, Today, Reason: "sale"))).Result.Value.DocumentId;
        await FillAsync(shop, draft, shop.Owner, lines);
        return draft;
    }

    private async Task FillAsync(Shop shop, Guid draft, Person person, params (string Code, decimal Pack, string Amount)[] lines)
    {
        var typed = new Dictionary<Guid, string>();
        foreach (var (code, pack, amount) in lines)
            typed[(await db.Work.AddPackAsync(person.Caller, shop.Id, draft, await shop.PackAsync(code, pack))).Result.Value.LineId!.Value] = amount;
        await OkAsync(db.Work.SetQuantitiesAsync(person.Caller, shop.Id, draft, typed));
    }

    private async Task ConfirmAsync(Shop shop, Guid draft) => await OkAsync(db.Work.ConfirmAsync(shop.Owner.Caller, shop.Id, draft, (await ViewAsync(shop, draft)).Version, Guid.NewGuid()));

    private async Task<Guid> ReceiveAsync(Shop shop, string slip, params (string Code, decimal Pack, string Amount)[] lines)
    {
        var draft = await DraftAsync(shop, slip, lines);
        await ConfirmAsync(shop, draft);
        return draft;
    }

    private async Task<Guid> IssueAsync(Shop shop, params (string Code, decimal Pack, string Amount)[] lines)
    {
        var draft = await DraftIssueAsync(shop, lines);
        await ConfirmAsync(shop, draft);
        return draft;
    }

    private static async Task OkAsync<T>(Task<Infrastructure.Tenancy.Visit<T>> change) => Assert.Null((await change).Result.Error);
}

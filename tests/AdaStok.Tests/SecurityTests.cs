using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text;
using AdaStok.Core.Access;
using AdaStok.Infrastructure.Identity;
using AdaStok.Infrastructure.Imports;
using AdaStok.Infrastructure.Mail;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AdaStok.Tests;

public sealed class PasswordRuleTests
{
    [Theory]
    [InlineData("1234567890")]
    [InlineData("0812-3456-7890")]
    [InlineData("17 08 1945 17")]
    [InlineData("aaaaaaaaaaaa")]
    [InlineData("Indonesia2026!")]
    [InlineData("P4ssw0rd!!password")]
    [InlineData("qwertyuiop")]
    [InlineData("ani.lestari99")]
    [InlineData("AniLestari!!!")]
    [InlineData("ani.lestari@example.test")]
    public void Refuses_what_is_tried_first(string password) =>
        Assert.Equal(password != "P4ssw0rd!!password", Passwords.IsGuessable(password, "ani.lestari@example.test", "Ani Lestari"));

    [Theory]
    [InlineData("kata sandi panjang")]
    [InlineData("sepeda biru di teras")]
    [InlineData("tr0ub4dor&3x")]
    public void Lets_phrases_through(string password) => Assert.False(Passwords.IsGuessable(password, "ani@example.test", "Ani"));
}

public sealed class HostileFileTests
{
    [Fact]
    public void A_row_of_millions_of_cells_is_refused_without_reading_it_whole()
    {
        var file = Workbook($"<row r=\"1\">{string.Concat(Enumerable.Repeat("<c/>", 3_000_000))}</row>");
        Assert.InRange(file.Length, 1, 200_000);
        var before = GC.GetTotalAllocatedBytes(true);
        Expect.Fails(SheetReader.Read(file, "besar.xlsx"), "file_columns");
        Assert.InRange(GC.GetTotalAllocatedBytes(true) - before, 0, 60_000_000);
    }

    [Fact]
    public void A_file_that_lies_about_its_size_cannot_unpack_beyond_what_it_said()
    {
        var file = Workbook(string.Concat(Enumerable.Range(1, 200_000).Select(i => $"<row r=\"{i}\"><c r=\"A{i}\"><v>{i}</v></c></row>")));
        // The directory at the end of the file says how large each part becomes. Write 1000 bytes there for the sheet.
        var name = Encoding.ASCII.GetBytes("xl/worksheets/sheet1.xml");
        for (var i = file.Length - 200; i > 0; i--)
            if (file.AsSpan(i, 4).SequenceEqual("PK\u0001\u0002"u8) && file.AsSpan(i + 46, name.Length).SequenceEqual(name)) BitConverter.TryWriteBytes(file.AsSpan(i + 24), 1000);
        var read = SheetReader.Read(file, "bohong.xlsx");
        Assert.Contains(read.Error?.Code, new[] { "file_unreadable", "file_rows" });
    }

    private static byte[] Workbook(string rows)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
        {
            void Part(string name, string xml) { using var writer = new StreamWriter(zip.CreateEntry(name).Open()); writer.Write(xml); }
            const string main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main", links = "http://schemas.openxmlformats.org/officeDocument/2006/relationships", package = "http://schemas.openxmlformats.org/package/2006";
            Part("[Content_Types].xml", $"<Types xmlns=\"{package}/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/></Types>");
            Part("_rels/.rels", $"<Relationships xmlns=\"{package}/relationships\"><Relationship Id=\"r1\" Type=\"{links}/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
            Part("xl/_rels/workbook.xml.rels", $"<Relationships xmlns=\"{package}/relationships\"><Relationship Id=\"r1\" Type=\"{links}/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
            Part("xl/workbook.xml", $"<workbook xmlns=\"{main}\" xmlns:r=\"{links}\"><sheets><sheet name=\"A\" sheetId=\"1\" r:id=\"r1\"/></sheets></workbook>");
            Part("xl/worksheets/sheet1.xml", $"<worksheet xmlns=\"{main}\"><sheetData>{rows}</sheetData></worksheet>");
        }
        return memory.ToArray();
    }
}

public sealed class MailQueueTests(TestDatabase db)
{
    [Fact]
    public async Task A_message_waits_encrypted_until_the_server_takes_it_and_is_then_gone()
    {
        await using var services = Services();
        var (queue, post) = (services.GetRequiredService<MailQueue>(), new Post());
        await queue.SendAsync("ani@example.test", "Atur ulang", "https://stok.example.test/reset-password?token=RAHASIA");
        Assert.DoesNotContain("RAHASIA", (await StoredAsync(services)).Sealed);
        Assert.DoesNotContain("example.test", (await StoredAsync(services)).Sealed);

        post.Broken = true;
        Assert.Equal(0, await queue.SendDueAsync(post, NullLogger.Instance));
        Assert.Equal(1, (await StoredAsync(services)).Tries);
        post.Broken = false;
        // It rests before the next try, so a server in trouble is not flooded.
        Assert.Equal(0, await queue.SendDueAsync(post, NullLogger.Instance));
        using (db.Clock.AheadBy(TimeSpan.FromMinutes(2)))
        {
            // Two copies of the app wake up together.
            Assert.Equal(1, (await Task.WhenAll(queue.SendDueAsync(post, NullLogger.Instance), queue.SendDueAsync(post, NullLogger.Instance))).Sum());
        }
        Assert.Equal(("ani@example.test", "Atur ulang", true), Assert.Single(post.Taken) is var letter ? (letter.To, letter.Subject, letter.Body.EndsWith("RAHASIA")) : default);
        await using var scope = services.CreateAsyncScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<IdentityDb>().OutgoingMail.AnyAsync());

        await queue.SendAsync("budi@example.test", "Lama", "x");
        using (db.Clock.AheadBy(TimeSpan.FromHours(25))) Assert.Equal(0, await queue.SendDueAsync(post, NullLogger.Instance));
        Assert.False(await scope.ServiceProvider.GetRequiredService<IdentityDb>().OutgoingMail.AnyAsync());
    }

    private ServiceProvider Services() => new ServiceCollection().AddSingleton<TimeProvider>(db.Clock).AddDbContext<IdentityDb>(o => o.UseNpgsql(db.AppConnection))
        .AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider()).AddSingleton<MailQueue>().BuildServiceProvider();

    private static async Task<OutgoingMail> StoredAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IdentityDb>().OutgoingMail.AsNoTracking().SingleAsync();
    }

    private sealed class Post : IMailTransport
    {
        public bool Broken { get; set; }
        public ConcurrentQueue<(string To, string Subject, string Body)> Taken { get; } = new();
        public Task DeliverAsync(string to, string subject, string body, CancellationToken cancel)
        {
            if (Broken) throw new IOException("The mail server is away.");
            Taken.Enqueue((to, subject, body));
            return Task.CompletedTask;
        }
    }
}

public sealed class HostingPageTests(TestDatabase db)
{
    [Fact]
    public async Task A_forged_address_never_ends_up_in_an_email()
    {
        var ani = await db.App.SignedUpAsync("Ani");
        var stranger = db.App.Open();
        await stranger.GoAsync("/forgot-password");
        await stranger.SubmitAsync("/forgot-password", ("Email", ani.Email));
        Assert.StartsWith("https://localhost/reset-password?", new Uri(System.Text.RegularExpressions.Regex.Match(db.App.Mail.LastFor(ani.Email).Body, @"https?://\S+").Value).ToString());

        var before = db.App.Mail.LastFor(ani.Email);
        HttpClient client;
        lock (db.App) client = db.App.CreateClient(new() { BaseAddress = new Uri("https://jahat.example"), AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/forgot-password")).StatusCode);
        Assert.Equal(before, db.App.Mail.LastFor(ani.Email));
    }

    [Fact]
    public async Task A_copy_of_the_database_holds_no_second_step_and_no_usable_keys()
    {
        var (ani, _) = await db.App.OwnerAsync("Ani", "Toko Aman");
        await using var connection = await db.OpenAsync(db.OwnerConnection);
        async Task<List<string>> ReadAsync(string sql)
        {
            await using var command = new Npgsql.NpgsqlCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new List<string>();
            while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
            return rows;
        }
        var secrets = await ReadAsync($"SELECT value FROM identity.user_tokens t JOIN identity.users u ON u.id = t.user_id WHERE u.email = '{ani.Email}'");
        // The authenticator secret and the recovery codes.
        Assert.Equal(2, secrets.Count);
        Assert.All(secrets, s => Assert.StartsWith("enc:", s));
        Assert.DoesNotContain(secrets, s => s.Contains(ani.Key, StringComparison.OrdinalIgnoreCase));
        var keys = await ReadAsync("SELECT xml FROM identity.data_protection_keys");
        Assert.NotEmpty(keys);
        Assert.All(keys, k => { Assert.Contains("EncryptedData", k); Assert.DoesNotContain("<masterKey", k); });
    }

    [Theory]
    [InlineData("PublicUrl", "", "Set PublicUrl")]
    [InlineData("PublicUrl", "http://stok.example.test", "full https address")]
    [InlineData("PublicUrl", "https://stok.example.test/toko", "without a path")]
    [InlineData("KeyCertificate:Path", "", "Set KeyCertificate")]
    [InlineData("Smtp:Host", "", "Set Smtp")]
    public void A_server_that_is_not_set_up_safely_does_not_start(string setting, string value, string says)
    {
        using var app = new TestApp(db, (setting, value));
        Assert.Contains(says, Assert.ThrowsAny<Exception>(() => app.Services).GetBaseException().Message);
    }

    [Fact]
    public async Task Only_a_named_proxy_may_say_who_the_visitor_is()
    {
        async Task<int> AllowedAsync(params (string, string)[] settings)
        {
            await using var app = new TestApp(db, [("SignInAttemptsPerMinute", "3"), .. settings]);
            using var client = app.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            var passed = 0;
            for (var i = 1; i <= 6; i++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "/confirm-email") { Headers = { { "X-Forwarded-For", $"203.0.113.{i}" } } };
                if ((await client.SendAsync(request)).StatusCode != HttpStatusCode.TooManyRequests) passed++;
            }
            return passed;
        }
        Assert.Equal(3, await AllowedAsync());
        Assert.Equal(6, await AllowedAsync(("ReverseProxy", "10.0.0.5, 172.16.0.0/12")));
    }

    [Fact]
    public async Task A_script_is_slowed_down_and_nobody_else_notices()
    {
        await using var app = new TestApp(db, ("PagesPerSecond", "1"));
        var (busy, calm) = (await app.SignedUpAsync("Budi"), await app.SignedUpAsync("Citra"));
        var refused = 0;
        for (var i = 0; i < 25; i++)
        {
            await busy.GoAsync("/businesses");
            if (busy.Status == HttpStatusCode.TooManyRequests) refused++;
        }
        Assert.InRange(refused, 1, 24);
        await calm.GoAsync("/businesses");
        Assert.Equal(HttpStatusCode.OK, calm.Status);
    }

    [Fact]
    public async Task A_guessable_password_and_a_name_with_a_link_are_refused_with_a_reason()
    {
        var browser = db.App.Open();
        await browser.GoAsync("/register");
        await browser.SubmitAsync("/register", ("Name", "Ani"), ("Email", $"ani-{Guid.NewGuid():N}@example.test"), ("Password", "Indonesia2026"));
        Assert.Contains("This password is easy to guess.", browser.Text);
        await browser.SubmitAsync("/register", ("Name", "Menang hadiah di https://jahat.example"), ("Password", TestApp.Password));
        Assert.Contains("Leave web addresses out of the name.", browser.Text);

        // The same rule holds when a password is replaced, and the link still works after the refusal.
        var budi = await db.App.SignedUpAsync("Budi");
        var stranger = db.App.Open();
        await stranger.GoAsync("/forgot-password");
        await stranger.SubmitAsync("/forgot-password", ("Email", budi.Email));
        await stranger.GoAsync(db.App.Mail.LinkFor(budi.Email));
        await stranger.SubmitAsync("/reset-password", ("Password", "budi123456789"));
        Assert.Contains("This password is easy to guess.", stranger.Text);
        await stranger.SubmitAsync("/reset-password", ("Password", "gelas kaca di meja"));
        Assert.StartsWith("/sign-in", stranger.Path);
    }
}

public sealed class MisuseTests(TestDatabase db)
{
    [Fact]
    public async Task A_business_cannot_be_used_to_send_mail_to_strangers()
    {
        var ani = await db.NewPersonAsync("Ani");
        var shop = await db.NewBusinessAsync(ani);
        var clerk = await db.RoleAsync(ani, shop, Roles.Clerk);
        for (var i = 1; i <= 50; i++) Assert.True((await db.People.InviteAsync(ani.Caller, shop, $"orang{i}@example.test", clerk, null)).Result.Ok);
        Expect.Fails(await db.People.InviteAsync(ani.Caller, shop, "orang51@example.test", clerk, null), "invite_many");
        using (db.Clock.AheadBy(TimeSpan.FromHours(25))) Assert.True((await db.People.InviteAsync(ani.Caller, shop, "orang51@example.test", clerk, null)).Result.Ok);
        Assert.Equal("name_link", (await CreateAsync(ani, "Klik www.jahat.example")).Error?.Code);
    }

    [Fact]
    public async Task Names_cannot_hide_characters_that_change_how_they_read()
    {
        var ani = await db.NewPersonAsync("Ani");
        var shop = (await CreateAsync(ani, "Toko\u202E  Maju\r\nJaya\u0000")).Value;
        Assert.Equal("Toko Maju Jaya", (await db.Gate.WorkspacesAsync(ani.Caller.UserId)).Single(w => w.TenantId == shop).Name);
        for (var i = 2; i <= 20; i++) Assert.True((await CreateAsync(ani, $"Toko {i}")).Ok);
        Assert.Equal("business_many", (await CreateAsync(ani, "Toko 21")).Error?.Code);
    }

    private Task<Core.Outcome<Guid>> CreateAsync(Person person, string name) =>
        db.Workspaces.CreateAsync(person.Caller.UserId, person.Name, person.Email, new(Guid.NewGuid(), name, "retail", "IDR", "Asia/Jakarta", "id-ID", "JKT", "Jakarta"));
}

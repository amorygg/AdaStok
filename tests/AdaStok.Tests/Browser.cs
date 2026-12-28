using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using AdaStok.Infrastructure.Mail;
using AngleSharp;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace AdaStok.Tests;

/// <summary>The real app with production cookie and transport settings, on the test database.</summary>
public sealed class TestApp(TestDatabase db, params (string Name, string Value)[] settings) : WebApplicationFactory<Program>
{
    private static readonly Lazy<string> Certificate = new(MakeCertificate);
    public const string Password = "kata sandi panjang";
    public Outbox Mail { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Test");
        builder.UseSetting("ConnectionStrings:App", db.AppConnection);
        builder.UseSetting("Smtp:Host", "replaced-below");
        builder.UseSetting("SignInAttemptsPerMinute", "100000");
        builder.UseSetting("PagesPerSecond", "100000");
        builder.UseSetting("PublicUrl", "https://localhost");
        builder.UseSetting("KeyCertificate:Path", Certificate.Value);
        builder.UseSetting("KeyCertificate:Password", Password);
        foreach (var (name, value) in settings) builder.UseSetting(name, value);
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IMailer>(Mail);
            // Rechecks the account on every request, so tests see at once what users see within a minute.
            services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.Zero);
        });
    }

    private static string MakeCertificate()
    {
        using var key = RSA.Create(2048);
        using var certificate = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=AdaStok tests", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var path = Path.Combine(AppContext.BaseDirectory, $"test-keys-{Environment.ProcessId}.pfx");
        File.WriteAllBytes(path, certificate.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx, Password));
        return path;
    }

    public Browser Open(string language = "en") => new(this, language);

    public async Task<Browser> SignedUpAsync(string name, string language = "en")
    {
        var browser = Open(language);
        browser.Email = $"{name.ToLowerInvariant()}-{Guid.NewGuid():N}@example.test";
        await browser.GoAsync("/register");
        await browser.SubmitAsync("/register", ("Name", name), ("Email", browser.Email), ("Password", Password));
        await browser.GoAsync(Mail.LinkFor(browser.Email));
        await browser.SignInAsync();
        return browser;
    }

    /// <summary>Signs up, creates a business and turns on two-step sign-in.</summary>
    public async Task<(Browser Browser, string Business)> OwnerAsync(string name, string business, string template = "retail")
    {
        var browser = await SignedUpAsync(name);
        await browser.GoAsync("/businesses/new");
        await browser.SubmitAsync("/businesses/new", ("Name", business), ("template", template), ("SiteName", "Main shop"), ("SiteCode", "jkt"));
        await browser.TurnOnTwoStepAsync();
        await browser.ClickAsync("I saved the codes. Continue");
        Assert.Equal(HttpStatusCode.OK, browser.Status);
        return (browser, browser.Path[..^"/today".Length]);
    }
}

public sealed class Outbox : IMailer
{
    private readonly ConcurrentQueue<(string To, string Subject, string Body)> _sent = new();

    public Task SendAsync(string to, string subject, string body, CancellationToken cancel = default)
    {
        _sent.Enqueue((to, subject, body));
        return Task.CompletedTask;
    }

    public (string To, string Subject, string Body) LastFor(string email) => _sent.Last(m => m.To == email);
    public string LinkFor(string email) => new Uri(Regex.Match(LastFor(email).Body, @"https?://\S+").Value).PathAndQuery;
}

/// <summary>Follows links and submits the forms that are really on the page, with their hidden fields.</summary>
public sealed class Browser
{
    private readonly HttpClient _client;

    public Browser(TestApp app, string language)
    {
        // The factory remembers its clients in a plain list, which parallel tests would corrupt.
        lock (app) _client = app.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        _client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(language);
    }

    public string Email { get; set; } = "";
    public string Key { get; private set; } = "";
    public HttpStatusCode Status { get; private set; }
    public string Path { get; private set; } = "/";
    public HttpResponseMessage Response { get; private set; } = null!;
    public IDocument Page { get; private set; } = null!;
    public string Text => Regex.Replace(Page.Body!.TextContent, @"\s+", " ");
    public string Heading => Page.QuerySelector("h1")!.TextContent;

    public async Task GoAsync(string path) => await ReadAsync(await _client.GetAsync(path));

    public Task ClickAsync(string link) =>
        GoAsync(Page.QuerySelectorAll<IHtmlAnchorElement>("a").First(a => a.TextContent.Trim() == link).GetAttribute("href")!);

    public Task SubmitAsync(string action, params (string Name, string Value)[] typed)
    {
        var form = Page.QuerySelectorAll<IHtmlFormElement>("form").First(f => (f.GetAttribute("action") ?? "").Split('?')[0] == action
            || f.QuerySelector($"[formaction='{action}']") is not null);
        var fields = new List<KeyValuePair<string, string>>();
        foreach (var element in form.Elements)
        {
            if (element is IHtmlInputElement { Type: "checkbox" or "radio", IsChecked: false } or IHtmlButtonElement) continue;
            var (name, value) = element switch
            {
                IHtmlInputElement input => (input.Name, input.Value),
                IHtmlSelectElement select => (select.Name, select.Value),
                _ => (null, null),
            };
            if (name is not null && !typed.Any(t => t.Name == name)) fields.Add(new(name, value ?? ""));
        }
        fields.AddRange(typed.Select(t => new KeyValuePair<string, string>(t.Name, t.Value)));
        return PostAsync(action, fields);
    }

    public async Task PostAsync(string action, IEnumerable<KeyValuePair<string, string>> fields) =>
        await ReadAsync(await _client.PostAsync(action, new FormUrlEncodedContent(fields)));

    public async Task UploadAsync(string action, string fileName, string text, params (string Name, string Value)[] typed)
    {
        using var body = new MultipartFormDataContent { { new StringContent(text), "File", fileName } };
        if (Page.QuerySelector($"form[action='{action}'] input[name=__RequestVerificationToken]")?.GetAttribute("value") is { } token)
            body.Add(new StringContent(token), "__RequestVerificationToken");
        foreach (var (name, value) in typed) body.Add(new StringContent(value), name);
        await ReadAsync(await _client.PostAsync(action, body));
    }

    public async Task SignInAsync(string password = TestApp.Password)
    {
        if (!Path.StartsWith("/sign-in")) await GoAsync("/sign-in");
        await SubmitAsync("/sign-in", ("Email", Email), ("Password", password));
    }

    public async Task TurnOnTwoStepAsync()
    {
        Assert.StartsWith("/account/two-step", Path);
        Key = Page.QuerySelector("code")!.TextContent.Replace(" ", "").ToUpperInvariant();
        await SubmitAsync("/account/two-step", ("Code", Code()));
        Assert.Equal("Save your recovery codes", Heading);
    }

    /// <summary>RFC 6238, as an authenticator app computes it.</summary>
    public string Code()
    {
        var bits = string.Concat(Key.Select(c => Convert.ToString("ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".IndexOf(c), 2).PadLeft(5, '0')));
        var secret = Enumerable.Range(0, bits.Length / 8).Select(i => Convert.ToByte(bits.Substring(i * 8, 8), 2)).ToArray();
        var step = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(step, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30);
        var hash = HMACSHA1.HashData(secret, step);
        return ((BinaryPrimitives.ReadInt32BigEndian(hash.AsSpan(hash[^1] & 15)) & int.MaxValue) % 1_000_000).ToString("D6");
    }

    private async Task ReadAsync(HttpResponseMessage response)
    {
        Response = response;
        Status = response.StatusCode;
        Path = response.RequestMessage!.RequestUri!.PathAndQuery;
        Page = await BrowsingContext.New(Configuration.Default).OpenAsync(async r => r.Content(await response.Content.ReadAsStringAsync()).Address("https://localhost" + Path));
    }
}

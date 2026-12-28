using System.Globalization;
using AdaStok.Infrastructure;
using AdaStok.Infrastructure.Database;
using AdaStok.Infrastructure.Identity;
using AdaStok.Infrastructure.Mail;
using AdaStok.Web;
using AdaStok.Web.Endpoints;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Localization;

var builder = WebApplication.CreateBuilder(args);
string Connection(string name) => builder.Configuration.GetConnectionString(name)
    ?? throw new InvalidOperationException($"Set ConnectionStrings:{name}. For development, run scripts/dev-db.ps1 start.");

if (args.Contains("migrate"))
{
    // Uses the owner login. The running app never has these rights.
    await DatabaseSetup.MigrateAsync(Connection("Owner"));
    Console.WriteLine("The database is up to date.");
    return;
}

var services = builder.Services;
services.AddAdaStokData(Connection("App"));
services.AddHostedService<Clock>();
builder.AddHosting();
services.AddIdentityCore<AppUser>(options =>
    {
        options.User.RequireUniqueEmail = true;
        options.SignIn.RequireConfirmedEmail = true;
        // Length over composition rules, so pass phrases and password managers work.
        options.Password.RequiredLength = Accounts.PasswordLength;
        options.Password.RequireDigit = options.Password.RequireUppercase = options.Password.RequireLowercase = options.Password.RequireNonAlphanumeric = false;
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
        options.Tokens.AuthenticatorIssuer = "AdaStok";
    })
    .AddEntityFrameworkStores<IdentityDb>().AddUserStore<AccountStore>().AddSignInManager().AddDefaultTokenProviders();
services.AddAuthentication(IdentityConstants.ApplicationScheme).AddIdentityCookies();
services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/sign-in";
    options.ReturnUrlParameter = "returnUrl";
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.SlidingExpiration = true;
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    if (!builder.Environment.IsDevelopment())
    {
        options.Cookie.Name = "__Host-adastok";
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    }
});
services.Configure<SecurityStampValidatorOptions>(options =>
{
    options.ValidationInterval = TimeSpan.FromMinutes(1);
    // The refreshed identity is rebuilt from the database, which does not know how this session signed in.
    options.OnRefreshingPrincipal = context =>
    {
        if (context.CurrentPrincipal?.FindFirst("amr") is { } method && context.NewPrincipal?.FindFirst("amr") is null)
            context.NewPrincipal?.Identities.First().AddClaim(method.Clone());
        return Task.CompletedTask;
    };
});
services.AddAuthorization();
services.AddAntiforgery();
services.AddRazorComponents();
builder.AddLimits();
services.Configure<RequestLocalizationOptions>(options =>
{
    options.SupportedCultures = options.SupportedUICultures = [.. Lang.Supported.Select(l => new CultureInfo(l))];
    options.DefaultRequestCulture = new RequestCulture("id");
    options.RequestCultureProviders =
        [new CookieRequestCultureProvider { CookieName = Accounts.LanguageCookie }, new AcceptLanguageHeaderRequestCultureProvider()];
});
if (builder.Configuration.GetSection("Smtp").Get<SmtpSettings>() is { Host.Length: > 0 } smtp)
    services.AddSingleton<IMailTransport>(new SmtpMailer(smtp));
else if (builder.Environment.IsDevelopment())
    services.AddSingleton<IMailTransport, LogMailer>();
else
    throw new InvalidOperationException("Set Smtp:Host, Smtp:Port, Smtp:User, Smtp:Password and Smtp:From. People cannot confirm accounts without email.");
services.AddSingleton<MailQueue>().AddSingleton<IMailer>(s => s.GetRequiredService<MailQueue>()).AddHostedService<MailSender>();

var app = builder.Build();

app.UseForwardedHeaders();
app.UseExceptionHandler("/error");
app.UseStatusCodePagesWithReExecute("/status/{0}");
if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
    app.UseHttpsRedirection();
}
app.Use((http, next) =>
{
    var headers = http.Response.Headers;
    headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";
    headers.XContentTypeOptions = "nosniff";
    // Invitation and reset links carry secrets in the address.
    headers["Referrer-Policy"] = "same-origin";
    headers["Cross-Origin-Opener-Policy"] = "same-origin";
    headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
    http.Response.OnStarting(() =>
    {
        // Back must not reveal the previous operator's page on a shared station.
        if (http.Response.ContentType?.StartsWith("text/html") == true) headers.CacheControl = "no-store";
        return Task.CompletedTask;
    });
    return next();
});
app.UseRequestLocalization();
app.UseRouting();
app.UseAuthentication();
// After authentication, so each person has a limit of their own even when a whole shop shares one address.
app.UseRateLimiter();
app.UseAuthorization();
app.UseAntiforgery();

app.MapStaticAssets().DisableRateLimiting();
app.MapGet("/health", async (IdentityDb db, CancellationToken cancel) => await db.Database.CanConnectAsync(cancel) ? Results.Ok() : Results.StatusCode(503));
app.MapAccounts();
app.MapBusinesses();
app.MapCatalog();
app.MapFields();
app.MapImports();
app.MapStock();
app.MapWork();
app.MapCounts();
app.MapReservations();
app.MapMoves();
app.MapOrders();
app.MapReturns();
app.MapReorder();
app.MapReports();
app.Run();

public partial class Program;

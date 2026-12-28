using System.Globalization;
using System.Threading.RateLimiting;
using AdaStok.Infrastructure;
using AdaStok.Infrastructure.Database;
using AdaStok.Infrastructure.Identity;
using AdaStok.Infrastructure.Mail;
using AdaStok.Web;
using AdaStok.Web.Endpoints;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.RateLimiting;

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
services.AddDataProtection().SetApplicationName("AdaStok").PersistKeysToDbContext<IdentityDb>();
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
    .AddEntityFrameworkStores<IdentityDb>().AddSignInManager().AddDefaultTokenProviders();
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
services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    var perMinute = builder.Configuration.GetValue("SignInAttemptsPerMinute", 30);
    options.AddPolicy(Accounts.AttemptLimit, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1) }));
    options.AddPolicy(ReportPages.DownloadLimit, http => RateLimitPartition.GetConcurrencyLimiter(
        http.Request.RouteValues["tenant"]?.ToString()?.ToLowerInvariant() ?? "unknown",
        _ => new ConcurrencyLimiterOptions { PermitLimit = 1, QueueLimit = 4 }));
});
services.Configure<RequestLocalizationOptions>(options =>
{
    options.SupportedCultures = options.SupportedUICultures = [.. Lang.Supported.Select(l => new CultureInfo(l))];
    options.DefaultRequestCulture = new RequestCulture("id");
    options.RequestCultureProviders =
        [new CookieRequestCultureProvider { CookieName = Accounts.LanguageCookie }, new AcceptLanguageHeaderRequestCultureProvider()];
});
if (builder.Configuration.GetSection("Smtp").Get<SmtpSettings>() is { Host.Length: > 0 } smtp)
    services.AddSingleton<IMailer>(new SmtpMailer(smtp));
else if (builder.Environment.IsDevelopment())
    services.AddSingleton<IMailer, LogMailer>();
else
    throw new InvalidOperationException("Set Smtp:Host, Smtp:Port, Smtp:User, Smtp:Password and Smtp:From. People cannot confirm accounts without email.");

var app = builder.Build();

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
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapStaticAssets();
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

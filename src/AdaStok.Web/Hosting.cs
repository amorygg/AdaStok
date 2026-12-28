using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Threading.RateLimiting;
using AdaStok.Infrastructure.Identity;
using AdaStok.Web.Endpoints;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.HttpOverrides;

namespace AdaStok.Web;

/// <summary>Where people reach AdaStok. Links in emails are built from this and never from what a request claims.</summary>
public sealed record PublicAddress(string? Fixed)
{
    /// <summary>Without a fixed address, which only development allows, the address of the request is used.</summary>
    public string Of(HttpContext http) => Fixed ?? $"{http.Request.Scheme}://{http.Request.Host}";
}

/// <summary>Everything that depends on where the app runs. A server that is not set up safely does not start.</summary>
internal static class Hosting
{
    public static void AddHosting(this WebApplicationBuilder builder)
    {
        var (services, configuration, development) = (builder.Services, builder.Configuration, builder.Environment.IsDevelopment());

        var address = configuration["PublicUrl"] is { Length: > 0 } given ? given.TrimEnd('/') : null;
        if (address is null && !development) throw new InvalidOperationException("Set PublicUrl to the address people open, for example https://stok.example.com.");
        if (address is not null && !(Uri.TryCreate(address, UriKind.Absolute, out var url) && url.PathAndQuery == "/" && (url.Scheme == Uri.UriSchemeHttps || development))) throw new InvalidOperationException("PublicUrl must be a full https address without a path.");
        services.AddSingleton(new PublicAddress(address));
        // A request for any other name is refused before it reaches a page. The health check runs on the server itself.
        if (address is not null) services.Configure<HostFilteringOptions>(o => o.AllowedHosts = [new Uri(address).Host, "localhost"]);

        // Only the named proxies may say who the visitor is. Otherwise anyone could write another address and escape the limits.
        if (configuration["ReverseProxy"] is { Length: > 0 } proxies)
            services.Configure<ForwardedHeadersOptions>(o =>
            {
                o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
                o.KnownIPNetworks.Clear();
                o.KnownProxies.Clear();
                foreach (var proxy in proxies.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    if (proxy.Contains('/')) o.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(proxy)); else o.KnownProxies.Add(IPAddress.Parse(proxy));
            });

        var keys = services.AddDataProtection().SetApplicationName("AdaStok").PersistKeysToDbContext<IdentityDb>();
        if (configuration["KeyCertificate:Path"] is { Length: > 0 } path)
            keys.ProtectKeysWithCertificate(X509CertificateLoader.LoadPkcs12FromFile(path, configuration["KeyCertificate:Password"]));
        else if (!development)
            throw new InvalidOperationException("Set KeyCertificate:Path and KeyCertificate:Password. Without them a copy of the database would be enough to sign in as anyone.");

        if (development) return;
        foreach (var scheme in new[] { "Identity.TwoFactorUserId", "Identity.TwoFactorRememberMe", "Identity.External" })
            services.Configure<CookieAuthenticationOptions>(scheme, o => o.Cookie.SecurePolicy = CookieSecurePolicy.Always);
        services.Configure<AntiforgeryOptions>(o => o.Cookie.SecurePolicy = CookieSecurePolicy.Always);
    }

    public static void AddLimits(this WebApplicationBuilder builder)
    {
        var attempts = builder.Configuration.GetValue("SignInAttemptsPerMinute", 30);
        var pages = builder.Configuration.GetValue("PagesPerSecond", 20);
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            // Far above what a person with a scanner can do. It stops a script from taking the server away from everybody else.
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(http => RateLimitPartition.GetTokenBucketLimiter(
                http.User.Identity is { IsAuthenticated: true } ? $"user {http.User.Caller().UserId}" : $"from {Visitor(http)}",
                _ => new TokenBucketRateLimiterOptions { TokenLimit = pages * 15, TokensPerPeriod = pages, ReplenishmentPeriod = TimeSpan.FromSeconds(1) }));
            options.AddPolicy(Accounts.AttemptLimit, http => RateLimitPartition.GetFixedWindowLimiter(Visitor(http), _ => new FixedWindowRateLimiterOptions { PermitLimit = attempts, Window = TimeSpan.FromMinutes(1) }));
            options.AddPolicy(ReportPages.HeavyLimit, http => RateLimitPartition.GetConcurrencyLimiter(
                http.Request.RouteValues["tenant"]?.ToString()?.ToLowerInvariant() ?? "unknown", _ => new ConcurrencyLimiterOptions { PermitLimit = 1, QueueLimit = 4 }));
        });
    }

    private static string Visitor(HttpContext http) => http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
}

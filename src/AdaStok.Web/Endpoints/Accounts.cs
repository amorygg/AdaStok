using System.Security.Claims;
using System.Text;
using System.Text.Json;
using AdaStok.Core;
using AdaStok.Core.Access;
using AdaStok.Core.Catalog;
using AdaStok.Infrastructure.Identity;
using AdaStok.Infrastructure.Mail;
using AdaStok.Infrastructure.Tenancy;
using AdaStok.Web.Pages;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using static AdaStok.Web.Lang;

namespace AdaStok.Web.Endpoints;

public sealed record Station(Guid TenantId, string Business, string? Site);

/// <summary>Sign-in, two-step sign-in, account recovery and shared stations.</summary>
internal static class Accounts
{
    public const int PasswordLength = 10;
    public const string AttemptLimit = "attempts";
    public const string LanguageCookie = "adastok-language";
    public const string ThemeCookie = "adastok-theme";
    private const string StationCookie = "adastok-station";
    private const int RecoveryCodes = 10;

    public static void MapAccounts(this WebApplication app)
    {
        var posts = app.MapPosts();
        var attempts = app.MapPosts().RequireRateLimiting(AttemptLimit);
        var signedIn = app.MapGroup("/account").RequireAuthorization();
        var changes = app.MapPosts().MapGroup("/account").RequireAuthorization().RequireRateLimiting(AttemptLimit);

        app.MapGet("/", (ClaimsPrincipal user) => Results.LocalRedirect(user.Identity!.IsAuthenticated ? "/businesses" : "/sign-in"));
        app.MapGet("/sign-in", (HttpContext http, string? returnUrl) => http.User.Identity!.IsAuthenticated
            ? Results.LocalRedirect(Reply.Local(returnUrl))
            : Reply.Page<SignInPage>(new { ReturnUrl = Reply.Local(returnUrl), Station = ReadStation(http) }));
        attempts.MapPost("/sign-in", SignInAsync);
        app.MapGet("/sign-in/code", async (SignInManager<AppUser> signIn, string? returnUrl, bool recovery = false) =>
            await signIn.GetTwoFactorAuthenticationUserAsync() is null
                ? Results.LocalRedirect("/sign-in")
                : Reply.Page<CodePage>(new { ReturnUrl = Reply.Local(returnUrl), Recovery = recovery }));
        attempts.MapPost("/sign-in/code", EnterCodeAsync);
        posts.MapPost("/sign-out", async (HttpContext http, SignInManager<AppUser> signIn) =>
        {
            await LeaveAsync(http, signIn);
            http.Response.Cookies.Delete(StationCookie);
            return Results.LocalRedirect("/sign-in");
        });
        posts.MapPost("/lock", LockAsync).RequireAuthorization();
        posts.MapPost("/station/clear", (HttpContext http) =>
        {
            http.Response.Cookies.Delete(StationCookie);
            return Results.LocalRedirect("/sign-in");
        });

        app.MapGet("/register", (string? returnUrl) => Reply.Page<RegisterPage>(new { ReturnUrl = Reply.Local(returnUrl) }));
        attempts.MapPost("/register", RegisterAsync);
        app.MapGet("/check-email", () => Reply.Page<CheckEmailPage>());
        app.MapGet("/confirm-email", ConfirmEmailAsync).RequireRateLimiting(AttemptLimit);
        app.MapGet("/forgot-password", () => Reply.Page<ForgotPasswordPage>());
        attempts.MapPost("/forgot-password", ForgotPasswordAsync);
        app.MapGet("/reset-password", (string? user, string? token) => Reply.Page<ResetPasswordPage>(new { User = user, Token = token }));
        attempts.MapPost("/reset-password", ResetPasswordAsync);

        posts.MapPost("/preferences", SavePreferencesAsync);
        signedIn.MapGet("", async (HttpContext http, UserManager<AppUser> users, bool saved = false) =>
            await users.GetUserAsync(http.User) is { } user ? Reply.Page<AccountPage>(new { User = user, Saved = saved }) : Results.LocalRedirect("/sign-in"));
        signedIn.MapGet("/two-step", ShowTwoStepAsync);
        changes.MapPost("/two-step", TurnOnTwoStepAsync);
        changes.MapPost("/two-step/recovery-codes", NewRecoveryCodesAsync);
        changes.MapPost("/two-step/replace", ReplaceAuthenticatorAsync);

        app.Map("/error", () => Reply.Page<TroublePage>(new { Status = 500 }, 500)).DisableAntiforgery();
        app.Map("/status/{code:int}", (int code) => code == 404 ? Reply.Page<NotFoundPage>(status: 404) : Reply.Page<TroublePage>(new { Status = code }, code)).DisableAntiforgery();
        app.MapFallback(() => Reply.Page<NotFoundPage>(status: 404));
    }

    private static async Task<IResult> SignInAsync(HttpContext http, SignInManager<AppUser> signIn, UserManager<AppUser> users,
        [FromForm] string? email, [FromForm] string? password, [FromForm] string? returnUrl)
    {
        var target = Reply.Local(returnUrl);
        // Drops whatever session this browser still holds, so a failed attempt never leaves the previous person signed in.
        if (http.User.Identity!.IsAuthenticated) await signIn.SignOutAsync();
        var result = await signIn.PasswordSignInAsync(email?.Trim() ?? "", password ?? "", isPersistent: false, lockoutOnFailure: true);
        if (result.RequiresTwoFactor)
            return Results.LocalRedirect($"/sign-in/code?returnUrl={Uri.EscapeDataString(target)}");
        if (!result.Succeeded)
        {
            // Unknown, unconfirmed and locked accounts are refused before the password is looked at.
            if (result.IsLockedOut || result.IsNotAllowed || await users.FindByNameAsync(email?.Trim() ?? "") is null) PretendToCheck(users, password ?? "");
            return Reply.Page<SignInPage>(new { ReturnUrl = target, Station = ReadStation(http), Email = email, Error = Error.Invalid("sign_in_failed", "Email") }, 422);
        }
        UseLanguage(http, (await users.FindByNameAsync(email!.Trim()))!.Language);
        return Results.LocalRedirect(target);
    }

    private static async Task<IResult> EnterCodeAsync(HttpContext http, SignInManager<AppUser> signIn, [FromForm] string? code, [FromForm] string? returnUrl, [FromForm] bool recovery = false)
    {
        if (await signIn.GetTwoFactorAuthenticationUserAsync() is not { } user)
            return Results.LocalRedirect("/sign-in");
        var clean = (code ?? "").Replace(" ", "");
        var result = recovery
            ? await signIn.TwoFactorRecoveryCodeSignInAsync(clean)
            : await signIn.TwoFactorAuthenticatorSignInAsync(clean.Replace("-", ""), isPersistent: false, rememberClient: false);
        if (!result.Succeeded)
            return Reply.Page<CodePage>(new
            {
                ReturnUrl = Reply.Local(returnUrl), Recovery = recovery,
                Error = Error.Invalid(result.IsLockedOut ? "locked_out" : recovery ? "recovery_code_wrong" : "code_wrong", "Code"),
            }, 422);
        UseLanguage(http, user.Language);
        return Results.LocalRedirect(Reply.Local(returnUrl));
    }

    /// <summary>Ends the session but keeps the business and site on screen, so the next operator knows which station this is.</summary>
    private static async Task<IResult> LockAsync(HttpContext http, SignInManager<AppUser> signIn, Workspaces workspaces, [FromForm] Guid tenant, [FromForm] string? site)
    {
        var visit = await workspaces.TodayAsync(http.User.Caller(), tenant, Guid.TryParse(site, out var id) ? id : null);
        await LeaveAsync(http, signIn);
        if (visit.Shell is { } shell)
            http.Response.Cookies.Append(StationCookie, Stations(http).Protect(JsonSerializer.Serialize(
                new Station(tenant, shell.BusinessName, visit.Result.Ok ? visit.Result.Value.Site?.Name : null))),
                new() { HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = http.Request.IsHttps, IsEssential = true });
        return Results.LocalRedirect($"/sign-in?returnUrl=/b/{tenant}/today");
    }

    private static async Task LeaveAsync(HttpContext http, SignInManager<AppUser> signIn)
    {
        await signIn.SignOutAsync();
        http.Response.Headers["Clear-Site-Data"] = "\"cache\"";
    }

    private static async Task<IResult> RegisterAsync(HttpContext http, UserManager<AppUser> users, IMailer mail,
        [FromForm] string? name, [FromForm] string? email, [FromForm] string? password, [FromForm] string? returnUrl)
    {
        (name, email, password) = (Variants.Clean(name), email?.Trim() ?? "", password ?? "");
        var target = Reply.Local(returnUrl);
        var error = name.Length is 0 or > 100 ? Error.Invalid("name_required", "Name") : Workspaces.HasLink(name) ? Error.Invalid("name_link", "Name")
            : !System.Net.Mail.MailAddress.TryCreate(email, out var address) || address.Address != email || email.Length > 256 ? Error.Invalid("email_invalid", "Email")
            : password.Length < PasswordLength ? Error.Invalid("password_short", "Password")
            : Passwords.IsGuessable(password, email, name) ? Error.Invalid("password_common", "Password") : null;
        if (error is null)
        {
            // The answer on screen is the same whether or not the address is known. Only its inbox learns the difference.
            if (await users.FindByEmailAsync(email) is { } existing)
            {
                PretendToCheck(users, password);
                if (existing.EmailConfirmed)
                    await mail.SendAsync(email, L("You already have an AdaStok account", "Anda sudah punya akun AdaStok"),
                        L($"Someone tried to create an account with this address. Sign in at {Origin(http)}/sign-in, or reset your password at {Origin(http)}/forgot-password. If this was not you, ignore this email.",
                          $"Seseorang mencoba membuat akun dengan alamat ini. Masuk di {Origin(http)}/sign-in, atau atur ulang kata sandi di {Origin(http)}/forgot-password. Jika ini bukan Anda, abaikan email ini."));
                else
                    await SendConfirmationAsync(http, users, mail, existing, target);
                return Results.LocalRedirect("/check-email");
            }
            var user = new AppUser { Id = Guid.CreateVersion7(), UserName = email, Email = email, DisplayName = name, Language = Current };
            var created = await users.CreateAsync(user, password);
            if (created.Succeeded)
            {
                await SendConfirmationAsync(http, users, mail, user, target);
                return Results.LocalRedirect("/check-email");
            }
            error = Error.Invalid("email_invalid", "Email");
        }
        return Reply.Page<RegisterPage>(new { ReturnUrl = target, Name = name, Email = email, Error = error }, 422);
    }

    private static async Task SendConfirmationAsync(HttpContext http, UserManager<AppUser> users, IMailer mail, AppUser user, string returnUrl)
    {
        var link = $"{Origin(http)}/confirm-email?user={user.Id}&token={Encode(await users.GenerateEmailConfirmationTokenAsync(user))}&returnUrl={Uri.EscapeDataString(returnUrl)}";
        await mail.SendAsync(user.Email!, L("Confirm your AdaStok email", "Konfirmasi email AdaStok Anda"),
            L($"Open this link to confirm your email address:\n{link}\n\nThe link works for one day.", $"Buka tautan ini untuk mengonfirmasi alamat email Anda:\n{link}\n\nTautan berlaku satu hari."));
    }

    private static async Task<IResult> ConfirmEmailAsync(UserManager<AppUser> users, string? user, string? token, string? returnUrl)
    {
        var confirmed = await FindAsync(users, user) is { } account && (await users.ConfirmEmailAsync(account, Decode(token))).Succeeded;
        return Reply.Page<ConfirmEmailPage>(new { Confirmed = confirmed, ReturnUrl = Reply.Local(returnUrl) }, confirmed ? 200 : 422);
    }

    private static async Task<IResult> ForgotPasswordAsync(HttpContext http, UserManager<AppUser> users, IMailer mail, [FromForm] string? email)
    {
        if (await users.FindByEmailAsync(email?.Trim() ?? "") is { } user)
        {
            if (!user.EmailConfirmed)
                await SendConfirmationAsync(http, users, mail, user, "/");
            else
            {
                var link = $"{Origin(http)}/reset-password?user={user.Id}&token={Encode(await users.GeneratePasswordResetTokenAsync(user))}";
                await mail.SendAsync(user.Email!, L("Reset your AdaStok password", "Atur ulang kata sandi AdaStok"),
                    L($"Open this link to choose a new password:\n{link}\n\nThe link works for one day. If you did not ask for this, ignore this email.",
                      $"Buka tautan ini untuk memilih kata sandi baru:\n{link}\n\nTautan berlaku satu hari. Jika Anda tidak memintanya, abaikan email ini."));
            }
        }
        return Results.LocalRedirect("/check-email");
    }

    private static async Task<IResult> ResetPasswordAsync(UserManager<AppUser> users, [FromForm] string? user, [FromForm] string? token, [FromForm] string? password)
    {
        if ((password ?? "").Length < PasswordLength)
            return Reply.Page<ResetPasswordPage>(new { User = user, Token = token, Error = Error.Invalid("password_short", "Password") }, 422);
        var found = await FindAsync(users, user);
        // Said only to someone with a working link, because it depends on the name and address of the account.
        if (found is not null && Passwords.IsGuessable(password!, found.Email!, found.DisplayName) && await users.VerifyUserTokenAsync(found, users.Options.Tokens.PasswordResetTokenProvider, UserManager<AppUser>.ResetPasswordTokenPurpose, Decode(token)))
            return Reply.Page<ResetPasswordPage>(new { User = user, Token = token, Error = Error.Invalid("password_common", "Password") }, 422);
        if (found is { } account && (await users.ResetPasswordAsync(account, Decode(token), password!)).Succeeded)
        {
            await users.SetLockoutEndDateAsync(account, null);
            return Results.LocalRedirect("/sign-in");
        }
        return Reply.Page<ResetPasswordPage>(new { Error = Error.Invalid("link_expired") }, 422);
    }

    private static async Task<IResult> SavePreferencesAsync(HttpContext http, UserManager<AppUser> users, [FromForm] string? language, [FromForm] string? theme, [FromForm] string? returnUrl)
    {
        if (language is not null && Supported.Contains(language))
        {
            UseLanguage(http, language);
            if (await users.GetUserAsync(http.User) is { } user && user.Language != language)
            {
                user.Language = language;
                await users.UpdateAsync(user);
            }
        }
        if (theme is "light" or "dark") http.Response.Cookies.Append(ThemeCookie, theme, Lasting(http));
        else if (theme is "system") http.Response.Cookies.Delete(ThemeCookie);
        return Results.LocalRedirect(Reply.Local(returnUrl));
    }

    private static async Task<IResult> ShowTwoStepAsync(HttpContext http, UserManager<AppUser> users, SignInManager<AppUser> signIn, string? returnUrl)
    {
        if (await users.GetUserAsync(http.User) is not { } user) return Results.LocalRedirect("/sign-in");
        if (!user.TwoFactorEnabled && string.IsNullOrEmpty(await users.GetAuthenticatorKeyAsync(user)))
        {
            await users.ResetAuthenticatorKeyAsync(user);
            // A new key ends every session of the account, including this one, unless its cookie is renewed.
            await signIn.RefreshSignInAsync(user);
        }
        return await TwoStepPageAsync(http, users, user, Reply.Local(returnUrl), null);
    }

    private static async Task<IResult> TwoStepPageAsync(HttpContext http, UserManager<AppUser> users, AppUser user, string returnUrl, Error? error)
    {
        var key = user.TwoFactorEnabled ? null : await users.GetAuthenticatorKeyAsync(user);
        return Reply.Page<TwoStepPage>(new
        {
            Email = user.Email, Enabled = user.TwoFactorEnabled, PassedToday = http.User.HasClaim("amr", "mfa"), Key = key,
            CodesLeft = user.TwoFactorEnabled ? await users.CountRecoveryCodesAsync(user) : 0, ReturnUrl = returnUrl, Error = error,
        }, error is null ? 200 : 422);
    }

    private static async Task<IResult> TurnOnTwoStepAsync(HttpContext http, UserManager<AppUser> users, SignInManager<AppUser> signIn, [FromForm] string? code, [FromForm] string? returnUrl)
    {
        if (await users.GetUserAsync(http.User) is not { } user) return Results.LocalRedirect("/sign-in");
        var target = Reply.Local(returnUrl);
        if (user.TwoFactorEnabled) return Results.LocalRedirect(target);
        if (!await users.VerifyTwoFactorTokenAsync(user, users.Options.Tokens.AuthenticatorTokenProvider, (code ?? "").Replace(" ", "")))
            return await TwoStepPageAsync(http, users, user, target, Error.Invalid("code_wrong", "Code"));
        await users.SetTwoFactorEnabledAsync(user, true);
        // The code just proved the second step, so this session continues without signing in again.
        await signIn.SignInWithClaimsAsync(user, isPersistent: false, [new Claim("amr", "mfa")]);
        return await ShowNewCodesAsync(users, user, target);
    }

    private static async Task<IResult> NewRecoveryCodesAsync(HttpContext http, UserManager<AppUser> users, [FromForm] string? password)
    {
        if (await users.GetUserAsync(http.User) is not { } user) return Results.LocalRedirect("/sign-in");
        return await MayChangeTwoStepAsync(http, users, user, password)
            ? await ShowNewCodesAsync(users, user, "/account/two-step")
            : await TwoStepPageAsync(http, users, user, "/account", Error.Invalid("password_wrong", "Password"));
    }

    private static async Task<IResult> ReplaceAuthenticatorAsync(HttpContext http, UserManager<AppUser> users, SignInManager<AppUser> signIn, [FromForm] string? password)
    {
        if (await users.GetUserAsync(http.User) is not { } user) return Results.LocalRedirect("/sign-in");
        if (!await MayChangeTwoStepAsync(http, users, user, password))
            return await TwoStepPageAsync(http, users, user, "/account", Error.Invalid("password_wrong", "Password"));
        await users.SetTwoFactorEnabledAsync(user, false);
        await users.ResetAuthenticatorKeyAsync(user);
        // No second step is active now, so this session loses owner access until the new app is set up.
        await signIn.SignInAsync(user, isPersistent: false);
        return Results.LocalRedirect("/account/two-step");
    }

    private static async Task<bool> MayChangeTwoStepAsync(HttpContext http, UserManager<AppUser> users, AppUser user, string? password)
    {
        if (!http.User.HasClaim("amr", "mfa") || await users.IsLockedOutAsync(user)) return false;
        if (await users.CheckPasswordAsync(user, password ?? "")) return true;
        await users.AccessFailedAsync(user);
        return false;
    }

    private static async Task<IResult> ShowNewCodesAsync(UserManager<AppUser> users, AppUser user, string returnUrl) =>
        Reply.Page<RecoveryCodesPage>(new { Codes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, RecoveryCodes))!.ToList(), ReturnUrl = returnUrl });

    private static IDataProtector Stations(HttpContext http) => http.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector("station");

    private static Station? ReadStation(HttpContext http)
    {
        if (http.Request.Cookies[StationCookie] is not { } cookie) return null;
        try { return JsonSerializer.Deserialize<Station>(Stations(http).Unprotect(cookie)); }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or JsonException) { return null; }
    }

    private static void UseLanguage(HttpContext http, string language) =>
        http.Response.Cookies.Append(LanguageCookie, CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(language)), Lasting(http));

    private static CookieOptions Lasting(HttpContext http) =>
        new() { HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = http.Request.IsHttps, MaxAge = TimeSpan.FromDays(365), IsEssential = true };

    /// <summary>Links get cut off in emails. An ID that is no longer one means nobody, not an error.</summary>
    private static async Task<AppUser?> FindAsync(UserManager<AppUser> users, string? id) => Guid.TryParse(id, out _) ? await users.FindByIdAsync(id) : null;

    private static string Origin(HttpContext http) => http.RequestServices.GetRequiredService<PublicAddress>().Of(http);

    /// <summary>Takes as long as checking a real password. Otherwise the time to answer tells which addresses have an account.</summary>
    private static void PretendToCheck(UserManager<AppUser> users, string password) => users.PasswordHasher.VerifyHashedPassword(Nobody, NobodysHash, password);
    private static readonly AppUser Nobody = new();
    private static readonly string NobodysHash = new PasswordHasher<AppUser>().HashPassword(Nobody, Guid.NewGuid().ToString());
    private static string Encode(string token) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token));

    private static string Decode(string? token)
    {
        try { return Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(token ?? "")); }
        catch (FormatException) { return ""; }
    }
}

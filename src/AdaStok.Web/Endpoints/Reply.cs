using System.Security.Claims;
using AdaStok.Core;
using AdaStok.Infrastructure.Tenancy;
using AdaStok.Web.Pages;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http.HttpResults;

namespace AdaStok.Web.Endpoints;

internal static class Reply
{
    public static IResult Page<TPage>(object? parameters = null, int status = 200) where TPage : IComponent =>
        new RazorComponentResult<TPage>(parameters ?? new { }) { StatusCode = status, PreventStreamingRendering = true };

    public static IResult Show<T>(HttpContext http, Visit<T> visit, Func<T, IResult> page) =>
        visit.Result.Ok ? page(visit.Result.Value) : Refuse(http, visit.Shell, visit.Result.Error!);

    public static IResult Refuse(HttpContext http, Shell? shell, Error error) => error.Kind switch
    {
        ErrorKind.NotFound => Page<NotFoundPage>(status: 404),
        ErrorKind.SecondStepRequired => Results.LocalRedirect($"/account/two-step?returnUrl={Uri.EscapeDataString(ReturnPath(http))}"),
        ErrorKind.Forbidden => Page<RefusedPage>(new { Shell = shell, Error = error }, 403),
        _ => Page<RefusedPage>(new { Shell = shell, Error = error }, 409),
    };

    /// <summary>True when the page should show the problem beside the form instead of replacing the page.</summary>
    public static bool CanCorrect(Error? error) => error is { Kind: ErrorKind.Conflict or ErrorKind.Invalid };

    public static int StatusOf(Error error) => error.Kind == ErrorKind.Conflict ? 409 : 422;

    public static Caller Caller(this ClaimsPrincipal user) =>
        new(Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!), user.HasClaim("amr", "mfa"));

    public static Guid Id(this IFormCollection form, string name) => Guid.TryParse(form[name], out var id) ? id : Guid.Empty;
    /// <summary>Reads a value that names a site, or a site and a place in it.</summary>
    public static (Guid Site, Guid? Place) Where(this IFormCollection form, string name) => form[name].ToString().Split('/') switch
    {
        [var site, var place] when Guid.TryParse(site, out var s) && Guid.TryParse(place, out var p) => (s, p),
        [var site] when Guid.TryParse(site, out var s) => (s, null),
        _ => (Guid.Empty, null),
    };

    public static DateOnly? Day(this IFormCollection form, string name) => DateOnly.TryParseExact(form[name], "yyyy-MM-dd", out var day) ? day : null;
    public static int Number(this IFormCollection form, string name) => int.TryParse(form[name], out var number) ? number : 0;

    /// <summary>Quantity fields are named q-{line}.</summary>
    public static Dictionary<Guid, string> Quantities(this IFormCollection form) =>
        form.Where(f => f.Key.StartsWith("q-") && Guid.TryParse(f.Key[2..], out _)).ToDictionary(f => Guid.Parse(f.Key[2..]), f => f.Value.ToString());

    /// <summary>The page the person was looking at. A failed form post has no address of its own, so use where it came from.</summary>
    public static string ReturnPath(HttpContext http)
    {
        if (HttpMethods.IsGet(http.Request.Method))
            return Local($"{http.Request.Path}{http.Request.QueryString}");
        return Uri.TryCreate(http.Request.Headers.Referer, UriKind.Absolute, out var from) && from.Authority == http.Request.Host.Value ? Local(from.PathAndQuery) : "/";
    }

    /// <summary>Keeps redirects inside this site.</summary>
    public static string Local(string? url) =>
        url is ['/'] or ['/', not ('/' or '\\'), ..] && !url.Any(char.IsControl) ? url : "/";

    /// <summary>Every change must carry the anti-forgery token, including posts that read no form fields.</summary>
    public static RouteGroupBuilder MapPosts(this IEndpointRouteBuilder routes) =>
        routes.MapGroup("").WithMetadata(new RequireAntiforgeryTokenAttribute()).AddEndpointFilter(async (context, next) =>
            context.HttpContext.Features.Get<IAntiforgeryValidationFeature>() is { IsValid: true } ? await next(context) : Results.StatusCode(400));
}

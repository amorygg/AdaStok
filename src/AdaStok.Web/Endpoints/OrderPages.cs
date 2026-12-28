using AdaStok.Core;
using AdaStok.Infrastructure.Purchasing;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using AdaStok.Web.Pages;

namespace AdaStok.Web.Endpoints;

/// <summary>Purchase orders and suppliers.</summary>
internal static class OrderPages
{
    public static void MapOrders(this WebApplication app)
    {
        var pages = app.MapGroup("/b/{tenant:guid}").RequireAuthorization();
        var changes = app.MapPosts().MapGroup("/b/{tenant:guid}").RequireAuthorization();

        pages.MapGet("/orders", (Guid tenant, HttpContext http, Orders orders, CancellationToken cancel) => ListAsync(tenant, http, orders, cancel));
        changes.MapPost("/orders", async (Guid tenant, IFormCollection form, HttpContext http, Orders orders, CancellationToken cancel) =>
        {
            var start = new StartOrder(form["Supplier"], form.Where("Site").Site, form.Day("ExpectedOn"), form["Note"]);
            var visit = await orders.StartAsync(http.User.Caller(), tenant, start, cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await ListAsync(tenant, http, orders, cancel, visit.Result.Error, start)
                : Reply.Show(http, visit, id => Results.LocalRedirect($"/b/{tenant}/orders/{id}"));
        });
        pages.MapGet("/orders/{order:guid}", (Guid tenant, Guid order, string? done, Guid? line, HttpContext http, Orders orders, CancellationToken cancel) => GetAsync(tenant, order, http, orders, cancel, done, line));
        pages.MapGet("/orders/{order:guid}/paper", async (Guid tenant, Guid order, HttpContext http, Orders orders, CancellationToken cancel) =>
        {
            var visit = await orders.GetAsync(http.User.Caller(), tenant, order, cancel);
            return Reply.Show(http, visit, view => Reply.Page<OrderPaperPage>(new { visit.Shell, View = view }));
        });

        changes.MapPost("/orders/{order:guid}/scan", async (Guid tenant, Guid order, IFormCollection form, HttpContext http, Orders orders, CancellationToken cancel) =>
            await AddedAsync(await orders.ScanAsync(http.User.Caller(), tenant, order, form["Text"], cancel), tenant, order, http, orders, cancel));
        changes.MapPost("/orders/{order:guid}/lines", async (Guid tenant, Guid order, IFormCollection form, HttpContext http, Orders orders, CancellationToken cancel) =>
            await AddedAsync(await orders.AddPackAsync(http.User.Caller(), tenant, order, form.Id("Pack"), cancel), tenant, order, http, orders, cancel));

        // Saves what is on the page first, whichever button was pressed, and then does what the button says.
        changes.MapPost("/orders/{order:guid}/save", async (Guid tenant, Guid order, IFormCollection form, HttpContext http, Orders orders, CancellationToken cancel) =>
        {
            var caller = http.User.Caller();
            Guid? remove = form["Act"].ToString().Split('/') is ["remove", var id] && Guid.TryParse(id, out var line) ? line : null;
            var typed = form.Where(f => f.Key.StartsWith("q-") || f.Key.StartsWith("p-")).ToDictionary(f => f.Key, f => f.Value.ToString());
            var prices = typed.Where(t => t.Key.StartsWith("p-") && Guid.TryParse(t.Key[2..], out _)).ToDictionary(t => Guid.Parse(t.Key[2..]), t => t.Value);
            var visit = await orders.SetLinesAsync(caller, tenant, order, form.Quantities(), prices, remove, cancel);
            var next = form["Next"].ToString();
            if (visit.Result.Ok && next is "submit" or "send")
                // Saving counted the version up by one. Anything else that happened since makes this step refuse.
                visit = next == "submit" ? await orders.SubmitAsync(caller, tenant, order, form.Number("Version") + 1, cancel) : await orders.SendAsync(caller, tenant, order, form.Number("Version") + 1, cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await GetAsync(tenant, order, http, orders, cancel, error: visit.Result.Error, typed: typed)
                : Reply.Show(http, visit, _ => Results.LocalRedirect($"/b/{tenant}/orders/{order}?done={next switch { "submit" => "order_submitted", "send" => "order_sent", _ => remove is null ? "order_saved" : "order_line_removed" }}"));
        });

        void Change(string route, string done, Func<Orders, Caller, Guid, Guid, IFormCollection, CancellationToken, Task<Visit<bool>>> change) =>
            changes.MapPost("/orders/{order:guid}/" + route, async (Guid tenant, Guid order, IFormCollection form, HttpContext http, Orders orders, CancellationToken cancel) =>
            {
                var visit = await change(orders, http.User.Caller(), tenant, order, form, cancel);
                return Reply.CanCorrect(visit.Result.Error) ? await GetAsync(tenant, order, http, orders, cancel, error: visit.Result.Error)
                    : Reply.Show(http, visit, _ => Results.LocalRedirect($"/b/{tenant}/orders/{order}?done={done}"));
            });
        Change("approve", "order_approved", (o, caller, tenant, order, form, cancel) => o.ApproveAsync(caller, tenant, order, form.Number("Version"), cancel));
        Change("reject", "order_rejected", (o, caller, tenant, order, form, cancel) => o.RejectAsync(caller, tenant, order, form["RejectReason"], cancel));
        Change("send", "order_sent", (o, caller, tenant, order, form, cancel) => o.SendAsync(caller, tenant, order, form.Number("Version"), cancel));
        Change("revise", "order_revised", (o, caller, tenant, order, _, cancel) => o.ReviseAsync(caller, tenant, order, cancel));
        Change("reschedule", "order_rescheduled", (o, caller, tenant, order, form, cancel) => o.RescheduleAsync(caller, tenant, order, form.Day("ExpectedOn"), cancel));
        Change("cancel", "order_cancelled", (o, caller, tenant, order, form, cancel) => o.CancelAsync(caller, tenant, order, form["OrderReason"], cancel));
        Change("close-short", "order_short", (o, caller, tenant, order, form, cancel) => o.CloseShortAsync(caller, tenant, order, form.Id("Line"), form["Short"], form["ShortReason"], form.Id("CommandKey"), cancel));

        pages.MapGet("/suppliers", (Guid tenant, string? done, HttpContext http, Suppliers suppliers, CancellationToken cancel) => SuppliersAsync(tenant, http, suppliers, cancel, done));
        changes.MapPost("/suppliers", async (Guid tenant, IFormCollection form, HttpContext http, Suppliers suppliers, CancellationToken cancel) =>
        {
            Guid? id = Guid.TryParse(form["Id"], out var known) ? known : null;
            var visit = await suppliers.SaveAsync(http.User.Caller(), tenant, id, form["SupplierName"], form["Contact"], form["LeadDays"], cancel);
            return Reply.CanCorrect(visit.Result.Error) ? await SuppliersAsync(tenant, http, suppliers, cancel, error: visit.Result.Error, at: id, typed: (form["SupplierName"], form["Contact"], form["LeadDays"]))
                : Reply.Show(http, visit, _ => Results.LocalRedirect($"/b/{tenant}/suppliers?done=supplier_saved"));
        });
    }

    private static async Task<IResult> AddedAsync(Visit<ScanResult> visit, Guid tenant, Guid order, HttpContext http, Orders orders, CancellationToken cancel)
    {
        if (Reply.CanCorrect(visit.Result.Error)) return await GetAsync(tenant, order, http, orders, cancel, error: visit.Result.Error);
        if (visit.Result is not { Ok: true, Value: { } scan }) return Reply.Refuse(http, visit.Shell, visit.Result.Error!);
        return scan.LineId is { } line ? Results.LocalRedirect($"/b/{tenant}/orders/{order}?done={(scan.Outcome == ScanOutcome.Added ? "order_line_added" : "order_line_there")}&line={line}")
            : scan.Text.Length == 0 ? Results.LocalRedirect($"/b/{tenant}/orders/{order}") : await GetAsync(tenant, order, http, orders, cancel, scan: scan);
    }

    private static async Task<IResult> ListAsync(Guid tenant, HttpContext http, Orders orders, CancellationToken cancel, Error? error = null, StartOrder? typed = null)
    {
        var visit = await orders.ListAsync(http.User.Caller(), tenant, cancel);
        return Reply.Show(http, visit, view => Reply.Page<OrdersPage>(new { visit.Shell, View = view, Error = error, Typed = typed }, error is null ? 200 : Reply.StatusOf(error)));
    }

    private static async Task<IResult> GetAsync(Guid tenant, Guid order, HttpContext http, Orders orders, CancellationToken cancel, string? done = null, Guid? line = null, Error? error = null, ScanResult? scan = null, IReadOnlyDictionary<string, string>? typed = null)
    {
        var visit = await orders.GetAsync(http.User.Caller(), tenant, order, cancel);
        return Reply.Show(http, visit, view => Reply.Page<OrderPage>(new { visit.Shell, View = view, Done = done, Line = line, Error = error, Scan = scan, Typed = typed }, error is null ? 200 : Reply.StatusOf(error)));
    }

    private static async Task<IResult> SuppliersAsync(Guid tenant, HttpContext http, Suppliers suppliers, CancellationToken cancel, string? done = null, Error? error = null, Guid? at = null, (string?, string?, string?) typed = default)
    {
        var visit = await suppliers.ListAsync(http.User.Caller(), tenant, cancel);
        return Reply.Show(http, visit, view => Reply.Page<SuppliersPage>(new { visit.Shell, View = view, Done = done, Error = error, At = at, Typed = typed }, error is null ? 200 : Reply.StatusOf(error)));
    }
}

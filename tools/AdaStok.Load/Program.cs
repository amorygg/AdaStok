using System.Diagnostics;
using AdaStok.Infrastructure;
using AdaStok.Infrastructure.Reports;
using AdaStok.Infrastructure.Stock;
using AdaStok.Infrastructure.Tenancy;
using AdaStok.Load;
using Microsoft.Extensions.DependencyInjection;

// Measures the real app on invented data. It works only in its own database, adastok_load, and removes it at the end.
//   dotnet run -c Release --project tools/AdaStok.Load -- [seconds=60] [stations=25] [items=100000] [movements=1000000] [cycles=1] [keep] [reuse]
int Setting(string name, int normal) => args.Select(a => a.Split('=')).FirstOrDefault(a => a[0] == name) is [_, var text] ? int.Parse(text) : normal;
var cycles = Setting("cycles", 1);
var (seconds, stations, items, movements) = (Setting("seconds", 60), Setting("stations", 25), Setting("items", 100_000), Setting("movements", 1_000_000));
var adminFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AdaStok-dev", "test-admin-connection.txt");
var admin = Environment.GetEnvironmentVariable("ADASTOK_TEST_ADMIN") ?? File.ReadAllText(adminFile);
var server = new Uri("http://localhost:5299");

var seed = new Seed(admin);
var clock = Stopwatch.StartNew();
Console.WriteLine(args.Contains("reuse") ? $"Going on with {Seed.Database}." : $"Filling {Seed.Database}: 10 businesses, {items:N0} items, {movements:N0} movements.");
var failed = 0.0;
Process? web = null;
try
{
    var shops = args.Contains("reuse") ? await seed.ReuseAsync() : await seed.FillAsync(items, movements);
    Console.WriteLine($"Ready after {clock.Elapsed.TotalSeconds:0} s.");
    web = StartWeb();
    await UntilHealthyAsync();
    web.Refresh();
    Console.WriteLine($"App started with {web.WorkingSet64 / 1048576} MiB.\n");

    var measures = new Measures();
    var places = shops.SelectMany(s => s.Staff.Select(e => (Shop: s, Email: e))).ToList();
    var staff = Enumerable.Range(0, stations).Select(i => new Staff(server, places[i % places.Count].Shop, places[i % places.Count].Email, i + 1, measures)).ToList();
    await Task.WhenAll(staff.Select(s => s.SignInAsync()));

    // The first requests compile code and fill caches. A shop meets that once a day, so it is not part of the measure.
    using (var warm = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Min(15, seconds)))) await Task.WhenAll(staff.Select(s => s.WorkAsync(warm.Token)));
    measures.Restart();

    Console.WriteLine($"{stations} stations for {seconds} s");
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
    var peak = WatchAsync(web, stop.Token);
    await Task.WhenAll(staff.Select(s => s.WorkAsync(stop.Token)));
    failed += measures.Print(new Dictionary<string, double> { ["Scan and look up"] = 250, ["Confirm a ten-line delivery"] = 750 }) + measures.Failures;
    Console.WriteLine($"Memory of the app: {await peak} MiB at most.\n");
    // Busy and quiet periods in turn. Memory that is still higher after every rest would be a leak.
    for (var cycle = 2; cycle <= cycles; cycle++)
    {
        using var end = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        var most = WatchAsync(web, end.Token);
        await Task.WhenAll(staff.Select(s => s.WorkAsync(end.Token)));
        await Task.Delay(TimeSpan.FromSeconds(30));
        web.Refresh();
        Console.WriteLine($"Busy period {cycle}: {await most} MiB at most, {web.WorkingSet64 / 1048576} MiB after 30 s of rest, {measures.Failures} wrong answers so far.");
    }

    // Reports run in this process on the same database, one at a time, for the largest business.
    await using var services = new ServiceCollection().AddAdaStokData(seed.AppConnection).BuildServiceProvider();
    var (owner, reports, views) = (new Caller(shops[0].Owner, true), services.GetRequiredService<ReportService>(), services.GetRequiredService<StockViews>());
    var alone = new Measures();
    async Task TimeAsync(string name, int times, Func<Task> work)
    {
        for (var i = 0; i < times; i++)
        {
            var start = Stopwatch.GetTimestamp();
            await work();
            alone.Add(name, Stopwatch.GetElapsedTime(start));
        }
    }
    async Task PageAsync<T>(Report<T> report) => await TimeAsync($"Report: {report.Key}", 5, async () => { if (!(await reports.PageAsync(owner, shops[0].Id, report, new())).Result.Ok) alone.Wrong(report.Key); });
    await PageAsync(ReportService.Stock);
    await PageAsync(ReportService.Statement);
    await PageAsync(ReportService.Changes);
    await PageAsync(ReportService.Slow);
    await PageAsync(ReportService.Deliveries);
    await PageAsync(ReportService.Corrections);
    await TimeAsync("Today page", 5, () => services.GetRequiredService<Workspaces>().TodayAsync(owner, shops[0].Id, null));
    await TimeAsync("Waiting too long", 3, () => services.GetRequiredService<Exceptions>().ListAsync(owner, shops[0].Id));
    var before = GC.GetTotalMemory(true) / 1048576;
    await TimeAsync($"File: statement, {shops[0].Items:N0} rows", 1, async () =>
    {
        var visit = await reports.DownloadAsync(owner, shops[0].Id, ReportService.Statement, new(), (_, _) => new SheetLayout<StatementRow>("Mutasi", [new("Kode", r => r.Item.Code), new("Awal", r => r.Start), new("Akhir", r => r.End)], "Tentang", (rows, _) => [("Baris", rows)]));
        await using var file = visit.Result.Value;
        Console.WriteLine($"The statement file has {file.Length / 1048576.0:0.0} MiB. Live memory went from {before} to {GC.GetTotalMemory(true) / 1048576} MiB.");
    });
    foreach (var shop in shops.Take(2))
        await TimeAsync($"Whole ledger check, {shop.Items:N0} items", 1, async () =>
        {
            var check = (await views.CheckAsync(new(shop.Owner, true), shop.Id)).Result.Value;
            if (check.Differences.Count > 0) alone.Wrong($"{check.Differences.Count} positions disagree with their history");
        });
    failed += alone.Print(new Dictionary<string, double>()) + alone.Failures;
    Console.WriteLine($"\n{staff.Sum(s => s.Receipts):N0} deliveries saved. {(failed == 0 ? "Everything within its limit." : "NOT within the limits.")}");
}
finally
{
    if (web is { HasExited: false }) web.Kill(entireProcessTree: true);
    web?.WaitForExit(5000);
    if (!args.Contains("keep")) await seed.DropAsync();
}
return failed == 0 ? 0 : 1;

Process StartWeb()
{
    var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
    var root = new DirectoryInfo(AppContext.BaseDirectory);
    while (!File.Exists(Path.Combine(root.FullName, "AdaStok.slnx"))) root = root.Parent!;
    var folder = Path.Combine(root.FullName, "src", "AdaStok.Web");
    var start = new ProcessStartInfo("dotnet", $"\"{Path.Combine(folder, "bin", configuration, "net10.0", "AdaStok.Web.dll")}\"") { WorkingDirectory = folder, UseShellExecute = false, RedirectStandardOutput = true };
    // Plain http on this PC needs the development cookies. Everything else runs as it would on a server.
    foreach (var (name, value) in new Dictionary<string, string> { ["ASPNETCORE_ENVIRONMENT"] = "Development", ["ASPNETCORE_URLS"] = server.ToString(), ["ConnectionStrings__App"] = seed.AppConnection, ["SignInAttemptsPerMinute"] = "100000", ["Logging__LogLevel__Default"] = "Warning", ["Logging__LogLevel__Microsoft"] = "Warning", ["DOTNET_gcServer"] = "0" })
        start.Environment[name] = value;
    var process = Process.Start(start)!;
    process.OutputDataReceived += (_, line) => { if (line.Data?.Contains("fail:") == true) Console.WriteLine($"  app: {line.Data}"); };
    process.BeginOutputReadLine();
    return process;
}

async Task UntilHealthyAsync()
{
    using var http = new HttpClient();
    for (var i = 0; i < 60; i++)
    {
        try { if ((await http.GetAsync(new Uri(server, "/health"))).IsSuccessStatusCode) return; } catch (HttpRequestException) { }
        await Task.Delay(500);
    }
    throw new InvalidOperationException("The app did not start.");
}

static async Task<long> WatchAsync(Process process, CancellationToken stop)
{
    long most = 0;
    while (!stop.IsCancellationRequested)
    {
        process.Refresh();
        most = Math.Max(most, process.WorkingSet64 / 1048576);
        try { await Task.Delay(500, stop); } catch (OperationCanceledException) { }
    }
    return most;
}

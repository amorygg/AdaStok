using System.Net;
using System.Text.RegularExpressions;

namespace AdaStok.Load;

/// <summary>One person at one station. It opens the real pages, sends the real forms and waits a moment between them.</summary>
internal sealed partial class Staff(Uri server, Shop shop, string email, int seed, Measures measures)
{
    private readonly HttpClient _http = new(new SocketsHttpHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = true, MaxAutomaticRedirections = 5 }) { BaseAddress = server, Timeout = TimeSpan.FromSeconds(30) };
    private readonly Random _random = new(seed);
    private string _html = "";
    private string _path = "";

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"|value=\"([^\"]+)\"[^>]*name=\"__RequestVerificationToken\"")]
    private static partial Regex Token();
    [GeneratedRegex("name=\"(q-[0-9a-f-]{36})\"")]
    private static partial Regex QuantityField();

    public int Receipts { get; private set; }
    public int Sales { get; private set; }

    public async Task SignInAsync()
    {
        await GetAsync("/sign-in", null);
        await PostAsync("/sign-in", null, ("Email", email), ("Password", Seed.Password));
        await GetAsync($"/b/{shop.Id}/today", null);
        if (!_path.EndsWith("/today")) throw new InvalidOperationException($"{email} could not sign in and landed on {_path}.");
    }

    public async Task WorkAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            var next = _random.Next(100);
            if (next < 70) await GetAsync($"/b/{shop.Id}/stock?find=899{Item():D9}", "Scan and look up");
            else if (next < 82) await GetAsync($"/b/{shop.Id}/stock?find=kabel+{Item() % 900}", "Search by words");
            else if (next < 88) await GetAsync($"/b/{shop.Id}/stock", "Stock list");
            else await ReceiveAsync();
            try { await Task.Delay(_random.Next(150, 450), stop); } catch (OperationCanceledException) { }
        }
    }

    private async Task ReceiveAsync()
    {
        await GetAsync($"/b/{shop.Id}/receive", "Open the receive page");
        var site = Regex.Match(_html, "name=\"Site\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        await PostAsync($"/b/{shop.Id}/receive", "Start a delivery", ("Site", site), ("Supplier", $"Pemasok {_random.Next(1, 30)}"), ("SlipNo", $"T-{Guid.NewGuid():N}"), ("OccurredOn", $"{DateTime.UtcNow.AddHours(7):yyyy-MM-dd}"));
        var draft = _path.Split('?')[0];
        // The busiest item is on every second delivery, so stations really wait for each other.
        var items = new HashSet<int> { _random.Next(2) == 0 ? 1 : Item() };
        while (items.Count < 10) items.Add(Item());
        foreach (var item in items) await PostAsync($"{draft}/scan", "Scan into a delivery", ("Text", $"899{item:D9}"), ("ScanKey", $"{Guid.NewGuid()}"));
        await PostAsync($"{draft}/quantities", "Save ten amounts and review", [("Next", "review"), .. QuantityField().Matches(_html).Select(m => m.Groups[1].Value).Distinct().Select(f => (f, $"{_random.Next(1, 9)}"))]);
        await PostAsync($"{draft}/confirm", "Confirm a ten-line delivery", ("Version", Hidden("Version")), ("CommandKey", Hidden("CommandKey")));
        if (_path.Contains("work_saved")) Receipts++; else measures.Wrong($"A delivery was not saved: {_path}");
    }

    private int Item() => _random.Next(1, shop.Items + 1);
    private string Hidden(string name) => Regex.Match(_html, $"name=\"{name}\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;

    private async Task GetAsync(string path, string? measure) => await SendAsync(measure, () => _http.GetAsync(path));

    private async Task PostAsync(string path, string? measure, params (string Name, string Value)[] fields)
    {
        var token = Token().Match(_html) is { Success: true } m ? m.Groups[1].Value + m.Groups[2].Value : "";
        await SendAsync(measure, () => _http.PostAsync(path, new FormUrlEncodedContent([new("__RequestVerificationToken", token), .. fields.Select(f => new KeyValuePair<string, string>(f.Name, f.Value))])));
    }

    /// <summary>Measured until the last byte, with the redirect that follows a saved form, because that is what the person waits for.</summary>
    private async Task SendAsync(string? measure, Func<Task<HttpResponseMessage>> send)
    {
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            using var response = await send();
            _html = await response.Content.ReadAsStringAsync();
            _path = response.RequestMessage!.RequestUri!.PathAndQuery;
            if (measure is not null) measures.Add(measure, System.Diagnostics.Stopwatch.GetElapsedTime(start));
            if (!response.IsSuccessStatusCode) measures.Wrong($"{(int)response.StatusCode} on {Regex.Replace(_path, "[0-9a-f-]{36}", "…")}");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { measures.Wrong(e.Message); }
    }
}

internal sealed class Measures
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, List<double>> _times = [];
    private readonly Dictionary<string, int> _wrong = [];

    public void Add(string name, TimeSpan time) { lock (_lock) { if (!_times.TryGetValue(name, out var list)) _times[name] = list = []; list.Add(time.TotalMilliseconds); } }
    public void Wrong(string what) { lock (_lock) _wrong[what] = _wrong.GetValueOrDefault(what) + 1; }
    public void Restart() { lock (_lock) _times.Clear(); }
    public int Failures => _wrong.Values.Sum();

    public double Print(IReadOnlyDictionary<string, double> limits)
    {
        Console.WriteLine($"{"",-32}{"times",7}{"p50",8}{"p95",8}{"p99",8}{"limit p95",11}");
        var missed = 0;
        foreach (var (name, times) in _times)
        {
            times.Sort();
            double At(double part) => times[(int)Math.Min(times.Count - 1, Math.Floor(times.Count * part))];
            var late = limits.TryGetValue(name, out var limit) && At(0.95) > limit;
            if (late) missed++;
            Console.WriteLine($"{name,-32}{times.Count,7}{At(0.5),8:0}{At(0.95),8:0}{At(0.99),8:0}{(limit > 0 ? $"{limit:0} {(late ? "OVER" : "ok")}" : ""),11}");
        }
        foreach (var (what, count) in _wrong) Console.WriteLine($"  WRONG {count} x {what}");
        return missed;
    }
}

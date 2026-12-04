using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Matchbox;

/// Stock ticker card from Yahoo Finance's public chart data — Stocks.swift.
sealed class Stocks
{
    public static readonly Stocks Shared = new();
    readonly object l = new();
    List<JsonObject> quotes = new();
    string? error;
    int version;
    DateTime lastFetch = DateTime.MinValue;
    bool anyOpen, busy;
    Every? timer;
    public const int MaxSymbols = 8;

    static readonly HttpClient Client = MakeClient();
    static HttpClient MakeClient()
    {
        var c = new HttpClient(new SocketsHttpHandler { UseCookies = false, AutomaticDecompression = System.Net.DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(15) };
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) MatchboxDashboard/1.0");
        c.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US");
        return c;
    }

    public int Version { get { lock (l) return version; } }

    public void Start()
    {
        timer = new Every(10, Tick);
        Config.Shared.Changed += () =>
        {
            var want = Symbols().Select(s => s.symbol).ToList();
            List<string> have; lock (l) have = quotes.Select(q => J.Str(q["symbol"]) ?? "").ToList();
            if (!want.SequenceEqual(have)) Task.Run(Refresh);
        };
        Task.Run(Refresh);
    }

    void Tick()
    {
        bool open; lock (l) open = anyOpen;
        if ((DateTime.UtcNow - lastFetch).TotalSeconds >= (open ? 30 : 900)) Refresh();
    }

    static List<(string symbol, string name)> Symbols() =>
        J.Objs(Config.Shared.Value("stocks.symbols")).Select(d => (J.Str(d["symbol"]) ?? "", J.Str(d["name"]) ?? J.Str(d["symbol"]) ?? ""))
            .Where(s => s.Item1.Length > 0).Take(MaxSymbols).ToList();

    public JsonObject Snapshot { get { lock (l) return J.O(("stocks", J.A(quotes)), ("error", error)); } }
    public string? LastError { get { lock (l) return error; } }

    public void Refresh()
    {
        lastFetch = DateTime.UtcNow;
        var syms = Symbols();
        if (!Config.Shared.Bool("cards.stocks", true) || syms.Count == 0)
        {
            lock (l) { bool changed = quotes.Count > 0 || error != null; quotes = new(); error = null; anyOpen = false; if (changed) version++; }
            return;
        }
        lock (l) { if (busy) return; busy = true; }
        try
        {
            var tasks = syms.Select(s => Fetch(s.symbol)).ToArray();
            try { Task.WaitAll(tasks); } catch { }
            var results = tasks.Select((t, i) =>
            {
                var q = t.IsCompletedSuccessfully ? t.Result : null;
                if (q != null && string.IsNullOrEmpty(J.Str(q["name"]))) q["name"] = syms[i].name;
                return q;
            }).ToList();
            int failures = results.Count(r => r == null);
            lock (l)
            {
                if (failures < syms.Count || failures == syms.Count)
                {
                    var old = new Dictionary<string, JsonObject>();
                    foreach (var q in quotes) if (J.Str(q["symbol"]) is string s) old.TryAdd(s, q);
                    quotes = syms.Select((s, i) => results[i] ?? old.GetValueOrDefault(s.symbol)).Where(q => q != null).Select(q => q!).ToList();
                }
                error = failures == syms.Count ? "Couldn’t reach Yahoo Finance" : failures > 0 ? $"{failures} symbol{(failures == 1 ? "" : "s")} didn’t load" : null;
                anyOpen = quotes.Any(q => J.Str(q["state"]) == "open");
                version++;
            }
        }
        finally { lock (l) busy = false; }
    }

    static async Task<JsonObject?> Fetch(string symbol)
    {
        var r = await Http.GetAsync($"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(symbol)}?range=1d&interval=5m&includePrePost=false", Client);
        if (r.Status != 200 || J.Parse(r.Data) is not JsonNode j) return null;
        var res = J.Objs(J.At(j, "chart.result")).FirstOrDefault();
        var meta = J.Obj(res?["meta"]);
        if (meta == null || J.Num(meta["regularMarketPrice"]) is not double price) return null;
        double prev = J.Num(meta["chartPreviousClose"]) ?? J.Num(meta["previousClose"]) ?? price;
        var closes = J.Arr(J.Objs(J.At(res, "indicators.quote")).FirstOrDefault()?["close"]).Select(J.Num).Where(x => x != null).Select(x => x!.Value).ToList();
        int step = Math.Max(1, (int)Math.Ceiling(closes.Count / 80.0));
        var pts = new List<double>();
        for (int i = 0; i < closes.Count; i += step) pts.Add(Math.Round(closes[i] * 1e4) / 1e4);
        if (closes.Count > 0 && (pts.Count == 0 || pts[^1] != closes[^1])) pts.Add(closes[^1]);
        double now = Text.NowSec;
        var state = "closed";
        if (J.Obj(meta["currentTradingPeriod"]) is JsonObject tp)
        {
            bool Inside(string k) => J.Num(J.At(tp, k + ".start")) is double s && J.Num(J.At(tp, k + ".end")) is double e && now >= s && now < e;
            state = Inside("regular") ? "open" : Inside("pre") ? "pre" : Inside("post") ? "post" : "closed";
        }
        double t = J.Num(meta["regularMarketTime"]) ?? 0;
        if (state == "open" && now - t > 3 * 3600) state = "closed";
        return J.O(("symbol", J.Str(meta["symbol"]) ?? symbol), ("name", J.Str(meta["shortName"]) ?? J.Str(meta["longName"]) ?? ""),
            ("price", price), ("prev", prev), ("change", price - prev), ("pct", prev != 0 ? (price - prev) / prev * 100 : 0),
            ("currency", J.Str(meta["currency"]) ?? ""), ("exchange", J.Str(meta["fullExchangeName"]) ?? J.Str(meta["exchangeName"]) ?? ""),
            ("time", t * 1000), ("state", state), ("points", J.A(pts.Select(p => (object?)p))),
            ("url", "https://finance.yahoo.com/quote/" + Uri.EscapeDataString(symbol)));
    }

    static readonly HashSet<string> SearchTypes = new() { "EQUITY", "ETF", "INDEX", "MUTUALFUND", "CRYPTOCURRENCY", "CURRENCY", "FUTURE" };

    public JsonObject Search(string q)
    {
        var s = q.Trim();
        if (s.Length == 0) return J.O(("results", new JsonArray()));
        var r = Http.Get($"https://query1.finance.yahoo.com/v1/finance/search?q={Uri.EscapeDataString(s)}&quotesCount=8&newsCount=0&listsCount=0", Client);
        if (J.Parse(r.Data) is not JsonObject j) return J.O(("error", "Couldn’t reach Yahoo Finance"), ("results", new JsonArray()));
        return J.O(("results", J.A(J.Objs(j["quotes"]).Where(x => J.Str(x["symbol"]) != null && SearchTypes.Contains(J.Str(x["quoteType"]) ?? ""))
            .Select(x => (object?)J.O(("symbol", J.Str(x["symbol"])), ("name", J.Str(x["shortname"]) ?? J.Str(x["longname"]) ?? J.Str(x["symbol"])),
                ("type", J.Str(x["typeDisp"]) ?? J.Str(x["quoteType"]) ?? ""), ("exchange", J.Str(x["exchDisp"]) ?? ""))))));
    }
}

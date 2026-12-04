using System.Text;
using System.Text.Json.Nodes;
using System.Xml;

namespace Matchbox;

/// Weather (Open-Meteo), sports (ESPN scoreboards) and headlines (RSS/Atom) — FeedService.swift.
sealed class FeedService
{
    public static readonly FeedService Shared = new();
    readonly object l = new();
    JsonNode? weather;
    double? weatherAt;
    List<JsonObject> sports = new();
    DateTime? sportsAt;
    List<JsonObject> news = new();
    readonly Dictionary<string, string> errors = new();
    int version;
    readonly List<Every> timers = new();
    Debounce? pending;

    public void Start()
    {
        RefreshAll();
        timers.Add(new Every(30, () =>
        {
            bool live; DateTime? at;
            lock (l) { live = sports.Any(g => J.Str(g["state"]) == "in"); at = sportsAt; }
            if (live || at == null || (DateTime.UtcNow - at.Value).TotalSeconds > 180) RefreshSports();
        }));
        timers.Add(new Every(600, RefreshWeather));
        timers.Add(new Every(600, RefreshNews));
        pending = new Debounce(1.0, RefreshAll);
        Config.Shared.Changed += () => pending.Poke();
    }

    public void RefreshAll() { Task.Run(RefreshWeather); Task.Run(RefreshSports); Task.Run(RefreshNews); }

    public int Version { get { lock (l) return version; } }

    public JsonObject Snapshot
    {
        get
        {
            lock (l)
            {
                return J.O(("version", version), ("weather", weather?.DeepClone()),
                    ("weatherAt", weatherAt), ("sports", J.A(sports.Select(s => (object)s.DeepClone()))),
                    ("sportsLive", sports.Any(g => J.Str(g["state"]) == "in")),
                    ("news", J.A(news.Select(s => (object)s.DeepClone()))),
                    ("errors", J.O(errors.Select(e => (e.Key, (object?)e.Value)).ToArray())));
            }
        }
    }
    public Dictionary<string, string> Errors { get { lock (l) return new(errors); } }

    void SetError(string k, string? v) { lock (l) { if (v == null) errors.Remove(k); else errors[k] = v; } }

    // MARK: Weather

    public void RefreshWeather()
    {
        var c = Config.Shared;
        double lat = c.Double("location.lat", 37.7749), lon = c.Double("location.lon", -122.4194);
        bool metric = c.Str("units", "imperial") == "metric";
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var url = "https://api.open-meteo.com/v1/forecast?latitude=" + lat.ToString(inv) + "&longitude=" + lon.ToString(inv)
            + "&current=temperature_2m,apparent_temperature,relative_humidity_2m,weather_code,wind_speed_10m,wind_direction_10m,is_day,precipitation,pressure_msl,uv_index,visibility,dew_point_2m"
            + "&hourly=temperature_2m,weather_code,precipitation_probability,is_day"
            + "&daily=weather_code,temperature_2m_max,temperature_2m_min,sunrise,sunset,precipitation_probability_max,uv_index_max,precipitation_sum,wind_speed_10m_max"
            + "&timezone=auto&forecast_days=7&forecast_hours=24"
            + "&temperature_unit=" + (metric ? "celsius" : "fahrenheit") + "&wind_speed_unit=" + (metric ? "kmh" : "mph");
        var (j, err) = Http.GetJson(url);
        if (j != null && err == null)
        {
            lock (l) { weather = j; weatherAt = Text.NowMs; version++; }
            SetError("weather", null);
        }
        else SetError("weather", err ?? "Bad weather response");
    }

    // MARK: Sports

    public static readonly Dictionary<string, string> LeagueNames = new()
    {
        ["football/nfl"] = "NFL", ["basketball/nba"] = "NBA", ["baseball/mlb"] = "MLB", ["hockey/nhl"] = "NHL",
        ["basketball/wnba"] = "WNBA", ["football/college-football"] = "NCAAF",
        ["basketball/mens-college-basketball"] = "NCAAM", ["basketball/womens-college-basketball"] = "NCAAW",
        ["soccer/usa.1"] = "MLS", ["soccer/eng.1"] = "Premier League", ["soccer/esp.1"] = "La Liga",
        ["soccer/uefa.champions"] = "Champions League", ["soccer/usa.nwsl"] = "NWSL",
    };

    public void RefreshSports()
    {
        var c = Config.Shared;
        var leagues = c.Strings("sports.leagues");
        var favs = c.Strings("sports.favorites").Select(s => s.Trim().ToUpperInvariant()).ToHashSet();
        if (leagues.Count == 0) { lock (l) { sports = new(); sportsAt = DateTime.UtcNow; version++; } return; }
        var all = new List<JsonObject>();
        var errs = new List<string>();
        Parallel.ForEach(leagues, league =>
        {
            var (j, err) = Http.GetJson($"https://site.api.espn.com/apis/site/v2/sports/{league}/scoreboard");
            if (j is not JsonObject o) { lock (errs) errs.Add($"{league}: {err ?? "bad response"}"); return; }
            var parsed = ParseScoreboard(o, league, favs);
            lock (all) all.AddRange(parsed);
        });
        static int Rank(JsonObject g) => J.Str(g["state"]) switch { "in" => 0, "pre" => 1, _ => 2 };
        all.Sort((a, b) =>
        {
            bool fa = J.Bool(a["favorite"]) == true, fb = J.Bool(b["favorite"]) == true;
            if (Rank(a) != Rank(b)) return Rank(a).CompareTo(Rank(b));
            if (fa != fb) return fa ? -1 : 1;
            string da = J.Str(a["date"]) ?? "", db = J.Str(b["date"]) ?? "";
            return Rank(a) == 2 ? string.CompareOrdinal(db, da) : string.CompareOrdinal(da, db);
        });
        lock (l) { sports = all; sportsAt = DateTime.UtcNow; version++; }
        SetError("sports", errs.Count == 0 ? null : string.Join("; ", errs));
    }

    static List<JsonObject> ParseScoreboard(JsonObject j, string league, HashSet<string> favorites)
    {
        var abbrLeague = LeagueNames.GetValueOrDefault(league) ?? J.Str(J.Objs(j["leagues"]).FirstOrDefault()?["abbreviation"]) ?? league.ToUpperInvariant();
        var outp = new List<JsonObject>();
        foreach (var ev in J.Objs(j["events"]))
        {
            var comp = J.Objs(ev["competitions"]).FirstOrDefault();
            if (comp == null || comp["competitors"] is not JsonArray competitors) continue;
            var st = J.Obj(J.At(ev, "status.type")) ?? new JsonObject();
            var teams = new Dictionary<string, JsonObject>();
            bool isFav = false;
            foreach (var cc in competitors.OfType<JsonObject>())
            {
                var team = J.Obj(cc["team"]) ?? new JsonObject();
                var abbr = J.Str(team["abbreviation"]) ?? "?";
                var shortN = J.Str(team["shortDisplayName"]) ?? J.Str(team["name"]) ?? abbr;
                var display = J.Str(team["displayName"]) ?? shortN;
                bool fav = favorites.Contains(abbr.ToUpperInvariant()) || favorites.Contains(shortN.ToUpperInvariant()) || favorites.Contains(display.ToUpperInvariant());
                isFav |= fav;
                var record = J.Str(J.Objs(cc["records"]).FirstOrDefault()?["summary"]) ?? "";
                teams[J.Str(cc["homeAway"]) ?? "home"] = J.O(("abbr", abbr), ("name", shortN), ("color", J.Str(team["color"]) ?? "888888"),
                    ("alt", J.Str(team["alternateColor"]) ?? "ffffff"), ("score", J.Str(cc["score"]) ?? ""), ("record", record),
                    ("favorite", fav), ("winner", J.Bool(cc["winner"]) ?? false));
            }
            var nets = new List<string>();
            foreach (var b in J.Objs(comp["broadcasts"]))
                foreach (var n in J.Arr(b["names"]).Select(J.Str)) if (n != null && !nets.Contains(n)) nets.Add(n);
            if (nets.Count == 0)
                foreach (var g in J.Objs(comp["geoBroadcasts"]))
                    if (J.Str(J.At(g, "media.shortName")) is string n && !nets.Contains(n)) nets.Add(n);
            var sit = J.Obj(comp["situation"]);
            outp.Add(J.O(("id", J.Str(ev["id"]) ?? Guid.NewGuid().ToString()), ("league", abbrLeague), ("leagueKey", league),
                ("date", J.Str(ev["date"]) ?? ""), ("state", J.Str(st["state"]) ?? "pre"), ("detail", J.Str(st["shortDetail"]) ?? ""),
                ("home", teams.GetValueOrDefault("home") ?? new JsonObject()), ("away", teams.GetValueOrDefault("away") ?? new JsonObject()),
                ("broadcasts", J.A(nets)), ("situation", J.Str(sit?["downDistanceText"]) ?? J.Str(sit?["shortDownDistanceText"]) ?? ""),
                ("favorite", isFav)));
        }
        return outp;
    }

    // MARK: News

    public void RefreshNews()
    {
        var feeds = J.Objs(Config.Shared.Value("feeds")).Where(f => J.Bool(f["enabled"]) ?? true).ToList();
        var results = new List<(int, JsonObject)>();
        var errs = new List<string>();
        Parallel.For(0, feeds.Count, i =>
        {
            var f = feeds[i];
            var s = J.Str(f["url"]);
            if (s == null) return;
            var name = J.Str(f["name"]) is { Length: > 0 } n ? n : null;
            var r = Http.Get(s);
            if (r.Data == null || r.Error != null) { lock (errs) errs.Add($"{name ?? s}: {r.Error ?? "?"}"); return; }
            var (items, title) = ParseFeed(r.Data);
            if (items.Count == 0) { lock (errs) errs.Add($"{name ?? s}: no items"); return; }
            var host = Uri.TryCreate(s, UriKind.Absolute, out var u) ? u.Host : s;
            var feed = J.O(("name", name ?? title ?? host), ("items", J.A(items.Take(12))));
            lock (results) results.Add((i, feed));
        });
        lock (l) { news = results.OrderBy(r => r.Item1).Select(r => r.Item2).ToList(); version++; }
        SetError("news", errs.Count == 0 ? null : string.Join("; ", errs));
    }

    /// RSS 2.0 / Atom → [{title, link, date}] plus the channel title (FeedParser).
    public static (List<JsonObject> items, string? title) ParseFeed(byte[] data)
    {
        var items = new List<JsonObject>();
        string? channelTitle = null;
        try
        {
            using var r = XmlReader.Create(new MemoryStream(data), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, IgnoreComments = true });
            Dictionary<string, string>? cur = null;
            var text = new StringBuilder();
            while (r.Read())
            {
                switch (r.NodeType)
                {
                    case XmlNodeType.Element:
                        var name = r.Name;
                        bool empty = r.IsEmptyElement;
                        text.Clear();
                        if (name is "item" or "entry") cur = new();
                        if (cur != null && name == "link" && r.GetAttribute("href") is string href && !cur.ContainsKey("link")) cur["link"] = href;
                        if (empty) End(name);
                        break;
                    case XmlNodeType.Text: case XmlNodeType.CDATA: case XmlNodeType.SignificantWhitespace: case XmlNodeType.Whitespace:
                        text.Append(r.Value); break;
                    case XmlNodeType.EndElement:
                        End(r.Name); break;
                }
            }
            void End(string name)
            {
                var t = text.ToString().Trim();
                if (cur != null)
                {
                    switch (name)
                    {
                        case "title": cur["title"] = Text.Clean(t); break;
                        case "link": if (t.Length > 0) cur["link"] = t; break;
                        case "pubDate": case "published": case "updated": case "dc:date": if (!cur.ContainsKey("date")) cur["date"] = t; break;
                        case "item": case "entry":
                            if (cur.TryGetValue("title", out var title) && title.Length > 0)
                            {
                                var item = J.O(("title", title), ("link", cur.GetValueOrDefault("link") ?? ""));
                                if (cur.TryGetValue("date", out var d) && Text.ParseDate(d) is double ms) item["date"] = ms;
                                items.Add(item);
                            }
                            cur = null; break;
                    }
                }
                else if (name == "title" && channelTitle == null) channelTitle = Text.Clean(t);
                text.Clear();
            }
        }
        catch (Exception e) { if (items.Count == 0) Log.Write($"feed parse: {e.Message}"); }
        return (items, channelTitle);
    }
}

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;

namespace Matchbox;

/// Steam activity, exchange rates, kanji of the hour, rain radar, Slickdeals and QR codes — MoreFeeds.swift.
sealed class MoreFeeds
{
    public static readonly MoreFeeds Shared = new();
    readonly object l = new();
    readonly JsonObject data = new();
    readonly Dictionary<string, string> errors = new();
    int version;
    public int Version { get { lock (l) return version; } }
    readonly List<Every> timers = new();
    Debounce? pending;
    readonly Dictionary<string, List<string>> kanjiLists = new();
    int kanjiHour = -1; string kanjiLevel = "";
    readonly Dictionary<int, Dictionary<string, JsonObject>> schemaCache = new();

    public void Start()
    {
        RefreshAll();
        timers.Add(new Every(1200, RefreshSteam));
        timers.Add(new Every(3600, RefreshFX));
        timers.Add(new Every(60, () => RefreshKanji(false)));
        timers.Add(new Every(300, RefreshRadar));
        timers.Add(new Every(600, RefreshSlickdeals));
        pending = new Debounce(1.5, RefreshAll);
        Config.Shared.Changed += () => pending.Poke();
    }

    public void RefreshAll()
    {
        Task.Run(RefreshSteam); Task.Run(RefreshFX); Task.Run(() => RefreshKanji(true)); Task.Run(RefreshRadar); Task.Run(RefreshSlickdeals);
    }

    public JsonObject Snapshot
    {
        get
        {
            lock (l)
            {
                var d = (JsonObject)data.DeepClone();
                d["errors"] = J.O(errors.Select(e => (e.Key, (object?)e.Value)).ToArray());
                return d;
            }
        }
    }
    public Dictionary<string, string> Errors { get { lock (l) return new(errors); } }

    void Put(string k, JsonNode? v, string? error = null)
    {
        lock (l) { data[k] = v; if (error == null) errors.Remove(k); else errors[k] = error; version++; }
    }
    void SetError(string k, string? e) { lock (l) { if (e == null) errors.Remove(k); else errors[k] = e; version++; } }

    static readonly HttpClient Client = Http.Slow;
    static JsonNode? Json(string url) { var r = Http.Get(url, Client); return r.Error == null ? J.Parse(r.Data) : null; }
    static string Enc(string s) => Uri.EscapeDataString(s);

    // MARK: Steam activity

    const string SteamCDN = "https://shared.fastly.steamstatic.com/community_assets/images/apps/";

    public void RefreshSteam()
    {
        var c = Config.Shared;
        var key = c.Str("steam.apiKey", "").Trim(); var profile = c.Str("steam.profile", "");
        bool wantAch = c.Bool("cards.steamAchievements", true) || c.Bool("cards.steamClosest", true);
        bool wantNews = c.Bool("cards.steamNews", true);
        if (profile.Length == 0 || key.Length == 0)
        {
            Put("steamRecent", new JsonArray()); Put("steamClosest", new JsonArray()); Put("steamNews", new JsonArray());
            SetError("steamActivity", null);
            return;
        }
        if (J.Str(ExtraFeeds.Shared.ResolveSteam(profile)["steamid"]) is not string sid) return;
        var owned = Json($"https://api.steampowered.com/IPlayerService/GetOwnedGames/v1/?key={Enc(key)}&steamid={sid}&include_appinfo=1&include_played_free_games=1");
        if (J.Obj(J.At(owned, "response")) is not JsonObject resp) { SetError("steamActivity", "Steam didn’t accept the API key, or the profile is private."); return; }
        var games = J.Objs(resp["games"]).Where(g => (J.Int(g["playtime_forever"]) ?? 0) > 0)
            .OrderByDescending(g => J.Num(g["rtime_last_played"]) ?? 0).ToList();
        if (games.Count == 0 && resp["game_count"] == null) { SetError("steamActivity", "Your game list is private. In Steam, set Privacy › Game details to Public."); return; }
        SetError("steamActivity", null);
        if (wantAch) BuildAchievements(games.Take(25).ToList(), key, sid);
        if (wantNews) BuildNews(games.Take(18).ToList());
    }

    Dictionary<string, JsonObject> Schema(int appid)
    {
        lock (l) if (schemaCache.TryGetValue(appid, out var s)) return s;
        var o = new Dictionary<string, JsonObject>();
        foreach (var a in J.Objs(J.At(Json($"https://api.steampowered.com/IPlayerService/GetGameAchievements/v1/?appid={appid}&language=english"), "response.achievements")))
            if (J.Str(a["internal_name"]) is string n) o[n] = a;
        lock (l) schemaCache[appid] = o;
        return o;
    }

    void BuildAchievements(List<JsonObject> games, string key, string sid)
    {
        var recent = new List<JsonObject>(); var closest = new List<JsonObject>();
        foreach (var g in games)
        {
            if (J.Int(g["appid"]) is not int appid) continue;
            var gname = J.Str(g["name"]) ?? "";
            var ps = J.Obj(J.At(Json($"https://api.steampowered.com/ISteamUserStats/GetPlayerAchievements/v1/?key={Enc(key)}&steamid={sid}&appid={appid}&l=english"), "playerstats"));
            var list = J.Objs(ps?["achievements"]).ToList();
            if (list.Count == 0) continue;
            var sch = Schema(appid);
            var unlocked = list.Where(a => J.Int(a["achieved"]) == 1).ToList();
            var page = $"https://steamcommunity.com/profiles/{sid}/stats/{appid}/achievements/";
            JsonObject Item(JsonObject a)
            {
                var api = J.Str(a["apiname"]) ?? ""; var s = sch.GetValueOrDefault(api) ?? new JsonObject();
                var icon = J.Str(s["icon"]) is { Length: > 0 } ic ? SteamCDN + $"{appid}/" + ic : "";
                var pctS = J.Str(s["player_percent_unlocked"]);
                double pct = pctS != null && double.TryParse(pctS, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : J.Num(s["player_percent_unlocked"]) ?? 0;
                return J.O(("game", gname), ("appid", appid), ("name", J.Str(a["name"]) ?? J.Str(s["localized_name"]) ?? api),
                    ("desc", J.Str(a["description"]) is { Length: > 0 } d ? d : J.Str(s["localized_desc"]) ?? ""),
                    ("hidden", J.Bool(s["hidden"]) ?? false), ("icon", icon), ("pct", pct), ("got", unlocked.Count), ("total", list.Count), ("url", page));
            }
            foreach (var a in unlocked) { var it = Item(a); it["at"] = (J.Num(a["unlocktime"]) ?? 0) * 1000; recent.Add(it); }
            if (unlocked.Count < list.Count)
                closest.AddRange(list.Where(a => J.Int(a["achieved"]) != 1).Select(Item).OrderByDescending(x => J.Num(x["pct"]) ?? 0).Take(2));
        }
        static double Score(JsonObject x) => (J.Num(x["pct"]) ?? 0) + 30.0 * (J.Int(x["got"]) ?? 0) / Math.Max(1, J.Int(x["total"]) ?? 1);
        Put("steamRecent", J.A(recent.OrderByDescending(x => J.Num(x["at"]) ?? 0).Take(12)));
        Put("steamClosest", J.A(closest.OrderByDescending(Score).Take(12)));
    }

    void BuildNews(List<JsonObject> games)
    {
        var outp = new List<JsonObject>();
        double cutoff = Text.NowSec - 60 * 86400;
        foreach (var g in games)
        {
            if (J.Int(g["appid"]) is not int appid) continue;
            foreach (var n in J.Objs(J.At(Json($"https://api.steampowered.com/ISteamNews/GetNewsForApp/v2/?appid={appid}&count=3&maxlength=0&feeds=steam_community_announcements"), "appnews.newsitems")))
            {
                double date = J.Num(n["date"]) ?? 0;
                if (date <= cutoff || J.Str(n["title"]) is not string title || J.Str(n["gid"]) is not string gid) continue;
                var body = J.Str(n["contents"]) ?? "";
                var img = FirstImage(body);
                outp.Add(J.O(("game", J.Str(g["name"]) ?? ""), ("appid", appid), ("title", title), ("date", date * 1000), ("text", Plain(body, 220)),
                    ("img", img ?? ""), ("noImg", img == null), ("url", $"https://store.steampowered.com/news/app/{appid}/view/{gid}")));
            }
        }
        outp = outp.OrderByDescending(x => J.Num(x["date"]) ?? 0).Take(16).ToList();
        var need = outp.Where(x => J.Bool(x["noImg"]) == true).Select(x => J.Int(x["appid"])).Where(x => x != null).Distinct().ToList();
        if (need.Count > 0)
        {
            var input = J.O(("ids", J.A(need.Select(a => (object?)J.O(("appid", a))))), ("context", J.O(("language", "english"), ("country_code", "US"))),
                ("data_request", J.O(("include_assets", true))));
            var art = new Dictionary<int, string>();
            foreach (var it in J.Objs(J.At(Json("https://api.steampowered.com/IStoreBrowseService/GetItems/v1/?input_json=" + Enc(input.ToJsonString())), "response.store_items")))
                if (J.Int(it["appid"]) is int id) art[id] = ExtraFeeds.Capsule(it);
            foreach (var x in outp)
                if (J.Bool(x["noImg"]) == true && J.Int(x["appid"]) is int id && art.TryGetValue(id, out var a)) x["img"] = a;
        }
        Put("steamNews", J.A(outp));
    }

    static string? FirstImage(string s)
    {
        var m = Regex.Match(s, @"\{STEAM_CLAN_IMAGE\}/[^\s\[\]""<>]+");
        if (m.Success) return "https://clan.akamai.steamstatic.com/images/" + m.Value["{STEAM_CLAN_IMAGE}/".Length..];
        foreach (var pat in new[] { @"\[img(?: [^\]]*)?\](https://[^\[]+)\[/img\]", @"<img[^>]+src=""(https://[^""]+)""", @"\[img src=""(https://[^""]+)""" })
        {
            var mm = Regex.Match(s, pat);
            if (mm.Success) return mm.Groups[1].Value;
        }
        return null;
    }

    static string Plain(string s, int limit)
    {
        var t = Regex.Replace(s, @"\{STEAM_CLAN_IMAGE\}\S*", " ");
        t = Regex.Replace(t, @"\[(img|previewyoutube|video)[^\]]*\].*?\[/\1\]", " ");
        t = Regex.Replace(t, @"\[/?(p|h\d|list|olist|\*|tr|td|th|table)[^\]]*\]", " ");
        t = Regex.Replace(t, @"\[[^\]]{0,200}\]", "");
        t = Text.Clean(t).Trim();
        return t.Length > limit ? t[..limit].Trim() + "…" : t;
    }

    // MARK: Exchange rates

    public void RefreshFX()
    {
        var pairs = J.Objs(Config.Shared.Value("exchange.pairs"))
            .Select(p => (f: J.Str(p["from"]), t: J.Str(p["to"]))).Where(p => p.f != null && p.t != null && p.f != p.t).ToList();
        if (pairs.Count == 0) { Put("fx", new JsonArray()); return; }
        var start = DateTime.UtcNow.AddDays(-45).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var outp = new List<JsonObject>(); string? err = null;
        foreach (var (f, t) in pairs.Take(4))
        {
            if (J.Obj(J.At(Json($"https://api.frankfurter.dev/v1/{start}..?from={f}&to={t}"), "rates")) is not JsonObject rates) { err = $"Couldn’t load rates for {f}→{t}"; continue; }
            var days = rates.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
            var series = days.Select(dd => J.Num(J.At(rates[dd], t!))).Where(x => x != null).Select(x => x!.Value).ToList();
            if (series.Count == 0) continue;
            double last = series[^1], prev = series.Count > 1 ? series[^2] : last, first = series[0];
            outp.Add(J.O(("from", f), ("to", t), ("rate", last), ("date", days.LastOrDefault() ?? ""), ("series", J.A(series.Cast<object?>())), ("dates", J.A(days)),
                ("d1", prev > 0 ? (last - prev) / prev * 100 : 0), ("d30", first > 0 ? (last - first) / first * 100 : 0),
                ("url", $"https://www.xe.com/currencyconverter/convert/?Amount=1&From={f}&To={t}")));
        }
        Put("fx", J.A(outp), outp.Count == 0 ? err : null);
    }

    // MARK: Kanji

    public void RefreshKanji(bool force)
    {
        var level = Config.Shared.Str("kanji.level", "jlpt-4");
        int hour = (int)(Text.NowSec / 3600);
        lock (l) if (hour == kanjiHour && level == kanjiLevel && !force) return;
        List<string>? list;
        lock (l) kanjiLists.TryGetValue(level, out list);
        if (list == null)
        {
            var arr = J.Arr(Json($"https://kanjiapi.dev/v1/kanji/{level}")).Select(J.Str).Where(x => x != null).Select(x => x!).ToList();
            if (arr.Count == 0) { SetError("kanji", "Couldn’t reach kanjiapi.dev"); return; }
            list = arr.OrderBy(Mix).ToList();
            lock (l) kanjiLists[level] = list;
        }
        string Pick(int h) => list[((h % list.Count) + list.Count) % list.Count];
        var k = Pick(hour);
        int code = char.ConvertToUtf32(k, 0);
        if (Json("https://kanjiapi.dev/v1/kanji/" + Enc(k)) is not JsonObject info) { SetError("kanji", "Couldn’t reach kanjiapi.dev"); return; }
        info["words"] = Examples(k);
        info["strokes"] = J.A(Strokes(code));
        info["hour"] = (double)hour * 3600 * 1000;
        info["next"] = Pick(hour + 1);
        info["url"] = "https://jisho.org/search/" + Enc(k) + "%20%23kanji";
        info["level"] = level;
        lock (l) { kanjiHour = hour; kanjiLevel = level; }
        Put("kanji", info);
    }

    static ulong Mix(string s)
    {
        ulong h = 1469598103934665603;
        foreach (var b in Encoding.UTF8.GetBytes(s)) h = unchecked((h ^ b) * 1099511628211);
        return h;
    }

    static JsonArray Examples(string k)
    {
        var scored = new List<(double, JsonObject)>();
        var seen = new HashSet<string>();
        foreach (var w in J.Objs(Json("https://kanjiapi.dev/v1/words/" + Enc(k))))
        {
            var v = J.Objs(w["variants"]).FirstOrDefault();
            var written = J.Str(v?["written"]);
            if (v == null || written == null || !written.Contains(k)) continue;
            int len = new StringInfo(written).LengthInTextElements;
            if (len < 2 || len > 4 || seen.Contains(written)) continue;
            var pri = J.Arr(v["priorities"]).Select(J.Str).Where(x => x != null).Select(x => x!).ToList();
            if (pri.Count == 0) continue;
            double score = 0;
            foreach (var p in pri)
            {
                if (p is "ichi1" or "news1" or "spec1") score += 3; else if (p.EndsWith('2')) score += 1;
                if (p.StartsWith("nf") && double.TryParse(p[2..], out var n)) score += (48 - n) / 8;
            }
            score -= len * 0.4;
            var gloss = string.Join("; ", J.Arr(J.Objs(w["meanings"]).FirstOrDefault()?["glosses"]).Select(J.Str).Where(x => x != null).Take(2));
            seen.Add(written);
            scored.Add((score, J.O(("w", written), ("r", J.Str(v["pronounced"]) ?? ""), ("m", gloss))));
        }
        return J.A(scored.OrderByDescending(x => x.Item1).Take(3).Select(x => (object?)x.Item2));
    }

    static List<string> Strokes(int code)
    {
        var s = Http.GetText($"https://raw.githubusercontent.com/KanjiVG/kanjivg/master/kanji/{code:x5}.svg", Client);
        if (s == null) return new();
        return Regex.Matches(s, @"<path id=""kvg:[0-9a-f]+-s\d+""[^>]*? d=""([^""]+)""").Select(m => m.Groups[1].Value).ToList();
    }

    // MARK: Radar

    public void RefreshRadar()
    {
        var c = Config.Shared;
        bool useWx = c.Bool("radar.useWeatherLocation", true);
        double lat = c.Double(useWx ? "location.lat" : "radar.lat", c.Double("location.lat", 0));
        double lon = c.Double(useWx ? "location.lon" : "radar.lon", c.Double("location.lon", 0));
        var name = c.Str(useWx ? "location.name" : "radar.name", "");
        int zoom = Math.Max(3, Math.Min(7, c.Int("radar.zoom", 6)));
        var j = Json("https://api.rainviewer.com/public/weather-maps.json");
        if (J.Str(J.At(j, "host")) is not string host || J.Obj(J.At(j, "radar")) is not JsonObject radar) { SetError("radar", "Couldn’t reach RainViewer"); return; }
        var frames = J.Objs(radar["past"]).Concat(J.Objs(radar["nowcast"])).ToList();
        var inv = CultureInfo.InvariantCulture;
        Put("radar", J.O(("host", host), ("lat", lat), ("lon", lon), ("zoom", zoom), ("name", name),
            ("frames", J.A(frames.TakeLast(10).Select(f => (object?)J.O(("t", (J.Num(f["time"]) ?? 0) * 1000), ("path", J.Str(f["path"]) ?? ""))))),
            ("url", $"https://www.rainviewer.com/map.html?loc={lat.ToString(inv)},{lon.ToString(inv)},{zoom}&layer=radar")));
    }

    // MARK: Slickdeals

    public void RefreshSlickdeals()
    {
        var c = Config.Shared;
        var sources = new List<(string, string)>();
        if (c.Bool("slickdeals.frontpage", true)) sources.Add(("Frontpage", "https://slickdeals.net/newsearch.php?mode=frontpage&searcharea=deals&searchin=first&rss=1"));
        if (c.Bool("slickdeals.popular", false)) sources.Add(("Popular", "https://slickdeals.net/newsearch.php?mode=popdeals&searcharea=deals&searchin=first&rss=1"));
        foreach (var q in c.Strings("slickdeals.searches").Take(8))
            if (q.Trim().Length > 0) sources.Add((q, "https://slickdeals.net/newsearch.php?searcharea=deals&searchin=first&rss=1&q=" + Enc(q)));
        if (sources.Count == 0) { Put("slickdeals", new JsonArray()); return; }
        var outp = new List<JsonObject>(); var seen = new HashSet<string>(); bool ok = false;
        foreach (var (label, u) in sources)
        {
            var r = Http.Get(u, Client);
            if (r.Data == null) continue;
            ok = true;
            foreach (var it in ParseSlick(r.Data).Take(15))
            {
                var id = J.Str(it["id"]) ?? J.Str(it["link"]) ?? "";
                if (!seen.Add(id)) continue;
                it["source"] = label; outp.Add(it);
            }
        }
        Put("slickdeals", J.A(outp.OrderByDescending(x => J.Num(x["date"]) ?? 0).Take(24)), ok ? null : "Couldn’t reach Slickdeals");
    }

    static List<JsonObject> ParseSlick(byte[] data)
    {
        var items = new List<JsonObject>();
        try
        {
            using var r = XmlReader.Create(new MemoryStream(data), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            Dictionary<string, string>? cur = null;
            var text = new StringBuilder();
            while (r.Read())
            {
                if (r.NodeType == XmlNodeType.Element) { text.Clear(); if (r.Name == "item") cur = new(); if (r.IsEmptyElement) End(r.Name); }
                else if (r.NodeType is XmlNodeType.Text or XmlNodeType.CDATA) text.Append(r.Value);
                else if (r.NodeType == XmlNodeType.EndElement) End(r.Name);
            }
            void End(string el)
            {
                if (cur == null) { text.Clear(); return; }
                var t = text.ToString().Trim();
                switch (el)
                {
                    case "title": case "link": case "pubDate": case "guid": case "content:encoded": cur[el] = t; break;
                    case "item":
                        if (cur.TryGetValue("title", out var title) && title.Length > 0)
                        {
                            var link = cur.GetValueOrDefault("link") ?? "";
                            var qi = link.IndexOf('?'); if (qi >= 0) link = link[..qi];
                            var html = cur.GetValueOrDefault("content:encoded") ?? "";
                            var it = J.O(("title", Text.Clean(title)), ("link", link), ("id", cur.GetValueOrDefault("guid") ?? link));
                            if (cur.TryGetValue("pubDate", out var d) && Text.ParseDate(d) is double ms) it["date"] = ms;
                            var im = Regex.Match(html, @"<img src=""(https://[^""]+)""");
                            if (im.Success) it["img"] = im.Groups[1].Value;
                            var sc = Regex.Match(html, @"Thumb Score: ([+-]?\d+)");
                            if (sc.Success) it["score"] = int.TryParse(sc.Groups[1].Value.Replace("+", ""), out var n) ? n : 0;
                            var st = Regex.Match(html, @"<a [^>]*data-cta=""outclick""[^>]*>([^<]{1,60})</a>");
                            if (st.Success) it["store"] = Text.Clean(st.Groups[1].Value);
                            var pr = Regex.Match(title, @"\$[0-9][0-9,]*(\.[0-9]{2})?");
                            if (pr.Success) it["price"] = pr.Value;
                            else if (title.Contains("free", StringComparison.OrdinalIgnoreCase)) it["price"] = "Free";
                            items.Add(it);
                        }
                        cur = null; break;
                }
                text.Clear();
            }
        }
        catch { }
        return items;
    }

    // MARK: QR codes

    readonly ConcurrentDictionary<string, byte[]> qrCache = new();
    public byte[]? QrPng(string text)
    {
        if (text.Length >= 1500 || !Uri.TryCreate(text, UriKind.Absolute, out var u) || (u.Scheme != "http" && u.Scheme != "https")) return null;
        if (qrCache.TryGetValue(text, out var hit)) return hit;
        using var gen = new QRCoder.QRCodeGenerator();
        using var qd = gen.CreateQrCode(text, QRCoder.QRCodeGenerator.ECCLevel.M);
        var png = new QRCoder.PngByteQRCode(qd).GetGraphic(8);
        if (qrCache.Count > 200) qrCache.Clear();
        qrCache[text] = png;
        return png;
    }
}

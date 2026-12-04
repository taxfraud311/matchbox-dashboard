using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Matchbox;

/// Bluesky posts and the Steam wishlist (upcoming releases, deals) — Extras.swift.
sealed class ExtraFeeds
{
    public static readonly ExtraFeeds Shared = new();
    readonly object l = new();
    List<JsonObject> bluesky = new(), steamUpcoming = new(), steamDeals = new();
    JsonObject steamInfo = new();
    readonly Dictionary<string, string> errors = new();
    int version;
    public int Version { get { lock (l) return version; } }
    readonly List<Every> timers = new();
    Debounce? pending;
    readonly Dictionary<string, (string id, string name)> steamIdCache = new();

    public void Start()
    {
        RefreshAll();
        timers.Add(new Every(180, RefreshBluesky));
        timers.Add(new Every(1800, RefreshSteam));
        pending = new Debounce(1.5, RefreshAll);
        Config.Shared.Changed += () => pending.Poke();
    }
    public void RefreshAll() { Task.Run(RefreshBluesky); Task.Run(RefreshSteam); }

    public JsonObject Snapshot
    {
        get
        {
            lock (l) return J.O(("bluesky", J.A(bluesky.Select(x => (object)x.DeepClone()))), ("steamUpcoming", J.A(steamUpcoming.Select(x => (object)x.DeepClone()))),
                ("steamDeals", J.A(steamDeals.Select(x => (object)x.DeepClone()))), ("steam", steamInfo.DeepClone()),
                ("errors", J.O(errors.Select(e => (e.Key, (object?)e.Value)).ToArray())));
        }
    }
    public Dictionary<string, string> Errors { get { lock (l) return new(errors); } }
    void SetError(string k, string? v) { lock (l) { if (v == null) errors.Remove(k); else errors[k] = v; } }
    void Bump() { lock (l) version++; }

    static (JsonNode?, string?) GetJson(string url) => Http.GetJson(url, Http.Slow);

    // MARK: Bluesky

    const string Bsky = "https://public.api.bsky.app/xrpc/";

    public JsonObject ResolveBluesky(string input)
    {
        var q = input.Trim();
        var i = q.IndexOf("bsky.app/profile/", StringComparison.Ordinal);
        if (i >= 0) q = q[(i + 17)..].Split('/')[0];
        if (q.StartsWith('@')) q = q[1..];
        if (!q.Contains('.') && !q.StartsWith("did:")) q += ".bsky.social";
        if (q.Length == 0) return J.O(("error", "Enter a Bluesky handle"));
        var r = Http.Get(Bsky + "app.bsky.actor.getProfile?actor=" + Http.Q(q), Http.Slow);
        var p = J.Parse(r.Data) as JsonObject;
        if (p == null || J.Str(p["did"]) is not string did) return J.O(("error", J.Str(p?["message"]) ?? r.Error ?? "Account not found"));
        var handle = J.Str(p["handle"]) ?? q;
        return J.O(("did", did), ("handle", handle), ("name", J.Str(p["displayName"]) is { Length: > 0 } n ? n : handle), ("avatar", J.Str(p["avatar"]) ?? ""));
    }

    public void RefreshBluesky()
    {
        var c = Config.Shared;
        var accounts = J.Objs(c.Value("bluesky.accounts")).Select(a => J.Str(a["did"]) ?? J.Str(a["handle"])).Where(a => a != null).Select(a => a!).ToList();
        bool reposts = c.Bool("bluesky.includeReposts", false);
        if (accounts.Count == 0) { lock (l) bluesky = new(); Bump(); SetError("bluesky", null); return; }
        var posts = new List<JsonObject>();
        int failed = 0;
        Parallel.ForEach(accounts, acct =>
        {
            var (j, _) = GetJson(Bsky + "app.bsky.feed.getAuthorFeed?actor=" + Http.Q(acct) + "&limit=15&filter=posts_no_replies");
            if (J.At(j, "feed") is not JsonArray feed) { Interlocked.Increment(ref failed); return; }
            var mine = new List<JsonObject>();
            foreach (var item in feed.OfType<JsonObject>())
            {
                var reason = J.Obj(item["reason"]);
                bool isRepost = (J.Str(reason?["$type"]) ?? "").Contains("reasonRepost");
                if (isRepost && !reposts) continue;
                if (ParsePost(item, isRepost ? reason : null) is JsonObject p) mine.Add(p);
            }
            lock (posts) posts.AddRange(mine);
        });
        var seen = new HashSet<string>();
        var list = posts.Where(p => seen.Add(J.Str(p["uri"]) ?? Guid.NewGuid().ToString())).OrderByDescending(p => J.Num(p["sort"]) ?? 0).Take(30).ToList();
        lock (l) bluesky = list;
        Bump();
        SetError("bluesky", failed == accounts.Count ? "Couldn’t reach Bluesky" : failed > 0 ? $"{failed} account(s) failed to load" : null);
    }

    static JsonObject? ParsePost(JsonObject item, JsonObject? repost)
    {
        if (J.Obj(item["post"]) is not JsonObject post || J.Obj(post["author"]) is not JsonObject author || J.Obj(post["record"]) is not JsonObject record) return null;
        double created = Text.ParseDate(J.Str(record["createdAt"])) ?? 0;
        var handle = J.Str(author["handle"]) ?? "";
        var o = J.O(("uri", J.Str(post["uri"]) ?? ""), ("text", (J.Str(record["text"]) ?? "").Trim()), ("date", created), ("handle", handle),
            ("name", J.Str(author["displayName"]) is { Length: > 0 } n ? n : handle), ("avatar", J.Str(author["avatar"]) ?? ""),
            ("likes", post["likeCount"] ?? 0), ("reposts", post["repostCount"] ?? 0), ("replies", post["replyCount"] ?? 0));
        if (repost != null)
        {
            var by = J.Obj(repost["by"]);
            o["repostBy"] = J.Str(by?["displayName"]) is { Length: > 0 } bn ? bn : J.Str(by?["handle"]) ?? "";
            o["sort"] = Text.ParseDate(J.Str(repost["indexedAt"])) ?? created;
        }
        else o["sort"] = created;
        static string? Image(JsonObject? e)
        {
            if (e == null) return null;
            if (J.Str(J.Objs(e["images"]).FirstOrDefault()?["thumb"]) is string t) return t;
            if (J.Str(J.At(e, "external.thumb")) is string t2) return t2;
            if (J.Str(e["thumbnail"]) is string t3) return t3;
            return Image(J.Obj(e["media"]));
        }
        if (Image(J.Obj(post["embed"])) is string img) o["image"] = img;
        if ((J.Str(o["text"]) ?? "").Length == 0 && o["image"] == null) return null;
        return o;
    }

    // MARK: Steam

    public JsonObject ResolveSteam(string input)
    {
        var q = input.Trim();
        lock (l) if (steamIdCache.TryGetValue(q, out var hit)) return J.O(("steamid", hit.id), ("name", hit.name));
        string profileURL;
        var m64 = Regex.Match(q, @"7656119\d{10}");
        var mid = Regex.Match(q, @"steamcommunity\.com/id/([^/?#]+)");
        if (m64.Success) profileURL = $"https://steamcommunity.com/profiles/{m64.Value}/?xml=1";
        else if (mid.Success) profileURL = $"https://steamcommunity.com/id/{mid.Groups[1].Value}/?xml=1";
        else if (q.Length > 0 && !q.Contains('/')) profileURL = $"https://steamcommunity.com/id/{Http.Q(q)}/?xml=1";
        else return J.O(("error", "Paste your Steam profile link, e.g. steamcommunity.com/id/yourname"));
        var xml = Http.GetText(profileURL, Http.Slow);
        if (xml == null) return J.O(("error", "Couldn’t reach Steam"));
        string? Tag(string t)
        {
            var mm = Regex.Match(xml, $"<{t}>(.*?)</{t}>", RegexOptions.Singleline);
            return mm.Success ? mm.Groups[1].Value.Replace("<![CDATA[", "").Replace("]]>", "") : null;
        }
        if (Tag("steamID64") is not string id) return J.O(("error", "No Steam profile found there"));
        var name = Tag("steamID") ?? id;
        lock (l) steamIdCache[q] = (id, name);
        return J.O(("steamid", id), ("name", name));
    }

    public void RefreshSteam()
    {
        var profile = Config.Shared.Str("steam.profile", "");
        if (profile.Length == 0) { lock (l) { steamUpcoming = new(); steamDeals = new(); steamInfo = new(); } Bump(); SetError("steam", null); return; }
        var who = ResolveSteam(profile);
        if (J.Str(who["steamid"]) is not string sid) { SetError("steam", J.Str(who["error"])); return; }
        var (j, err) = GetJson($"https://api.steampowered.com/IWishlistService/GetWishlist/v1/?steamid={sid}");
        if (J.Obj(J.At(j, "response")) is not JsonObject resp) { SetError("steam", err ?? "Steam unavailable"); return; }
        var allIds = J.Objs(resp["items"]).OrderBy(x => J.Int(x["priority"]) ?? 0).Select(x => J.Int(x["appid"])).Where(x => x != null).Select(x => x!.Value).ToList();
        var appids = allIds.Take(1500).ToList();
        if (appids.Count == 0)
        {
            lock (l) { steamUpcoming = new(); steamDeals = new(); steamInfo = J.O(("name", who["name"]), ("count", 0)); }
            Bump();
            SetError("steam", "Your wishlist looks empty or private. In Steam, set Privacy › Game details to Public.");
            return;
        }
        var country = RegionInfo.CurrentRegion.TwoLetterISORegionName is { Length: 2 } cc && cc != "IV" ? cc : "US";
        var items = new List<JsonObject>();
        for (int i = 0; i < appids.Count; i += 100)
        {
            var chunk = appids.Skip(i).Take(100);
            var input = J.O(("ids", J.A(chunk.Select(a => (object?)J.O(("appid", a))))),
                ("context", J.O(("language", "english"), ("country_code", country))),
                ("data_request", J.O(("include_basic_info", true), ("include_release", true), ("include_assets", true))));
            var (r, _) = GetJson("https://api.steampowered.com/IStoreBrowseService/GetItems/v1/?input_json=" + Http.Q(input.ToJsonString()));
            items.AddRange(J.Objs(J.At(r, "response.store_items")));
        }
        var (up, deals) = BuildSteam(items);
        lock (l) { steamUpcoming = up; steamDeals = deals; steamInfo = J.O(("name", who["name"]), ("count", allIds.Count)); }
        Bump();
        SetError("steam", null);
    }

    internal static string Capsule(JsonObject it)
    {
        var a = J.Obj(it["assets"]);
        var fmt = J.Str(a?["asset_url_format"]);
        var file = J.Str(a?["header"]) ?? J.Str(a?["main_capsule"]) ?? J.Str(a?["small_capsule"]);
        if (fmt == null || file == null) return $"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{J.Int(it["appid"]) ?? 0}/header.jpg";
        return "https://shared.akamai.steamstatic.com/store_item_assets/" + fmt.Replace("${FILENAME}", file);
    }

    static (List<JsonObject>, List<JsonObject>) BuildSteam(List<JsonObject> items)
    {
        double now = Text.NowSec;
        var upcoming = new List<JsonObject>(); var deals = new List<JsonObject>();
        foreach (var it in items)
        {
            if (J.Bool(it["visible"]) == false || J.Str(it["name"]) is not string name) continue;
            int appid = J.Int(it["appid"]) ?? 0;
            var rel = J.Obj(it["release"]) ?? new JsonObject();
            var img = Capsule(it);
            bool soon = J.Bool(it["is_coming_soon"]) == true || J.Bool(rel["is_coming_soon"]) == true;
            double? date = J.Num(rel["steam_release_date"]), ea = J.Num(rel["release_from_early_access_date"]);
            var display = J.Str(rel["coming_soon_display"]) ?? "";
            if (soon)
            {
                var e = J.O(("appid", appid), ("name", name), ("img", img), ("precision", display));
                if (date != null) e["date"] = date * 1000;
                if (J.Str(rel["custom_release_date_message"]) is string msg) e["label"] = msg;
                upcoming.Add(e);
            }
            else if (date != null && now - date < 3 * 86400 && date <= now)
                upcoming.Add(J.O(("appid", appid), ("name", name), ("img", img), ("precision", "date_full"), ("date", date * 1000), ("out", true)));
            else if (ea != null && ea > now - 3 * 86400)
                upcoming.Add(J.O(("appid", appid), ("name", name), ("img", img), ("precision", "date_full"), ("date", ea * 1000), ("earlyAccessExit", true)));
            if (J.Obj(it["best_purchase_option"]) is JsonObject po && J.Int(po["discount_pct"]) is int pct && pct > 0 && J.Bool(po["hide_discount_pct_for_compliance"]) != true)
            {
                var d = J.O(("appid", appid), ("name", name), ("img", img), ("pct", pct), ("final", po["formatted_final_price"] ?? ""), ("orig", po["formatted_original_price"] ?? ""));
                var ends = J.Objs(po["active_discounts"]).Select(x => J.Num(x["discount_end_date"])).Where(x => x != null).Min();
                if (ends != null) d["ends"] = ends * 1000;
                deals.Add(d);
            }
        }
        static int Rank(JsonObject e) => J.Bool(e["out"]) == true ? 0 : (J.Str(e["precision"]) ?? "") switch
        { "date_full" => 1, "date_month" => 2, "date_quarter" => 3, "date_year" => 4, _ => 5 };
        upcoming = upcoming.OrderBy(Rank).ThenBy(e => J.Num(e["date"]) ?? double.MaxValue).Take(24).ToList();
        deals = deals.OrderByDescending(d => J.Int(d["pct"]) ?? 0).ThenBy(d => J.Str(d["name"]) ?? "", StringComparer.Ordinal).Take(24).ToList();
        return (upcoming, deals);
    }
}

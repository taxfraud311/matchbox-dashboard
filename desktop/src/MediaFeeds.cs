using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;

namespace Matchbox;

/// YouTube uploads (public channel RSS), anime schedules (AniList) and the image proxy — MediaFeeds.swift.
sealed class MediaFeeds
{
    public static readonly MediaFeeds Shared = new();
    readonly object l = new();
    List<JsonObject> youtube = new(), anime = new();
    readonly Dictionary<string, string> errors = new();
    int version;
    public int Version { get { lock (l) return version; } }
    readonly List<Every> timers = new();
    Debounce? pending;

    public void Start()
    {
        RefreshAll();
        timers.Add(new Every(900, RefreshYouTube));
        timers.Add(new Every(900, RefreshAnime));
        pending = new Debounce(1.5, RefreshAll);
        Config.Shared.Changed += () => pending.Poke();
    }

    public void RefreshAll() { Task.Run(RefreshYouTube); Task.Run(RefreshAnime); }

    public JsonObject Snapshot
    {
        get
        {
            lock (l) return J.O(("youtube", J.A(youtube.Select(x => (object)x.DeepClone()))), ("anime", J.A(anime.Select(x => (object)x.DeepClone()))),
                ("errors", J.O(errors.Select(e => (e.Key, (object?)e.Value)).ToArray())), ("version", version));
        }
    }
    public Dictionary<string, string> Errors { get { lock (l) return new(errors); } }
    void SetError(string k, string? v) { lock (l) { if (v == null) errors.Remove(k); else errors[k] = v; } }

    static Http.Result Get(string url) => Http.Get(url, Http.Browser);

    // MARK: YouTube

    public void RefreshYouTube()
    {
        var c = Config.Shared;
        var channels = J.Objs(c.Value("youtube.channels")).Select(x => J.Str(x["id"])).Where(x => x != null).Select(x => x!).ToList();
        double maxAge = Math.Max(1, c.Int("youtube.maxAgeDays", 7)) * 86400.0;
        bool hideShorts = c.Bool("youtube.hideShorts", true);
        var videos = new List<JsonObject>();
        int failed = 0;
        Parallel.ForEach(channels, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(4, Environment.ProcessorCount) }, id =>
        {
            var r = Get($"https://www.youtube.com/feeds/videos.xml?channel_id={id}");
            if (r.Data == null || r.Error != null) { Interlocked.Increment(ref failed); return; }
            var (items, _) = ParseYouTube(r.Data);
            lock (videos) videos.AddRange(items);
        });
        double cutoff = Text.NowMs - maxAge * 1000;
        var list = videos.Where(v => (J.Num(v["date"]) ?? 0) >= cutoff);
        if (hideShorts) list = list.Where(v => J.Bool(v["short"]) != true);
        var sorted = list.OrderByDescending(v => J.Num(v["date"]) ?? 0).Take(30).ToList();
        lock (l) { youtube = sorted; version++; }
        SetError("youtube", failed > 0 && failed == channels.Count ? "Couldn’t reach YouTube"
            : failed > 0 ? $"{failed} of {channels.Count} channel feeds failed to load" : null);
    }

    public static (List<JsonObject> items, string? channelTitle) ParseYouTube(byte[] data)
    {
        var items = new List<JsonObject>();
        string? channelTitle = null;
        try
        {
            using var r = XmlReader.Create(new MemoryStream(data), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            JsonObject? cur = null;
            var text = new StringBuilder();
            while (r.Read())
            {
                if (r.NodeType == XmlNodeType.Element)
                {
                    text.Clear();
                    var el = r.Name; bool empty = r.IsEmptyElement;
                    if (el == "entry") cur = new JsonObject();
                    else if (el == "link" && cur != null && r.GetAttribute("href") is string h) { cur["link"] = h; if (h.Contains("/shorts/")) cur["short"] = true; }
                    else if (el == "media:statistics" && cur != null && double.TryParse(r.GetAttribute("views"), out var v)) cur["views"] = v;
                    if (empty) End(el);
                }
                else if (r.NodeType is XmlNodeType.Text or XmlNodeType.CDATA) text.Append(r.Value);
                else if (r.NodeType == XmlNodeType.EndElement) End(r.Name);
            }
            void End(string el)
            {
                var t = text.ToString().Trim();
                if (cur == null) { if (el == "title" && channelTitle == null) channelTitle = t; }
                else switch (el)
                {
                    case "yt:videoId": cur["id"] = t; cur["thumb"] = $"https://i.ytimg.com/vi/{t}/mqdefault.jpg"; break;
                    case "title": cur["title"] = t; break;
                    case "name": cur["channel"] = t; break;
                    case "published": if (Text.ParseDate(t) is double ms) cur["date"] = ms; break;
                    case "entry": if (cur["id"] != null) items.Add(cur); cur = null; break;
                }
                text.Clear();
            }
        }
        catch { }
        return (items, channelTitle);
    }

    public JsonObject ResolveChannel(string input)
    {
        var q = input.Trim();
        var idm = Regex.Match(q, "UC[A-Za-z0-9_-]{22}");
        if (idm.Success) return J.O(("id", idm.Value), ("title", ChannelTitle(idm.Value) ?? idm.Value));
        if (q.StartsWith('@')) q = "https://www.youtube.com/" + q;
        if (!q.StartsWith("http", StringComparison.OrdinalIgnoreCase)) q = "https://www.youtube.com/@" + q;
        if (!Uri.TryCreate(q, UriKind.Absolute, out _)) return J.O(("error", "That doesn’t look like a YouTube channel"));
        var r = Get(q);
        if (r.Data == null) return J.O(("error", r.Error ?? "Couldn’t load that page"));
        var html = Encoding.UTF8.GetString(r.Data);
        string? First(string p) { var m = Regex.Match(html, p); return m.Success ? m.Groups[1].Value : null; }
        var patterns = new[]
        {
            "<link rel=\"canonical\" href=\"https://www\\.youtube\\.com/channel/(UC[A-Za-z0-9_-]{22})\"",
            "<meta property=\"og:url\" content=\"https://www\\.youtube\\.com/channel/(UC[A-Za-z0-9_-]{22})\"",
            "\"channelMetadataRenderer\":\\{[^{}]*?\"externalId\":\"(UC[A-Za-z0-9_-]{22})\"",
            "\"externalId\":\"(UC[A-Za-z0-9_-]{22})\"",
        };
        var id = patterns.Select(First).FirstOrDefault(x => x != null);
        if (id == null) return J.O(("error", "Couldn’t find a channel at that address"));
        var outp = J.O(("id", id), ("title", ChannelTitle(id) ?? q));
        if (First("\"vanityChannelUrl\":\"https?://www\\.youtube\\.com/(@[^\"/?]+)\"") is string h)
        {
            var handle = Uri.UnescapeDataString(h);
            outp["handle"] = handle;
            var asked = Regex.Match(q, "/(@[^/?#]+)");
            if (asked.Success && !string.Equals(Uri.UnescapeDataString(asked.Groups[1].Value), handle, StringComparison.OrdinalIgnoreCase))
                return J.O(("error", $"YouTube sent a different channel ({handle}) for {asked.Groups[1].Value}"));
        }
        return outp;
    }

    string? ChannelTitle(string id)
    {
        var r = Get($"https://www.youtube.com/feeds/videos.xml?channel_id={id}");
        return r.Data == null ? null : ParseYouTube(r.Data).channelTitle;
    }

    // MARK: Anime (AniList)

    const string Fragment = "fragment F on Media { id siteUrl status episodes title { english romaji } coverImage { large color }\n  nextAiringEpisode { airingAt episode } externalLinks { site url } }";

    (JsonObject? data, string? error) AniList(string query, JsonObject vars)
    {
        try
        {
            var body = J.O(("query", query), ("variables", vars)).ToJsonString();
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://graphql.anilist.co") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var resp = Http.Browser.Send(req);
            var j = J.Parse(resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()) as JsonObject;
            if (j == null) return (null, "AniList unavailable");
            return (J.Obj(j["data"]), J.Str(J.Objs(j["errors"]).FirstOrDefault()?["message"]));
        }
        catch (Exception e) { return (null, e.Message); }
    }

    public void RefreshAnime()
    {
        var c = Config.Shared;
        var ids = J.Objs(c.Value("anime.shows")).Select(x => J.Int(x["id"])).Where(x => x != null).Select(x => x!.Value).ToList();
        var user = c.Str("anime.anilistUser", "").Trim();
        if (ids.Count == 0 && user.Length == 0) { lock (l) { anime = new(); version++; } SetError("anime", null); return; }
        var media = new Dictionary<int, JsonObject>();
        var errs = new List<string>();
        if (ids.Count > 0)
        {
            var (d, e) = AniList("query ($ids: [Int]) { Page(perPage: 50) { media(id_in: $ids, type: ANIME) { ...F } } }\n" + Fragment, J.O(("ids", J.A(ids.Cast<object?>()))));
            foreach (var m in J.Objs(J.At(d, "Page.media"))) if (J.Int(m["id"]) is int id) media[id] = m;
            if (e != null) errs.Add(e);
        }
        if (user.Length > 0)
        {
            var q = "query ($u: String) { MediaListCollection(userName: $u, type: ANIME, status_in: [CURRENT, PLANNING, REPEATING]) {\n  lists { entries { media { ...F } } } } }\n" + Fragment;
            var (d, e) = AniList(q, J.O(("u", user)));
            foreach (var li in J.Objs(J.At(d, "MediaListCollection.lists")))
                foreach (var entry in J.Objs(li["entries"]))
                    if (J.Obj(entry["media"]) is JsonObject m && J.Int(m["id"]) is int id && J.Str(m["status"]) is "RELEASING" or "NOT_YET_RELEASED") media[id] = m;
            if (e != null) errs.Add($"AniList user “{user}”: {e}");
        }
        var schedule = new Dictionary<int, List<JsonObject>>();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (media.Count > 0)
        {
            var q = "query ($ids: [Int], $from: Int, $to: Int) { Page(perPage: 100) {\n  airingSchedules(mediaId_in: $ids, airingAt_greater: $from, airingAt_lesser: $to, sort: TIME) { mediaId episode airingAt } } }";
            var (d, e) = AniList(q, J.O(("ids", J.A(media.Keys.Cast<object?>())), ("from", now - 2 * 86400), ("to", now + 21 * 86400)));
            foreach (var s in J.Objs(J.At(d, "Page.airingSchedules")))
                if (J.Int(s["mediaId"]) is int id)
                {
                    if (!schedule.TryGetValue(id, out var lst)) schedule[id] = lst = new();
                    lst.Add(J.O(("ep", s["episode"] ?? 0), ("at", s["airingAt"] ?? 0)));
                }
            if (e != null) errs.Add(e);
        }
        var shows = new List<JsonObject>();
        foreach (var (id, m) in media)
        {
            var title = J.Str(J.At(m, "title.english")) ?? J.Str(J.At(m, "title.romaji")) ?? "Untitled";
            var eps = schedule.GetValueOrDefault(id) ?? new();
            if (eps.Count == 0 && J.Obj(m["nextAiringEpisode"]) is JsonObject n) eps.Add(J.O(("ep", n["episode"] ?? 0), ("at", n["airingAt"] ?? 0)));
            shows.Add(J.O(("id", id), ("title", title), ("cover", J.Str(J.At(m, "coverImage.large")) ?? ""),
                ("color", J.Str(J.At(m, "coverImage.color")) ?? "#888888"), ("episodes", m["episodes"]), ("status", m["status"] ?? ""),
                ("crunchyroll", J.Objs(m["externalLinks"]).Any(x => J.Str(x["site"]) == "Crunchyroll")), ("schedule", J.A(eps))));
        }
        lock (l) { anime = shows; version++; }
        SetError("anime", errs.Count == 0 ? null : string.Join("; ", errs));
    }

    // MARK: Image proxy

    static readonly HashSet<string> ImageHosts = new()
    {
        "i.ytimg.com", "i1.ytimg.com", "i2.ytimg.com", "i3.ytimg.com", "i4.ytimg.com", "s4.anilist.co", "img.anili.st",
        "cdn.bsky.app", "video.bsky.app", "video.cdn.bsky.app",
        "shared.akamai.steamstatic.com", "shared.fastly.steamstatic.com", "shared.cloudflare.steamstatic.com", "cdn.akamai.steamstatic.com",
        "cdn.cloudflare.steamstatic.com", "cdn.fastly.steamstatic.com", "clan.akamai.steamstatic.com", "clan.fastly.steamstatic.com",
        "tilecache.rainviewer.com", "static.slickdealscdn.com", "tile.openstreetmap.org",
    };
    readonly ConcurrentDictionary<string, (byte[] data, DateTime at)> cache = new();
    long cacheBytes;

    public async Task<(byte[] data, string type)?> ImageAsync(string s)
    {
        if (!Uri.TryCreate(s, UriKind.Absolute, out var u) || u.Scheme != "https" || !ImageHosts.Contains(u.Host)) return null;
        var type = Path.GetExtension(u.AbsolutePath).ToLowerInvariant() == ".png" ? "image/png" : "image/jpeg";
        if (cache.TryGetValue(s, out var hit)) return (hit.data, type);
        Dictionary<string, string>? h = u.Host == "tile.openstreetmap.org"
            ? new() { ["User-Agent"] = $"MatchboxDashboard/1.0 (personal home info display; {Http.OsName})" } : null;
        var r = await Http.GetAsync(s, h != null ? Http.Api : Http.Browser, h);
        if (r.Data == null || r.Error != null || r.Data.Length >= 2_000_000) return null;
        cache[s] = (r.Data, DateTime.UtcNow);
        if (Interlocked.Add(ref cacheBytes, r.Data.Length) > 64_000_000) Trim();
        return (r.Data, type);
    }

    void Trim()
    {
        foreach (var k in cache.OrderBy(kv => kv.Value.at).Take(cache.Count / 2).Select(kv => kv.Key).ToList())
            if (cache.TryRemove(k, out var v)) Interlocked.Add(ref cacheBytes, -v.data.Length);
    }
}

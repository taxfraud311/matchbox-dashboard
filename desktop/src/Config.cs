using System.Text.Json;
using System.Text.Json.Nodes;

namespace Matchbox;

/// Config is a JSON object deep-merged over defaults (same file format and defaults as the Mac app).
sealed class Config
{
    public static readonly Config Shared = new();

    readonly object l = new();
    JsonObject dict;
    public int Revision { get; private set; } = 1;
    public readonly string FilePath;
    /// Raised (on a pool thread) after every change.
    public event Action? Changed;

    public const string DefaultsJson = """
    {
      "port": 8787,
      "allowNetwork": true,
      "deviceName": "",
      "units": "imperial",
      "clock24h": false,
      "theme": "auto",
      "compact": false,
      "cycleSeconds": 12,
      "useMacFont": true,
      "dayColors": { "mode": "wallpaper", "custom": "#3a82f7" },
      "worldClocks": [
        { "name": "New York", "tz": "America/New_York" },
        { "name": "London", "tz": "Europe/London" },
        { "name": "Tokyo", "tz": "Asia/Tokyo" },
        { "name": "Sydney", "tz": "Australia/Sydney" }
      ],
      "location": { "name": "San Francisco", "lat": 37.7749, "lon": -122.4194 },
      "cards": { "weather": true, "sports": true, "news": true, "youtube": true, "anime": true, "bluesky": true, "steamUpcoming": true, "steamDeals": true,
                 "steamAchievements": true, "steamClosest": true, "steamNews": true, "fx": true, "kanji": true, "radar": true, "slickdeals": true, "stocks": true,
                 "cpuDetail": false, "gpuDetail": false, "memDetail": false, "diskDetail": false, "netDetail": false, "claudeDetail": false },
      "exchange": { "pairs": [ { "from": "USD", "to": "JPY" } ] },
      "kanji": { "level": "jlpt-4" },
      "radar": { "useWeatherLocation": true, "name": "", "lat": 0, "lon": 0, "zoom": 6 },
      "stocks": { "symbols": [] },
      "slickdeals": { "frontpage": true, "popular": false, "searches": [] },
      "bluesky": { "accounts": [], "includeReposts": false },
      "steam": { "profile": "", "minDiscount": 10, "apiKey": "" },
      "updates": { "check": true },
      "youtube": { "channels": [], "maxAgeDays": 7, "hideShorts": true },
      "anime": { "shows": [], "anilistUser": "", "delayMinutes": 0 },
      "sports": {
        "leagues": ["football/nfl", "basketball/nba"],
        "favorites": [],
        "onlyFavorites": false,
        "includeFinals": true,
        "maxPerCard": 4
      },
      "feeds": [
        { "name": "BBC News", "url": "https://feeds.bbci.co.uk/news/rss.xml", "enabled": true },
        { "name": "NPR", "url": "https://feeds.npr.org/1001/rss.xml", "enabled": true },
        { "name": "The Verge", "url": "https://www.theverge.com/rss/index.xml", "enabled": true }
      ],
      "headlinesPerCard": 3,
      "speedTest": { "enabled": true, "intervalMinutes": 60 },
      "brightness": { "day": -1, "night": 0.2 },
      "screen": { "mode": "always", "timeoutMinutes": 10 },
      "claude": { "enabled": false, "tile": "context", "resetDay": -1, "resetTime": "09:00" },
      "adb": { "autoReverse": true, "autoLaunch": true, "anyDevice": false, "mdns": false, "allowed": [], "path": "" },
      "camera": { "enabled": false, "facing": "front", "size": "1280x720", "fps": 15, "quality": 75, "port": 8788 }
    }

    """;

    public static JsonObject Defaults => (JsonObject)JsonNode.Parse(DefaultsJson)!;

    Config()
    {
        FilePath = Path.Combine(Paths.Data, "config.json");
        var d = Defaults;
        try
        {
            if (File.Exists(FilePath) && JsonNode.Parse(File.ReadAllText(FilePath)) is JsonObject saved) d = Merge(d, saved);
        }
        catch (Exception e) { Log.Write($"config: {e.Message}"); }
        dict = d;
    }

    public static JsonObject Merge(JsonObject b, JsonObject over)
    {
        var o = (JsonObject)b.DeepClone();
        foreach (var (k, v) in over)
        {
            if (o[k] is JsonObject bo && v is JsonObject ov) o[k] = Merge(bo, ov);
            else o[k] = v?.DeepClone();
        }
        return o;
    }

    public JsonObject Snapshot { get { lock (l) return (JsonObject)dict.DeepClone(); } }

    public void Update(JsonObject patch)
    {
        string text;
        lock (l)
        {
            dict = Merge(dict, patch);
            Revision++;
            text = SortedJson(dict);
        }
        try
        {
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, text);
            File.Move(tmp, FilePath, true);
        }
        catch (Exception e) { Log.Write($"config save: {e.Message}"); }
        Fire();
    }

    public void Reset()
    {
        lock (l) { dict = Defaults; Revision++; }
        try { File.Delete(FilePath); } catch { }
        Fire();
    }

    void Fire() { var c = Changed; if (c != null) ThreadPool.QueueUserWorkItem(_ => { try { c(); } catch (Exception e) { Log.Write($"config event: {e}"); } }); }

    static string SortedJson(JsonNode n)
    {
        JsonNode Sort(JsonNode x) => x switch
        {
            JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, p.Value == null ? null : Sort(p.Value)))),
            JsonArray a => new JsonArray(a.Select(i => i == null ? null : Sort(i)).ToArray()),
            _ => x.DeepClone(),
        };
        return Sort(n).ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    public JsonNode? Value(string path) { lock (l) return J.At(dict, path)?.DeepClone(); }
    public int Int(string p, int d) => J.Int(Value(p)) ?? d;
    public double Double(string p, double d) => J.Num(Value(p)) ?? d;
    public bool Bool(string p, bool d) => J.Bool(Value(p)) ?? (J.Num(Value(p)) is double x ? x != 0 : d);
    public string Str(string p, string d) => J.Str(Value(p)) ?? d;
    public List<string> Strings(string p) => J.Arr(Value(p)).Select(J.Str).Where(s => s != null).Select(s => s!).ToList();
}

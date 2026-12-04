using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Matchbox;

/// Small helpers for the loosely typed JSON the Mac app passes around as [String: Any].
static class J
{
    public static readonly JsonSerializerOptions Opts = new() { WriteIndented = false };

    public static JsonNode? Parse(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        try { return JsonNode.Parse(s); } catch { return null; }
    }
    public static JsonNode? Parse(byte[]? b)
    {
        if (b == null || b.Length == 0) return null;
        try { return JsonNode.Parse(b); } catch { return null; }
    }

    public static string? Str(JsonNode? n)
    {
        if (n is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) return s;
        }
        return null;
    }
    public static double? Num(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<decimal>(out var m)) return (double)m;
        if (v.TryGetValue<JsonElement>(out var e) && e.ValueKind == JsonValueKind.Number) return e.GetDouble();
        return null;
    }
    public static int? Int(JsonNode? n) => Num(n) is double d ? (int)d : null;
    public static long? Long(JsonNode? n) => Num(n) is double d ? (long)d : null;
    public static bool? Bool(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<bool>(out var b)) return b;
        if (v.TryGetValue<JsonElement>(out var e) && (e.ValueKind == JsonValueKind.True || e.ValueKind == JsonValueKind.False)) return e.GetBoolean();
        return null;
    }
    public static JsonObject? Obj(JsonNode? n) => n as JsonObject;
    public static JsonArray Arr(JsonNode? n) => n as JsonArray ?? new JsonArray();
    public static IEnumerable<JsonObject> Objs(JsonNode? n) => Arr(n).OfType<JsonObject>();

    /// Path lookup: "a.b.c".
    public static JsonNode? At(JsonNode? n, string path)
    {
        foreach (var p in path.Split('.'))
        {
            if (n is JsonObject o && o.TryGetPropertyValue(p, out var x)) n = x; else return null;
        }
        return n;
    }

    public static JsonNode? Clone(JsonNode? n) => n?.DeepClone();
    public static string Dump(JsonNode? n) => n?.ToJsonString(Opts) ?? "null";

    /// Builds an object from pairs, cloning nodes that already have a parent.
    public static JsonObject O(params (string k, object? v)[] kv)
    {
        var o = new JsonObject();
        foreach (var (k, v) in kv) o[k] = From(v);
        return o;
    }
    public static JsonArray A(IEnumerable<object?> items)
    {
        var a = new JsonArray();
        foreach (var i in items) a.Add(From(i));
        return a;
    }
    public static JsonNode? From(object? v) => v switch
    {
        null => null,
        JsonNode n => n.Parent != null ? n.DeepClone() : n,
        string s => JsonValue.Create(s),
        bool b => JsonValue.Create(b),
        int i => JsonValue.Create(i),
        long l => JsonValue.Create(l),
        double d => JsonValue.Create(double.IsFinite(d) ? d : 0),
        float f => JsonValue.Create((double)f),
        IEnumerable<object?> e => A(e),
        _ => JsonValue.Create(v.ToString()),
    };
}

/// Shared HTTP clients (the Mac app's URLSessions).
static class Http
{
    public const string UA = "MatchboxDashboard/1.0 (info display)";
    public const string BrowserUA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36";
    public static string OsName => OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : "macOS";

    static HttpClient Make(string ua, int timeout, string? lang = null)
    {
        var h = new SocketsHttpHandler { UseCookies = false, AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
        var c = new HttpClient(h) { Timeout = TimeSpan.FromSeconds(timeout) };
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ua);
        if (lang != null) c.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", lang);
        return c;
    }
    public static readonly HttpClient Api = Make($"MatchboxDashboard/1.0 ({OsName} info display)", 15, "en-US");
    public static readonly HttpClient Slow = Make($"MatchboxDashboard/1.0 ({OsName} info display)", 20, "en-US");
    public static readonly HttpClient Browser = Make(BrowserUA, 15, "en-US,en;q=0.9");

    public record Result(byte[]? Data, string? Error, int Status);

    public static async Task<Result> GetAsync(string url, HttpClient? client = null, Dictionary<string, string>? headers = null)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (headers != null) foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
            using var r = await (client ?? Api).SendAsync(req);
            var d = await r.Content.ReadAsByteArrayAsync();
            int code = (int)r.StatusCode;
            return code >= 400 ? new Result(d, $"HTTP {code}", code) : new Result(d, null, code);
        }
        catch (TaskCanceledException) { return new Result(null, "The request timed out.", 0); }
        catch (Exception e) { return new Result(null, e.InnerException?.Message ?? e.Message, 0); }
    }
    public static Result Get(string url, HttpClient? client = null, Dictionary<string, string>? headers = null) =>
        GetAsync(url, client, headers).GetAwaiter().GetResult();

    public static (JsonNode? json, string? error) GetJson(string url, HttpClient? client = null)
    {
        var r = Get(url, client);
        return (J.Parse(r.Data), r.Error ?? (r.Data == null ? "No data" : null));
    }
    public static string? GetText(string url, HttpClient? client = null)
    {
        var r = Get(url, client);
        return r.Data == null ? null : Encoding.UTF8.GetString(r.Data);
    }

    public static string Q(string s) => Uri.EscapeDataString(s);
}

/// Process runner with timeout (Shell.run).
static class Shell
{
    public record Result(int Status, string Stdout, string Stderr);

    public static Result Run(string path, IEnumerable<string> args, int timeoutSec = 15)
    {
        try
        {
            var psi = new ProcessStartInfo(path)
            {
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                UseShellExecute = false, CreateNoWindow = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            p.StandardInput.Close();
            var o = p.StandardOutput.ReadToEndAsync();
            var e = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutSec * 1000)) { try { p.Kill(true); } catch { } }
            p.WaitForExit(2000);
            Task.WaitAll(new Task[] { o, e }, 2000);
            return new Result(p.HasExited ? p.ExitCode : -1, o.IsCompleted ? o.Result : "", e.IsCompleted ? e.Result.Trim() : "");
        }
        catch (Exception ex) { return new Result(-1, "", ex.Message); }
    }

    /// Opens a URL or file with the desktop's default handler.
    public static void Open(string target)
    {
        try
        {
            if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS()) Process.Start("open", target);
            else Process.Start(new ProcessStartInfo("xdg-open", target) { UseShellExecute = false });
        }
        catch (Exception e) { Log.Write($"open {target}: {e.Message}"); }
    }

    /// Finds an executable on PATH.
    public static string? Which(string name)
    {
        var exts = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".bat", "" } : new[] { "" };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            foreach (var x in exts)
            {
                var p = Path.Combine(dir.Trim('"'), name + x);
                if (File.Exists(p)) return p;
            }
        }
        return null;
    }
}

static class Log
{
    static readonly object L = new();
    public static string FilePath => Path.Combine(Paths.Data, "matchbox.log");
    public static void Write(string msg)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}";
        Console.Error.WriteLine(line);
        lock (L)
        {
            try
            {
                var f = new FileInfo(FilePath);
                if (f.Exists && f.Length > 1_000_000) f.Delete();
                File.AppendAllText(FilePath, line + Environment.NewLine);
            }
            catch { }
        }
    }
}

static class Paths
{
    /// Settings folder: %APPDATA%\Plinth on Windows, ~/.config/Plinth on Linux (same name as the Mac app's folder).
    public static string Data
    {
        get
        {
            if (Environment.GetEnvironmentVariable("PLINTH_DATA") is { Length: > 0 } over) { Directory.CreateDirectory(over); return over; }
            var root = OperatingSystem.IsWindows()
                ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
                : OperatingSystem.IsMacOS()
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support")
                    : (Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x
                        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"));
            var d = Path.Combine(root, "Plinth");
            Directory.CreateDirectory(d);
            return d;
        }
    }
    public static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static string Exe => Environment.ProcessPath ?? "";
}

static class Text
{
    public static string StripTags(string s) => Regex.Replace(s, "<[^>]+>", "");

    /// FeedParser.clean
    public static string Clean(string s)
    {
        var o = StripTags(s);
        foreach (var (k, v) in new[] { ("&amp;", "&"), ("&quot;", "\""), ("&#39;", "'"), ("&apos;", "'"), ("&lt;", "<"), ("&gt;", ">"), ("&nbsp;", " "),
                                        ("&#8217;", "’"), ("&#8216;", "‘"), ("&#8220;", "“"), ("&#8221;", "”"), ("&#8211;", "–"), ("&#8212;", "—") })
            o = o.Replace(k, v);
        return Regex.Replace(o, "\\s+", " ").Trim();
    }

    static readonly string[] Rfc822 = { "ddd, dd MMM yyyy HH:mm:ss zzz", "ddd, d MMM yyyy HH:mm:ss zzz", "dd MMM yyyy HH:mm:ss zzz", "ddd, dd MMM yyyy HH:mm zzz" };

    /// Milliseconds since 1970 for ISO 8601 and RFC 822 dates (FeedParser.parseDate).
    public static double? ParseDate(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (DateTimeOffset.TryParse(s, inv, System.Globalization.DateTimeStyles.AssumeUniversal, out var d) && (s.Contains('T') || s.Contains('-')))
            return d.ToUnixTimeMilliseconds();
        // RFC 822: normalise named zones and "+0000" to "+00:00".
        var t = Regex.Replace(s, @"\s(GMT|UT|UTC|Z)$", " +00:00");
        t = Regex.Replace(t, @"\s(EST)$", " -05:00"); t = Regex.Replace(t, @"\s(EDT)$", " -04:00");
        t = Regex.Replace(t, @"\s(CST)$", " -06:00"); t = Regex.Replace(t, @"\s(CDT)$", " -05:00");
        t = Regex.Replace(t, @"\s(MST)$", " -07:00"); t = Regex.Replace(t, @"\s(MDT)$", " -06:00");
        t = Regex.Replace(t, @"\s(PST)$", " -08:00"); t = Regex.Replace(t, @"\s(PDT)$", " -07:00");
        t = Regex.Replace(t, @"([+-]\d\d)(\d\d)$", "$1:$2");
        if (DateTimeOffset.TryParseExact(t, Rfc822, inv, System.Globalization.DateTimeStyles.None, out d)) return d.ToUnixTimeMilliseconds();
        if (DateTimeOffset.TryParse(t, inv, System.Globalization.DateTimeStyles.AssumeUniversal, out d)) return d.ToUnixTimeMilliseconds();
        return null;
    }

    public static double NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public static double NowSec => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}

/// Runs a block every N seconds on the thread pool (the Mac app's Timers).
sealed class Every : IDisposable
{
    readonly Timer t;
    int busy;
    public Every(double seconds, Action a, double firstAfter = -1)
    {
        t = new Timer(_ =>
        {
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            try { a(); } catch (Exception e) { Log.Write($"timer: {e}"); } finally { busy = 0; }
        }, null, TimeSpan.FromSeconds(firstAfter >= 0 ? firstAfter : seconds), TimeSpan.FromSeconds(seconds));
    }
    public void Dispose() => t.Dispose();
}

/// Coalesces bursts of calls (the manager saves several times in quick succession).
sealed class Debounce
{
    readonly double secs; readonly Action a; Timer? t; readonly object l = new();
    public Debounce(double seconds, Action action) { secs = seconds; a = action; }
    public void Poke()
    {
        lock (l)
        {
            t?.Dispose();
            t = new Timer(_ => { try { a(); } catch (Exception e) { Log.Write($"debounce: {e}"); } }, null, TimeSpan.FromSeconds(secs), Timeout.InfiniteTimeSpan);
        }
    }
}

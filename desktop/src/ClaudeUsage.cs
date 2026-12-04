using System.Text;
using System.Text.Json.Nodes;

namespace Matchbox;

/// Claude Code usage from its local logs (~/.claude/projects/**/*.jsonl) — ClaudeUsage.swift. Only usage numbers,
/// model, session id and folder are read from each line, never the conversation itself.
sealed class ClaudeUsage
{
    public static readonly ClaudeUsage Shared = new();

    record Rec(double T, string Model, int Input, int CacheW, int CacheR, int Output, string Session, bool Side)
    {
        public int Tokens => Input + CacheW + Output;
        public int Context => Input + CacheW + CacheR + Output;
    }

    readonly object l = new();      // guards everything below (the Mac app's serial queue)
    readonly Dictionary<string, Rec> recs = new();
    readonly Dictionary<string, (DateTime mod, long offset)> files = new();
    readonly Dictionary<string, string> cwds = new();
    readonly Dictionary<string, double> hits = new();
    JsonObject? summaryCache;
    Every? timer;
    const double KeepDays = 9;

    public static string Root => Environment.GetEnvironmentVariable("PLINTH_CLAUDE_DIR") is { Length: > 0 } d ? d : Path.Combine(Paths.Home, ".claude");

    public void Start()
    {
        if (ClaudeBridge.IsConnected) ClaudeBridge.Refresh();
        timer = new Every(20, Tick, 2);
    }

    void Tick()
    {
        if (!Config.Shared.Bool("claude.enabled", false)) return;
        lock (l) { Scan(); summaryCache = BuildSummary(); }
    }

    public JsonObject? Summary
    {
        get
        {
            if (!Config.Shared.Bool("claude.enabled", false)) return null;
            JsonObject? s;
            lock (l) s = summaryCache?.DeepClone() as JsonObject;
            if (s == null) Task.Run(Tick);
            return s ?? J.O(("loading", true));
        }
    }

    void Scan()
    {
        var b = Path.Combine(Root, "projects");
        if (!Directory.Exists(b)) return;
        var cutoff = DateTime.UtcNow.AddDays(-KeepDays);
        var seen = new HashSet<string>();
        IEnumerable<string> all;
        try { all = Directory.EnumerateFiles(b, "*.jsonl", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).ToList(); }
        catch { return; }
        foreach (var path in all)
        {
            FileInfo fi;
            try { fi = new FileInfo(path); if (fi.LastWriteTimeUtc <= cutoff) continue; } catch { continue; }
            seen.Add(path);
            long start = 0;
            if (files.TryGetValue(path, out var f) && f.offset <= fi.Length) start = f.offset;
            if (start == fi.Length) continue;
            files[path] = (fi.LastWriteTimeUtc, Read(path, start));
        }
        foreach (var k in files.Keys.Where(k => !seen.Contains(k)).ToList()) files.Remove(k);
        double old = Text.NowSec - KeepDays * 86400;
        foreach (var k in recs.Where(kv => kv.Value.T < old).Select(kv => kv.Key).ToList()) recs.Remove(k);
    }

    static readonly byte[] UsageKey = Encoding.UTF8.GetBytes("\"usage\":{");

    long Read(string path, long offset)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            fs.Seek(offset, SeekOrigin.Begin);
            long pos = offset;
            var carry = new List<byte>();
            var buf = new byte[4 << 20];
            int n;
            while ((n = fs.Read(buf, 0, buf.Length)) > 0)
            {
                var data = carry.Count > 0 ? carry.Concat(buf.Take(n)).ToArray() : buf.AsSpan(0, n).ToArray();
                carry.Clear();
                int lineStart = 0;
                while (true)
                {
                    int nl = Array.IndexOf(data, (byte)'\n', lineStart);
                    if (nl < 0) break;
                    var line = new ReadOnlySpan<byte>(data, lineStart, nl - lineStart);
                    if (line.IndexOf(UsageKey) >= 0) Parse(line.ToArray());
                    pos += nl - lineStart + 1;
                    lineStart = nl + 1;
                }
                carry.AddRange(data.Skip(lineStart));
            }
            return pos;
        }
        catch { return offset; }
    }

    void Parse(byte[] line)
    {
        if (J.Parse(line) is not JsonObject j || J.Str(j["type"]) != "assistant" || J.Obj(j["message"]) is not JsonObject m
            || J.Obj(m["usage"]) is not JsonObject u || J.Str(j["timestamp"]) is not string ts
            || !DateTimeOffset.TryParse(ts, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var d)) return;
        var model = J.Str(m["model"]) ?? "";
        if (model.StartsWith('<'))
        {
            var info = J.Obj(J.At(j, "apiErrorParams.rate_limit_info"));
            if (info != null && J.Str(info["status"]) == "rejected" && J.Str(info["rateLimitType"]) is string type && J.Num(info["resetsAt"]) is double r)
                hits[type] = Math.Max(hits.GetValueOrDefault(type), r);
            return;
        }
        int N(string k) => J.Int(u[k]) ?? 0;
        var session = J.Str(j["sessionId"]) ?? "";
        if (J.Str(j["cwd"]) is string c && session.Length > 0) cwds[session] = c;
        var key = (J.Str(m["id"]) ?? Guid.NewGuid().ToString()) + "|" + (J.Str(j["requestId"]) ?? "");
        recs[key] = new Rec(d.ToUnixTimeMilliseconds() / 1000.0, model, N("input_tokens"), N("cache_creation_input_tokens"),
            N("cache_read_input_tokens"), N("output_tokens"), session, J.Bool(j["isSidechain"]) ?? false);
    }

    Dictionary<string, (int window, string name)> Catalog()
    {
        var o = new Dictionary<string, (int, string)>();
        var dir = Path.Combine(Root, "cache", "model-catalog");
        if (!Directory.Exists(dir)) return o;
        foreach (var f in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                foreach (var mm in J.Objs(J.At(J.Parse(File.ReadAllText(f)), "catalog.config.models")))
                    if (J.Str(mm["id"]) is string id) o[id] = (J.Int(J.At(mm, "runtime.max_input_tokens")) ?? 0, J.Str(mm["name"]) ?? id);
            }
            catch { }
        }
        return o;
    }

    Dictionary<string, string> SessionNames()
    {
        var o = new Dictionary<string, string>();
        var dir = Path.Combine(Root, "sessions");
        if (!Directory.Exists(dir)) return o;
        foreach (var f in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                var j = J.Parse(File.ReadAllText(f));
                if (J.Str(J.At(j, "sessionId")) is string id && J.Str(J.At(j, "name")) is { Length: > 0 } name) o[id] = name;
            }
            catch { }
        }
        return o;
    }

    static string ModelName(string id, Dictionary<string, (int window, string name)> cat)
    {
        if (cat.TryGetValue(id, out var c)) return c.name;
        var parts = id.Replace("claude-", "").Split('-');
        if (parts.Length == 0 || parts[0].Length == 0) return id;
        var ver = string.Join(".", parts.Skip(1).TakeWhile(p => p.Length <= 2 && p.All(char.IsDigit)));
        return char.ToUpperInvariant(parts[0][0]) + parts[0][1..] + (ver.Length == 0 ? "" : " " + ver);
    }

    JsonObject Limits(double now)
    {
        var o = new JsonObject();
        var st = ClaudeBridge.Latest();
        foreach (var (key, type) in new[] { ("five", "five_hour"), ("week", "seven_day") })
        {
            if (st != null && st.Value.limits.TryGetValue(type, out var s) && s.reset > now)
                o[key] = J.O(("used", s.used), ("reset", s.reset * 1000), ("src", "statusline"), ("at", st.Value.at * 1000));
            else if (hits.TryGetValue(type, out var r) && r > now)
                o[key] = J.O(("used", 100), ("reset", r * 1000), ("src", "limit"));
        }
        return o;
    }

    DateTime? NextReset(DateTime now)
    {
        if (J.Num(J.At(Limits(Text.NowSec), "week.reset")) is double r) return DateTimeOffset.FromUnixTimeMilliseconds((long)r).LocalDateTime;
        int day = Config.Shared.Int("claude.resetDay", -1);
        if (day < 0 || day > 6) return null;
        var hm = Config.Shared.Str("claude.resetTime", "09:00").Split(':').Select(x => int.TryParse(x, out var v) ? v : -1).Where(v => v >= 0).ToList();
        int h = hm.Count > 0 ? hm[0] : 9, mi = hm.Count > 1 ? hm[1] : 0;
        var cand = now.Date.AddHours(h).AddMinutes(mi);
        int delta = ((day - (int)cand.DayOfWeek) + 7) % 7;
        cand = cand.AddDays(delta);
        if (cand <= now) cand = cand.AddDays(7);
        return cand;
    }

    static (double start, double end, int tokens, int msgs)? Block(List<Rec> sorted, double now)
    {
        double start = 0, end = 0; int tokens = 0, msgs = 0;
        foreach (var r in sorted)
        {
            if (r.T >= end) { start = Math.Floor(r.T / 3600) * 3600; end = start + 5 * 3600; tokens = 0; msgs = 0; }
            tokens += r.Tokens; msgs++;
        }
        return end > now ? (start, end, tokens, msgs) : null;
    }

    sealed class Totals
    {
        public int Tokens, Input, CacheW, CacheR, Output, Msgs;
        public void Add(Rec r) { Tokens += r.Tokens; Input += r.Input; CacheW += r.CacheW; CacheR += r.CacheR; Output += r.Output; Msgs++; }
        public JsonObject Dict => J.O(("tokens", Tokens), ("input", Input), ("cacheWrite", CacheW), ("cacheRead", CacheR), ("output", Output), ("messages", Msgs));
    }

    JsonObject? CurrentContext(List<Rec> all, Dictionary<string, (int window, string name)> cat, Dictionary<string, string> names)
    {
        var last = all.Where(r => !r.Side).MaxBy(r => r.T);
        if (last == null) return null;
        int known = cat.TryGetValue(last.Model, out var c) ? c.window : 0;
        int window = known > 0 ? known : 200_000;
        int used = Math.Min(last.Context, window);
        var folder = cwds.TryGetValue(last.Session, out var cw) ? Path.GetFileName(cw.TrimEnd('/', '\\')) : "";
        return J.O(("used", used), ("window", window), ("left", (double)(window - used) / window * 100), ("model", ModelName(last.Model, cat)),
            ("session", names.GetValueOrDefault(last.Session) ?? folder), ("folder", folder), ("at", last.T * 1000));
    }

    static double Ms(DateTime local) => new DateTimeOffset(local).ToUnixTimeMilliseconds();

    JsonObject BuildSummary()
    {
        var now = DateTime.Now; double t = Text.NowSec;
        var all = recs.Values.OrderBy(r => r.T).ToList();
        var cat = Catalog(); var names = SessionNames();
        double dayStart = Ms(now.Date) / 1000;
        var reset = NextReset(now);
        double weekStart = reset is DateTime rs ? Ms(rs) / 1000 - 7 * 86400 : t - 7 * 86400;
        long today = 0, week = 0;
        foreach (var r in all) { if (r.T >= dayStart) today += r.Tokens; if (r.T >= weekStart) week += r.Tokens; }
        var o = J.O(("today", today), ("week", week), ("any", all.Count > 0), ("tile", Config.Shared.Str("claude.tile", "context")),
            ("limits", Limits(t)), ("bridge", ClaudeBridge.IsConnected));
        if (CurrentContext(all, cat, names) is JsonObject c) o["ctx"] = c;
        if (reset is DateTime rr) o["reset"] = Ms(rr);
        if (Block(all, t) is var (_, end, tok, _)) o["block"] = J.O(("end", end * 1000), ("tokens", tok));
        return o;
    }

    public JsonObject Detail()
    {
        lock (l)
        {
            if (Config.Shared.Bool("claude.enabled", false)) Scan();
            var now = DateTime.Now; double t = Text.NowSec;
            var all = recs.Values.OrderBy(r => r.T).ToList();
            var cat = Catalog(); var names = SessionNames();
            double dayStart = Ms(now.Date) / 1000;
            var reset = NextReset(now);
            double weekStart = reset is DateTime rs ? Ms(rs) / 1000 - 7 * 86400 : t - 7 * 86400;
            var todayT = new Totals(); var weekT = new Totals(); var blockT = new Totals();
            var blk = Block(all, t);
            var models = new Dictionary<string, int>(); var sessions = new Dictionary<string, (int tokens, double last)>();
            var days = new int[7];
            foreach (var r in all)
            {
                if (r.T >= dayStart) todayT.Add(r);
                if (blk is var (bs, _, _, _) && blk != null && r.T >= bs) blockT.Add(r);
                if (r.T >= weekStart)
                {
                    weekT.Add(r);
                    var mn = ModelName(r.Model, cat);
                    models[mn] = models.GetValueOrDefault(mn) + r.Tokens;
                    var s = sessions.GetValueOrDefault(r.Session);
                    sessions[r.Session] = (s.tokens + r.Tokens, Math.Max(s.last, r.T));
                }
                int ago = (int)(now.Date - DateTimeOffset.FromUnixTimeMilliseconds((long)(r.T * 1000)).LocalDateTime.Date).TotalDays;
                if (ago >= 0 && ago < 7) days[6 - ago] += r.Tokens;
            }
            var o = J.O(("today", todayT.Dict), ("week", weekT.Dict), ("weekFromReset", reset != null),
                ("days", J.A(Enumerable.Range(0, 7).Select(i => (object?)J.O(("t", Ms(now.Date.AddDays(i - 6))), ("tokens", days[i]))))),
                ("models", J.A(models.OrderByDescending(kv => kv.Value).Select(kv => (object?)J.O(("name", kv.Key), ("tokens", kv.Value))))),
                ("sessions", J.A(sessions.OrderByDescending(kv => kv.Value.tokens).Take(6).Select(kv => (object?)J.O(
                    ("name", names.GetValueOrDefault(kv.Key) ?? (cwds.TryGetValue(kv.Key, out var cw) ? Path.GetFileName(cw.TrimEnd('/', '\\')) : "Session")),
                    ("tokens", kv.Value.tokens), ("at", kv.Value.last * 1000))))),
                ("any", all.Count > 0));
            if (blk is var (bst, ben, _, _) && blk != null) { var d = blockT.Dict; d["end"] = ben * 1000; d["start"] = bst * 1000; o["block"] = d; }
            if (CurrentContext(all, cat, names) is JsonObject c) o["ctx"] = c;
            if (reset is DateTime rr) o["reset"] = Ms(rr);
            o["limits"] = Limits(t); o["bridge"] = ClaudeBridge.IsConnected;
            return o;
        }
    }
}

/// Connects Claude Code's status line to the dashboard (ClaudeBridge in the Mac app). Here the status line command
/// is this app itself run with --claude-statusline: it saves the plan limits and context numbers, then runs the
/// status line you had before. Off until you click Connect in the manager; Disconnect puts your settings back.
static class ClaudeBridge
{
    public const string Flag = "--claude-statusline";
    static string Dir => Paths.Data;
    static string Previous => Path.Combine(Dir, "claude-statusline-previous.json");
    static string DataFile => Path.Combine(Dir, "claude-status.json");
    static string LimitsFile => Path.Combine(Dir, "claude-limits.json");
    static string Settings => Path.Combine(ClaudeUsage.Root, "settings.json");

    /// The command Claude Code runs. Forward slashes and quotes work in both Git Bash (Windows) and sh.
    static string Command => "\"" + Paths.Exe.Replace('\\', '/') + "\" " + Flag;

    public static (Dictionary<string, (double used, double reset)> limits, double at)? Latest()
    {
        try
        {
            if (!File.Exists(LimitsFile)) return null;
            var j = J.Parse(File.ReadAllText(LimitsFile)) as JsonObject;
            if (j == null) return null;
            double at = new DateTimeOffset(File.GetLastWriteTimeUtc(LimitsFile)).ToUnixTimeMilliseconds() / 1000.0;
            var d = new Dictionary<string, (double, double)>();
            foreach (var (k, v) in j)
                if (J.Num(J.At(v, "used_percentage")) is double u && J.Num(J.At(v, "resets_at")) is double r) d[k] = (u, r);
            return (d, at);
        }
        catch { return null; }
    }

    static JsonObject? ReadSettings()
    {
        if (!File.Exists(Settings)) return new JsonObject();
        try { return JsonNode.Parse(File.ReadAllText(Settings)) as JsonObject; } catch { return null; }
    }

    public static bool IsConnected => J.Str(J.At(ReadSettings(), "statusLine.command")) is string c && c.Contains(Flag);

    public static JsonObject Status
    {
        get
        {
            var o = J.O(("connected", IsConnected));
            double? seen = File.Exists(DataFile) ? new DateTimeOffset(File.GetLastWriteTimeUtc(DataFile)).ToUnixTimeMilliseconds() / 1000.0 : null;
            if (seen != null) o["lastData"] = seen * 1000;
            if (Latest() is var st && st != null && st.Value.limits.Count > 0) { o["hasLimits"] = true; o["lastData"] = Math.Max(seen ?? 0, st.Value.at) * 1000; }
            return o;
        }
    }

    static void WriteSettings(JsonObject s)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Settings)!);
        var tmp = Settings + ".matchbox-tmp";
        File.WriteAllText(tmp, s.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        File.Move(tmp, Settings, true);
    }

    /// Keeps the command pointing at this copy of the app (it may have moved since you connected).
    public static void Refresh()
    {
        var s = ReadSettings();
        if (s?["statusLine"] is JsonObject sl && J.Str(sl["command"]) is string c && c.Contains(Flag) && c != Command)
        {
            sl["command"] = Command;
            try { WriteSettings(s); } catch { }
        }
    }

    public static string? Connect()
    {
        var s = ReadSettings();
        if (s == null) return "Claude Code’s settings.json couldn’t be read, so it was left alone.";
        if (IsConnected) return null;
        if (string.IsNullOrEmpty(Paths.Exe)) return "Couldn’t find this app’s own location.";
        try { if (File.Exists(Settings)) File.Copy(Settings, Settings + ".matchbox-backup", true); } catch { }
        var prev = J.Obj(s["statusLine"]) ?? new JsonObject();
        try { File.WriteAllText(Previous, prev.ToJsonString()); } catch { }
        var nsl = J.O(("type", "command"), ("command", Command));
        foreach (var k in new[] { "padding", "refreshInterval", "hideVimModeIndicator" }) if (prev[k] != null) nsl[k] = prev[k]!.DeepClone();
        s["statusLine"] = nsl;
        try { WriteSettings(s); } catch (Exception e) { return $"Couldn’t save Claude Code’s settings: {e.Message}"; }
        return null;
    }

    public static string? Disconnect()
    {
        var s = ReadSettings();
        if (s == null) return "Claude Code’s settings.json couldn’t be read, so it was left alone.";
        if (!IsConnected) return null;
        JsonObject? p = null;
        try { if (File.Exists(Previous)) p = J.Parse(File.ReadAllText(Previous)) as JsonObject; } catch { }
        if (p != null && p.Count > 0) s["statusLine"] = p.DeepClone(); else s.Remove("statusLine");
        try { WriteSettings(s); } catch (Exception e) { return $"Couldn’t save Claude Code’s settings: {e.Message}"; }
        foreach (var f in new[] { Previous, DataFile, LimitsFile }) try { File.Delete(f); } catch { }
        return null;
    }

    /// Runs as Claude Code's status line command: reads its JSON on stdin, saves the numbers, prints a status line.
    public static int RunStatusLine()
    {
        string input;
        try { input = Console.In.ReadToEnd(); } catch { input = ""; }
        var j = J.Parse(input);
        void Save(string name, string text)
        {
            try { var tmp = Path.Combine(Dir, "." + name + "." + Environment.ProcessId); File.WriteAllText(tmp, text); File.Move(tmp, Path.Combine(Dir, name), true); } catch { }
        }
        Save("claude-status.json", J.O(("context_window", J.At(j, "context_window")?.DeepClone())).ToJsonString());
        if (J.At(j, "rate_limits") is JsonNode lim) Save("claude-limits.json", lim.ToJsonString());

        string? prev = null;
        try { if (File.Exists(Previous)) prev = J.Str(J.At(J.Parse(File.ReadAllText(Previous)), "command")); } catch { }
        if (!string.IsNullOrWhiteSpace(prev))
        {
            try
            {
                var shell = OperatingSystem.IsWindows() ? (Shell.Which("bash") ?? "cmd.exe") : "/bin/sh";
                var psi = new System.Diagnostics.ProcessStartInfo(shell) { RedirectStandardInput = true, UseShellExecute = false };
                if (shell.EndsWith("cmd.exe", StringComparison.OrdinalIgnoreCase)) { psi.ArgumentList.Add("/c"); psi.ArgumentList.Add(prev); }
                else { psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(prev); }
                using var p = System.Diagnostics.Process.Start(psi)!;
                p.StandardInput.Write(input); p.StandardInput.Close();
                p.WaitForExit(10000);
                return p.HasExited ? p.ExitCode : 0;
            }
            catch { }
        }
        var parts = new List<string>();
        if (J.Num(J.At(j, "context_window.remaining_percentage")) is double ctx) parts.Add($"Context {(int)ctx}% left");
        if (J.Num(J.At(j, "rate_limits.five_hour.used_percentage")) is double five) parts.Add($"5h {(int)five}% used");
        if (J.Num(J.At(j, "rate_limits.seven_day.used_percentage")) is double wk) parts.Add($"Week {(int)wk}% used");
        Console.Out.WriteLine(string.Join(" · ", parts));
        return 0;
    }
}

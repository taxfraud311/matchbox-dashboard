using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Matchbox;

/// Checks GitHub for a newer release, then downloads it, checks it against GitHub's SHA-256 digest and swaps the
/// program file in place of this one — Updater.swift.
sealed class Updater
{
    public static readonly Updater Shared = new();
    public const string Repo = "taxfraud311/matchbox-dashboard";
    readonly string apiUrl = Environment.GetEnvironmentVariable("PLINTH_UPDATE_API") ?? $"https://api.github.com/repos/{Repo}/releases/latest";

    public record Release(string Version, string Page, string Notes, string Published, string? Url, string? Sha, long Size);

    readonly object l = new();
    Release? latest;
    bool checking;
    DateTime? checkedAt;
    string? checkError, phaseError;
    string phase = "idle";
    double progress;
    Every? timer;
    public event Action? Changed;

    public static string Current => typeof(Updater).Assembly.GetName().Version is Version v ? $"{v.Major}.{v.Minor}.{v.Build}" : "0";
    public static string Os => OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : "macOS-dotnet";
    public static string Arch => RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
    public static string AssetSuffix => $"-{Os}-{Arch}" + (OperatingSystem.IsWindows() ? ".zip" : ".tar.gz");

    bool AutoCheck => Config.Shared.Bool("updates.check", true);

    public void Start()
    {
        timer = new Every(6 * 3600, () => { if (AutoCheck) Check(); }, 15);
        AfterUpdate();
    }

    public Release? Available { get { lock (l) return latest != null && IsNewer(latest.Version, Current) ? latest : null; } }
    public bool Busy { get { lock (l) return phase is "downloading" or "verifying" or "installing"; } }

    public static string? CantInstallReason
    {
        get
        {
            var exe = Paths.Exe;
            if (string.IsNullOrEmpty(exe) || Path.GetFileNameWithoutExtension(exe) is "dotnet") return "This copy isn’t running as a standalone program.";
            var dir = Path.GetDirectoryName(exe)!;
            try { var t = Path.Combine(dir, $".mbd-write-test-{Environment.ProcessId}"); File.WriteAllText(t, ""); File.Delete(t); }
            catch { return $"You don’t have permission to replace the program in {dir}."; }
            return null;
        }
    }

    public JsonObject Status
    {
        get
        {
            lock (l)
            {
                var s = J.O(("current", Current), ("checking", checking), ("auto", AutoCheck), ("phase", phase),
                    ("checkedAt", checkedAt is DateTime c ? new DateTimeOffset(c).ToUnixTimeMilliseconds() : null), ("error", checkError), ("installError", phaseError),
                    ("progress", progress));
                if (latest is Release r)
                {
                    s["latest"] = J.O(("version", r.Version), ("url", r.Page), ("notes", r.Notes), ("published", r.Published), ("size", r.Size));
                    s["available"] = IsNewer(r.Version, Current);
                }
                else s["available"] = false;
                s["cantInstall"] = CantInstallReason;
                return s;
            }
        }
    }

    void Fire() => Changed?.Invoke();

    public static bool IsNewer(string a, string b)
    {
        int[] P(string s) => s.Trim('v', 'V').Split('-')[0].Split('.').Select(x => int.TryParse(x, out var i) ? i : 0).ToArray();
        var x = P(a); var y = P(b);
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            int p = i < x.Length ? x[i] : 0, q = i < y.Length ? y[i] : 0;
            if (p != q) return p > q;
        }
        return false;
    }

    public void Check(Action<bool>? done = null)
    {
        lock (l) { if (checking) { done?.Invoke(false); return; } checking = true; }
        Fire();
        Task.Run(async () =>
        {
            Release? rel = null; string? problem = null;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
                req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
                req.Headers.TryAddWithoutValidation("User-Agent", $"MatchboxDashboard/{Current}");
                using var r = await Http.Slow.SendAsync(req);
                int code = (int)r.StatusCode;
                var j = J.Parse(await r.Content.ReadAsByteArrayAsync());
                if (code == 404) problem = "No releases found";
                else if (code is 403 or 429) problem = "GitHub is limiting requests; trying again later";
                else if (J.Str(j?["tag_name"]) is string tag)
                {
                    var asset = J.Objs(j!["assets"]).FirstOrDefault(a => (J.Str(a["name"]) ?? "").EndsWith(AssetSuffix));
                    var sha = J.Str(asset?["digest"]) is string d && d.StartsWith("sha256:") ? d[7..].ToLowerInvariant() : null;
                    rel = new Release(tag.TrimStart('v', 'V'), J.Str(j["html_url"]) ?? "", J.Str(j["body"]) ?? "", J.Str(j["published_at"]) ?? "",
                        J.Str(asset?["browser_download_url"]), sha, J.Long(asset?["size"]) ?? 0);
                }
                else problem = $"Unexpected reply from GitHub ({code})";
            }
            catch (Exception e) { problem = e.InnerException?.Message ?? e.Message; }
            lock (l) { checking = false; checkedAt = DateTime.Now; checkError = problem; if (rel != null) latest = rel; }
            Fire();
            done?.Invoke(problem == null);
        });
    }

    static string WorkDir => Path.Combine(Path.GetTempPath(), "MatchboxDashboard-update");

    void Fail(string msg) { lock (l) { phase = "failed"; phaseError = msg; } Fire(); Log.Write($"Update failed: {msg}"); }
    void SetPhase(string p) { lock (l) phase = p; Fire(); }

    /// Downloads the available release and relaunches into it. Returns an error message if it can't start.
    public string? Install()
    {
        if (Available is not Release rel) return "No update available.";
        if (CantInstallReason is string why) return why;
        if (rel.Url == null || rel.Sha == null) return $"This release has no {Os} download with a published checksum.";
        lock (l) { if (phase is "downloading" or "verifying" or "installing") return null; phase = "downloading"; phaseError = null; progress = 0; }
        Fire();
        Task.Run(async () =>
        {
            var dir = WorkDir;
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "update" + (rel.Url.EndsWith(".zip") ? ".zip" : ".tar.gz"));
            try
            {
                using var r = await Http.Slow.GetAsync(rel.Url, HttpCompletionOption.ResponseHeadersRead);
                if (!r.IsSuccessStatusCode) { Fail($"Download failed ({(int)r.StatusCode})"); return; }
                long total = r.Content.Headers.ContentLength ?? rel.Size, got = 0;
                await using (var s = await r.Content.ReadAsStreamAsync())
                await using (var f = File.Create(file))
                {
                    var buf = new byte[1 << 16]; int n;
                    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                    while ((n = await s.ReadAsync(buf, cts.Token)) > 0)
                    {
                        await f.WriteAsync(buf.AsMemory(0, n)); got += n;
                        if (total > 0) { lock (l) progress = (double)got / total; }
                    }
                }
            }
            catch (Exception e) { Fail(e.InnerException?.Message ?? e.Message); return; }
            VerifyAndSwap(file, rel);
        });
        return null;
    }

    void VerifyAndSwap(string file, Release rel)
    {
        SetPhase("verifying");
        string digest;
        using (var f = File.OpenRead(file)) digest = Convert.ToHexString(SHA256.HashData(f)).ToLowerInvariant();
        if (digest != rel.Sha) { Fail("The download doesn’t match GitHub’s checksum, so it wasn’t installed."); return; }
        var outDir = Path.Combine(WorkDir, "unpacked");
        try
        {
            if (file.EndsWith(".zip")) ZipFile.ExtractToDirectory(file, outDir);
            else { Directory.CreateDirectory(outDir); using var fs = File.OpenRead(file); using var gz = new GZipStream(fs, CompressionMode.Decompress); TarFile.ExtractToDirectory(gz, outDir, true); }
        }
        catch { Fail("Couldn’t unpack the download."); return; }
        var name = Path.GetFileName(Paths.Exe);
        var found = Directory.EnumerateFiles(outDir, OperatingSystem.IsWindows() ? "MatchboxDashboard.exe" : "MatchboxDashboard", SearchOption.AllDirectories).ToList();
        if (found.Count != 1) { Fail("The download doesn’t contain the program."); return; }
        var newExe = found[0];
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(newExe, (UnixFileMode)0b111_101_101);
        // The new program must say it's the release's version.
        var v = Shell.Run(newExe, new[] { "--version" }, 20).Stdout.Trim();
        if (v != rel.Version) { Fail("The download’s version doesn’t match the release."); return; }

        SetPhase("installing");
        var dest = Paths.Exe;
        var old = dest + ".old";
        try
        {
            try { File.Delete(old); } catch { }
            File.Move(dest, old);       // a running program can be renamed, just not overwritten
            try { File.Move(newExe, dest); }
            catch { File.Move(old, dest); throw; }
        }
        catch (Exception e) { Fail($"Couldn’t replace the program: {e.Message}"); return; }
        try { File.WriteAllText(Path.Combine(Paths.Data, "updated-from"), Current); } catch { }
        Log.Write($"Installed {rel.Version}; relaunching");
        try { Process.Start(new ProcessStartInfo(dest) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(dest)! }); }
        catch (Exception e) { Fail($"Updated, but couldn’t relaunch: {e.Message}"); return; }
        App.Quit();
    }

    /// The first launch after an update: clean up and bring USB tablets up to the bundled tablet app.
    void AfterUpdate()
    {
        try { File.Delete(Paths.Exe + ".old"); } catch { }
        var marker = Path.Combine(Paths.Data, "updated-from");
        if (!File.Exists(marker)) return;
        var from = File.ReadAllText(marker).Trim();
        try { File.Delete(marker); } catch { }
        Log.Write($"Updated from {from} to {Current}");
        try { if (Directory.Exists(WorkDir)) Directory.Delete(WorkDir, true); } catch { }
        Task.Delay(12000).ContinueWith(_ => AdbBridge.Shared.UpdateOutdatedTablets());
    }
}

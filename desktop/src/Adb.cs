using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Matchbox;

/// Runs work items one at a time on a background thread (a serial DispatchQueue).
sealed class SerialQueue
{
    readonly BlockingCollection<Action> q = new();
    public SerialQueue(string name)
    {
        new Thread(() => { foreach (var a in q.GetConsumingEnumerable()) { try { a(); } catch (Exception e) { Log.Write($"{name}: {e}"); } } })
        { IsBackground = true, Name = name }.Start();
    }
    public void Post(Action a) => q.Add(a);
}

/// Watches for USB-connected Android devices and sets up `adb reverse` so the tablet can reach this computer at
/// http://127.0.0.1:<port> over the cable — ADB.swift.
sealed class AdbBridge
{
    public static readonly AdbBridge Shared = new();
    public const string Package = "com.plinth.display";
    public const string Activity = "com.plinth.display/.MainActivity";

    sealed class Device
    {
        public string Serial = "", State = "", Model = "", Transport = "", ForwardedOn = "";
        public bool Reversed; public bool? AppInstalled; public string? LastMessage;
        public Device Copy() => (Device)MemberwiseClone();
    }

    readonly SerialQueue queue = new("adb");
    readonly object l = new();
    Dictionary<string, Device> devices = new();
    Every? timer;
    public string? AdbPath { get; private set; }
    public event Action? Changed;

    public void Start() => timer = new Every(4, () => { var done = new ManualResetEventSlim(); queue.Post(() => { try { Poll(); } finally { done.Set(); } }); done.Wait(60000); }, 0.5);

    public static string? LocateAdb()
    {
        var c = new List<string>();
        var custom = Config.Shared.Str("adb.path", "");
        if (custom.Length > 0) c.Add(custom.StartsWith("~") ? Paths.Home + custom[1..] : custom);
        var home = Paths.Home;
        if (OperatingSystem.IsWindows())
        {
            var la = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            c.Add(Path.Combine(la, "Android", "Sdk", "platform-tools", "adb.exe"));
            // winget install Google.PlatformTools (its PATH change doesn't reach a program that's already running)
            c.Add(Path.Combine(la, "Microsoft", "WinGet", "Links", "adb.exe"));
            try
            {
                var pk = Path.Combine(la, "Microsoft", "WinGet", "Packages");
                if (Directory.Exists(pk))
                    c.AddRange(Directory.EnumerateDirectories(pk, "Google.PlatformTools*").Select(d => Path.Combine(d, "platform-tools", "adb.exe")));
            }
            catch { }
            c.Add(Path.Combine(AppContext.BaseDirectory, "platform-tools", "adb.exe"));
            c.Add(Path.Combine(AppContext.BaseDirectory, "adb.exe"));
            c.Add(@"C:\platform-tools\adb.exe");
            if (Environment.GetEnvironmentVariable("ANDROID_HOME") is { Length: > 0 } ah) c.Add(Path.Combine(ah, "platform-tools", "adb.exe"));
        }
        else
        {
            c.AddRange(new[] { "/usr/bin/adb", "/usr/local/bin/adb", "/opt/homebrew/bin/adb", Path.Combine(home, "Android", "Sdk", "platform-tools", "adb"),
                Path.Combine(home, "Library", "Android", "sdk", "platform-tools", "adb"), Path.Combine(AppContext.BaseDirectory, "platform-tools", "adb") });
            if (Environment.GetEnvironmentVariable("ANDROID_HOME") is { Length: > 0 } ah) c.Add(Path.Combine(ah, "platform-tools", "adb"));
        }
        if (Shell.Which("adb") is string w) c.Add(w);
        return c.FirstOrDefault(p => p.Length > 0 && File.Exists(p));
    }

    public static string InstallHint => OperatingSystem.IsWindows()
        ? "adb not found — install Android SDK Platform-Tools (winget install Google.PlatformTools) or set its path in the manager."
        : "adb not found — install it with your package manager (e.g. sudo apt install adb).";

    public JsonObject Status
    {
        get
        {
            lock (l)
            {
                return J.O(("tabletSeenAgo", everPolled ? (DateTime.UtcNow - lastTabletPoll).TotalSeconds : null), ("adbPath", AdbPath),
                    ("devices", J.A(devices.Values.OrderBy(d => d.Serial, StringComparer.Ordinal).Select(d => (object?)J.O(("serial", d.Serial), ("state", d.State),
                        ("model", d.Model), ("reversed", d.Reversed), ("fire", IsFire(d)), ("eligible", Eligible(d)), ("appInstalled", d.AppInstalled), ("message", d.LastMessage))))));
            }
        }
    }

    static bool IsFire(Device d) => d.Model.ToUpperInvariant().StartsWith("KF");
    static bool Eligible(Device d) => IsFire(d) || Config.Shared.Bool("adb.anyDevice", false) || Config.Shared.Strings("adb.allowed").Contains(d.Serial);

    List<Device> Targets() { lock (l) return devices.Values.Where(d => d.State == "device" && Eligible(d)).Select(d => d.Copy()).ToList(); }

    public string ConnectedSummary
    {
        get
        {
            lock (l)
            {
                var ready = devices.Values.FirstOrDefault(d => d.State == "device" && d.Reversed && Eligible(d));
                if (ready != null) return $"USB: {FriendlyModel(ready.Model)} connected";
                if (devices.Values.Any(d => d.State == "unauthorized")) return "USB: tap “Allow” on the tablet";
                if (AdbPath == null) return "USB: adb not installed";
                return "USB: no tablet";
            }
        }
    }

    public static string FriendlyModel(string m) => m switch
    {
        "KFQUWI" => "Fire 7 (12th gen)", "KFMUWI" => "Fire 7 (9th gen)", "" => "Tablet", _ => m.Replace('_', ' '),
    };

    Shell.Result Adb(IEnumerable<string> args, int timeout = 10) =>
        AdbPath is string p ? Shell.Run(p, args, timeout) : new Shell.Result(-1, "", "adb not found");

    int pollCount;
    readonly Dictionary<string, string> serialByTransport = new();
    DateTime lastTabletPoll = DateTime.UtcNow, lastRepair = DateTime.MinValue;
    DateTime? offlineSince;
    bool? mdnsApplied;
    DateTime lastReconnect = DateTime.MinValue;
    bool everPolled;
    public void TabletPolled() { lock (l) { lastTabletPoll = DateTime.UtcNow; everPolled = true; } }
    public double? TabletSeenAgo { get { lock (l) return everPolled ? (DateTime.UtcNow - lastTabletPoll).TotalSeconds : null; } }

    static readonly HashSet<string> States = new() { "device", "unauthorized", "offline", "authorizing", "connecting", "recovery", "sideload", "bootloader", "rescue", "host", "unknown" };

    public static (string serial, string state, string model, string transport)? ParseDeviceLine(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        int i = -1;
        for (int k = 1; k < parts.Length; k++) if (States.Contains(parts[k])) { i = k; break; }
        if (i < 0) return null;
        var serial = string.Join(" ", parts.Take(i));
        if (serial == "(no serial number)" || serial.All(ch => ch == '?')) serial = "";
        var model = parts.FirstOrDefault(p => p.StartsWith("model:"))?[6..] ?? "";
        var transport = parts.FirstOrDefault(p => p.StartsWith("transport_id:"))?[13..] ?? "";
        return (serial, parts[i], model, transport);
    }

    bool InFront(Device d) => Adb(new[] { "-t", d.Transport, "shell", "dumpsys", "activity", "activities" }).Stdout
        .Split('\n').Any(x => x.Contains("ResumedActivity") && x.Contains(Package));

    void Poll()
    {
        pollCount++;
        AdbPath = LocateAdb();
        // adb 37 can crash in its mDNS code on some networks while browsing for Wi-Fi debugging devices, taking the
        // USB forward down. Unless wireless auto-connect is wanted, the adb server this app starts runs without mDNS.
        bool mdns = Config.Shared.Bool("adb.mdns", false);
        if (mdns != mdnsApplied) { mdnsApplied = mdns; Environment.SetEnvironmentVariable("ADB_MDNS", mdns ? null : "0"); }
        if (AdbPath == null || !Config.Shared.Bool("adb.autoReverse", true))
        {
            bool ch; lock (l) { ch = devices.Count > 0; devices = new(); }
            if (ch) Changed?.Invoke();
            return;
        }
        var port = Config.Shared.Int("port", 8787).ToString();
        var outp = Adb(new[] { "devices", "-l" }).Stdout.Replace("\r", "");
        // A tablet that slept with the cable in can come back with its adb link stuck "offline" (and the USB forward
        // dead) until it's replugged. After 30 s offline, ask adb to reconnect it, at most once a minute.
        if (outp.Split('\n').Skip(1).Any(x => x.Contains(" offline") || x.Contains("\toffline")))
        {
            offlineSince ??= DateTime.UtcNow;
            if ((DateTime.UtcNow - offlineSince.Value).TotalSeconds > 30 && (DateTime.UtcNow - lastReconnect).TotalSeconds > 60)
            {
                lastReconnect = DateTime.UtcNow;
                Adb(new[] { "reconnect", "offline" });
                outp = Adb(new[] { "devices", "-l" }).Stdout.Replace("\r", "");
            }
        }
        else offlineSince = null;
        var seen = new Dictionary<string, Device>();
        bool justConnected = false;
        foreach (var line in outp.Split('\n').Skip(1))
        {
            if (ParseDeviceLine(line) is not var (eserial, state, model, transport)) continue;
            var serial = eserial;
            if (serial.Length == 0)
            {
                if (state != "device" || transport.Length == 0) continue;
                if (!serialByTransport.TryGetValue(transport, out serial!))
                {
                    var own = Adb(new[] { "-t", transport, "shell", "getprop", "ro.serialno" }).Stdout.Trim();
                    serial = own.Length == 0 ? $"transport-{transport}" : own;
                    serialByTransport[transport] = serial;
                }
            }
            Device? prev; lock (l) prev = devices.GetValueOrDefault(serial)?.Copy();
            var d = prev?.Copy() ?? new Device { Serial = serial, State = state, Model = model };
            d.State = state; d.Transport = transport;
            if (model.Length > 0) d.Model = model;
            string[] T(params string[] a) => new[] { "-t", d.Transport }.Concat(a).ToArray();
            if (state == "device" && !Eligible(d)) { d.Reversed = false; d.LastMessage = "Not set up: choose Use This Device in the manager"; }
            else if (state == "device")
            {
                var list = Adb(T("reverse", "--list")).Stdout;
                if (list.Contains($"tcp:{port} tcp:{port}") && d.ForwardedOn == transport) d.Reversed = true;
                else
                {
                    Adb(T("reverse", "--remove", $"tcp:{port}"));
                    var r = Adb(T("reverse", $"tcp:{port}", $"tcp:{port}"));
                    d.Reversed = r.Status == 0; d.ForwardedOn = r.Status == 0 ? transport : "";
                    d.LastMessage = r.Status == 0 ? $"Port {port} forwarded over USB" : r.Stderr;
                }
                if (d.AppInstalled == null || prev?.State != "device")
                {
                    d.AppInstalled = Adb(T("shell", "pm", "path", Package)).Stdout.Contains("package:");
                    if (d.AppInstalled == true) justConnected = true;   // bring an older tablet app up to date
                    if (d.AppInstalled == true && Config.Shared.Bool("adb.autoLaunch", true)) Adb(T("shell", "am", "start", "-n", Activity));
                }
                if (pollCount % 3 == 0 && d.AppInstalled == true && prev?.State == "device" && !screenOff.Contains(serial) && Config.Shared.Bool("adb.autoLaunch", true)
                    && !PanelOff(d))   // a locked tablet still reports the display in front; never restart it then
                {
                    var pid = Adb(T("shell", "pidof", Package)).Stdout.Trim();
                    double silent; lock (l) silent = (DateTime.UtcNow - lastTabletPoll).TotalSeconds;
                    if (pid.Length == 0) { Adb(T("shell", "am", "start", "-n", Activity)); d.LastMessage = "Relaunched the display"; }
                    else if (silent > 60 && (DateTime.UtcNow - lastRepair).TotalSeconds > 180 && InFront(d))
                    {
                        lastRepair = DateTime.UtcNow;
                        Adb(T("reverse", "--remove", $"tcp:{port}"));
                        Adb(T("reverse", $"tcp:{port}", $"tcp:{port}"));
                        d.ForwardedOn = transport;
                        Adb(T("shell", "am", "force-stop", Package));
                        Adb(T("shell", "am", "start", "-n", Activity));
                        d.LastMessage = "Restarted the display (it had stopped updating)";
                        lock (l) lastTabletPoll = DateTime.UtcNow;
                    }
                }
            }
            else d.Reversed = false;
            if (state != "device") { screenOff.Remove(serial); cameraGranted.Remove(serial); }
            seen[serial] = d;
        }
        if (justConnected) UpdateOutdatedTablets();
        SyncCamera(seen.Values.Where(d => d.State == "device" && d.AppInstalled == true && Eligible(d)).ToList());
        bool changed;
        lock (l)
        {
            changed = !seen.Keys.ToHashSet().SetEquals(devices.Keys)
                || seen.Any(kv => devices.GetValueOrDefault(kv.Key) is not Device o || o.State != kv.Value.State || o.Reversed != kv.Value.Reversed);
            devices = seen;
        }
        if (changed) Changed?.Invoke();
    }

    // Tablet camera
    string cameraTransport = "";
    readonly HashSet<string> cameraGranted = new();
    public bool CameraForwarded { get { lock (l) return cameraTransport.Length > 0; } }

    void SyncCamera(List<Device> ready)
    {
        var spec = $"tcp:{CameraProxy.Port}";
        var target = $"localabstract:{CameraProxy.SocketName}";
        string current; lock (l) current = cameraTransport;
        var d = ready.OrderBy(x => x.Serial, StringComparer.Ordinal).FirstOrDefault();
        if (!Config.Shared.Bool("camera.enabled", false) || d == null)
        {
            if (current.Length > 0) { Adb(new[] { "forward", "--remove", spec }); lock (l) cameraTransport = ""; }
            return;
        }
        if (!cameraGranted.Contains(d.Serial) && Adb(new[] { "-t", d.Transport, "shell", "pm", "grant", Package, "android.permission.CAMERA" }).Status == 0)
            cameraGranted.Add(d.Serial);
        var list = Adb(new[] { "forward", "--list" }).Stdout.Replace("\r", "");
        if (current != d.Transport || !list.Split('\n').Any(x => x.EndsWith($"{spec} {target}")))
        {
            var r = Adb(new[] { "-t", d.Transport, "forward", spec, target });
            lock (l) cameraTransport = r.Status == 0 ? d.Transport : "";
            if (r.Status != 0) Log.Write($"camera forward failed: {r.Stderr}");
        }
    }

    // Screen off / on
    readonly HashSet<string> screenOff = new();

    bool PanelOff(Device d) => Adb(new[] { "-t", d.Transport, "shell", "dumpsys", "power" }).Stdout.Contains("Display Power: state=OFF");

    public void SetScreen(bool on, bool fromTablet = false, bool force = false) => queue.Post(() =>
    {
        if (AdbPath == null) return;
        foreach (var d in Targets())
        {
            string[] T(params string[] a) => new[] { "-t", d.Transport }.Concat(a).ToArray();
            if (on)
            {
                bool ours = screenOff.Remove(d.Serial);
                if (fromTablet || !(ours || (force && PanelOff(d) && InFront(d)))) continue;
                Adb(T("shell", "input", "keyevent", "KEYCODE_WAKEUP"));
                Adb(T("shell", "wm", "dismiss-keyguard"));
                Adb(T("shell", "am", "start", "-n", Activity));
            }
            else if (CameraProxy.Shared.Active) continue;
            else if (!screenOff.Contains(d.Serial) && InFront(d))
            {
                Adb(T("shell", "input", "keyevent", "KEYCODE_SLEEP"));
                screenOff.Add(d.Serial);
            }
        }
    });

    public void InstallApp(Action<string> completion) => queue.Post(() =>
    {
        var apk = Bundle.ExtractApk();
        if (apk == null) { completion("Tablet APK not bundled with this build."); return; }
        AdbPath = LocateAdb();
        if (AdbPath == null) { completion(InstallHint); return; }
        var targets = Targets();
        if (targets.Count == 0) { completion("No authorized tablet connected over USB."); return; }
        var msgs = new List<string>();
        foreach (var d in targets)
        {
            var r = Adb(new[] { "-t", d.Transport, "install", "-r", apk }, 120);
            bool ok = r.Stdout.Contains("Success");
            msgs.Add($"{FriendlyModel(d.Model)}: {(ok ? "installed" : (r.Stderr.Length == 0 ? r.Stdout.Trim() : r.Stderr))}");
            if (ok)
            {
                lock (l) if (devices.TryGetValue(d.Serial, out var dd)) dd.AppInstalled = true;
                Adb(new[] { "-t", d.Transport, "shell", "appops", "set", Package, "SYSTEM_ALERT_WINDOW", "allow" });
                Adb(new[] { "-t", d.Transport, "shell", "am", "start", "-n", Activity });
            }
        }
        completion(string.Join("\n", msgs));
    });

    public void UpdateOutdatedTablets()
    {
        if (Bundle.TabletVersion is not string want) return;
        queue.Post(() =>
        {
            if (AdbPath == null) return;
            var old = Targets().Where(d =>
            {
                var line = Adb(new[] { "-t", d.Transport, "shell", "dumpsys", "package", Package }).Stdout.Split('\n').FirstOrDefault(x => x.Contains("versionName="));
                return line != null && Updater.IsNewer(want, line.Split('=').Last().Trim());
            }).ToList();
            if (old.Count > 0) InstallApp(m => Log.Write($"Tablet app update: {m}"));
        });
    }

    public void LaunchApp() => queue.Post(() => { foreach (var d in Targets()) Adb(new[] { "-t", d.Transport, "shell", "am", "start", "-n", Activity }); });
}

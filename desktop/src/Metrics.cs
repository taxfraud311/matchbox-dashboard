using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Matchbox;

/// Samples system metrics once per second and keeps a short history for sparklines — Metrics.swift.
sealed class MetricsCollector
{
    public static readonly MetricsCollector Shared = new();
    public const int HistoryLength = 90;

    readonly object l = new();
    JsonObject latest = new();
    readonly Dictionary<string, List<double>> history = new() { ["cpu"] = new(), ["gpu"] = new(), ["mem"] = new(), ["rx"] = new(), ["tx"] = new(), ["dr"] = new(), ["dw"] = new() };
    Every? timer;
    (ulong busy, ulong total)[] prevCpu = Array.Empty<(ulong, ulong)>();
    (ulong rx, ulong tx, double t)? prevNet;
    (ulong r, ulong w, double t)? prevDisk;
    (long r, long w, long t)? prevDiskWin;
    JsonArray volumes = new(); double volumesAt = -100;
    NetworkInterface? iface; double ifaceAt = -100;
    double load1;
    JsonObject speedTest = new();
    bool speedTestRunning;
    DateTime? lastSpeedTestStart;
    DateTime firstSpeedTestAfter = DateTime.MaxValue;
    readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();

    // Windows performance counters
    IntPtr pdhQuery, gpuCounter, gpuMemCounter, diskRead, diskWrite;
    // Linux GPU via nvidia-smi (sampled every few seconds)
    double nvUsage, nvMem; double nvAt = -100; bool? hasNvidiaSmi;

    public void Start()
    {
        if (OperatingSystem.IsWindows()) StartPdh();
        timer = new Every(1, Sample, 0);
        firstSpeedTestAfter = DateTime.UtcNow.AddSeconds(60);
    }

    public (JsonObject latest, JsonObject history) Snapshot
    {
        get
        {
            lock (l)
            {
                var h = new JsonObject();
                foreach (var (k, v) in history) h[k] = J.A(v.Select(x => (object?)x));
                return ((JsonObject)latest.DeepClone(), h);
            }
        }
    }

    void Sample()
    {
        double now = clock.Elapsed.TotalSeconds;
        var m = new JsonObject();
        var (cpuTotal, cores) = SampleCpu();
        // Windows has no load average; an exponentially damped "busy cores" figure stands in for it.
        double load = OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() ? LoadAvg() : (load1 = load1 * Math.Exp(-1 / 60.0) + cpuTotal / 100 * cores.Count * (1 - Math.Exp(-1 / 60.0)));
        m["cpu"] = J.O(("usage", cpuTotal), ("cores", J.A(cores.Select(c => (object?)c))), ("load", load), ("coreCount", cores.Count));
        var mem = SampleMemory(); m["mem"] = mem;
        var gpu = SampleGpu(now); m["gpu"] = gpu;

        var disk = DiskCapacity();
        var (drRate, dwRate) = DiskRates(now);
        disk["readBps"] = drRate; disk["writeBps"] = dwRate;
        if (now - volumesAt > 10) { volumes = DiskScanner.Capacities(); volumesAt = now; }
        disk["volumes"] = volumes.DeepClone();
        m["disk"] = disk;

        if (now - ifaceAt > 15) { iface = PrimaryInterface(); ifaceAt = now; }
        double rxRate = 0, txRate = 0;
        if (iface != null)
        {
            try
            {
                var s = iface.GetIPStatistics();
                ulong rx = (ulong)s.BytesReceived, tx = (ulong)s.BytesSent;
                if (prevNet is var (prx, ptx, pt) && now > pt && rx >= prx && tx >= ptx) { rxRate = (rx - prx) * 8 / (now - pt); txRate = (tx - ptx) * 8 / (now - pt); }
                prevNet = (rx, tx, now);
            }
            catch { prevNet = null; }
        }
        JsonObject st; bool running;
        lock (l) { st = (JsonObject)speedTest.DeepClone(); running = speedTestRunning; }
        m["net"] = J.O(("iface", iface?.Name ?? ""), ("ifaceName", FriendlyIface(iface)), ("rxBps", rxRate), ("txBps", txRate), ("speedTest", st), ("speedTestRunning", running));
        m["uptime"] = Uptime();
        m["thermal"] = "nominal";
        m["t"] = Text.NowMs;

        lock (l)
        {
            latest = m;
            Push("cpu", cpuTotal); Push("gpu", J.Num(gpu["usage"]) ?? 0); Push("mem", J.Num(mem["percent"]) ?? 0);
            Push("rx", rxRate); Push("tx", txRate); Push("dr", drRate); Push("dw", dwRate);
        }
        MaybeRunSpeedTest();
    }

    void Push(string k, double v)
    {
        var a = history[k];
        a.Add(double.IsFinite(v) ? v : 0);
        if (a.Count > HistoryLength) a.RemoveRange(0, a.Count - HistoryLength);
    }

    // CPU

    (double, List<double>) SampleCpu()
    {
        var cur = CpuTimes();
        var cores = new List<double>();
        ulong busySum = 0, totalSum = 0;
        if (prevCpu.Length == cur.Length)
        {
            for (int i = 0; i < cur.Length; i++)
            {
                ulong db = cur[i].busy - prevCpu[i].busy, dt = cur[i].total - prevCpu[i].total;
                bool ok = cur[i].total >= prevCpu[i].total && cur[i].busy >= prevCpu[i].busy && dt > 0;
                cores.Add(ok ? Math.Min(100, (double)db / dt * 100) : 0);
                if (ok) { busySum += db; totalSum += dt; }
            }
        }
        else cores = Enumerable.Repeat(0.0, cur.Length).ToList();
        prevCpu = cur;
        return (totalSum > 0 ? (double)busySum / totalSum * 100 : 0, cores);
    }

    static unsafe (ulong busy, ulong total)[] CpuTimes()
    {
        if (OperatingSystem.IsWindows())
        {
            int n = Environment.ProcessorCount;
            var buf = new Win.SPPI[n];
            fixed (Win.SPPI* p = buf)
                if (Win.NtQuerySystemInformation(8, p, sizeof(Win.SPPI) * n, out _) != 0) return Array.Empty<(ulong, ulong)>();
            // KernelTime includes idle time.
            return buf.Select(c => ((ulong)(c.KernelTime + c.UserTime - c.IdleTime), (ulong)(c.KernelTime + c.UserTime))).ToArray();
        }
        if (OperatingSystem.IsLinux())
        {
            try
            {
                return File.ReadLines("/proc/stat").Where(x => x.StartsWith("cpu") && x.Length > 3 && char.IsDigit(x[3])).Select(x =>
                {
                    var f = x.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(v => ulong.TryParse(v, out var u) ? u : 0).ToArray();
                    // user nice system idle iowait irq softirq steal
                    ulong idle = f[3] + (f.Length > 4 ? f[4] : 0);
                    ulong total = 0; for (int i = 0; i < Math.Min(8, f.Length); i++) total += f[i];
                    return (total - idle, total);
                }).ToArray();
            }
            catch { }
        }
        return Array.Empty<(ulong, ulong)>();
    }

    static double LoadAvg()
    {
        try { if (OperatingSystem.IsLinux()) return double.Parse(File.ReadAllText("/proc/loadavg").Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture); }
        catch { }
        return 0;
    }

    static double Uptime()
    {
        try { if (OperatingSystem.IsLinux()) return double.Parse(File.ReadAllText("/proc/uptime").Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture); }
        catch { }
        return Environment.TickCount64 / 1000.0;
    }

    // Memory

    static Dictionary<string, double> MemInfo()
    {
        var d = new Dictionary<string, double>();
        foreach (var line in File.ReadLines("/proc/meminfo"))
        {
            var p = line.Split(':', 2);
            if (p.Length < 2) continue;
            var v = p[1].Trim().Split(' ');
            if (double.TryParse(v[0], out var x)) d[p[0]] = x * (v.Length > 1 && v[1] == "kB" ? 1024 : 1);
        }
        return d;
    }

    static JsonObject SampleMemory()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var s = new Win.MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<Win.MEMORYSTATUSEX>() };
                Win.GlobalMemoryStatusEx(ref s);
                var pi = new Win.PERFORMANCE_INFORMATION { cb = (uint)Marshal.SizeOf<Win.PERFORMANCE_INFORMATION>() };
                Win.GetPerformanceInfo(ref pi, pi.cb);
                double page = pi.PageSize, total = s.ullTotalPhys, used = total - s.ullAvailPhys;
                double commitOver = Math.Max(0, (double)pi.CommitTotal * page - total);
                return J.O(("total", total), ("used", used), ("percent", Math.Min(100, used / total * 100)), ("wired", (double)pi.KernelNonpaged * page),
                    ("compressed", 0.0), ("cached", (double)pi.SystemCache * page), ("swapUsed", commitOver),
                    ("pressure", s.dwMemoryLoad >= 95 ? "critical" : s.dwMemoryLoad >= 85 ? "warn" : "normal"));
            }
            if (OperatingSystem.IsLinux())
            {
                var d = MemInfo();
                double total = d.GetValueOrDefault("MemTotal"), avail = d.GetValueOrDefault("MemAvailable", d.GetValueOrDefault("MemFree")), used = total - avail;
                string pressure = "normal";
                try
                {
                    // Pressure stall info: share of time tasks waited on memory over the last 10 s.
                    var some = File.ReadLines("/proc/pressure/memory").First().Split(' ').First(x => x.StartsWith("avg10="))[6..];
                    double p = double.Parse(some, System.Globalization.CultureInfo.InvariantCulture);
                    pressure = p > 30 ? "critical" : p > 5 ? "warn" : "normal";
                }
                catch { pressure = used / total > 0.95 ? "critical" : used / total > 0.85 ? "warn" : "normal"; }
                return J.O(("total", total), ("used", used), ("percent", total > 0 ? Math.Min(100, used / total * 100) : 0),
                    ("wired", d.GetValueOrDefault("Unevictable") + d.GetValueOrDefault("Mlocked") * 0), ("compressed", d.GetValueOrDefault("Zswap")),
                    ("cached", d.GetValueOrDefault("Cached") + d.GetValueOrDefault("Buffers")), ("swapUsed", d.GetValueOrDefault("SwapTotal") - d.GetValueOrDefault("SwapFree")),
                    ("pressure", pressure));
            }
        }
        catch (Exception e) { Log.Write($"memory: {e.Message}"); }
        double t = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return J.O(("total", t), ("used", 0.0), ("percent", 0.0), ("pressure", "normal"));
    }

    // GPU

    void StartPdh()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            if (Win.PdhOpenQueryW(null, IntPtr.Zero, out pdhQuery) != 0) return;
            Win.PdhAddEnglishCounterW(pdhQuery, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out gpuCounter);
            Win.PdhAddEnglishCounterW(pdhQuery, @"\GPU Adapter Memory(*)\Dedicated Usage", IntPtr.Zero, out gpuMemCounter);
            Win.PdhAddEnglishCounterW(pdhQuery, @"\PhysicalDisk(_Total)\Disk Read Bytes/sec", IntPtr.Zero, out diskRead);
            Win.PdhAddEnglishCounterW(pdhQuery, @"\PhysicalDisk(_Total)\Disk Write Bytes/sec", IntPtr.Zero, out diskWrite);
            Win.PdhCollectQueryData(pdhQuery);
        }
        catch (Exception e) { Log.Write($"pdh: {e.Message}"); pdhQuery = IntPtr.Zero; }
    }

    JsonObject SampleGpu(double now)
    {
        double usage = 0, mem = 0;
        if (OperatingSystem.IsWindows() && pdhQuery != IntPtr.Zero)
        {
            // Called first in each sample, so the disk counters below read the same collection.
            Win.PdhCollectQueryData(pdhQuery);
            if (gpuCounter != IntPtr.Zero) usage = Math.Min(100, Win.Sum(gpuCounter, "engtype_3D"));
            if (gpuMemCounter != IntPtr.Zero) mem = Win.Sum(gpuMemCounter);
        }
        else if (OperatingSystem.IsLinux())
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories("/sys/class/drm", "card?"))
                {
                    var f = Path.Combine(dir, "device", "gpu_busy_percent");
                    if (File.Exists(f) && double.TryParse(File.ReadAllText(f).Trim(), out var u)) usage = Math.Max(usage, u);
                    var vm = Path.Combine(dir, "device", "mem_info_vram_used");
                    if (File.Exists(vm) && double.TryParse(File.ReadAllText(vm).Trim(), out var v)) mem = Math.Max(mem, v);
                }
            }
            catch { }
            if (usage == 0)
            {
                hasNvidiaSmi ??= Shell.Which("nvidia-smi") != null;
                if (hasNvidiaSmi == true && now - nvAt >= 3)
                {
                    nvAt = now;
                    var r = Shell.Run("nvidia-smi", new[] { "--query-gpu=utilization.gpu,memory.used", "--format=csv,noheader,nounits" }, 3);
                    var p = r.Stdout.Split('\n')[0].Split(',');
                    if (p.Length >= 2 && double.TryParse(p[0].Trim(), out var u) && double.TryParse(p[1].Trim(), out var mb)) { nvUsage = u; nvMem = mb * 1048576; }
                }
                if (hasNvidiaSmi == true) { usage = nvUsage; mem = nvMem; }
            }
        }
        return J.O(("usage", usage), ("renderer", usage), ("memUsed", mem));
    }

    // Disk

    static JsonObject DiskCapacity()
    {
        var v = DiskScanner.Volumes().FirstOrDefault(x => x.Root) ?? DiskScanner.Volumes().FirstOrDefault();
        if (v == null) return J.O(("total", 0), ("free", 0), ("percent", 0));
        double t = v.Total, free = v.Free;
        return J.O(("name", v.Name), ("total", t), ("free", free), ("used", t - free), ("percent", t > 0 ? (t - free) / t * 100 : 0));
    }

    (double, double) DiskRates(double now)
    {
        if (OperatingSystem.IsWindows())
        {
            // Raw cumulative byte counts with our own deltas (the formatted per-second values came out wrong).
            if (Win.Raw(diskRead) is not var (rv, rt) || Win.Raw(diskWrite) is not var (wv, _)) return (0, 0);
            double a = 0, b = 0;
            if (prevDiskWin is var (qr, qw, qt) && rt > qt && rv >= qr && wv >= qw) { double s = (rt - qt) / 1e7; a = (rv - qr) / s; b = (wv - qw) / s; }
            prevDiskWin = (rv, wv, rt);
            return (a, b);
        }
        if (!OperatingSystem.IsLinux()) return (0, 0);
        ulong r = 0, w = 0;
        try
        {
            foreach (var line in File.ReadLines("/proc/diskstats"))
            {
                var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (f.Length < 10) continue;
                var name = f[2];
                // Whole physical disks only (partitions and device-mapper volumes would count the same bytes twice).
                if (name.StartsWith("loop") || name.StartsWith("ram") || name.StartsWith("zram") || name.StartsWith("dm-") || name.StartsWith("md")) continue;
                if (!Directory.Exists("/sys/block/" + name)) continue;
                r += ulong.Parse(f[5]) * 512; w += ulong.Parse(f[9]) * 512;
            }
        }
        catch { return (0, 0); }
        double rr = 0, wr = 0;
        if (prevDisk is var (pr, pw, pt) && now > pt && r >= pr && w >= pw) { rr = (r - pr) / (now - pt); wr = (w - pw) / (now - pt); }
        prevDisk = (r, w, now);
        return (rr, wr);
    }

    // Network

    public static NetworkInterface? PrimaryInterface()
    {
        try
        {
            var all = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
                .ToList();
            var withGw = all.Where(n => { try { return n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !g.Address.Equals(System.Net.IPAddress.Any)); } catch { return false; } }).ToList();
            var pool = withGw.Count > 0 ? withGw : all;
            return pool.OrderByDescending(n => { try { return n.GetIPStatistics().BytesReceived; } catch { return 0; } }).FirstOrDefault();
        }
        catch { return null; }
    }

    public static string FriendlyIface(NetworkInterface? n)
    {
        if (n == null) return "";
        if (OperatingSystem.IsWindows()) return n.Name;
        if (n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 || n.Name.StartsWith("wl")) return "Wi-Fi";
        if (n.Name.StartsWith("en") || n.Name.StartsWith("eth")) return "Ethernet";
        return n.Name;
    }

    // Speed test (Cloudflare's speed test service)

    void MaybeRunSpeedTest()
    {
        var c = Config.Shared;
        if (!c.Bool("speedTest.enabled", true)) return;
        var interval = TimeSpan.FromMinutes(Math.Max(15, c.Int("speedTest.intervalMinutes", 60)));
        lock (l) if (speedTestRunning) return;
        if (DateTime.UtcNow < firstSpeedTestAfter) return;
        if (lastSpeedTestStart is DateTime last && DateTime.UtcNow - last < interval) return;
        RunSpeedTest();
    }

    public void RunSpeedTest()
    {
        lock (l) { if (speedTestRunning) return; speedTestRunning = true; }
        lastSpeedTestStart = DateTime.UtcNow;
        Task.Run(async () =>
        {
            var result = await SpeedTest.Run(iface?.Name ?? "");
            lock (l)
            {
                if (result["error"] != null && speedTest["down"] != null) speedTest["error"] = result["error"]!.DeepClone();
                else speedTest = result;
                speedTestRunning = false;
            }
        });
    }
}

/// Download / upload throughput and latency against speed.cloudflare.com (in place of macOS networkQuality).
static class SpeedTest
{
    const string Base = "https://speed.cloudflare.com";
    static readonly HttpClient C = new(new SocketsHttpHandler { UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(1) }) { Timeout = TimeSpan.FromSeconds(30) };

    static async Task<double?> Ping()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try { using var r = await C.GetAsync($"{Base}/__down?bytes=0", HttpCompletionOption.ResponseHeadersRead); return r.IsSuccessStatusCode ? sw.Elapsed.TotalMilliseconds : null; }
        catch { return null; }
    }

    /// Bits per second over `seconds`, using several parallel streams.
    static async Task<double> Download(double seconds)
    {
        long bytes = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        async Task One()
        {
            var buf = new byte[64 * 1024];
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    using var r = await C.GetAsync($"{Base}/__down?bytes=25000000", HttpCompletionOption.ResponseHeadersRead, cts.Token);
                    using var s = await r.Content.ReadAsStreamAsync(cts.Token);
                    int n;
                    while ((n = await s.ReadAsync(buf, cts.Token)) > 0) Interlocked.Add(ref bytes, n);
                }
                catch { break; }
            }
        }
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => One()));
        return bytes * 8 / Math.Max(0.5, sw.Elapsed.TotalSeconds);
    }

    sealed class CountingContent : HttpContent
    {
        readonly int size; readonly Action<int> progress;
        public CountingContent(int size, Action<int> progress) { this.size = size; this.progress = progress; }
        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            var chunk = new byte[64 * 1024];
            Random.Shared.NextBytes(chunk);
            for (int sent = 0; sent < size; sent += chunk.Length)
            {
                int n = Math.Min(chunk.Length, size - sent);
                await stream.WriteAsync(chunk.AsMemory(0, n));
                progress(n);
            }
        }
        protected override bool TryComputeLength(out long length) { length = size; return true; }
    }

    static async Task<double> Upload(double seconds)
    {
        long bytes = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        async Task One()
        {
            while (!cts.IsCancellationRequested)
            {
                try { using var r = await C.PostAsync($"{Base}/__up", new CountingContent(10_000_000, n => Interlocked.Add(ref bytes, n)), cts.Token); }
                catch { break; }
            }
        }
        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => One()));
        return bytes * 8 / Math.Max(0.5, sw.Elapsed.TotalSeconds);
    }

    public static async Task<JsonObject> Run(string iface)
    {
        try
        {
            var idle = new List<double>();
            for (int i = 0; i < 5; i++) if (await Ping() is double p) idle.Add(p);
            if (idle.Count == 0) return J.O(("error", "Couldn’t reach speed.cloudflare.com"), ("at", Text.NowMs));
            // Latency while the line is busy gives the responsiveness figure (round trips per minute).
            var loaded = new List<double>();
            var dl = Download(8);
            while (!dl.IsCompleted) { if (await Ping() is double p) loaded.Add(p); await Task.Delay(400); }
            double down = await dl;
            double up = await Upload(8);
            double median = loaded.Count > 0 ? loaded.OrderBy(x => x).ElementAt(loaded.Count / 2) : idle.Min();
            return J.O(("down", down), ("up", up), ("rpm", 60000 / Math.Max(1, median)), ("rtt", idle.Min()), ("iface", iface), ("at", Text.NowMs));
        }
        catch (Exception e) { return J.O(("error", e.Message), ("at", Text.NowMs)); }
    }
}

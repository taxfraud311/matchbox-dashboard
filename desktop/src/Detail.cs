using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace Matchbox;

/// On-demand detail for the tablet's expanded metric panels — Detail.swift. Apps are grouped by name
/// (all chrome.exe processes count as one Google Chrome).
sealed class DetailService
{
    public static readonly DetailService Shared = new();
    readonly object l = new();
    readonly Dictionary<int, string> names = new();     // pid → app name (descriptions are slow to read)
    Dictionary<int, (ulong r, ulong w)> prevIo = new();
    DateTime prevIoAt = DateTime.MinValue;

    record Proc(int Pid, string Name, double Cpu, double Mem);

    string AppName(Process p)
    {
        lock (l) if (names.TryGetValue(p.Id, out var n)) return n;
        string name = p.ProcessName;
        if (OperatingSystem.IsWindows())
        {
            try { var d = p.MainModule?.FileVersionInfo.FileDescription; if (!string.IsNullOrWhiteSpace(d)) name = d.Trim(); } catch { }
        }
        lock (l) names[p.Id] = name;
        return name;
    }

    /// Two samples half a second apart for CPU percentages.
    List<Proc> Processes(bool cpu)
    {
        var first = new Dictionary<int, TimeSpan>();
        if (cpu)
        {
            foreach (var p in Process.GetProcesses()) { try { first[p.Id] = p.TotalProcessorTime; } catch { } finally { p.Dispose(); } }
            Thread.Sleep(500);
        }
        var o = new List<Proc>();
        var live = new HashSet<int>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                live.Add(p.Id);
                if (p.Id == 0) continue;   // Windows "Idle"
                double c = 0;
                if (cpu && first.TryGetValue(p.Id, out var t0)) { try { c = (p.TotalProcessorTime - t0).TotalSeconds / 0.5 * 100; } catch { } }
                double mem = 0; try { mem = p.WorkingSet64; } catch { }
                o.Add(new Proc(p.Id, AppName(p), c, mem));
            }
            catch { }
            finally { p.Dispose(); }
        }
        lock (l) foreach (var k in names.Keys.Where(k => !live.Contains(k)).ToList()) names.Remove(k);
        return o;
    }

    static JsonArray Group(IEnumerable<(string name, double v)> items, int top) =>
        J.A(items.Where(x => x.v > 0).GroupBy(x => x.name).Select(g => (name: g.Key, v: g.Sum(x => x.v), n: g.Count()))
            .OrderByDescending(x => x.v).Take(top).Select(x => (object?)J.O(("name", x.name), ("value", x.v), ("count", x.n), ("icon", false))));

    public JsonObject Detail(string kind) => kind switch
    {
        "cpu" => Cpu(), "mem" => Mem(), "gpu" => Gpu(), "disk" => Disk(), "net" => Net(), "claude" => ClaudeUsage.Shared.Detail(),
        _ => J.O(("error", "unknown")),
    };

    static string? chip;
    public static string Chip => chip ??= ReadChip();
    static string ReadChip()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                if (k?.GetValue("ProcessorNameString") is string s) return s.Trim();
            }
            if (OperatingSystem.IsLinux())
            {
                var line = File.ReadLines("/proc/cpuinfo").FirstOrDefault(x => x.StartsWith("model name") || x.StartsWith("Model"));
                if (line != null) return line.Split(':', 2)[1].Trim();
            }
        }
        catch { }
        return $"{Environment.ProcessorCount}-core processor";
    }

    JsonObject Cpu()
    {
        var procs = Processes(true);
        // Like Activity Monitor on the Mac: 100% = one full core.
        var load = J.Num(J.At(MetricsCollector.Shared.Snapshot.latest, "cpu.load")) ?? 0;
        return J.O(("chip", Chip), ("load", J.A(new object?[] { load, load, load })), ("levels", new JsonArray()),
            ("processCount", procs.Count), ("apps", Group(procs.Select(p => (p.Name, p.Cpu)), 8)));
    }

    JsonObject Mem()
    {
        var procs = Processes(false);
        return J.O(("apps", Group(procs.Select(p => (p.Name, p.Mem)), 8)), ("processCount", procs.Count));
    }

    static string? gpuModel;
    static string GpuModel => gpuModel ??= ReadGpu();
    static string ReadGpu()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var cls = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
                foreach (var sub in cls?.GetSubKeyNames() ?? Array.Empty<string>())
                {
                    if (!sub.All(char.IsDigit)) continue;
                    using var k = cls!.OpenSubKey(sub);
                    if (k?.GetValue("DriverDesc") is string d && !d.Contains("Basic", StringComparison.OrdinalIgnoreCase)) return d;
                }
            }
            if (OperatingSystem.IsLinux() && Shell.Which("lspci") is string lspci)
            {
                var line = Shell.Run(lspci, Array.Empty<string>(), 5).Stdout.Split('\n').FirstOrDefault(x => x.Contains("VGA") || x.Contains("3D controller"));
                if (line != null) return line.Split(':', 3).Last().Trim();
            }
        }
        catch { }
        return "Graphics";
    }

    JsonObject Gpu()
    {
        var g = J.Obj(J.At(MetricsCollector.Shared.Snapshot.latest, "gpu")) ?? new JsonObject();
        double u = J.Num(g["usage"]) ?? 0;
        return J.O(("model", GpuModel), ("renderer", u), ("tiler", 0), ("device", u), ("memUsed", J.Num(g["memUsed"]) ?? 0), ("memAlloc", 0), ("chip", Chip));
    }

    static (ulong r, ulong w)? Io(Process p)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return Win.GetProcessIoCounters(p.Handle, out var c) ? (c.ReadTransferCount, c.WriteTransferCount) : null;
            if (OperatingSystem.IsLinux())
            {
                ulong r = 0, w = 0;
                foreach (var line in File.ReadLines($"/proc/{p.Id}/io"))
                {
                    if (line.StartsWith("read_bytes:")) r = ulong.Parse(line[11..].Trim());
                    else if (line.StartsWith("write_bytes:")) w = ulong.Parse(line[12..].Trim());
                }
                return (r, w);
            }
        }
        catch { }
        return null;
    }

    JsonObject Disk()
    {
        var vols = J.A(DiskScanner.Volumes().Select(v => (object?)J.O(("name", v.Name), ("total", (double)v.Total), ("free", (double)v.Free), ("internal", true), ("root", v.Root))));
        var now = DateTime.UtcNow;
        Dictionary<int, (ulong r, ulong w)> prev; double dt;
        lock (l) { prev = prevIo; dt = (now - prevIoAt).TotalSeconds; }
        var cur = new Dictionary<int, (ulong, ulong)>();
        var items = new List<(string, double)>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (Io(p) is not var (r, w)) continue;
                cur[p.Id] = (r, w);
                if (prev.TryGetValue(p.Id, out var o) && dt > 0.3 && dt < 30 && r >= o.r && w >= o.w)
                {
                    double bytes = (r - o.r) + (double)(w - o.w);
                    if (bytes > 0 && bytes < 1e12) items.Add((AppName(p), bytes / dt));
                }
            }
            catch { }
            finally { p.Dispose(); }
        }
        lock (l) { prevIo = cur; prevIoAt = now; }
        return J.O(("volumes", vols), ("apps", Group(items, 6)), ("ready", dt > 0.3 && dt < 30));
    }

    JsonObject Net()
    {
        var o = J.O(("apps", new JsonArray()));
        var n = MetricsCollector.PrimaryInterface();
        if (n == null) return o;
        try
        {
            var ip = n.GetIPProperties();
            o["iface"] = MetricsCollector.FriendlyIface(n);
            o["router"] = ip.GatewayAddresses.Select(g => g.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)?.ToString();
            o["ip"] = ip.UnicastAddresses.Select(a => a.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)?.ToString();
            var dns = ip.DnsAddresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork).Take(2).Select(a => a.ToString()).ToList();
            if (OperatingSystem.IsLinux() && (dns.Count == 0 || dns.All(d => d.StartsWith("127."))) && Shell.Which("resolvectl") is string rc)
            {
                // systemd-resolved hides the real servers behind 127.0.0.53.
                var line = Shell.Run(rc, new[] { "dns", n.Name }, 3).Stdout.Split(':', 2).ElementAtOrDefault(1);
                if (!string.IsNullOrWhiteSpace(line)) dns = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).ToList();
            }
            o["dns"] = dns.Count > 0 ? string.Join(", ", dns) : null;
        }
        catch { }
        return o;
    }

    /// Local IPv4 addresses for the manager's "connect over Wi-Fi" note.
    public static JsonArray LocalAddresses() => J.A(NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
        .SelectMany(n => { try { return n.GetIPProperties().UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Select(a => (n, a)); } catch { return Enumerable.Empty<(NetworkInterface, UnicastIPAddressInformation)>(); } })
        .Where(x => !x.Item2.Address.ToString().StartsWith("169.254."))
        .Select(x => (object?)J.O(("iface", x.Item1.Name), ("ip", x.Item2.Address.ToString()))));
}

using System.Text.Json.Nodes;

namespace Matchbox;

/// What's taking up space on a drive: a background walk kept as a pruned tree, served a few levels at a time to
/// the tablet's list + treemap — DiskScan.swift.
sealed class DiskScanner
{
    public static readonly DiskScanner Shared = new();

    sealed class Node
    {
        public readonly string Name; public readonly bool IsDir;
        public long Size; public int Files; public long OtherSize; public int OtherCount;
        public List<Node> Children = new();
        public Node(string n, bool d) { Name = n; IsDir = d; }
    }
    public record Volume(string Id, string Name, string Mount, long Total, long Free, bool Root);

    sealed class Scan
    {
        public bool Running = true; public long Scanned; public int Files; public DateTime? Finished; public Node? Tree; public long Used; public int Denied;
    }

    readonly object l = new();
    readonly Dictionary<string, Scan> scans = new();

    static readonly HashSet<string> PseudoFs = new(StringComparer.OrdinalIgnoreCase)
    {
        "proc", "sysfs", "tmpfs", "devtmpfs", "devpts", "cgroup", "cgroup2", "overlay", "squashfs", "securityfs", "pstore", "bpf", "tracefs",
        "debugfs", "configfs", "fusectl", "mqueue", "hugetlbfs", "autofs", "binfmt_misc", "efivarfs", "ramfs", "rpc_pipefs", "nsfs", "fuse.portal",
        "fuse.gvfsd-fuse", "selinuxfs", "ecryptfs", "iso9660", "udf",
    };

    public static List<Volume> Volumes()
    {
        var outp = new List<Volume>();
        var seen = new HashSet<(long, long)>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady || d.TotalSize <= 0) continue;
                if (OperatingSystem.IsWindows())
                {
                    if (d.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                }
                else
                {
                    if (PseudoFs.Contains(d.DriveFormat)) continue;
                    var m = d.RootDirectory.FullName;
                    if (m != "/" && !(m.StartsWith("/home") || m.StartsWith("/mnt/") || m.StartsWith("/media/") || m.StartsWith("/run/media/") || m.StartsWith("/data"))) continue;
                    if (!seen.Add((d.TotalSize, d.AvailableFreeSpace))) continue;   // bind mounts of the same disk
                }
                var root = OperatingSystem.IsWindows()
                    ? string.Equals(d.Name.TrimEnd('\\'), Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                    : d.RootDirectory.FullName == "/";
                var label = OperatingSystem.IsWindows()
                    ? (string.IsNullOrEmpty(d.VolumeLabel) ? (root ? "Local Disk" : "Disk") : d.VolumeLabel) + $" ({d.Name.TrimEnd('\\')})"
                    : root ? "Root" : Path.GetFileName(d.RootDirectory.FullName.TrimEnd('/'));
                outp.Add(new Volume(d.RootDirectory.FullName, label, d.RootDirectory.FullName, d.TotalSize, d.AvailableFreeSpace, root));
            }
            catch { }
        }
        return outp.OrderBy(v => v.Root ? 0 : 1).ThenBy(v => v.Name).ToList();
    }

    public static JsonArray Capacities() => J.A(Volumes().Select(v =>
    {
        double used = Math.Max(0, v.Total - v.Free), t = v.Total;
        return (object?)J.O(("name", v.Name), ("total", t), ("free", (double)v.Free), ("used", used), ("percent", t > 0 ? used / t * 100 : 0), ("root", v.Root));
    }));

    public JsonObject Status(string? id, string path, bool rescan)
    {
        var vols = Volumes();
        var vol = vols.FirstOrDefault(v => v.Id == id) ?? vols.FirstOrDefault();
        if (vol == null) return J.O(("error", "No volumes"));
        Scan s;
        lock (l)
        {
            scans.TryGetValue(vol.Id, out var cur);
            bool stale = cur == null || (!cur.Running && DateTime.UtcNow - (cur.Finished ?? DateTime.MinValue) > TimeSpan.FromHours(6));
            if (cur == null || (rescan && !cur.Running) || (stale && !cur.Running))
            {
                s = new Scan { Used = Math.Max(1, vol.Total - vol.Free), Tree = cur?.Tree, Finished = cur?.Finished };
                scans[vol.Id] = s;
                var sc = s;
                new Thread(() => Walk(sc, vol), 64 * 1024 * 1024) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "disk scan" }.Start();
            }
            else s = cur;
        }
        JsonObject o; Node? tree;
        lock (l)
        {
            o = J.O(("volumes", J.A(vols.Select(v => (object?)J.O(("id", v.Id), ("name", v.Name), ("total", (double)v.Total), ("used", (double)Math.Max(0, v.Total - v.Free)), ("root", v.Root))))),
                ("volume", vol.Id), ("running", s.Running), ("scanned", (double)s.Scanned), ("files", s.Files), ("used", (double)s.Used),
                ("fullDiskAccess", true), ("denied", s.Denied));
            if (s.Finished is DateTime f) o["at"] = new DateTimeOffset(f).ToUnixTimeMilliseconds();
            tree = s.Tree;
        }
        if (tree != null)
        {
            var node = tree; var trail = new List<string>();
            foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                var next = node.Children.FirstOrDefault(c => c.Name == part && c.IsDir);
                if (next == null) break;
                node = next; trail.Add(part);
            }
            o["path"] = J.A(trail);
            o["node"] = Export(node, 3, 0.0025, node.Size);
            if (trail.Count == 0) o["unseen"] = (double)Math.Max(0, s.Used - tree.Size);
        }
        return o;
    }

    static JsonObject Export(Node n, int depth, double minFrac, long top)
    {
        var o = J.O(("n", n.Name), ("s", (double)n.Size), ("d", n.IsDir));
        if (n.IsDir) o["f"] = n.Files;
        if (depth <= 0 || !n.IsDir) return o;
        long cut = (long)(top * minFrac);
        var kids = new JsonArray();
        long restSize = n.OtherSize; int restCount = n.OtherCount;
        for (int i = 0; i < n.Children.Count; i++)
        {
            var c = n.Children[i];
            if (c.Size >= cut && i < 80) kids.Add(Export(c, depth - 1, minFrac, top));
            else { restSize += c.Size; restCount++; }
        }
        if (restSize > 0) kids.Add(J.O(("n", $"{restCount} smaller item{(restCount == 1 ? "" : "s")}"), ("s", (double)restSize), ("d", false), ("o", true)));
        o["c"] = kids;
        return o;
    }

    static readonly string[] LinuxSkip = { "/proc", "/sys", "/dev", "/run", "/snap", "/tmp/.X11-unix", "/var/lib/docker/overlay2" };

    void Walk(Scan s, Volume vol)
    {
        long keepMin = Math.Max(1L << 20, s.Used / 40000);
        var root = new Node(vol.Name, true);
        var otherMounts = OperatingSystem.IsLinux()
            ? Volumes().Where(v => v.Mount != vol.Mount).Select(v => v.Mount.TrimEnd('/')).ToHashSet() : new HashSet<string>();
        var opts = new EnumerationOptions { IgnoreInaccessible = false, RecurseSubdirectories = false, AttributesToSkip = 0, ReturnSpecialDirectories = false };

        void Fold(Node parent, Node done)
        {
            done.Children.Sort((a, b) => b.Size.CompareTo(a.Size));
            parent.Size += done.Size; parent.Files += done.Files;
            if (done.Size >= keepMin) parent.Children.Add(done); else { parent.OtherSize += done.Size; parent.OtherCount++; }
        }

        void Dir(DirectoryInfo d, Node node)
        {
            IEnumerable<FileSystemInfo> entries;
            try { entries = d.EnumerateFileSystemInfos("*", opts).ToList(); }
            catch { lock (l) s.Denied++; return; }
            foreach (var e in entries)
            {
                try
                {
                    if ((e.Attributes & FileAttributes.ReparsePoint) != 0) continue;   // symlinks, junctions, OneDrive placeholders
                    if (e is DirectoryInfo sub)
                    {
                        var full = sub.FullName.TrimEnd('/', '\\');
                        if (OperatingSystem.IsLinux() && (LinuxSkip.Contains(full) || otherMounts.Contains(full))) continue;
                        var child = new Node(sub.Name, true);
                        Dir(sub, child);
                        Fold(node, child);
                    }
                    else if (e is FileInfo f)
                    {
                        long bytes = f.Length;
                        node.Size += bytes; node.Files++;
                        if (bytes >= keepMin) node.Children.Add(new Node(f.Name, false) { Size = bytes });
                        else { node.OtherSize += bytes; node.OtherCount++; }
                        lock (l) { s.Scanned += bytes; s.Files++; }
                    }
                }
                catch { }
            }
        }
        try { Dir(new DirectoryInfo(vol.Mount), root); } catch (Exception e) { Log.Write($"disk scan: {e.Message}"); }
        root.Children.Sort((a, b) => b.Size.CompareTo(a.Size));
        lock (l) { s.Tree = root; s.Running = false; s.Finished = DateTime.UtcNow; }
    }
}

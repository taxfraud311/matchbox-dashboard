using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SkiaSharp;

namespace Matchbox;

/// Tracks the desktop's light/dark setting.
sealed class Appearance
{
    public static readonly Appearance Shared = new();
    volatile bool dark;
    Every? timer;
    public bool IsDark => dark;
    public event Action? Changed;

    public void Start() { Update(); timer = new Every(5, Update); }

    void Update()
    {
        var d = Read();
        if (d != dark) { dark = d; Changed?.Invoke(); }
    }

    static bool Read()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
            }
            if (OperatingSystem.IsLinux())
            {
                if (Shell.Which("gsettings") is string g)
                {
                    var cs = Shell.Run(g, new[] { "get", "org.gnome.desktop.interface", "color-scheme" }, 3).Stdout;
                    if (cs.Contains("dark")) return true;
                    if (cs.Contains("light")) return false;
                    var gtk = Shell.Run(g, new[] { "get", "org.gnome.desktop.interface", "gtk-theme" }, 3).Stdout;
                    if (gtk.Contains("dark", StringComparison.OrdinalIgnoreCase)) return true;
                }
                var kde = Path.Combine(Paths.Home, ".config", "kdeglobals");
                if (File.Exists(kde))
                {
                    var m = Regex.Match(File.ReadAllText(kde), @"^ColorScheme=(.*)$", RegexOptions.Multiline);
                    if (m.Success) return m.Groups[1].Value.Contains("dark", StringComparison.OrdinalIgnoreCase);
                }
            }
        }
        catch { }
        return false;
    }
}

/// Finds the desktop wallpaper and samples colors from five regions for the tablet's day theme — Wallpaper.swift.
sealed class WallpaperSampler
{
    public static readonly WallpaperSampler Shared = new();
    readonly object l = new();
    string lastKey = "";
    JsonObject info = new();
    byte[]? thumb;
    Every? timer;

    public JsonObject Snapshot { get { lock (l) return (JsonObject)info.DeepClone(); } }
    public byte[]? ThumbnailPng { get { lock (l) return thumb; } }

    public void Start() => timer = new Every(15, Refresh, 0);
    public void RefreshNow() => Task.Run(() => { lastKey = ""; Refresh(); });

    static string? FromUri(string s)
    {
        s = s.Trim().Trim('\'', '"');
        if (s.StartsWith("file://")) { try { return new Uri(s).LocalPath; } catch { return Uri.UnescapeDataString(s[7..]); } }
        return s.Length > 0 ? s : null;
    }

    unsafe string? Locate(out string? solid)
    {
        solid = null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var buf = new char[1024];
                fixed (char* p = buf) Win.SystemParametersInfoW(Win.SPI_GETDESKWALLPAPER, (uint)buf.Length, p, 0);
                var path = new string(buf).TrimEnd('\0');
                if (path.Length > 0 && File.Exists(path)) return path;
                var tw = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Windows", "Themes", "TranscodedWallpaper");
                if (path.Length > 0 && File.Exists(tw)) return tw;
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Colors");
                if (k?.GetValue("Background") is string rgb) solid = rgb;
                return null;
            }
            if (OperatingSystem.IsLinux())
            {
                if (Shell.Which("gsettings") is string g)
                {
                    var key = Appearance.Shared.IsDark ? "picture-uri-dark" : "picture-uri";
                    foreach (var k in new[] { key, "picture-uri" })
                    {
                        var r = Shell.Run(g, new[] { "get", "org.gnome.desktop.background", k }, 3);
                        if (r.Status == 0 && FromUri(r.Stdout) is string p && File.Exists(p)) return p;
                    }
                }
                var kde = Path.Combine(Paths.Home, ".config", "plasma-org.kde.plasma.desktop-appletsrc");
                if (File.Exists(kde))
                {
                    foreach (Match m in Regex.Matches(File.ReadAllText(kde), @"^Image=(.*)$", RegexOptions.Multiline))
                    {
                        var p = FromUri(m.Groups[1].Value);
                        if (p == null) continue;
                        if (Directory.Exists(p))
                        {
                            // A wallpaper package: pick its largest image.
                            var img = Directory.EnumerateFiles(p, "*.*", SearchOption.AllDirectories)
                                .Where(f => Regex.IsMatch(f, @"\.(jpe?g|png|webp)$", RegexOptions.IgnoreCase)).OrderByDescending(f => new FileInfo(f).Length).FirstOrDefault();
                            if (img != null) return img;
                        }
                        else if (File.Exists(p)) return p;
                    }
                }
            }
        }
        catch (Exception e) { Log.Write($"wallpaper: {e.Message}"); }
        return null;
    }

    void Refresh()
    {
        var path = Locate(out var solid);
        if (path == null)
        {
            if (solid == null) return;
            var key0 = "solid|" + solid;
            if (key0 == lastKey) return;
            var c = solid.Split(' ').Select(x => byte.TryParse(x, out var b) ? b : (byte)128).ToArray();
            if (c.Length < 3) return;
            var hex = $"#{c[0]:x2}{c[1]:x2}{c[2]:x2}";
            using var bmp0 = new SKBitmap(64, 36); bmp0.Erase(new SKColor(c[0], c[1], c[2]));
            lock (l)
            {
                info = J.O(("key", Hash(key0)), ("source", "color"), ("name", "Solid color"), ("colors", J.O(("tl", hex), ("tr", hex), ("bl", hex), ("br", hex), ("c", hex), ("all", hex))));
                thumb = Encode(bmp0);
            }
            lastKey = key0;
            return;
        }
        var key = $"{path}|{File.GetLastWriteTimeUtc(path).Ticks}";
        if (key == lastKey) return;
        SKBitmap? bmp = null;
        try
        {
            using var codec = SKCodec.Create(path);
            if (codec == null) return;
            // Decode at a reduced size: wallpapers can be 6K+.
            var full = codec.Info;
            float scale = Math.Min(1f, 960f / Math.Max(full.Width, full.Height));
            var size = codec.GetScaledDimensions(scale);
            var decoded = SKBitmap.Decode(codec, new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
            bmp = decoded ?? SKBitmap.Decode(path);
            if (bmp == null) return;
            lastKey = key;
            var colors = SampleRegions(bmp);
            var t = Thumbnail(bmp, 320);
            lock (l)
            {
                info = J.O(("key", Hash(key)), ("source", "image"), ("name", Path.GetFileNameWithoutExtension(path)), ("colors", colors));
                thumb = t;
            }
        }
        catch (Exception e) { Log.Write($"wallpaper decode: {e.Message}"); }
        finally { bmp?.Dispose(); }
    }

    static string Hash(string s)
    {
        ulong h = 1469598103934665603;
        foreach (var ch in s) { h ^= ch; h *= 1099511628211; }
        return Convert.ToString((long)(h & 0x7fffffffffffffff), 16);
    }

    static byte[]? Encode(SKBitmap b)
    {
        using var img = SKImage.FromBitmap(b);
        using var d = img.Encode(SKEncodedImageFormat.Png, 90);
        return d?.ToArray();
    }

    static byte[]? Thumbnail(SKBitmap b, int maxWidth)
    {
        double s = Math.Min(1, (double)maxWidth / b.Width);
        using var r = b.Resize(new SKImageInfo(Math.Max(1, (int)(b.Width * s)), Math.Max(1, (int)(b.Height * s))), SKFilterQuality.Medium);
        return r == null ? null : Encode(r);
    }

    /// Same weighting as the Mac app: saturated, bright pixels count more than large dull areas.
    static JsonObject SampleRegions(SKBitmap src)
    {
        const int w = 48, h = 30;
        using var b = src.Resize(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul), SKFilterQuality.Medium) ?? src;
        string Region(int x0, int x1, int y0, int y1)
        {
            double r = 0, g = 0, bl = 0, ws = 0, pr = 0, pg = 0, pb = 0, n = 0;
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    var c = b.GetPixel(Math.Min(x, b.Width - 1), Math.Min(y, b.Height - 1));
                    double R = c.Red / 255.0, G = c.Green / 255.0, B = c.Blue / 255.0;
                    double mx = Math.Max(R, Math.Max(G, B)), mn = Math.Min(R, Math.Min(G, B));
                    double sat = mx > 0 ? (mx - mn) / mx : 0, wt = 0.04 + sat * sat * mx;
                    r += R * wt; g += G * wt; bl += B * wt; ws += wt; pr += R; pg += G; pb += B; n++;
                }
            if (ws <= 0) return "#888888";
            int C(double v, double p) => Math.Clamp((int)((0.8 * v / ws + 0.2 * p / n) * 255), 0, 255);
            return $"#{C(r, pr):x2}{C(g, pg):x2}{C(bl, pb):x2}";
        }
        return J.O(("tl", Region(0, w / 2, 0, h / 2)), ("tr", Region(w / 2, w, 0, h / 2)), ("bl", Region(0, w / 2, h / 2, h)),
            ("br", Region(w / 2, w, h / 2, h)), ("c", Region(w / 4, w * 3 / 4, h / 4, h * 3 / 4)), ("all", Region(0, w, 0, h)));
    }
}

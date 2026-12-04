using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Matchbox;

sealed record Req(string Method, string Path, Dictionary<string, string> Query, Dictionary<string, string> Headers, byte[] Body, bool IsLoopback)
{
    public JsonObject JsonBody => J.Parse(Body) as JsonObject ?? new JsonObject();
}

sealed class Resp
{
    public int Status = 200;
    public Dictionary<string, string> Headers = new();
    public byte[] Body = Array.Empty<byte>();

    public static Resp Json(JsonNode? o, int status = 200) => new()
    {
        Status = status, Body = Encoding.UTF8.GetBytes(J.Dump(o)),
        Headers = { ["Content-Type"] = "application/json; charset=utf-8", ["Cache-Control"] = "no-store" },
    };
    public static Resp Text(string s, int status = 200) => new() { Status = status, Body = Encoding.UTF8.GetBytes(s), Headers = { ["Content-Type"] = "text/plain; charset=utf-8" } };
    public static Resp Redirect(string to) => new() { Status = 302, Headers = { ["Location"] = to } };
    public static Resp Data(byte[] d, string type, string cache = "no-cache") => new() { Body = d, Headers = { ["Content-Type"] = type, ["Cache-Control"] = cache } };
}

/// The web pages and tablet APK compiled into the program (or a folder given by PLINTH_WEB while developing).
static class Bundle
{
    static readonly System.Reflection.Assembly Asm = typeof(Bundle).Assembly;

    public static byte[]? Get(string name)
    {
        if (Environment.GetEnvironmentVariable("PLINTH_WEB") is { Length: > 0 } dev && name.StartsWith("web/"))
        {
            var p = Path.GetFullPath(Path.Combine(dev, name[4..]));
            if (p.StartsWith(Path.GetFullPath(dev)) && File.Exists(p)) return File.ReadAllBytes(p);
        }
        using var s = Asm.GetManifestResourceStream("bundle/" + name);
        if (s == null) return null;
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }

    public static bool HasApk => Asm.GetManifestResourceInfo("bundle/MatchboxDashboard.apk") != null;

    static string? tabletVersion; static bool tvRead;
    public static string? TabletVersion
    {
        get
        {
            if (!tvRead) { tvRead = true; if (Get("tablet-version.txt") is byte[] b) tabletVersion = Encoding.UTF8.GetString(b).Trim(); }
            return string.IsNullOrEmpty(tabletVersion) ? null : tabletVersion;
        }
    }

    /// Writes the APK to a temp file for adb install.
    public static string? ExtractApk()
    {
        var d = Get("MatchboxDashboard.apk");
        if (d == null) return null;
        var p = Path.Combine(Path.GetTempPath(), "MatchboxDashboard.apk");
        File.WriteAllBytes(p, d);
        return p;
    }

    public static string Mime(string ext) => ext.ToLowerInvariant() switch
    {
        "html" => "text/html; charset=utf-8", "css" => "text/css; charset=utf-8", "js" => "application/javascript; charset=utf-8",
        "json" => "application/json", "svg" => "image/svg+xml", "png" => "image/png", "ttf" => "font/ttf", "otf" => "font/otf",
        "woff2" => "font/woff2", "apk" => "application/vnd.android.package-archive", "ico" => "image/x-icon", _ => "application/octet-stream",
    };

    /// The pages were written for the Mac; on Windows and Linux, say "PC" and drop Mac-only advice.
    public static string Localize(string s)
    {
        if (OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable("PLINTH_AS_PC") == null) return s;
        var tray = OperatingSystem.IsWindows() ? "system tray" : "panel";
        foreach (var (a, b) in new[]
        {
            ("Uses macOS networkQuality — each run uses some bandwidth", "Uses Cloudflare’s speed test (speed.cloudflare.com) — each run uses some bandwidth"),
            ("macOS only lets signed camera extensions appear as a camera, so the tablet reaches video apps", "The tablet reaches video apps"),
            ("Install adb on this Mac if needed: <code>brew install android-platform-tools</code>.",
                OperatingSystem.IsWindows() ? "Install adb on this PC if needed: <code>winget install Google.PlatformTools</code>, then restart Matchbox Dashboard."
                                            : "Install adb on this PC if needed, e.g. <code>sudo apt install adb</code> (Debian/Ubuntu) or <code>sudo dnf install android-tools</code> (Fedora)."),
            ("Install with <code>brew install android-platform-tools</code> for USB mode",
                OperatingSystem.IsWindows() ? "Install with <code>winget install Google.PlatformTools</code> for USB mode"
                                            : "Install adb (e.g. <code>sudo apt install adb</code>) for USB mode"),
            ("<b>⌘A</b> then <b>⌘C</b>, come back here and paste with <b>⌘V</b>", "<b>Ctrl+A</b> then <b>Ctrl+C</b>, come back here and paste with <b>Ctrl+V</b>"),
            ("Mac’s Light/Dark appearance", "PC’s light/dark mode"),
            ("from the menu bar on your Mac", $"from the {tray} icon on your PC"),
            ("menu bar", tray),
            ("\"Apple GPU\"", "\"GPU\""),
            ("macOS doesn’t let third-party apps see which apps are using the GPU.", "Per-app GPU use isn’t shown on this computer."),
            ("For a complete picture, add Matchbox Dashboard in System Settings › Privacy &amp; Security › Full Disk Access.",
                OperatingSystem.IsWindows() ? "Folders only administrators can read aren’t counted." : "Folders your user can’t read aren’t counted."),
            ("Use the Mac’s San Francisco font", "Use the San Francisco font (Mac only)"),
        }) s = s.Replace(a, b);
        s = Regex.Replace(s, @"\bMac’s\b", "PC’s");
        s = Regex.Replace(s, @"(?<![\w-])Mac(?![\w-])", "PC");
        return s;
    }
}

/// A small HTTP/1.1 server: one request per connection, Connection: close — HTTPServer.swift.
sealed class HttpServer
{
    readonly Func<Req, Task<Resp>> handler;
    /// Takes over the connection for a long-lived response (the camera stream). Returns false to pass.
    public Func<Req, NetworkStream, Task<bool>>? StreamHandler;
    TcpListener? listener;
    CancellationTokenSource? cts;
    public int Port { get; private set; }
    public bool LocalOnly { get; private set; }
    public string? LastError { get; private set; }
    public bool IsReady => listener != null && LastError == null;
    public event Action? StateChanged;

    public HttpServer(Func<Req, Task<Resp>> handler) { this.handler = handler; }

    public void Start(int port, bool localOnly)
    {
        Stop();
        Port = port; LocalOnly = localOnly;
        try
        {
            TcpListener l;
            if (localOnly) l = new TcpListener(IPAddress.Loopback, port);
            else
            {
                l = new TcpListener(IPAddress.IPv6Any, port);
                try { l.Server.DualMode = true; } catch { l = new TcpListener(IPAddress.Any, port); }
            }
            if (!OperatingSystem.IsWindows()) l.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            l.Start(256);
            listener = l; LastError = null;
            var c = cts = new CancellationTokenSource();
            _ = Task.Run(() => AcceptLoop(l, c.Token));
        }
        catch (Exception e)
        {
            LastError = e is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } ? $"port {port} is already in use" : e.Message;
            Log.Write($"server: {LastError}");
        }
        StateChanged?.Invoke();
    }

    public void Stop()
    {
        cts?.Cancel();
        try { listener?.Stop(); } catch { }
        listener = null;
    }

    async Task AcceptLoop(TcpListener l, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await l.AcceptTcpClientAsync(ct); }
            catch (OperationCanceledException) { return; }
            catch (Exception e)
            {
                if (ct.IsCancellationRequested) return;
                LastError = e.Message; StateChanged?.Invoke();
                Log.Write($"accept: {e.Message}");
                return;
            }
            _ = Task.Run(() => Handle(c));
        }
    }

    async Task Handle(TcpClient c)
    {
        bool streaming = false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            c.NoDelay = true;
            var s = c.GetStream();
            var buf = new MemoryStream();
            var chunk = new byte[65536];
            Req? req = null;
            while (req == null)
            {
                int n = await s.ReadAsync(chunk, timeout.Token);
                if (n <= 0) return;
                buf.Write(chunk, 0, n);
                if (buf.Length > 2_000_000) return;
                req = Parse(buf.GetBuffer().AsSpan(0, (int)buf.Length), c.Client.RemoteEndPoint as IPEndPoint);
            }
            if (StreamHandler != null)
            {
                streaming = true;
                if (await StreamHandler(req, s)) return;
                streaming = false;
            }
            Resp r;
            try { r = await handler(req); }
            catch (Exception e) { Log.Write($"route {req.Path}: {e}"); r = Resp.Text("Internal error", 500); }
            await Send(s, r, req.Method == "HEAD", timeout.Token);
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (Exception e) { if (!streaming) Log.Write($"connection: {e.Message}"); }
        finally { try { c.Close(); } catch { } }
    }

    static readonly Dictionary<int, string> Reasons = new()
    {
        [200] = "OK", [204] = "No Content", [302] = "Found", [304] = "Not Modified", [400] = "Bad Request", [403] = "Forbidden",
        [404] = "Not Found", [405] = "Method Not Allowed", [409] = "Conflict", [500] = "Internal Server Error", [503] = "Service Unavailable",
    };

    public static async Task Send(Stream s, Resp r, bool head = false, CancellationToken ct = default)
    {
        var h = new StringBuilder($"HTTP/1.1 {r.Status} {Reasons.GetValueOrDefault(r.Status, "OK")}\r\n");
        r.Headers["Content-Length"] = r.Body.Length.ToString();
        r.Headers["Connection"] = "close";
        r.Headers.TryAdd("Cache-Control", "no-cache");
        foreach (var (k, v) in r.Headers) h.Append(k).Append(": ").Append(v).Append("\r\n");
        h.Append("\r\n");
        await s.WriteAsync(Encoding.ASCII.GetBytes(h.ToString()), ct);
        if (!head && r.Body.Length > 0) await s.WriteAsync(r.Body, ct);
        await s.FlushAsync(ct);
    }

    static Req? Parse(ReadOnlySpan<byte> data, IPEndPoint? remote)
    {
        int end = data.IndexOf("\r\n\r\n"u8);
        if (end < 0) return null;
        var head = Encoding.UTF8.GetString(data[..end]).Split("\r\n");
        var first = head[0].Split(' ');
        if (first.Length < 2) return null;
        var headers = new Dictionary<string, string>();
        foreach (var line in head.Skip(1))
        {
            int i = line.IndexOf(':');
            if (i > 0) headers[line[..i].Trim().ToLowerInvariant()] = line[(i + 1)..].Trim();
        }
        int len = int.TryParse(headers.GetValueOrDefault("content-length"), out var x) ? x : 0;
        if (data.Length - (end + 4) < len) return null;
        var body = data.Slice(end + 4, len).ToArray();
        var target = first[1];
        int q = target.IndexOf('?');
        var rawPath = q >= 0 ? target[..q] : target;
        var query = new Dictionary<string, string>();
        if (q >= 0)
            foreach (var part in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int e = part.IndexOf('=');
                string Dec(string v) { try { return Uri.UnescapeDataString(v.Replace('+', ' ')); } catch { return v; } }
                if (e < 0) query[Dec(part)] = ""; else query[Dec(part[..e])] = Dec(part[(e + 1)..]);
            }
        string path;
        try { path = Uri.UnescapeDataString(rawPath); } catch { path = rawPath; }
        var addr = remote?.Address;
        if (addr != null && addr.IsIPv4MappedToIPv6) addr = addr.MapToIPv4();
        return new Req(first[0], path, query, headers, body, addr != null && IPAddress.IsLoopback(addr));
    }
}

/// Tablet as a webcam: relays the tablet's MJPEG stream (forwarded by adb to 127.0.0.1:<camera.port>) at
/// http://127.0.0.1:8787/camera.mjpg, loopback only — Camera.swift.
sealed class CameraProxy
{
    public static readonly CameraProxy Shared = new();
    public const string SocketName = "plinth_camera";
    public static int Port => Config.Shared.Int("camera.port", 8788);
    int streams;
    public bool Active => Volatile.Read(ref streams) > 0;

    JsonObject? TabletStatus()
    {
        try
        {
            using var c = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            return J.Parse(c.GetByteArrayAsync($"http://127.0.0.1:{Port}/status").GetAwaiter().GetResult()) as JsonObject;
        }
        catch { return null; }
    }

    public JsonObject Status
    {
        get
        {
            bool enabled = Config.Shared.Bool("camera.enabled", false), fwd = AdbBridge.Shared.CameraForwarded;
            int port = Config.Shared.Int("port", 8787);
            return J.O(("enabled", enabled), ("forwarded", fwd), ("tablet", enabled && fwd ? TabletStatus() : null), ("streams", Volatile.Read(ref streams)),
                ("url", $"http://127.0.0.1:{port}/camera.mjpg"), ("page", $"http://127.0.0.1:{port}/camera/"));
        }
    }

    public async Task<bool> Handle(Req req, NetworkStream client)
    {
        if (req.Method != "GET" || (req.Path != "/camera.mjpg" && req.Path != "/camera.jpg")) return false;
        if (!req.IsLoopback) { await HttpServer.Send(client, Resp.Text(Bundle.Localize("The tablet camera is only available to apps on this Mac."), 403)); return true; }
        if (!Config.Shared.Bool("camera.enabled", false)) { await HttpServer.Send(client, Resp.Text("The tablet camera is turned off. Turn it on in Matchbox Dashboard › Camera.", 503)); return true; }
        if (!AdbBridge.Shared.CameraForwarded) { await HttpServer.Send(client, Resp.Text("No tablet connected over USB. The camera works over the USB cable only.", 503)); return true; }
        var c = Config.Shared;
        string Pick(string k, string def) => req.Query.TryGetValue(k, out var v) && Regex.IsMatch(v, "^[A-Za-z0-9x]{1,12}$") ? v : def;
        var q = $"facing={Pick("facing", c.Str("camera.facing", "front"))}&size={Pick("size", c.Str("camera.size", "1280x720"))}"
              + $"&fps={Pick("fps", c.Int("camera.fps", 15).ToString())}&quality={Pick("quality", c.Int("camera.quality", 75).ToString())}";
        var path = req.Path == "/camera.jpg" ? "/snapshot.jpg" : "/camera.mjpg";
        const string unreachable = "Couldn’t reach the tablet’s camera. Make sure the display app (version 1.5 or later) is open on the tablet — "
            + "click Install App on Tablet in the manager if it needs updating.";
        Interlocked.Increment(ref streams);
        bool gotData = false;
        using var up = new TcpClient();
        using var stop = new CancellationTokenSource();
        try
        {
            await up.ConnectAsync(IPAddress.Loopback, Port).WaitAsync(TimeSpan.FromSeconds(5));
            var us = up.GetStream();
            await us.WriteAsync(Encoding.ASCII.GetBytes($"GET {path}?{q} HTTP/1.0\r\nHost: plinth\r\nConnection: close\r\n\r\n"));
            // The viewer going away ends the stream and lets the tablet's camera power down.
            _ = Task.Run(async () =>
            {
                var b = new byte[4096];
                try { while (await client.ReadAsync(b, stop.Token) > 0) { } } catch { }
                stop.Cancel();
            });
            var buf = new byte[512 * 1024];
            int n;
            while ((n = await us.ReadAsync(buf, stop.Token)) > 0)
            {
                gotData = true;
                await client.WriteAsync(buf.AsMemory(0, n), stop.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }
        finally
        {
            Interlocked.Decrement(ref streams);
            stop.Cancel();
        }
        if (!gotData) { try { await HttpServer.Send(client, Resp.Text(unreachable, 503)); } catch { } }
        return true;
    }
}

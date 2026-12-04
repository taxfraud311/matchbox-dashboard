using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.Themes.Fluent;

namespace Matchbox;

static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--version")) { Console.Out.WriteLine(Updater.Current); return 0; }
        if (args.Contains(ClaudeBridge.Flag)) return ClaudeBridge.RunStatusLine();

        using var single = new Mutex(true, "MatchboxDashboard-" + Environment.UserName, out bool first);
        // Right after an update the old copy may still be shutting down: give it a few seconds.
        if (!first) { try { first = single.WaitOne(TimeSpan.FromSeconds(5)); } catch (AbandonedMutexException) { first = true; } }
        if (!first)
        {
            // Already running: just bring up the manager.
            Shell.Open($"http://localhost:{Config.Shared.Int("port", 8787)}/manager/");
            return 0;
        }
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write($"crash: {e.ExceptionObject}");
        Log.Write($"Matchbox Dashboard {Updater.Current} starting on {Updater.Os} {Updater.Arch}");
        bool firstRun = !File.Exists(Config.Shared.FilePath);
        App.OpenManagerAtStart = firstRun || args.Contains("--open-manager");
        // No desktop session (a server, or started over SSH): run without the tray; the manager is in the browser.
        bool noDisplay = OperatingSystem.IsLinux() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))
                         && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        if (args.Contains("--headless") || noDisplay) { App.Services(); App.StartServer(); Thread.Sleep(Timeout.Infinite); return 0; }
        return AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace()
            .StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
    }
}

sealed class App : Application
{
    public static bool OpenManagerAtStart;
    static HttpServer server = null!;
    static int reloadToken = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    static string lastActionMessage = "";
    static int currentPort; static bool currentLocalOnly;
    static Every? watchdog;
    static string HostName => Environment.MachineName;
    static string Machine => OperatingSystem.IsMacOS() && Environment.GetEnvironmentVariable("PLINTH_AS_PC") == null ? "Mac" : "PC";

    TrayIcon? tray;
    NativeMenuItem serverInfo = new() { IsEnabled = false }, tabletInfo = new() { IsEnabled = false }, themeInfo = new() { IsEnabled = false };
    NativeMenuItem loginItem = new("Open at Login") { ToggleType = NativeMenuItemToggleType.CheckBox };
    NativeMenuItem updateItem = new("Check for Updates…"), versionItem = new() { IsEnabled = false };

    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        Services();
        StartServer();
        BuildTray();
        AdbBridge.Shared.Changed += () => Dispatcher.UIThread.Post(RefreshMenu);
        Updater.Shared.Changed += () => Dispatcher.UIThread.Post(RefreshMenu);
        Appearance.Shared.Changed += () => Dispatcher.UIThread.Post(RefreshMenu);
        server.StateChanged += () => Dispatcher.UIThread.Post(RefreshMenu);
        Config.Shared.Changed += () => Dispatcher.UIThread.Post(RefreshMenu);
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d)
            d.ShutdownRequested += (_, _) => Goodbye();
        if (OpenManagerAtStart) Task.Delay(800).ContinueWith(_ => OpenManager());
        base.OnFrameworkInitializationCompleted();
    }

    public static void Services()
    {
        Appearance.Shared.Start();
        Presence.Shared.Start();
        MetricsCollector.Shared.Start();
        FeedService.Shared.Start();
        WallpaperSampler.Shared.Start();
        MediaFeeds.Shared.Start();
        ExtraFeeds.Shared.Start();
        MoreFeeds.Shared.Start();
        AdbBridge.Shared.Start();
        ClaudeUsage.Shared.Start();
        Stocks.Shared.Start();
        Updater.Shared.Start();
        LoginItem.Refresh();
        Presence.Shared.IdleChanged += idle =>
        {
            // Screen-saver mode: over USB, switch the tablet off (and back on) directly.
            if (Config.Shared.Str("screen.mode", "always") == "screensaver") AdbBridge.Shared.SetScreen(!idle);
        };
        var lastMode = Config.Shared.Str("screen.mode", "always");
        Config.Shared.Changed += () =>
        {
            var mode = Config.Shared.Str("screen.mode", "always");
            if (mode == "always" && lastMode != "always") AdbBridge.Shared.SetScreen(true, force: true);
            lastMode = mode;
            int port = Config.Shared.Int("port", 8787); bool lo = !Config.Shared.Bool("allowNetwork", true);
            if (port != currentPort || lo != currentLocalOnly) StartServer();
        };
    }

    public static void StartServer()
    {
        server ??= new HttpServer(Route) { StreamHandler = CameraProxy.Shared.Handle };
        currentPort = Config.Shared.Int("port", 8787);
        currentLocalOnly = !Config.Shared.Bool("allowNetwork", true);
        server.Start(currentPort, currentLocalOnly);
        if (!currentLocalOnly && server.LastError == null) Bonjour.Publish($"Matchbox Dashboard on {HostName}", currentPort); else Bonjour.Unpublish();
        watchdog ??= new Every(30, () =>
        {
            if (server.IsReady) return;
            Log.Write($"HTTP listener not ready ({server.LastError ?? "no error"}); restarting");
            server.Start(currentPort, currentLocalOnly);
        });
    }

    /// Lets the tablet hear that the server is going away (logout, shutdown or Quit).
    static void Goodbye()
    {
        if (Presence.Shared.Current is Presence.State.awake or Presence.State.locked) Presence.Shared.Set(Presence.State.quitting);
        Thread.Sleep((int)(Presence.AnnounceDelay * 1000));
        Bonjour.Unpublish();
        Presence.Shared.Stop();
    }

    public static void Quit()
    {
        if (Current == null) { Goodbye(); Environment.Exit(0); }   // headless
        Dispatcher.UIThread.Post(() =>
        {
            if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d) d.Shutdown();
            else { Goodbye(); Environment.Exit(0); }
        });
    }

    // ---------- Tray ----------

    static WindowIcon LoadIcon(string name)
    {
        try { return new WindowIcon(AssetLoader.Open(new Uri($"avares://MatchboxDashboard/assets/{name}"))); }
        catch { return new WindowIcon(new WriteableBitmap(new PixelSize(16, 16), new Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, AlphaFormat.Premul)); }
    }

    void BuildTray()
    {
        var menu = new NativeMenu();
        foreach (var i in new[] { serverInfo, tabletInfo, themeInfo }) menu.Add(i);
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(Item("Open Manager…", OpenManager));
        menu.Add(Item("Preview Display in Browser", () => Shell.Open($"http://localhost:{currentPort}/display/")));
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(Item("Install App on Tablet (USB)", InstallApp));
        menu.Add(Item("Relaunch Tablet Display", AdbBridge.Shared.LaunchApp));
        menu.Add(Item("Run Network Speed Test", MetricsCollector.Shared.RunSpeedTest));
        menu.Add(Item("Refresh Weather, Scores & News", () => FeedService.Shared.RefreshAll()));
        menu.Add(new NativeMenuItemSeparator());
        loginItem.Click += (_, _) => { try { LoginItem.Set(!LoginItem.Enabled); } catch (Exception e) { Alert("Couldn’t change login item", e.Message); } RefreshMenu(); };
        menu.Add(loginItem);
        updateItem.Click += (_, _) => UpdateMenu();
        menu.Add(updateItem);
        menu.Add(versionItem);
        menu.Add(Item("Quit Matchbox Dashboard", Quit));
        tray = new TrayIcon { Icon = LoadIcon(OperatingSystem.IsWindows() ? "tray.ico" : "tray.png"), ToolTipText = "Matchbox Dashboard", Menu = menu, IsVisible = true };
        tray.Clicked += (_, _) => OpenManager();
        TrayIcon.SetIcons(this, new TrayIcons { tray });
        RefreshMenu();
        // Some details (tablet state, update progress) change without an event; keep the menu fresh.
        DispatcherTimer.Run(() => { RefreshMenu(); return true; }, TimeSpan.FromSeconds(5));
    }

    static NativeMenuItem Item(string title, Action a)
    {
        var i = new NativeMenuItem(title);
        i.Click += (_, _) => a();
        return i;
    }

    static string EffectiveTheme => Config.Shared.Str("theme", "auto") switch { "day" => "day", "night" => "night", _ => Appearance.Shared.IsDark ? "night" : "day" };

    void RefreshMenu()
    {
        serverInfo.Header = server.LastError is string e ? $"Server error on :{currentPort} — {e}" : $"Serving on port {currentPort}" + (currentLocalOnly ? " (USB only)" : " (USB + Wi-Fi)");
        tabletInfo.Header = AdbBridge.Shared.ConnectedSummary;
        themeInfo.Header = "Display mode: " + (EffectiveTheme == "night" ? "Night" : "Day");
        loginItem.IsChecked = LoginItem.Enabled;
        versionItem.Header = $"Version {Updater.Current}";
        var u = Updater.Shared.Status;
        if (Updater.Shared.Busy)
            updateItem.Header = J.Str(u["phase"]) == "downloading" ? $"Downloading Update… {(int)((J.Num(u["progress"]) ?? 0) * 100)}%" : "Installing Update…";
        else if (Updater.Shared.Available is Updater.Release rel) updateItem.Header = $"Install Update {rel.Version}…";
        else updateItem.Header = J.Bool(u["checking"]) == true ? "Checking for Updates…" : "Check for Updates…";
    }

    static void OpenManager() => Shell.Open($"http://localhost:{currentPort}/manager/");

    void InstallApp() => AdbBridge.Shared.InstallApp(msg => { lastActionMessage = msg; Dispatcher.UIThread.Post(() => Alert("Install on Tablet", msg)); });

    void UpdateMenu()
    {
        if (Updater.Shared.Busy) return;
        if (Updater.Shared.Available != null) { ConfirmUpdate(); return; }
        Updater.Shared.Check(ok => Dispatcher.UIThread.Post(() =>
        {
            if (Updater.Shared.Available != null) { ConfirmUpdate(); return; }
            Alert(ok ? "You’re up to date" : "Couldn’t check for updates",
                ok ? $"Matchbox Dashboard {Updater.Current} is the latest version." : J.Str(Updater.Shared.Status["error"]) ?? "Try again later.");
        }));
    }

    async void ConfirmUpdate()
    {
        if (Updater.Shared.Available is not Updater.Release rel) return;
        var notes = rel.Notes.Replace("**", "").Replace("## ", "");
        if (notes.Length > 700) notes = notes[..700] + "…";
        int b = await Dialog($"Matchbox Dashboard {rel.Version} is available",
            $"You have {Updater.Current}. The app will download the update, check it and relaunch.\n\n{notes}", "Install and Relaunch", "Later", "Release Notes");
        if (b == 0) { if (Updater.Shared.Install() is string err) Alert("Couldn’t install the update", err); }
        else if (b == 2) Shell.Open(rel.Page);
    }

    static void Alert(string title, string text) => _ = Dialog(title, text, "OK");

    /// A small message box (Avalonia has no native one). Returns the index of the button clicked, or -1.
    static Task<int> Dialog(string title, string text, params string[] buttons)
    {
        var tcs = new TaskCompletionSource<int>();
        var w = new Window
        {
            Title = "Matchbox Dashboard", Width = 460, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Topmost = true, ShowInTaskbar = true,
        };
        try { w.Icon = LoadIcon("tray.png"); } catch { }
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Margin = new Thickness(0, 16, 0, 0) };
        for (int i = 0; i < buttons.Length; i++)
        {
            int idx = i;
            var b = new Button { Content = buttons[i], MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
            if (i == 0) b.Classes.Add("accent");
            b.Click += (_, _) => { tcs.TrySetResult(idx); w.Close(); };
            row.Children.Add(b);
        }
        w.Content = new StackPanel
        {
            Margin = new Thickness(22),
            Children =
            {
                new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = text, Margin = new Thickness(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap, MaxHeight = 360 },
                row,
            },
        };
        w.Closed += (_, _) => tcs.TrySetResult(-1);
        w.Show(); w.Activate();
        return tcs.Task;
    }

    // ---------- Routes (main.swift) ----------

    static JsonObject FeedsPayload()
    {
        var f = FeedService.Shared.Snapshot;
        var errs = J.Obj(f["errors"])?.DeepClone() as JsonObject ?? new JsonObject();
        var media = MediaFeeds.Shared.Snapshot;
        f["youtube"] = media["youtube"]?.DeepClone(); f["anime"] = media["anime"]?.DeepClone();
        var extra = ExtraFeeds.Shared.Snapshot;
        foreach (var k in new[] { "bluesky", "steamUpcoming", "steamDeals", "steam" }) f[k] = extra[k]?.DeepClone();
        var more = MoreFeeds.Shared.Snapshot;
        foreach (var k in new[] { "steamRecent", "steamClosest", "steamNews", "fx", "kanji", "radar", "slickdeals" }) f[k] = more[k]?.DeepClone();
        foreach (var src in new[] { media, extra, more })
            if (J.Obj(src["errors"]) is JsonObject e) foreach (var (k, v) in e) errs[k] = v?.DeepClone();
        f["stocks"] = Stocks.Shared.Snapshot["stocks"]?.DeepClone();
        if (Stocks.Shared.LastError is string se) errs["stocks"] = se;
        f["errors"] = errs;
        return f;
    }

    static readonly HashSet<string> OpenableHosts = new() { "www.espn.com", "anilist.co", "bsky.app", "store.steampowered.com" };

    /// Links the tablet may ask this computer to open: ones in the current feeds, or on sites the display builds links for.
    static Uri? OpenableUrl(string s)
    {
        if (s.Length >= 4096 || !Uri.TryCreate(s, UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http")) return null;
        if (OpenableHosts.Contains(u.Host.ToLowerInvariant())) return u;
        bool found = false;
        void Walk(JsonNode? n)
        {
            if (found || n == null) return;
            if (n is JsonValue && J.Str(n) == s) found = true;
            else if (n is JsonObject o) foreach (var (_, v) in o) Walk(v);
            else if (n is JsonArray a) foreach (var v in a) Walk(v);
        }
        Walk(FeedsPayload());
        return found ? u : null;
    }

    static readonly string ManagerOnlyText = "The manager is only available on the Mac itself.";

    static async Task<Resp> Route(Req r)
    {
        // Slow or blocking work runs off the connection's thread.
        return await Task.Run(() => RouteSync(r));
    }

    static Resp RouteSync(Req r)
    {
        var path = r.Path;
        Resp ManagerOnly(Func<Resp> f) => r.IsLoopback ? f() : Resp.Text(Bundle.Localize(ManagerOnlyText), 403);

        switch (r.Method, path)
        {
            case (_, "/"): return Resp.Redirect("/display/");
            case (_, "/manager"): return Resp.Redirect("/manager/");
            case (_, "/display"): return Resp.Redirect("/display/");
            case (_, "/camera"): return Resp.Redirect("/camera/");

            case ("GET", "/api/metrics"):
            {
                if ((r.Headers.GetValueOrDefault("user-agent") ?? "").Contains("; wv)")) AdbBridge.Shared.TabletPolled();
                var (latest, history) = MetricsCollector.Shared.Snapshot;
                var theme = EffectiveTheme;
                var c = Config.Shared;
                var body = J.O(("m", latest), ("theme", theme), ("macDark", Appearance.Shared.IsDark), ("rev", c.Revision),
                    ("fv", $"{FeedService.Shared.Version}.{MediaFeeds.Shared.Version}.{ExtraFeeds.Shared.Version}.{MoreFeeds.Shared.Version}.{Stocks.Shared.Version}"),
                    ("reload", reloadToken), ("brightness", c.Double(theme == "night" ? "brightness.night" : "brightness.day", -1)),
                    ("host", HostName), ("tz", TimeZoneId()), ("presence", Presence.Shared.Current.ToString()), ("machine", Machine),
                    ("screen", J.O(("mode", c.Str("screen.mode", "always")), ("timeout", Math.Max(1, c.Int("screen.timeoutMinutes", 10)) * 60), ("saver", Presence.Shared.MacIdle))),
                    ("day", J.O(("mode", c.Str("dayColors.mode", "wallpaper")), ("custom", c.Str("dayColors.custom", "#3a82f7")), ("wallpaper", WallpaperSampler.Shared.Snapshot))));
                if (r.Query.ContainsKey("h")) body["h"] = history;
                if (ClaudeUsage.Shared.Summary is JsonObject cl) body["claude"] = cl;
                var ver = J.O(("mac", Updater.Current));
                if (Updater.Shared.Available is Updater.Release rel) ver["update"] = rel.Version;
                if (Bundle.TabletVersion is string tv) ver["tablet"] = tv;
                body["version"] = ver;
                return Resp.Json(body);
            }

            case ("GET", "/api/feeds"): return Resp.Json(FeedsPayload());

            case ("GET", "/img"):
            {
                var img = MediaFeeds.Shared.ImageAsync(r.Query.GetValueOrDefault("u") ?? "").GetAwaiter().GetResult();
                return img is var (data, type) ? Resp.Data(data, type, "max-age=86400") : Resp.Text("Not found", 404);
            }

            case ("GET", "/api/stocks/search"): return ManagerOnly(() => Resp.Json(Stocks.Shared.Search(r.Query.GetValueOrDefault("q") ?? "")));
            case ("GET", "/api/detail"): return Resp.Json(DetailService.Shared.Detail(r.Query.GetValueOrDefault("kind") ?? ""));
            case ("GET", "/api/appicon"): return Resp.Text("Not found", 404);

            case ("POST", "/api/tablet"):
            {
                var j = r.JsonBody;
                switch (J.Str(j["action"]) ?? "")
                {
                    case "speedtest": MetricsCollector.Shared.RunSpeedTest(); return Resp.Json(J.O(("ok", true)));
                    case "screen": AdbBridge.Shared.SetScreen(J.Bool(j["on"]) ?? true, fromTablet: true); return Resp.Json(J.O(("ok", true)));
                    case "open":
                        if (OpenableUrl(J.Str(j["url"]) ?? "") is not Uri u) return Resp.Json(J.O(("error", "That link can’t be opened")), 403);
                        Shell.Open(u.ToString());
                        return Resp.Json(J.O(("ok", true), ("presence", Presence.Shared.Current.ToString())));
                    case "cycle":
                        if (J.Int(j["seconds"]) is not int n || n < 4 || n > 600) return Resp.Json(J.O(("error", "bad value")), 400);
                        Config.Shared.Update(J.O(("cycleSeconds", n))); return Resp.Json(J.O(("ok", true)));
                    default: return Resp.Json(J.O(("error", "not allowed")), 403);
                }
            }

            case ("POST", "/api/claude/bridge"):
                return ManagerOnly(() =>
                {
                    var err = J.Str(r.JsonBody["action"]) == "connect" ? ClaudeBridge.Connect() : ClaudeBridge.Disconnect();
                    return err != null ? Resp.Json(J.O(("error", err)), 500) : Resp.Json(ClaudeBridge.Status);
                });

            case ("GET", "/api/update"): return ManagerOnly(() => Resp.Json(Updater.Shared.Status));
            case ("POST", "/api/update"):
                return ManagerOnly(() =>
                {
                    switch (J.Str(r.JsonBody["action"]) ?? "")
                    {
                        case "check": Updater.Shared.Check(); break;
                        case "install": if (Updater.Shared.Install() is string err) return Resp.Json(J.O(("error", err)), 409); break;
                        default: return Resp.Json(J.O(("error", "unknown action")), 400);
                    }
                    return Resp.Json(Updater.Shared.Status);
                });

            case ("GET", "/api/diskscan"):
                return Resp.Json(DiskScanner.Shared.Status(r.Query.GetValueOrDefault("vol"), r.Query.GetValueOrDefault("path") ?? "", r.Query.GetValueOrDefault("rescan") == "1"));

            case ("GET", "/api/qr"):
                return MoreFeeds.Shared.QrPng(r.Query.GetValueOrDefault("u") ?? "") is byte[] png ? Resp.Data(png, "image/png", "max-age=86400") : Resp.Text("Not found", 404);

            case ("GET", "/api/bluesky/resolve"): return ManagerOnly(() => Resp.Json(ExtraFeeds.Shared.ResolveBluesky(r.Query.GetValueOrDefault("q") ?? "")));
            case ("GET", "/api/steam/resolve"): return ManagerOnly(() => Resp.Json(ExtraFeeds.Shared.ResolveSteam(r.Query.GetValueOrDefault("q") ?? "")));
            case ("GET", "/api/youtube/resolve"): return ManagerOnly(() => Resp.Json(MediaFeeds.Shared.ResolveChannel(r.Query.GetValueOrDefault("q") ?? "")));

            case ("GET", "/api/config"):
            {
                var c = Config.Shared.Snapshot;
                if (string.IsNullOrEmpty(J.Str(c["deviceName"]))) c["deviceName"] = HostName;
                c["_rev"] = Config.Shared.Revision;
                // The Steam Web API key never leaves this computer; the manager only learns whether one is saved.
                if (c["steam"] is JsonObject st) { st["apiKeySet"] = !string.IsNullOrEmpty(J.Str(st["apiKey"])); st["apiKey"] = ""; }
                c["_platform"] = Updater.Os;
                return Resp.Json(c);
            }

            case ("POST", "/api/config"):
                return ManagerOnly(() =>
                {
                    if (J.Parse(r.Body) is not JsonObject patch) return Resp.Json(J.O(("error", "Invalid JSON")), 400);
                    patch.Remove("_rev"); patch.Remove("_platform");
                    Config.Shared.Update(patch);
                    return Resp.Json(J.O(("ok", true), ("rev", Config.Shared.Revision)));
                });

            case ("POST", "/api/config/reset"): return ManagerOnly(() => { Config.Shared.Reset(); return Resp.Json(J.O(("ok", true))); });
            case ("GET", "/api/camera/status"): return ManagerOnly(() => Resp.Json(CameraProxy.Shared.Status));

            case ("GET", "/api/status"):
                return ManagerOnly(() =>
                {
                    var e = J.Obj(FeedService.Shared.Snapshot["errors"]) ?? new JsonObject();
                    foreach (var src in new[] { MediaFeeds.Shared.Snapshot, ExtraFeeds.Shared.Snapshot, MoreFeeds.Shared.Snapshot })
                        if (J.Obj(src["errors"]) is JsonObject x) foreach (var (k, v) in x) e[k] = v?.DeepClone();
                    if (Stocks.Shared.LastError is string s) e["stocks"] = s;
                    return Resp.Json(J.O(("version", Updater.Current), ("port", currentPort), ("localOnly", currentLocalOnly), ("serverError", server.LastError),
                        ("addresses", DetailService.LocalAddresses()), ("adb", AdbBridge.Shared.Status), ("feedErrors", e), ("theme", EffectiveTheme),
                        ("macDark", Appearance.Shared.IsDark), ("lastAction", lastActionMessage), ("apkBundled", Bundle.HasApk),
                        ("configPath", Config.Shared.FilePath), ("claudeBridge", ClaudeBridge.Status), ("platform", Updater.Os)));
                });

            case ("POST", "/api/action"):
                return ManagerOnly(() =>
                {
                    var j = r.JsonBody;
                    switch (J.Str(j["action"]) ?? "")
                    {
                        case "speedtest": MetricsCollector.Shared.RunSpeedTest(); break;
                        case "refresh": FeedService.Shared.RefreshAll(); MediaFeeds.Shared.RefreshAll(); ExtraFeeds.Shared.RefreshAll(); MoreFeeds.Shared.RefreshAll(); Task.Run(Stocks.Shared.Refresh); break;
                        case "wallpaper": WallpaperSampler.Shared.RefreshNow(); break;
                        case "presence":
                            var st = Enum.TryParse<Presence.State>(J.Str(j["state"]) ?? "", out var ps) ? ps : Presence.State.sleeping;
                            Presence.Shared.Simulate(st, J.Num(j["seconds"]) ?? 30); break;
                        case "reload": Interlocked.Increment(ref reloadToken); break;
                        case "launch": AdbBridge.Shared.LaunchApp(); break;
                        case "install": lastActionMessage = "Installing…"; AdbBridge.Shared.InstallApp(m => lastActionMessage = m); break;
                        default: return Resp.Json(J.O(("error", "unknown action")), 400);
                    }
                    return Resp.Json(J.O(("ok", true)));
                });

            case ("GET", "/api/wallpaper.png"):
                return ManagerOnly(() => WallpaperSampler.Shared.ThumbnailPng is byte[] png ? Resp.Data(png, "image/png", "no-store") : Resp.Text("No wallpaper sampled yet", 404));

            case ("GET", "/download/MatchboxDashboard.apk"):
            case ("GET", "/download/Plinth.apk"):
            {
                var apk = Bundle.Get("MatchboxDashboard.apk");
                if (apk == null) return Resp.Text("Not bundled", 404);
                var resp = Resp.Data(apk, Bundle.Mime("apk"));
                resp.Headers["Content-Disposition"] = "attachment; filename=MatchboxDashboard.apk";
                return resp;
            }
        }

        if (r.Method is "GET" or "HEAD")
        {
            if (path.StartsWith("/fonts/")) return Resp.Text("Not found", 404);   // the Mac's system font isn't available here
            if (path.StartsWith("/manager/") && !r.IsLoopback) return Resp.Text(Bundle.Localize(ManagerOnlyText), 403);
            return Static(path);
        }
        return Resp.Text("Not found", 404);
    }

    static Resp Static(string path)
    {
        var rel = path.EndsWith('/') ? path + "index.html" : path;
        var parts = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(p => p == ".." || p == "." || p.Contains('\\'))) return Resp.Text("Not found", 404);
        var data = Bundle.Get("web/" + string.Join('/', parts));
        if (data == null) return Resp.Text("Not found", 404);
        var ext = Path.GetExtension(rel).TrimStart('.');
        if (ext is "html" or "js") data = System.Text.Encoding.UTF8.GetBytes(Bundle.Localize(System.Text.Encoding.UTF8.GetString(data)));
        return Resp.Data(data, Bundle.Mime(ext));
    }

    /// IANA zone name for the tablet (Windows reports its own names).
    static string TimeZoneId()
    {
        var tz = TimeZoneInfo.Local;
        if (tz.HasIanaId) return tz.Id;
        return TimeZoneInfo.TryConvertWindowsIdToIanaId(tz.Id, out var iana) ? iana : tz.Id;
    }
}

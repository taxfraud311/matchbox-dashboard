using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Matchbox;

/// Tells the tablet whether this computer is awake, locked, about to sleep or logged out — Presence.swift.
sealed class Presence
{
    public static readonly Presence Shared = new();
    public enum State { awake, locked, sleeping, loggedOut, quitting }

    readonly object l = new();
    State state = State.awake;
    bool locked;
    (State s, DateTime until)? overrideState;
    DateTime stateSince = DateTime.UtcNow;
    bool saver, displaysAsleep, sleeping, lastIdle;
    Every? timer;
    public event Action<bool>? IdleChanged;
    public const double AnnounceDelay = 1.6;

    public State Current
    {
        get
        {
            lock (l)
            {
                if (overrideState is var (s, until) && DateTime.UtcNow < until) return s;
                return state == State.awake && locked ? State.locked : state;
            }
        }
    }

    public void Set(State s)
    {
        lock (l) { if (state != s) stateSince = DateTime.UtcNow; state = s; }
        if (s == State.sleeping) SetIdle(sleeping: true); else if (s == State.awake) SetIdle(sleeping: false);
        if (s == State.awake) Task.Run(() => { FeedService.Shared.RefreshAll(); MediaFeeds.Shared.RefreshAll(); ExtraFeeds.Shared.RefreshAll(); MoreFeeds.Shared.RefreshAll(); });
    }

    public bool MacIdle { get { lock (l) return saver || displaysAsleep || sleeping; } }

    void SetIdle(bool? saver = null, bool? displays = null, bool? sleeping = null)
    {
        bool now, changed;
        lock (l)
        {
            if (saver is bool a) this.saver = a; if (displays is bool b) displaysAsleep = b; if (sleeping is bool c) this.sleeping = c;
            now = this.saver || displaysAsleep || this.sleeping; changed = now != lastIdle; lastIdle = now;
        }
        if (changed) IdleChanged?.Invoke(now);
    }

    void SetLocked(bool v) { lock (l) locked = v; }

    public void Simulate(State s, double seconds) { lock (l) overrideState = (s, DateTime.UtcNow.AddSeconds(seconds)); }

    public void Start()
    {
        if (OperatingSystem.IsWindows()) StartWindows();
        else if (OperatingSystem.IsLinux()) StartLinux();
        timer = new Every(3, Poll, 1);
    }

    void Poll()
    {
        if (OperatingSystem.IsWindows()) PollWindows();
        else if (OperatingSystem.IsLinux()) PollLinux();
        Unstick();
    }

    /// Still running well after announcing sleep or logout means it didn't happen (a cancelled logout, a missed resume).
    void Unstick()
    {
        State s; double age;
        lock (l) { s = state; age = (DateTime.UtcNow - stateSince).TotalSeconds; }
        if ((s == State.sleeping && age > 90) || (s == State.loggedOut && age > 120) || (s == State.quitting && age > 30))
        {
            Log.Write($"Presence: still running {(int)age} s after {s}; back to awake");
            Set(State.awake);
        }
    }

    // ---------- Windows ----------

    static Presence? me;
    static unsafe uint OnPower(IntPtr ctx, uint type, IntPtr setting)
    {
        try
        {
            const uint PBT_APMSUSPEND = 4, PBT_APMRESUMESUSPEND = 7, PBT_APMRESUMEAUTOMATIC = 0x12, PBT_POWERSETTINGCHANGE = 0x8013;
            if (type == PBT_APMSUSPEND)
            {
                me?.Set(State.sleeping);
                Thread.Sleep((int)(AnnounceDelay * 1000));   // Windows waits (briefly) for this callback, giving the tablet a poll
            }
            else if (type is PBT_APMRESUMESUSPEND or PBT_APMRESUMEAUTOMATIC) me?.Set(State.awake);
            else if (type == PBT_POWERSETTINGCHANGE && setting != IntPtr.Zero)
            {
                // POWERBROADCAST_SETTING { GUID; DWORD DataLength; BYTE Data[] }: 0 = display off, 1 = on, 2 = dimmed
                uint v = *(uint*)((byte*)setting + 20);
                me?.SetIdle(displays: v == 0);
            }
        }
        catch { }
        return 0;
    }

    unsafe void StartWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        me = this;
        try
        {
            delegate* unmanaged<IntPtr, uint, IntPtr, uint> cb = &OnPowerUnmanaged;
            var p = new Win.DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS { Callback = (IntPtr)cb };
            Win.PowerRegisterSuspendResumeNotification(Win.DEVICE_NOTIFY_CALLBACK, ref p, out _);
            var p2 = new Win.DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS { Callback = (IntPtr)cb };
            Win.PowerSettingRegisterNotification(ref Win.GUID_CONSOLE_DISPLAY_STATE, Win.DEVICE_NOTIFY_CALLBACK, ref p2, out _);
        }
        catch (Exception e) { Log.Write($"power notifications: {e.Message}"); }
#pragma warning disable CA1416
        try
        {
            Microsoft.Win32.SystemEvents.SessionEnding += (_, _) => Set(State.loggedOut);
            Microsoft.Win32.SystemEvents.SessionSwitch += (_, e) =>
            {
                switch (e.Reason)
                {
                    case Microsoft.Win32.SessionSwitchReason.SessionLock: SetLocked(true); break;
                    case Microsoft.Win32.SessionSwitchReason.SessionUnlock: SetLocked(false); break;
                    case Microsoft.Win32.SessionSwitchReason.ConsoleDisconnect: Set(State.loggedOut); break;
                    case Microsoft.Win32.SessionSwitchReason.ConsoleConnect: Set(State.awake); break;
                }
            };
        }
        catch (Exception e) { Log.Write($"session events: {e.Message}"); }
#pragma warning restore CA1416
        PollWindows();
    }

    [UnmanagedCallersOnly]
    static uint OnPowerUnmanaged(IntPtr ctx, uint type, IntPtr setting) => OnPower(ctx, type, setting);

    unsafe void PollWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        // The input desktop can't be opened while the lock screen (Winlogon desktop) is up.
        var h = Win.OpenInputDesktop(0, false, 0x0100);
        SetLocked(h == IntPtr.Zero);
        if (h != IntPtr.Zero) Win.CloseDesktop(h);
        int running = 0;
        if (Win.SystemParametersInfoW(Win.SPI_GETSCREENSAVERRUNNING, 0, &running, 0)) SetIdle(saver: running != 0);
    }

    // ---------- Linux (systemd-logind) ----------

    Process? inhibitor;
    string Session => Environment.GetEnvironmentVariable("XDG_SESSION_ID") is { Length: > 0 } s ? s : "auto";

    void TakeInhibitor()
    {
        try
        {
            if (inhibitor is { HasExited: false } || Shell.Which("systemd-inhibit") is not string si) return;
            // A delay lock: logind waits (up to its InhibitDelayMaxSec) for us to let go before sleeping.
            var psi = new ProcessStartInfo(si) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
            foreach (var a in new[] { "--what=sleep:shutdown", "--mode=delay", "--who=Matchbox Dashboard", "--why=Telling the tablet display", "sleep", "infinity" }) psi.ArgumentList.Add(a);
            inhibitor = Process.Start(psi);
        }
        catch (Exception e) { Log.Write($"inhibit: {e.Message}"); }
    }

    void ReleaseInhibitor() { try { inhibitor?.Kill(true); } catch { } inhibitor = null; }

    void StartLinux()
    {
        TakeInhibitor();
        if (Shell.Which("gdbus") is not string gdbus) { Log.Write("gdbus not found: sleep notices disabled"); return; }
        new Thread(() =>
        {
            while (true)
            {
                try
                {
                    var psi = new ProcessStartInfo(gdbus) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                    foreach (var a in new[] { "monitor", "--system", "--dest", "org.freedesktop.login1", "--object-path", "/org/freedesktop/login1" }) psi.ArgumentList.Add(a);
                    using var p = Process.Start(psi)!;
                    string? line;
                    while ((line = p.StandardOutput.ReadLine()) != null)
                    {
                        if (line.Contains("PrepareForSleep (true"))
                        {
                            Set(State.sleeping);
                            Thread.Sleep((int)(AnnounceDelay * 1000));
                            ReleaseInhibitor();
                        }
                        else if (line.Contains("PrepareForSleep (false")) { Set(State.awake); TakeInhibitor(); }
                        else if (line.Contains("PrepareForShutdown (true"))
                        {
                            Set(State.loggedOut);
                            Thread.Sleep((int)(AnnounceDelay * 1000));
                            ReleaseInhibitor();
                        }
                        else if (line.Contains("PrepareForShutdown (false")) { Set(State.awake); TakeInhibitor(); }
                    }
                }
                catch (Exception e) { Log.Write($"logind monitor: {e.Message}"); }
                Thread.Sleep(5000);
            }
        }) { IsBackground = true, Name = "logind" }.Start();
    }

    void PollLinux()
    {
        if (Shell.Which("loginctl") is string lc)
        {
            var r = Shell.Run(lc, new[] { "show-session", Session, "-p", "LockedHint", "-p", "Active" }, 3);
            if (r.Status == 0)
            {
                SetLocked(r.Stdout.Contains("LockedHint=yes"));
                // Another user switched to the screen (fast user switching).
                var active = !r.Stdout.Contains("Active=no");
                State s; lock (l) s = state;
                if (!active && s == State.awake) Set(State.loggedOut);
                else if (active && s == State.loggedOut) Set(State.awake);
            }
        }
        if (Shell.Which("gdbus") is string g)
        {
            bool? on = null;
            foreach (var (dest, path, iface) in new[] { ("org.gnome.ScreenSaver", "/org/gnome/ScreenSaver", "org.gnome.ScreenSaver"),
                                                       ("org.freedesktop.ScreenSaver", "/org/freedesktop/ScreenSaver", "org.freedesktop.ScreenSaver") })
            {
                var r = Shell.Run(g, new[] { "call", "--session", "--dest", dest, "--object-path", path, "--method", iface + ".GetActive" }, 2);
                if (r.Status == 0) { on = r.Stdout.Contains("true"); break; }
            }
            if (on is bool b) SetIdle(saver: b);
        }
    }

    public void Stop() => ReleaseInhibitor();
}

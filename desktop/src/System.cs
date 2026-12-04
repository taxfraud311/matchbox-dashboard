using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Matchbox;

/// Advertises the server as _plinth._tcp so tablets on Wi-Fi find it (Windows DNS-SD API, or Avahi on Linux).
static unsafe class Bonjour
{
    static Process? avahi;
    static IntPtr winInstance;
    static IntPtr winRequest;

    public static void Publish(string name, int port)
    {
        Unpublish();
        try
        {
            if (OperatingSystem.IsLinux())
            {
                if (Shell.Which("avahi-publish-service") is not string ap) { Log.Write("avahi-publish-service not found: Wi-Fi discovery off"); return; }
                var psi = new ProcessStartInfo(ap) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var a in new[] { name, "_plinth._tcp", port.ToString() }) psi.ArgumentList.Add(a);
                avahi = Process.Start(psi);
            }
            else if (OperatingSystem.IsWindows()) PublishWindows(name, port);
        }
        catch (Exception e) { Log.Write($"bonjour: {e.Message}"); }
    }

    public static void Unpublish()
    {
        try { avahi?.Kill(); } catch { }
        avahi = null;
        if (OperatingSystem.IsWindows() && winRequest != IntPtr.Zero)
        {
            try { DnsServiceDeRegister(winRequest, IntPtr.Zero); } catch { }
            Marshal.FreeHGlobal(winRequest); winRequest = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DNS_SERVICE_REGISTER_REQUEST
    {
        public uint Version, InterfaceIndex;
        public IntPtr pServiceInstance, pRegisterCompletionCallback, pQueryContext, hCredentials;
        public int unicastEnabled;
    }

    [DllImport("dnsapi.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr DnsServiceConstructInstance(string serviceName, string hostName, IntPtr ip4, IntPtr ip6, ushort port, ushort priority, ushort weight, uint propCount, IntPtr keys, IntPtr values);
    [DllImport("dnsapi.dll")] static extern uint DnsServiceRegister(IntPtr request, IntPtr cancel);
    [DllImport("dnsapi.dll")] static extern uint DnsServiceDeRegister(IntPtr request, IntPtr cancel);

    [UnmanagedCallersOnly]
    static void Done(uint status, IntPtr ctx, IntPtr instance) { if (status != 0) Log.Write($"DNS-SD register status {status}"); }

    static void PublishWindows(string name, int port)
    {
        var host = Environment.MachineName + ".local";
        winInstance = DnsServiceConstructInstance($"{name}._plinth._tcp.local", host, IntPtr.Zero, IntPtr.Zero, (ushort)port, 0, 0, 0, IntPtr.Zero, IntPtr.Zero);
        if (winInstance == IntPtr.Zero) { Log.Write("DNS-SD: couldn't build the service record"); return; }
        delegate* unmanaged<uint, IntPtr, IntPtr, void> cb = &Done;
        var req = new DNS_SERVICE_REGISTER_REQUEST { Version = 1, pServiceInstance = winInstance, pRegisterCompletionCallback = (IntPtr)cb };
        winRequest = Marshal.AllocHGlobal(Marshal.SizeOf<DNS_SERVICE_REGISTER_REQUEST>());
        Marshal.StructureToPtr(req, winRequest, false);
        uint r = DnsServiceRegister(winRequest, IntPtr.Zero);
        if (r != 9506) Log.Write($"DNS-SD register returned {r}");   // DNS_REQUEST_PENDING
    }
}

/// "Open at Login": the Run key on Windows, an XDG autostart entry on Linux.
static class LoginItem
{
    const string Name = "Matchbox Dashboard";
    static string Desktop => Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : Path.Combine(Paths.Home, ".config"), "autostart", "matchbox-dashboard.desktop");

    public static bool Enabled
    {
        get
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
                    return k?.GetValue(Name) is string;
                }
                if (OperatingSystem.IsLinux()) return File.Exists(Desktop);
            }
            catch { }
            return false;
        }
    }

    public static void Set(bool on)
    {
        if (OperatingSystem.IsWindows())
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if (on) k.SetValue(Name, $"\"{Paths.Exe}\""); else k.DeleteValue(Name, false);
        }
        else if (OperatingSystem.IsLinux())
        {
            if (on)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Desktop)!);
                File.WriteAllText(Desktop, $"[Desktop Entry]\nType=Application\nName={Name}\nComment=Serves the info display to your tablet\nExec=\"{Paths.Exe}\"\nIcon=matchbox-dashboard\nTerminal=false\nX-GNOME-Autostart-enabled=true\n");
            }
            else File.Delete(Desktop);
        }
    }

    /// Keeps an existing entry pointing at this copy of the program (it may have been moved).
    public static void Refresh() { try { if (Enabled) Set(true); } catch { } }
}

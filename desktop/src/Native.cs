using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Matchbox;

/// Windows API calls used for metrics, presence and the wallpaper.
[SupportedOSPlatform("windows")]
static unsafe class Win
{
    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);

    [StructLayout(LayoutKind.Sequential)]
    public struct PERFORMANCE_INFORMATION
    {
        public uint cb;
        public nuint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache, KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }
    [DllImport("kernel32.dll", EntryPoint = "K32GetPerformanceInfo")] public static extern bool GetPerformanceInfo(ref PERFORMANCE_INFORMATION p, uint cb);

    [StructLayout(LayoutKind.Sequential)]
    public struct SPPI { public long IdleTime, KernelTime, UserTime, DpcTime, InterruptTime; public uint InterruptCount; }
    [DllImport("ntdll.dll")] public static extern int NtQuerySystemInformation(int cls, void* buf, int len, out int ret);

    [StructLayout(LayoutKind.Sequential)]
    public struct IO_COUNTERS { public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount; }
    [DllImport("kernel32.dll")] public static extern bool GetProcessIoCounters(IntPtr h, out IO_COUNTERS c);

    [StructLayout(LayoutKind.Sequential)] public struct LASTINPUTINFO { public uint cbSize, dwTime; }
    [DllImport("user32.dll")] public static extern bool GetLastInputInfo(ref LASTINPUTINFO i);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool SystemParametersInfoW(uint action, uint param, void* pv, uint winIni);
    public const uint SPI_GETSCREENSAVERRUNNING = 0x0072, SPI_GETDESKWALLPAPER = 0x0073;

    [DllImport("user32.dll")] public static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] public static extern bool CloseDesktop(IntPtr h);

    // PDH (performance counters) for GPU and disk throughput.
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] public static extern uint PdhOpenQueryW(string? src, IntPtr user, out IntPtr q);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] public static extern uint PdhAddEnglishCounterW(IntPtr q, string path, IntPtr user, out IntPtr c);
    [DllImport("pdh.dll")] public static extern uint PdhCollectQueryData(IntPtr q);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] public static extern uint PdhGetFormattedCounterArrayW(IntPtr c, uint fmt, ref uint size, out uint count, void* buf);
    [StructLayout(LayoutKind.Sequential)]
    public struct PDH_RAW_COUNTER { public uint CStatus, TsLow, TsHigh; public long FirstValue, SecondValue; public uint MultiCount; }
    [DllImport("pdh.dll")] public static extern uint PdhGetRawCounterValue(IntPtr c, out uint type, out PDH_RAW_COUNTER v);

    /// A cumulative counter (e.g. bytes read) and its time stamp in 100 ns units.
    public static (long value, long time)? Raw(IntPtr counter)
    {
        if (counter == IntPtr.Zero || PdhGetRawCounterValue(counter, out _, out var r) != 0 || r.CStatus > 1) return null;
        return (r.FirstValue, ((long)r.TsHigh << 32) | r.TsLow);
    }

    const uint PDH_FMT_DOUBLE = 0x200, PDH_FMT_NOCAP100 = 0x8000, PDH_MORE_DATA = 0x800007D2;

    /// Sums of formatted counter values over all instances (optionally only instance names containing `filter`).
    public static double Sum(IntPtr counter, string? filter = null)
    {
        uint size = 0;
        uint r = PdhGetFormattedCounterArrayW(counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, out var n, null);
        if (r != PDH_MORE_DATA || size == 0) return 0;
        var buf = new byte[size];
        double sum = 0;
        fixed (byte* p = buf)
        {
            if (PdhGetFormattedCounterArrayW(counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, out n, p) != 0) return 0;
            for (int i = 0; i < n; i++)
            {
                byte* item = p + i * (IntPtr.Size + 16);
                var name = Marshal.PtrToStringUni(*(IntPtr*)item) ?? "";
                uint status = *(uint*)(item + IntPtr.Size);
                double v = *(double*)(item + IntPtr.Size + 8);
                if (status > 1 || (filter != null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))) continue;
                if (double.IsFinite(v)) sum += v;
            }
        }
        return sum;
    }

    // Sleep / resume and display on / off without a window (DEVICE_NOTIFY_CALLBACK).
    [StructLayout(LayoutKind.Sequential)] public struct DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS { public IntPtr Callback; public IntPtr Context; }
    [DllImport("powrprof.dll")] public static extern uint PowerRegisterSuspendResumeNotification(uint flags, ref DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS r, out IntPtr h);
    [DllImport("powrprof.dll")] public static extern uint PowerSettingRegisterNotification(ref Guid setting, uint flags, ref DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS r, out IntPtr h);
    public const uint DEVICE_NOTIFY_CALLBACK = 2;
    public static Guid GUID_CONSOLE_DISPLAY_STATE = new("6FE69556-704A-47A0-8F24-C28D936FDA47");
}

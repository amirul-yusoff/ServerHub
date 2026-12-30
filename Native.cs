using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ServerHub;

internal sealed record ServiceRow(string Name, string DisplayName, bool Running, string State, string StartMode, bool AutoStart, bool TriggerStart, int Pid);

internal sealed record SessionRow(int Id, string User, string State, string From, string Computer, DateTime? SignedIn, DateTime? LastInput);

/// <summary>Direct Windows API calls, so no NuGet packages are needed.</summary>
internal static class Native
{
    // ------------------------------------------------------------ memory + CPU
    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtended;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    public static (ulong Total, ulong Free) Memory()
    {
        var m = new MEMORYSTATUSEX { Length = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref m)) throw new Win32Exception();
        return (m.TotalPhys, m.AvailPhys);
    }

    /// <summary>Committed memory: RAM + page file promised to programs, and its limit.</summary>
    public static (ulong Limit, ulong Used) Committed()
    {
        var m = new MEMORYSTATUSEX { Length = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref m)) throw new Win32Exception();
        return (m.TotalPageFile, m.TotalPageFile - m.AvailPageFile);
    }

    /// <summary>Average CPU use over one second.</summary>
    public static int CpuPercent()
    {
        if (!GetSystemTimes(out long i1, out long k1, out long u1)) return 0;
        Thread.Sleep(1000);
        if (!GetSystemTimes(out long i2, out long k2, out long u2)) return 0;
        long total = (k2 - k1) + (u2 - u1);          // kernel time includes idle time
        return total <= 0 ? 0 : (int)Math.Clamp(100 * (total - (i2 - i1)) / total, 0, 100);
    }

    // ------------------------------------------------------------ services
    [StructLayout(LayoutKind.Sequential)]
    private struct ENUM_SERVICE
    {
        public IntPtr Name, DisplayName;
        public uint Type, State, Accepted, ExitCode, SpecificExit, CheckPoint, WaitHint, Pid, Flags;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr h);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool EnumServicesStatusExW(IntPtr scm, int level, uint type, uint state, IntPtr buffer,
        uint size, out uint needed, out uint count, ref uint resume, string? group);

    public static List<ServiceRow> Services()
    {
        IntPtr scm = OpenSCManagerW(null, null, 0x0004);      // SC_MANAGER_ENUMERATE_SERVICE
        if (scm == IntPtr.Zero) throw new Win32Exception();
        IntPtr buf = IntPtr.Zero;
        try
        {
            uint size = 0, needed, count, resume = 0;
            while (!EnumServicesStatusExW(scm, 0, 0x30, 3, buf, size, out needed, out count, ref resume, null))
            {
                int err = Marshal.GetLastWin32Error();
                if (err != 234) throw new Win32Exception(err); // ERROR_MORE_DATA -> grow and read again
                size += needed + 4096;
                resume = 0;
                buf = buf == IntPtr.Zero ? Marshal.AllocHGlobal((int)size) : Marshal.ReAllocHGlobal(buf, (IntPtr)size);
            }

            var list = new List<ServiceRow>((int)count);
            int step = Marshal.SizeOf<ENUM_SERVICE>();
            for (int i = 0; i < count; i++)
            {
                var s = Marshal.PtrToStructure<ENUM_SERVICE>(buf + i * step);
                string name = Marshal.PtrToStringUni(s.Name) ?? "";
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name);
                int start = key?.GetValue("Start") as int? ?? -1;
                bool delayed = (key?.GetValue("DelayedAutostart") as int?) == 1;
                bool trigger = key?.GetSubKeyNames().Contains("TriggerInfo", StringComparer.OrdinalIgnoreCase) == true;
                string mode = start switch { 2 => delayed ? "Automatic (delayed)" : "Automatic", 3 => "Manual", 4 => "Disabled", _ => "-" };
                string state = s.State switch
                {
                    1 => "Stopped", 2 => "Starting", 3 => "Stopping", 4 => "Running", 5 => "Resuming", 6 => "Pausing", 7 => "Paused", _ => "Unknown"
                };
                list.Add(new ServiceRow(name, Marshal.PtrToStringUni(s.DisplayName) ?? name, s.State == 4, state, mode, start == 2, trigger, (int)s.Pid));
            }
            return list.OrderBy(x => x.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        finally
        {
            if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
            CloseServiceHandle(scm);
        }
    }

    // ------------------------------------------------------------ signed-in users
    [StructLayout(LayoutKind.Sequential)]
    private struct WTS_SESSION { public int Id; public IntPtr Station; public int State; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WTSINFO
    {
        public int State, SessionId, IncomingBytes, OutgoingBytes, IncomingFrames, OutgoingFrames, IncomingCompressed, OutgoingCompressed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Station;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 17)] public string Domain;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 21)] public string User;
        public long Connect, Disconnect, LastInput, Logon, Current;
    }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSEnumerateSessionsW(IntPtr server, int reserved, int version, out IntPtr info, out int count);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int id, int infoClass, out IntPtr buf, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr p);

    private static T Query<T>(int id, int infoClass, Func<IntPtr, int, T> read, T fallback)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, id, infoClass, out IntPtr p, out int bytes)) return fallback;
        try { return read(p, bytes); } finally { WTSFreeMemory(p); }
    }

    private static string QueryText(int id, int infoClass) => Query(id, infoClass, (p, _) => Marshal.PtrToStringUni(p) ?? "", "");

    // WTS_CLIENT_ADDRESS: family (4 bytes), then the address. IPv4 starts at byte 2 of it.
    private static string ReadAddress(IntPtr p, int bytes)
    {
        if (bytes < 24) return "";
        int family = Marshal.ReadInt32(p);
        var a = new byte[20];
        Marshal.Copy(p + 4, a, 0, 20);
        return family switch
        {
            2 => $"{a[2]}.{a[3]}.{a[4]}.{a[5]}",
            23 => new System.Net.IPAddress(a.AsSpan(0, 16)).ToString(),
            _ => ""
        };
    }

    public static List<SessionRow> Sessions()
    {
        if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out IntPtr p, out int count)) throw new Win32Exception();
        try
        {
            var list = new List<SessionRow>();
            int step = Marshal.SizeOf<WTS_SESSION>();
            for (int i = 0; i < count; i++)
            {
                var s = Marshal.PtrToStructure<WTS_SESSION>(p + i * step);
                string user = QueryText(s.Id, 5);
                if (user == "") continue;
                string domain = QueryText(s.Id, 7);
                var info = Query<WTSINFO?>(s.Id, 24, (q, n) => n >= Marshal.SizeOf<WTSINFO>() ? Marshal.PtrToStructure<WTSINFO>(q) : null, null);
                string ip = Query(s.Id, 14, ReadAddress, "");
                string state = s.State switch { 0 => "Active", 1 => "Connected", 4 => "Disconnected", 5 => "Idle", _ => "Other" };
                list.Add(new SessionRow(s.Id, domain == "" ? user : domain + "\\" + user, state,
                    ip != "" ? ip : s.State == 4 ? "-" : "Console", QueryText(s.Id, 10), Time(info?.Logon), Time(info?.LastInput)));
            }
            return list;
        }
        finally { WTSFreeMemory(p); }
    }

    private static DateTime? Time(long? t)
    {
        try { return t is > 0 ? DateTime.FromFileTime(t.Value) : null; }
        catch (ArgumentOutOfRangeException) { return null; }
    }
}

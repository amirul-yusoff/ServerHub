using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Win32;

namespace ServerHub;

internal enum Level { Ok, Warn, Bad }

internal sealed record Finding(Level Level, string Title, string Detail);
internal sealed record DriveRow(string Name, string Label, long Total, long Free)
{
    public int UsedPercent => Total <= 0 ? 0 : (int)Math.Round(100.0 * (Total - Free) / Total);
    public double FreePercent => Total <= 0 ? 0 : 100.0 * Free / Total;
}
internal sealed record ProcessRow(string Name, int Pid, long Memory, DateTime? Started);
internal sealed record KasperskyProduct(string Name, string Version);

internal sealed class KasperskyInfo
{
    public List<KasperskyProduct> Products = new();
    public List<ServiceRow> Services = new();
    public string? DisplayVersion, Protection, AgentVersion, AdminServer;
    public bool? Running;
    public DateTime? Databases, LastFullScan, LastConnected;

    /// <summary>The protection application, not the Network Agent.</summary>
    public KasperskyProduct? Main => Products.FirstOrDefault(p => !p.Name.Contains("Agent", StringComparison.OrdinalIgnoreCase));

    /// <summary>Version shown in the Kaspersky window. Windows lists an internal number instead (11.27.6.536 = 14.2.0.536).</summary>
    public string? Version => DisplayVersion ?? Main?.Version;
}

internal sealed class ScanResult
{
    public DateTime Time = DateTime.Now, Boot;
    public string Server = Environment.MachineName, Domain = "", Ip = "", Os = "", Cpu = "";
    public int Cores = Environment.ProcessorCount, CpuPercent;
    public ulong MemoryTotal, MemoryFree, CommitLimit, CommitUsed;
    public int MemoryPercent => MemoryTotal == 0 ? 0 : (int)Math.Round(100.0 * (MemoryTotal - MemoryFree) / MemoryTotal);
    public List<DriveRow> Drives = new();
    public List<ProcessRow> Processes = new();
    public List<ServiceRow> Services = new();
    public HashSet<int> Ports = new();
    public KasperskyInfo Kaspersky = new();
    public List<Finding> Findings = new();
}

internal static class ServerScanner
{
    // Services that normally stop by themselves, so "stopped" is not a problem
    private static readonly string[] IgnoreStopped = { "edgeupdate", "gupdate", "GoogleUpdater", "sppsvc", "MapsBroker", "clr_optimization", "RemoteRegistry", "ShellHWDetection", "TrustedInstaller" };

    public static ScanResult Run()
    {
        var r = new ScanResult();
        var failed = new List<string>();
        void Part(string name, Action work)
        {
            try { work(); } catch (Exception ex) { failed.Add($"{name}: {ex.Message}"); }
        }

        Part("System", () => ReadSystem(r));
        Part("Memory", () => (r.MemoryTotal, r.MemoryFree) = Native.Memory());
        Part("Page file", () => (r.CommitLimit, r.CommitUsed) = Native.Committed());
        Part("CPU", () => r.CpuPercent = Native.CpuPercent());
        Part("Drives", () => r.Drives = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
            .Select(d => new DriveRow(d.Name.TrimEnd('\\'), d.VolumeLabel, d.TotalSize, d.TotalFreeSpace)).ToList());
        Part("Processes", () => r.Processes = ReadProcesses());
        Part("Services", () => r.Services = Native.Services());
        Part("Ports", () => r.Ports = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(e => e.Port).ToHashSet());
        Part("Kaspersky", () => r.Kaspersky = ReadKaspersky(r.Services));

        Evaluate(r);
        foreach (string f in failed) r.Findings.Add(new Finding(Level.Warn, "Could not check everything", f));
        r.Findings = r.Findings.OrderByDescending(f => f.Level).ToList();
        return r;
    }

    private static void ReadSystem(ScanResult r)
    {
        r.Boot = DateTime.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);
        r.Domain = IPGlobalProperties.GetIPGlobalProperties().DomainName;
        using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
            r.Os = $"{k?.GetValue("ProductName")} {k?.GetValue("DisplayVersion") ?? k?.GetValue("ReleaseId")} (build {k?.GetValue("CurrentBuild")}.{k?.GetValue("UBR")})";
        using (var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
            r.Cpu = (k?.GetValue("ProcessorNameString") as string ?? "").Trim();
        r.Ip = string.Join(", ", NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !a.Address.ToString().StartsWith("169.254."))
            .Select(a => a.Address.ToString()).Distinct());
    }

    private static List<ProcessRow> ReadProcesses()
    {
        var list = new List<ProcessRow>();
        foreach (var p in Process.GetProcesses())
            using (p)
            {
                try
                {
                    DateTime? started = null;
                    try { started = p.StartTime; } catch { /* protected process */ }
                    list.Add(new ProcessRow(p.ProcessName, p.Id, p.WorkingSet64, started));
                }
                catch { /* process ended while reading */ }
            }
        return list.OrderByDescending(p => p.Memory).Take(15).ToList();
    }

    private static KasperskyInfo ReadKaspersky(List<ServiceRow> services)
    {
        var shown = new List<string>();
        var k = new KasperskyInfo { Services = services.Where(s => s.DisplayName.Contains("Kaspersky", StringComparison.OrdinalIgnoreCase)).ToList() };

        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var root = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            foreach (string sub in root?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                using var app = root!.OpenSubKey(sub);
                if (app?.GetValue("DisplayName") is string name && name.Contains("Kaspersky", StringComparison.OrdinalIgnoreCase))
                {
                    var p = new KasperskyProduct(name, app.GetValue("DisplayVersion") as string ?? "-");
                    if (!k.Products.Contains(p)) k.Products.Add(p);
                }
            }

            using (var prot = hklm.OpenSubKey(@"SOFTWARE\KasperskyLab\protected"))
                foreach (string sub in prot?.GetSubKeyNames() ?? Array.Empty<string>())
                {
                    try
                    {
                        using var env = prot!.OpenSubKey(sub + @"\environment");
                        if (env?.GetValue("ProductDisplayVersion") is string v && System.Version.TryParse(v, out _)) shown.Add(v);
                    }
                    catch (System.Security.SecurityException) { /* key is protected by Kaspersky */ }
                }

            // Written by Kaspersky Network Agent (support.kaspersky.com/ksc14/3644)
            using var av = hklm.OpenSubKey(@"SOFTWARE\KasperskyLab\Components\34\1103\1.0.0.0\Statistics\AVState");
            if (av == null || k.Protection != null) continue;
            k.Protection = (av.GetValue("Protection_RtpState") as int?) switch
            {
                1 => "Disabled", 2 => "Paused", 3 => "Starting", 4 => "Enabled", 5 => "Enabled (maximum protection)",
                6 => "Enabled (maximum speed)", 7 => "Enabled (recommended settings)", 8 => "Enabled (custom settings)", 9 => "Failed", _ => "Unknown"
            };
            k.Running = av.GetValue("Protection_AvRunning") is int run ? run == 1 : null;
            k.AgentVersion = (av.GetValue("Protection_NagentFullVersion") ?? av.GetValue("Protection_NagentVersion")) as string;
            k.AdminServer = av.GetValue("Protection_AdmServer") as string;
            k.Databases = UtcTime(av.GetValue("Protection_BasesDate"));
            k.LastFullScan = UtcTime(av.GetValue("Protection_LastFscan"));
            k.LastConnected = UtcTime(av.GetValue("Protection_LastConnected"));
        }

        // Older versions can leave keys behind: the build (last number) must match the installed product
        string build = k.Main?.Version.Split('.')[^1] ?? "";
        k.DisplayVersion = shown.Where(v => v.Split('.')[^1] == build).MaxBy(System.Version.Parse);
        return k;
    }

    internal static DateTime? UtcTime(object? value) =>
        DateTime.TryParseExact(value as string, "dd-MM-yyyy HH-mm-ss", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var t) ? t : null;       // result is local time

    internal static bool IsDatabase(ServiceRow s) =>
        s.Name.Contains("mysql", StringComparison.OrdinalIgnoreCase) || s.Name.Contains("mariadb", StringComparison.OrdinalIgnoreCase);

    internal static bool IsProblem(ServiceRow s) =>
        s.AutoStart && !s.Running && !s.TriggerStart && !IgnoreStopped.Any(i => s.Name.StartsWith(i, StringComparison.OrdinalIgnoreCase));

    internal static void Evaluate(ScanResult r)
    {
        var f = r.Findings;

        foreach (var d in r.Drives.Where(d => d.FreePercent < ApiConfig.DiskWarnFreePercent))
            f.Add(new Finding(d.FreePercent < ApiConfig.DiskBadFreePercent ? Level.Bad : Level.Warn,
                $"Drive {d.Name} is almost full", $"{Ui.Size(d.Free)} free of {Ui.Size(d.Total)} ({d.FreePercent:0.#}% free)"));

        if (r.MemoryPercent >= ApiConfig.MemoryWarnUsedPercent)
            f.Add(new Finding(Level.Warn, "Memory is almost full",
                $"{r.MemoryPercent}% used. Largest: {string.Join(", ", r.Processes.Take(3).Select(p => $"{p.Name} {Ui.Size(p.Memory)}"))}"));

        foreach (var s in r.Services.Where(s => IsDatabase(s) && !s.Running && s.StartMode != "Disabled"))
            f.Add(new Finding(Level.Bad, "Database service is not running", $"{s.Name} is {s.State.ToLower()}. JTKMS and other systems using it will be down."));

        var db = r.Services.Where(s => IsDatabase(s) && s.Running).ToList();
        if (db.Count > 0 && !r.Ports.Overlaps(new[] { 3306, 3307, 3308 }))
            f.Add(new Finding(Level.Warn, "Database is running but not listening", $"{string.Join(", ", db.Select(s => s.Name))}: nothing is open on port 3306, 3307 or 3308. It may still be starting."));

        foreach (var s in r.Services.Where(s => IsProblem(s) && !IsDatabase(s)))
            f.Add(new Finding(Level.Warn, "Automatic service is stopped", $"{s.DisplayName} ({s.Name})"));

        var k = r.Kaspersky;
        if (k.Main == null)
            f.Add(new Finding(Level.Bad, "Kaspersky protection not found", k.Products.Count > 0 ? "Only the Network Agent is installed." : "No Kaspersky application is installed on this server."));
        else
        {
            if (k.Running == false || k.Protection is "Disabled" or "Paused" or "Failed")
                f.Add(new Finding(Level.Bad, "Kaspersky protection is off", $"Real-time protection: {k.Protection}"));
            if (k.Databases is { } db2 && (DateTime.Now - db2).TotalDays > ApiConfig.KasperskyDatabaseMaxDays)
                f.Add(new Finding(Level.Warn, "Kaspersky databases are old", $"Last released {Ui.Date(db2)}"));
        }

        if (PendingRestart())
            f.Add(new Finding(Level.Warn, "Restart needed", "Windows updates are waiting for a restart."));
    }

    private static bool PendingRestart()
    {
        foreach (string path in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending", @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired" })
            using (var k = Registry.LocalMachine.OpenSubKey(path))
                if (k != null) return true;
        return false;
    }
}

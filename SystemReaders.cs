using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Xml.Linq;

namespace ServerHub;

internal sealed record AppRow(string Name, string Description, int Pid, int Count, double Cpu, long Memory, string User, string Services, DateTime? Started);
internal sealed record AppSnapshot(List<AppRow> Processes, ulong MemoryTotal, ulong MemoryFree, double Cpu);
internal sealed record TaskRow(string Name, string Folder, string State, DateTime? LastRun, string Result, Level? Mark, DateTime? NextRun, string RunAs, string Action, bool Failed, bool Overdue, string Schedule, string LastResult, string Problem);

/// <summary>Running programs with CPU, memory and user.</summary>
internal static class AppReader
{
    [StructLayout(LayoutKind.Sequential)]
    private struct WTS_PROCESS { public int Session, Pid; public IntPtr Name, Sid; }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSEnumerateProcessesW(IntPtr server, int reserved, int version, out IntPtr info, out int count);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr p);

    private static readonly Dictionary<string, string> UserNames = new(), Descriptions = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    public static AppSnapshot Read()
    {
        lock (Gate)
        {
            var before = CpuTimes();
            var clock = Stopwatch.StartNew();
            Thread.Sleep(1000);

            var users = Users();
            var services = new Dictionary<int, string>();
            try { services = Native.Services().Where(s => s.Pid != 0).GroupBy(s => s.Pid).ToDictionary(g => g.Key, g => string.Join(", ", g.Select(s => s.Name))); }
            catch { /* shown without service names */ }

            var list = new List<AppRow>();
            foreach (var p in Process.GetProcesses())
                using (p)
                {
                    if (p.Id == 0) continue;                   // System Idle Process
                    try
                    {
                        double cpu = 0;
                        if (before.TryGetValue(p.Id, out var t) && CpuTime(p) is { } now && now >= t)
                            cpu = 100 * (now - t).TotalMilliseconds / clock.Elapsed.TotalMilliseconds / Environment.ProcessorCount;
                        DateTime? started = null;
                        try { started = p.StartTime; } catch { /* protected process */ }
                        list.Add(new AppRow(p.ProcessName, Describe(p), p.Id, 1, Math.Min(cpu, 100), p.WorkingSet64,
                            users.GetValueOrDefault(p.Id, "-"), services.GetValueOrDefault(p.Id, ""), started));
                    }
                    catch (InvalidOperationException) { /* closed while reading */ }
                }
            var (total, free) = Native.Memory();
            return new AppSnapshot(list, total, free, Math.Min(100, list.Sum(a => a.Cpu)));
        }
    }

    /// <summary>One row per program, for example all svchost processes together.</summary>
    public static List<AppRow> Group(IEnumerable<AppRow> rows) => rows.GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Select(g => new AppRow(
        g.Key, g.Select(r => r.Description).FirstOrDefault(d => d != "") ?? "", 0, g.Count(), g.Sum(r => r.Cpu), g.Sum(r => r.Memory),
        string.Join(", ", g.Select(r => r.User).Distinct()), string.Join(", ", g.Select(r => r.Services).Where(s => s != "")), g.Min(r => r.Started))).ToList();

    private static TimeSpan? CpuTime(Process p) { try { return p.TotalProcessorTime; } catch { return null; } }

    private static Dictionary<int, TimeSpan> CpuTimes()
    {
        var d = new Dictionary<int, TimeSpan>();
        foreach (var p in Process.GetProcesses()) using (p) if (CpuTime(p) is { } t) d[p.Id] = t;
        return d;
    }

    private static string Describe(Process p)
    {
        string? path;
        try { path = p.MainModule?.FileName; } catch { return ""; }
        if (path == null) return "";
        if (!Descriptions.TryGetValue(path, out var text))
        {
            try { text = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim() ?? ""; } catch { text = ""; }
            Descriptions[path] = text;
        }
        return text;
    }

    private static Dictionary<int, string> Users()
    {
        var d = new Dictionary<int, string>();
        if (!WTSEnumerateProcessesW(IntPtr.Zero, 0, 1, out IntPtr p, out int count)) return d;
        try
        {
            int step = Marshal.SizeOf<WTS_PROCESS>();
            for (int i = 0; i < count; i++)
            {
                var w = Marshal.PtrToStructure<WTS_PROCESS>(p + i * step);
                if (w.Sid == IntPtr.Zero) continue;
                var sid = new SecurityIdentifier(w.Sid);
                if (!UserNames.TryGetValue(sid.Value, out var name))
                {
                    try { name = sid.Translate(typeof(NTAccount)).Value; } catch { name = sid.Value; }
                    UserNames[sid.Value] = name;
                }
                d[w.Pid] = name;
            }
        }
        finally { WTSFreeMemory(p); }
        return d;
    }
}

/// <summary>Reads Windows Task Scheduler. Changes are in TaskManager.</summary>
internal static class TaskReader
{
    public static dynamic Connect()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("Task Scheduler is not available.");
        dynamic service = Activator.CreateInstance(type)!;
        service.Connect();
        return service;
    }

    public static List<TaskRow> Read(bool includeWindows, List<string> problems, CancellationToken stop)
    {
        dynamic service = Connect();
        var rows = new List<TaskRow>();
        ReadFolder(service.GetFolder("\\"), includeWindows, rows, problems, stop);
        return rows.OrderByDescending(r => r.Failed || r.Overdue).ThenBy(r => r.Folder).ThenBy(r => r.Name).ToList();
    }

    private static void ReadFolder(dynamic folder, bool includeWindows, List<TaskRow> rows, List<string> problems, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        string path = folder.Path;
        // Windows' own tasks are many and slow to read, so they are skipped unless asked for
        if (!includeWindows && path.StartsWith(@"\Microsoft", StringComparison.OrdinalIgnoreCase)) return;

        dynamic tasks = folder.GetTasks(1);                       // 1 = include hidden tasks
        int count = tasks.Count;
        for (int i = 1; i <= count; i++)
        {
            stop.ThrowIfCancellationRequested();
            string name = "?";
            try
            {
                dynamic t = tasks.Item(i);
                name = t.Name;
                int state = (int)t.State, result = (int)t.LastTaskResult;
                DateTime? last = Date(() => t.LastRunTime), next = Date(() => t.NextRunTime);
                var (text, mark) = last == null ? ("Never run", (Level?)null) : Explain(result);
                string user = "", action = "";
                try { user = (string?)t.Definition.Principal.UserId ?? (string?)t.Definition.Principal.GroupId ?? ""; } catch { /* not readable */ }
                try
                {
                    dynamic a = t.Definition.Actions.Item(1);
                    action = (int)a.Type == 0 ? $"{(string?)a.Path} {(string?)a.Arguments}".Trim() : "(not a program)";
                }
                catch { /* no action */ }

                bool overdue = false;
                string schedule = "", problem = "", lastResult = text;
                try
                {
                    var xml = XElement.Parse((string)t.Xml);
                    schedule = Plan.Read(TaskXml.Child(xml, "Triggers")).ToString();
                    // An old "Success" must not hide a task that stopped running. Windows' own tasks wait for idle time, so they are not checked.
                    if (state is 2 or 3 && next != null && !TaskManager.IsWindows(path) && TaskXml.IsOverdue(xml, last, DateTime.Now))
                        (overdue, text, mark) = (true, last == null ? "Overdue: never ran" : $"Overdue: last ran {last:dd/MM/yyyy}", Level.Bad);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { /* shown without schedule */ }
                if (Accounts.IsSid(user)) problem = "Account not found. It was probably deleted, so the task cannot sign in.";
                bool failed = state != 1 && last != null && Explain(result).Item2 == Level.Bad;
                rows.Add(new TaskRow(name, path, state switch { 1 => "Disabled", 2 => "Queued", 3 => "Ready", 4 => "Running", _ => "Unknown" },
                    last, text, mark, state == 1 ? null : next, user, action, failed, overdue, schedule, lastResult, problem));
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { problems.Add($"{name}: {ex.Message}"); }
        }

        dynamic folders = folder.GetFolders(0);
        int n = folders.Count;
        for (int i = 1; i <= n; i++) ReadFolder(folders.Item(i), includeWindows, rows, problems, stop);
    }

    // Task Scheduler uses 30/11/1999 (or an empty date) for "never"
    internal static DateTime? Date(Func<object?> read)
    {
        try { return read() is DateTime d && d.Year > 2000 ? d : null; } catch { return null; }
    }

    internal static (string, Level?) Explain(int code) => unchecked((uint)code) switch
    {
        0 => ("Success", Level.Ok),
        0x41300 => ("Ready", null),
        0x41301 => ("Running now", Level.Ok),
        0x41302 => ("Disabled", null),
        0x41303 => ("Never run", null),
        0x41304 or 0x41305 => ("No more runs scheduled", null),
        0x41306 => ("Stopped by a user", Level.Warn),
        0x41325 => ("Queued", null),
        0x80070002 or 2 => ("Failed: file not found", Level.Bad),
        0x80070005 or 5 => ("Failed: access denied", Level.Bad),
        0x8007010B => ("Failed: \"Start in\" folder is wrong", Level.Bad),
        0x8007052E => ("Failed: wrong user name or password", Level.Bad),
        0x80070569 => ("Failed: user may not log on as a batch job", Level.Bad),
        0x800710E0 => ("Did not start: conditions not met or already running", Level.Bad),
        0xC000013A => ("Stopped (window closed or Ctrl+C)", Level.Warn),
        1 => ("Failed: code 1 (check the script)", Level.Bad),
        var c => ($"Failed: code 0x{c:X}", Level.Bad)
    };
}

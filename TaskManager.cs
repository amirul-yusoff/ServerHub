using System.Globalization;
using System.Security.Principal;
using System.Xml;
using System.Xml.Linq;

namespace ServerHub;

internal enum PlanKind { Daily, Weekly, Monthly, Repeat, Once, Startup, None, Custom }
internal enum RunAsKind { System, LocalService, NetworkService, User, ManagedAccount, SignedIn, NoPassword, Group }

/// <summary>When a task runs. Custom = more than the form can show, so it is kept exactly as it is.</summary>
/// <param name="Days">Weekly: bit 0 = Sunday ... bit 6 = Saturday.</param>
/// <param name="Day">Monthly: 1-28, or 0 for the last day.</param>
internal sealed record Plan(PlanKind Kind, DateTime Start = default, int Days = 0, int Day = 0, TimeSpan Every = default)
{
    private static readonly string[] Weekdays = CultureInfo.InvariantCulture.DateTimeFormat.DayNames;
    private static readonly string[] Months = CultureInfo.InvariantCulture.DateTimeFormat.MonthNames.Take(12).ToArray();

    public bool SameAs(Plan o) => Kind == o.Kind && Kind switch
    {
        PlanKind.Once => Start == o.Start,
        PlanKind.Startup or PlanKind.None or PlanKind.Custom => true,
        PlanKind.Weekly => Start.TimeOfDay == o.Start.TimeOfDay && Days == o.Days,
        PlanKind.Monthly => Start.TimeOfDay == o.Start.TimeOfDay && Day == o.Day,
        PlanKind.Repeat => Start.TimeOfDay == o.Start.TimeOfDay && Every == o.Every,
        _ => Start.TimeOfDay == o.Start.TimeOfDay
    };

    public override string ToString() => Kind switch
    {
        PlanKind.Daily => $"Daily at {Start:HH:mm:ss}",
        PlanKind.Weekly => $"Weekly at {Start:HH:mm:ss} on {string.Join(", ", Weekdays.Where((_, i) => (Days & (1 << i)) != 0).Select(d => d[..3]))}",
        PlanKind.Monthly => $"Monthly at {Start:HH:mm:ss} on {(Day == 0 ? "the last day" : "day " + Day)}",
        PlanKind.Repeat => "Every " + EveryText(Every),
        PlanKind.Once => $"Once at {Start:dd/MM/yyyy HH:mm:ss}",
        PlanKind.Startup => "When the server starts",
        PlanKind.None => "No schedule",
        _ => "Custom"
    };

    public static string EveryText(TimeSpan t) => t.TotalHours >= 1 && t.Minutes == 0 ? $"{t.TotalHours:0} hour{(t.TotalHours > 1 ? "s" : "")}" : $"{t.TotalMinutes:0} minutes";

    // ------------------------------------------------------------ XML -> plan
    public static Plan Read(XElement? triggers)
    {
        var all = triggers?.Elements().ToList() ?? new();
        if (all.Count == 0) return new(PlanKind.None);
        var custom = new Plan(PlanKind.Custom);
        if (all.Count > 1) return custom;
        var t = all[0];
        if (TaskXml.Value(t, "Enabled") is { } on && on is not ("true" or "1")) return custom;

        bool Only(params string[] names) => t.Elements().All(e => e.Name.LocalName is "Enabled" || names.Contains(e.Name.LocalName));
        if (t.Name.LocalName == "BootTrigger") return Only("StartBoundary") ? new(PlanKind.Startup) : custom;

        // A time with "Z" or an offset follows another time zone: not for this form
        if (!DateTime.TryParseExact(TaskXml.Value(t, "StartBoundary"), "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)) return custom;

        if (t.Name.LocalName == "TimeTrigger")
        {
            if (Only("StartBoundary")) return new(PlanKind.Once, start);
            var r = TaskXml.Child(t, "Repetition");
            return Only("StartBoundary", "Repetition") && TaskXml.Value(r, "Duration") == null && TaskXml.Span(TaskXml.Value(r, "Interval")) is { } every && Repeats.Contains(every)
                ? new(PlanKind.Repeat, start, Every: every) : custom;
        }
        if (t.Name.LocalName != "CalendarTrigger" || !Only("StartBoundary", "ScheduleByDay", "ScheduleByWeek", "ScheduleByMonth")) return custom;

        if (TaskXml.Child(t, "ScheduleByDay") is { } d) return (TaskXml.Value(d, "DaysInterval") ?? "1") == "1" ? new(PlanKind.Daily, start) : custom;
        if (TaskXml.Child(t, "ScheduleByWeek") is { } w)
        {
            int days = 0;
            foreach (var e in TaskXml.Child(w, "DaysOfWeek")?.Elements() ?? Array.Empty<XElement>()) days |= 1 << Array.IndexOf(Weekdays, e.Name.LocalName);
            return days != 0 && (TaskXml.Value(w, "WeeksInterval") ?? "1") == "1" ? new(PlanKind.Weekly, start, days) : custom;
        }
        if (TaskXml.Child(t, "ScheduleByMonth") is { } m)
        {
            var on2 = TaskXml.Child(m, "DaysOfMonth")?.Elements().Select(e => e.Value.Trim()).ToList() ?? new();
            if (on2.Count != 1 || TaskXml.Child(m, "Months")?.Elements().Count() != 12) return custom;
            if (on2[0] == "Last") return new(PlanKind.Monthly, start);
            if (int.TryParse(on2[0], out int day) && day is >= 1 and <= 28) return new(PlanKind.Monthly, start, Day: day);
        }
        return custom;
    }

    public static readonly TimeSpan[] Repeats = new[] { 5, 10, 15, 30, 60, 120, 240, 360, 720 }.Select(m => TimeSpan.FromMinutes(m)).ToArray();

    // ------------------------------------------------------------ plan -> XML
    public XElement Write(XNamespace ns, DateTime now)
    {
        XElement E(string name, params object[] content) => new(ns + name, content);
        XElement At(DateTime t) => E("StartBoundary", t.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture));
        var enabled = E("Enabled", "true");
        // Always a time still to come. A start in the past could make Windows run the task as soon as it is saved.
        var next = now.Date + Start.TimeOfDay;
        if (next <= now) next = next.AddDays(1);

        switch (Kind)
        {
            case PlanKind.Daily: return E("Triggers", E("CalendarTrigger", At(next), enabled, E("ScheduleByDay", E("DaysInterval", "1"))));
            case PlanKind.Weekly:
                return E("Triggers", E("CalendarTrigger", At(next), enabled, E("ScheduleByWeek",
                    E("DaysOfWeek", Weekdays.Where((_, i) => (Days & (1 << i)) != 0).Select(d => E(d)).ToArray<object>()), E("WeeksInterval", "1"))));
            case PlanKind.Monthly:
                return E("Triggers", E("CalendarTrigger", At(next), enabled, E("ScheduleByMonth",
                    E("DaysOfMonth", E("Day", Day == 0 ? "Last" : Day.ToString())), E("Months", Months.Select(m => E(m)).ToArray<object>()))));
            case PlanKind.Repeat:
                while (next - Every > now) next -= Every;
                return E("Triggers", E("TimeTrigger", E("Repetition", E("Interval", XmlConvert.ToString(Every)), E("StopAtDurationEnd", "false")), At(next), enabled));
            case PlanKind.Once: return E("Triggers", E("TimeTrigger", At(Start), enabled));
            case PlanKind.Startup: return E("Triggers", E("BootTrigger", enabled));
            case PlanKind.None: return E("Triggers");
            default: throw new InvalidOperationException("A custom schedule cannot be written.");
        }
    }
}

/// <summary>What the New / Edit form shows.</summary>
internal sealed record TaskForm(string Name, string Description, string Program, string Arguments, string StartIn, Plan Plan, RunAsKind RunAs, string Account, bool Highest, bool CatchUp)
{
    /// <summary>False when the first action is not a program, or there are several. The actions are then left alone.</summary>
    public bool CanEditProgram { get; init; } = true;
}

/// <summary>Reads and changes the XML of a task. Everything the form does not show stays as it was.</summary>
internal static class TaskXml
{
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private const string System = "S-1-5-18", Local = "S-1-5-19", Network = "S-1-5-20";

    public static XElement? Child(XElement? e, string name) => e?.Elements().FirstOrDefault(x => x.Name.LocalName == name);
    public static string? Value(XElement? e, string name) => Child(e, name)?.Value.Trim();
    public static TimeSpan? Span(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        try { return XmlConvert.ToTimeSpan(text); } catch (FormatException) { return null; }
    }

    public static TaskForm Read(string name, string xml)
    {
        var x = XElement.Parse(xml);
        var actions = Child(x, "Actions")?.Elements().ToList() ?? new();
        bool program = actions.Count == 1 && actions[0].Name.LocalName == "Exec";
        var exec = actions.FirstOrDefault(a => a.Name.LocalName == "Exec");
        var principal = Child(Child(x, "Principals"), "Principal");
        var (kind, account) = RunAs(principal);
        return new TaskForm(name, Value(Child(x, "RegistrationInfo"), "Description") ?? "", Value(exec, "Command") ?? "", Value(exec, "Arguments") ?? "", Value(exec, "WorkingDirectory") ?? "",
            Plan.Read(Child(x, "Triggers")), kind, account, Value(principal, "RunLevel") == "HighestAvailable", Value(Child(x, "Settings"), "StartWhenAvailable") is "true" or "1")
        { CanEditProgram = program };
    }

    private static (RunAsKind, string) RunAs(XElement? p)
    {
        if (Value(p, "GroupId") is { Length: > 0 } g) return (RunAsKind.Group, Accounts.Name(g));
        string id = Value(p, "UserId") ?? "";
        switch (id.ToUpperInvariant())
        {
            case System or "SYSTEM" or @"NT AUTHORITY\SYSTEM": return (RunAsKind.System, "");
            case Local or "LOCAL SERVICE" or @"NT AUTHORITY\LOCAL SERVICE" or @"NT AUTHORITY\LOCALSERVICE": return (RunAsKind.LocalService, "");
            case Network or "NETWORK SERVICE" or @"NT AUTHORITY\NETWORK SERVICE" or @"NT AUTHORITY\NETWORKSERVICE": return (RunAsKind.NetworkService, "");
        }
        string name = Accounts.Name(id);
        return (Value(p, "LogonType") switch
        {
            "Password" or "InteractiveTokenOrPassword" => name.EndsWith('$') ? RunAsKind.ManagedAccount : RunAsKind.User,
            "S4U" => RunAsKind.NoPassword,
            _ => RunAsKind.SignedIn
        }, name);
    }

    public static string New(TaskForm f, string author, DateTime now)
    {
        XElement E(string name, params object[] content) => new(Ns + name, content);
        var x = new XElement(Ns + "Task", new XAttribute("version", "1.2"),
            E("RegistrationInfo", E("Date", now.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)), E("Author", author)),
            E("Triggers"),
            E("Principals", new XElement(Ns + "Principal", new XAttribute("id", "Author"))),
            E("Settings", E("MultipleInstancesPolicy", "IgnoreNew"), E("DisallowStartIfOnBatteries", "false"), E("StopIfGoingOnBatteries", "false"),
                E("AllowStartOnDemand", "true"), E("Enabled", "true"), E("ExecutionTimeLimit", "P3D")),
            new XElement(Ns + "Actions", new XAttribute("Context", "Author"), E("Exec")));
        return Change(x, null, f, now);
    }

    public static string Change(string xml, TaskForm old, TaskForm f, DateTime now) => Change(XElement.Parse(xml), old, f, now);

    private static string Change(XElement x, TaskForm? old, TaskForm f, DateTime now)
    {
        var ns = x.Name.Namespace;
        XElement Part(XElement parent, string name, bool first = false)
        {
            if (Child(parent, name) is { } e) return e;
            e = new XElement(ns + name);
            if (first) parent.AddFirst(e); else parent.Add(e);
            return e;
        }
        void Set(XElement parent, string name, string value)
        {
            if (value == "") Child(parent, name)?.Remove(); else Part(parent, name).Value = value;
        }

        if (f.Description != (old?.Description ?? "")) Set(Part(x, "RegistrationInfo", true), "Description", f.Description);

        if (old == null || !f.Plan.SameAs(old.Plan))
            if (f.Plan.Kind != PlanKind.Custom)
            {
                var triggers = f.Plan.Write(ns, now);
                if (Child(x, "Triggers") is { } was) was.ReplaceWith(triggers);
                else if (Child(x, "RegistrationInfo") is { } info) info.AddAfterSelf(triggers);
                else x.AddFirst(triggers);
            }

        if (f.CanEditProgram && (old == null || (f.Program, f.Arguments, f.StartIn) != (old.Program, old.Arguments, old.StartIn)))
        {
            var exec = Child(Child(x, "Actions"), "Exec") ?? throw new InvalidOperationException("This task does not run a program.");
            // Windows wants Command, Arguments, WorkingDirectory in this order
            foreach (string n in new[] { "Command", "Arguments", "WorkingDirectory" }) Child(exec, n)?.Remove();
            exec.Add(new XElement(ns + "Command", f.Program));
            if (f.Arguments != "") exec.Add(new XElement(ns + "Arguments", f.Arguments));
            if (f.StartIn != "") exec.Add(new XElement(ns + "WorkingDirectory", f.StartIn));
        }

        var settings = Part(x, "Settings");
        if (old == null || f.CatchUp != old.CatchUp) Set(settings, "StartWhenAvailable", f.CatchUp ? "true" : "false");

        var principal = Part(Part(x, "Principals"), "Principal");
        if (old == null || (f.RunAs, f.Account) != (old.RunAs, old.Account))
        {
            foreach (string n in new[] { "UserId", "GroupId", "LogonType" }) Child(principal, n)?.Remove();
            var (user, logon) = f.RunAs switch
            {
                RunAsKind.System => (System, ""), RunAsKind.LocalService => (Local, ""), RunAsKind.NetworkService => (Network, ""),
                RunAsKind.User or RunAsKind.ManagedAccount => (f.Account, "Password"),
                RunAsKind.SignedIn => (f.Account, "InteractiveToken"),
                RunAsKind.NoPassword => (f.Account, "S4U"),
                _ => throw new InvalidOperationException("A group cannot be chosen here.")
            };
            if (logon != "") principal.AddFirst(new XElement(ns + "LogonType", logon));
            principal.AddFirst(new XElement(ns + "UserId", user));
        }
        if (old == null || f.Highest != old.Highest) Set(principal, "RunLevel", f.Highest ? "HighestAvailable" : "LeastPrivilege");
        return x.ToString();
    }

    /// <summary>User, password and logon type for ITaskFolder.RegisterTask.</summary>
    public static (string? User, string? Password, int Logon) SignIn(TaskForm f, string password) => f.RunAs switch
    {
        RunAsKind.System => (System, null, 5), RunAsKind.LocalService => (Local, null, 5), RunAsKind.NetworkService => (Network, null, 5),
        RunAsKind.User => (f.Account, password, 1),
        RunAsKind.ManagedAccount => (f.Account, null, 1),           // Windows gets the password from the domain
        RunAsKind.SignedIn => (f.Account, null, 3),
        RunAsKind.NoPassword => (f.Account, null, 2),
        _ => (null, null, 4)
    };

    // ------------------------------------------------------------ overdue
    /// <summary>True when an enabled task with a regular schedule has missed it by more than one day.</summary>
    public static bool IsOverdue(XElement x, DateTime? lastRun, DateTime now)
    {
        // Tasks that only run while their user is signed in are expected to miss runs
        if (RunAs(Child(Child(x, "Principals"), "Principal")).Item1 is RunAsKind.SignedIn or RunAsKind.Group) return false;

        foreach (var t in Child(x, "Triggers")?.Elements() ?? Array.Empty<XElement>())
        {
            if (Value(t, "Enabled") is "false" or "0") continue;
            if (Time(Value(t, "EndBoundary")) is { } end && end < now) continue;
            if (Time(Value(t, "StartBoundary")) is not { } start || Gap(t) is not { } gap) continue;
            var expected = lastRun > start ? lastRun.Value : start;
            if (now - expected > gap + TimeSpan.FromDays(1)) return true;
        }
        return false;
    }

    private static DateTime? Time(string? s) => DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;

    /// <summary>Longest normal time between two runs, or null when there is no regular schedule.</summary>
    private static TimeSpan? Gap(XElement t)
    {
        static int Number(string? s) => int.TryParse(s, out int n) && n > 0 ? n : 1;
        if (Child(t, "ScheduleByDay") is { } d) return TimeSpan.FromDays(Number(Value(d, "DaysInterval")));
        if (Child(t, "ScheduleByWeek") is { } w) return TimeSpan.FromDays(7 * Number(Value(w, "WeeksInterval")));
        if ((Child(t, "ScheduleByMonth") ?? Child(t, "ScheduleByMonthDayOfWeek")) is { } m)
        {
            if (Child(m, "Months")?.Elements().Count() is { } n and < 12 and > 0) return TimeSpan.FromDays(366);
            bool skips = Child(m, "DaysOfMonth")?.Elements().All(e => int.TryParse(e.Value, out int day) && day > 28) == true
                || Child(m, "Weeks")?.Elements().All(e => e.Value.Trim() == "5") == true;
            return TimeSpan.FromDays(skips ? 92 : 36);
        }
        var r = Child(t, "Repetition");
        return Value(r, "Duration") == null ? Span(Value(r, "Interval")) : null;
    }
}

/// <summary>Account names and SIDs.</summary>
internal static class Accounts
{
    public static bool IsSid(string text) => text.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase);

    /// <summary>SID or short name -> DOMAIN\name. Unknown accounts come back unchanged.</summary>
    public static string Name(string id)
    {
        if (id == "") return "";
        try
        {
            var sid = IsSid(id) ? new SecurityIdentifier(id) : (SecurityIdentifier)new NTAccount(id).Translate(typeof(SecurityIdentifier));
            return sid.Translate(typeof(NTAccount)).Value;
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or SystemException) { return id; }
    }

    /// <summary>Full name of an account typed in the form, or an error the user can act on.</summary>
    public static string Check(string typed)
    {
        string text = typed.StartsWith(@".\") ? Environment.MachineName + typed[1..] : typed;
        if (IsSid(text) && Name(text) == text) throw new InvalidOperationException("This account no longer exists in Windows or the domain. Choose another account.");
        try { return Name(((SecurityIdentifier)new NTAccount(IsSid(text) ? Name(text) : text).Translate(typeof(SecurityIdentifier))).Value); }
        catch (Exception ex) when (ex is IdentityNotMappedException or SystemException) { throw new InvalidOperationException($"Windows cannot find the account \"{typed}\". Use DOMAIN\\name."); }
    }
}

/// <summary>Changes Windows Task Scheduler. Every change is written to task-changes.log.</summary>
internal static class TaskManager
{
    public const string LogName = "task-changes.log";
    private const int Create = 2, Update = 4, Running = 4;

    /// <summary>Windows' own tasks can be seen but never changed from ServerHub.</summary>
    public static bool IsWindows(string folder) => folder.Equals(@"\Microsoft", StringComparison.OrdinalIgnoreCase) || folder.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase);

    public static string FullName(string folder, string name) => folder.TrimEnd('\\') + "\\" + name;

    private static dynamic Folder(string folder)
    {
        if (IsWindows(folder)) throw new InvalidOperationException("Windows' own tasks cannot be changed from ServerHub.");
        return TaskReader.Connect().GetFolder(folder);
    }

    public static (TaskForm Form, string Xml) Load(string folder, string name)
    {
        string xml = Folder(folder).GetTask(name).Xml;
        return (TaskXml.Read(name, xml), xml);
    }

    public static void Add(TaskForm f, string password) => Logged($"Created {FullName("\\", f.Name)} ({f.Plan}, runs as {RunAsText(f)})", () =>
        Register(Folder("\\"), f, TaskXml.New(f, User, DateTime.Now), Create, password));

    public static void Save(string folder, TaskForm old, TaskForm f, string oldXml, string password) => Logged($"Edited {FullName(folder, f.Name)}: {Differences(old, f)}", () =>
    {
        dynamic target = Folder(folder);
        string now = target.GetTask(f.Name).Xml;
        if (now != oldXml) throw new InvalidOperationException("This task was changed somewhere else while the form was open. Close the form, refresh and try again.");
        Register(target, f, TaskXml.Change(now, old, f, DateTime.Now), Update, password);
    });

    private static void Register(dynamic folder, TaskForm f, string xml, int how, string password)
    {
        var (user, secret, logon) = TaskXml.SignIn(f, password);
        folder.RegisterTask(f.Name, xml, how, user, secret, logon, null);
    }

    public static void Enable(string folder, string name, bool on) => Logged($"{(on ? "Enabled" : "Disabled")} {FullName(folder, name)}", () =>
    {
        dynamic t = Folder(folder).GetTask(name);
        t.Enabled = on;
    });

    /// <summary>Starts the task. False when Windows accepted it but the task did not start, for example with an old password.</summary>
    public static bool Run(string folder, string name)
    {
        bool started = false;
        Logged(() => $"Run now {FullName(folder, name)}: {(started ? "started" : "FAILED, it did not start")}", () =>
        {
            dynamic target = Folder(folder), t = target.GetTask(name);
            DateTime? before = TaskReader.Date(() => t.LastRunTime);
            t.Run(null);
            for (int i = 0; i < 16 && !started; i++)
            {
                Thread.Sleep(500);
                t = target.GetTask(name);
                started = (int)t.State == Running || TaskReader.Date(() => t.LastRunTime) != before;
            }
        });
        return started;
    }

    // ------------------------------------------------------------ text for people
    private static string User { get { using var me = WindowsIdentity.GetCurrent(); return me.Name; } }

    public static string RunAsText(TaskForm f) => f.RunAs switch { RunAsKind.System => "SYSTEM", RunAsKind.LocalService => "LOCAL SERVICE", RunAsKind.NetworkService => "NETWORK SERVICE", _ => f.Account };

    /// <summary>What changed. Arguments are never written out, because they can hold a password.</summary>
    internal static string Differences(TaskForm a, TaskForm b)
    {
        var list = new List<string>();
        void Add(string what, string x, string y) { if (x != y) list.Add($"{what} {(x == "" ? "(empty)" : x)} -> {(y == "" ? "(empty)" : y)}"); }
        if (!a.Plan.SameAs(b.Plan)) list.Add($"schedule {a.Plan} -> {b.Plan}");
        Add("program", a.Program, b.Program);
        if (a.Arguments != b.Arguments) list.Add("arguments changed");
        Add("start in", a.StartIn, b.StartIn);
        Add("run as", $"{RunAsText(a)} ({a.RunAs})", $"{RunAsText(b)} ({b.RunAs})");
        Add("highest privileges", a.Highest.ToString(), b.Highest.ToString());
        Add("run if missed", a.CatchUp.ToString(), b.CatchUp.ToString());
        if (a.Description != b.Description) list.Add("description changed");
        return list.Count > 0 ? string.Join("; ", list) : "password entered again";
    }

    public static string Explain(Exception ex) => unchecked((uint)ex.HResult) switch
    {
        0x8007052E => "Wrong user name or password.",
        0x80070534 => "Windows cannot find this account.",
        0x80070533 => "This account is disabled.",
        0x80070775 => "This account is locked out.",
        0x80070532 => "The password of this account has expired.",
        0x800700B7 => "A task with this name already exists.",
        0x80070005 => "Access denied. Run ServerHub as Administrator.",
        0x80070569 => "This account may not run scheduled tasks. Give it the right \"Log on as a batch job\".",
        0x80070520 => "Windows policy does not allow saving passwords for tasks. Use SYSTEM or a managed service account.",
        0x80070002 => "This task no longer exists. Click Refresh.",
        0x80041326 => "This task is disabled. Enable it first.",
        _ => ex.Message
    };

    // ------------------------------------------------------------ log
    private static void Logged(string text, Action work) => Logged(() => text, work);

    private static void Logged(Func<string> text, Action work)
    {
        try { work(); }
        catch (Exception ex) { Write($"{text()} - FAILED: {Explain(ex)}"); throw; }
        Write(text());
    }

    private static void Write(string text)
    {
        try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, LogName), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {User}: {text.ReplaceLineEndings(" ")}\r\n"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the change itself is already done */ }
    }
}

using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ServerHub;

internal sealed record LogRow(DateTime? Time, string Level, string Source, string Id, string Message);
internal sealed record ActivityRow(DateTime Time, string User, string Action, string From, string Detail, bool Alert);
internal sealed record LogSource(string Name, string? EventLog, string? File)
{
    public override string ToString() => Name;
}

internal static class LogReader
{
    public const int MaxRows = 2000;
    private const int MaxFileBytes = 4 * 1024 * 1024;     // read only the end of big files

    public static List<LogSource> Sources()
    {
        var list = new List<LogSource>
        {
            new("Windows: System", "System", null),
            new("Windows: Application", "Application", null),
            new("Windows: Security", "Security", null),
        };
        foreach (var (name, folder, pattern) in ApiConfig.LogFiles)
        {
            try
            {
                var file = new DirectoryInfo(folder).EnumerateFiles(pattern).OrderByDescending(f => f.LastWriteTime).FirstOrDefault();
                if (file != null) list.Add(new($"{name}: {file.Name}", null, file.FullName));
            }
            catch { /* this server does not have that folder */ }
        }
        return list;
    }

    // ------------------------------------------------------------ Windows event logs
    private static string Since(DateTime t) => $"TimeCreated[@SystemTime>='{t.ToUniversalTime():yyyy-MM-ddTHH:mm:ss.fffZ}']";

    public static List<LogRow> ReadEvents(string log, DateTime since, bool problemsOnly, CancellationToken stop)
    {
        // Security events have no error level; failed audits carry this keyword
        string filter = !problemsOnly ? "" : log == "Security"
            ? " and band(Keywords,4503599627370496)" : " and (Level=1 or Level=2 or Level=3)";
        var query = new EventLogQuery(log, PathType.LogName, $"*[System[{Since(since)}{filter}]]") { ReverseDirection = true };

        var rows = new List<LogRow>();
        using var reader = new EventLogReader(query);
        while (rows.Count < MaxRows && reader.ReadEvent() is { } ev)
            using (ev)
            {
                stop.ThrowIfCancellationRequested();
                string? text = null;
                try { text = ev.FormatDescription(); } catch (EventLogException) { }
                if (string.IsNullOrWhiteSpace(text))
                    text = string.Join(" | ", ev.Properties.Select(p => p.Value?.ToString()).Where(v => !string.IsNullOrWhiteSpace(v)));
                bool failedAudit = ((ev.Keywords ?? 0) & 0x10000000000000) != 0;
                string level = failedAudit ? "Failure" : ev.Level switch { 1 => "Critical", 2 => "Error", 3 => "Warning", _ => "Info" };
                rows.Add(new LogRow(ev.TimeCreated, level, ev.ProviderName ?? "", ev.Id.ToString(), text.Trim()));
            }
        return rows;
    }

    // ------------------------------------------------------------ log files
    public static List<LogRow> ReadFile(string path, DateTime since, bool problemsOnly)
    {
        string text;
        bool cut;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            cut = fs.Length > MaxFileBytes;
            if (cut) fs.Seek(-MaxFileBytes, SeekOrigin.End);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            text = sr.ReadToEnd();
        }
        if (cut) text = text[(text.IndexOf('\n') + 1)..];

        return Parse(text)
            .Where(r => (r.Time == null || r.Time >= since) && (!problemsOnly || r.Level != "Info"))
            .Reverse().Take(MaxRows).ToList();
    }

    private static readonly Regex
        Iso = new(@"^\[?(\d{4}-\d{2}-\d{2})[T ](\d{2}:\d{2}:\d{2})(?:[.,]\d+)?(Z|[+-]\d{2}:?\d{2})?\]?\s*(.*)$", RegexOptions.Compiled | RegexOptions.Singleline),
        Apache = new(@"^\[\w{3} (\w{3}) +(\d{1,2}) (\d{2}:\d{2}:\d{2})(?:\.\d+)? (\d{4})\]\s*(.*)$", RegexOptions.Compiled | RegexOptions.Singleline),
        Php = new(@"^\[(\d{2}-\w{3}-\d{4} \d{2}:\d{2}:\d{2})(?: ([^\]]+))?\]\s*(.*)$", RegexOptions.Compiled | RegexOptions.Singleline),
        Critical = new(@"\[(?:\w+:)?(?:emerg|alert|crit)\]|\.(?:EMERGENCY|ALERT|CRITICAL):|\bFatal error\b", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        Error = new(@"\bERROR\b|\bFAILED\b|\bException\b|\[(?:\w+:)?error\]", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        Warning = new(@"\bWARN(?:ING)?\b|\[(?:\w+:)?warn\]|\bDeprecated\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>One row per log entry. Lines without a time (stack traces) belong to the entry above.</summary>
    internal static List<LogRow> Parse(string text)
    {
        var rows = new List<LogRow>();
        DateTime? time = null;
        string first = "";
        StringBuilder? body = null;

        void Flush()
        {
            if (body == null) return;
            string level = Critical.IsMatch(first) ? "Critical" : Error.IsMatch(first) ? "Error" : Warning.IsMatch(first) ? "Warning" : "Info";
            rows.Add(new LogRow(time, level, "", "", body.ToString().TrimEnd()));
            body = null;
        }

        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (TryTime(line, out var t, out string rest))
            {
                Flush();
                (time, first, body) = (t, rest, new StringBuilder(rest));
            }
            else if (body != null) body.Append("\r\n").Append(line);
            else if (line.Trim() != "") (time, first, body) = (null, line, new StringBuilder(line));
        }
        Flush();
        return rows;
    }

    private static bool TryTime(string line, out DateTime time, out string rest)
    {
        time = default; rest = line;
        if (line.Length < 19) return false;
        var inv = CultureInfo.InvariantCulture;

        Match m = Iso.Match(line);
        if (m.Success)
        {
            rest = m.Groups[4].Value.TrimStart('|', ' ');
            string stamp = m.Groups[1].Value + "T" + m.Groups[2].Value;
            if (m.Groups[3].Success && DateTimeOffset.TryParse(stamp + m.Groups[3].Value, inv, DateTimeStyles.None, out var o)) { time = o.LocalDateTime; return true; }
            return DateTime.TryParse(stamp, inv, DateTimeStyles.None, out time);
        }
        m = Apache.Match(line);
        if (m.Success)
        {
            rest = m.Groups[5].Value;
            return DateTime.TryParseExact($"{m.Groups[2].Value} {m.Groups[1].Value} {m.Groups[4].Value} {m.Groups[3].Value}", "d MMM yyyy HH:mm:ss", inv, DateTimeStyles.None, out time);
        }
        m = Php.Match(line);
        if (m.Success)
        {
            rest = m.Groups[3].Value;
            if (!DateTime.TryParseExact(m.Groups[1].Value, "dd-MMM-yyyy HH:mm:ss", inv, DateTimeStyles.None, out time)) return false;
            if (m.Groups[2].Value == "UTC") time = DateTime.SpecifyKind(time, DateTimeKind.Utc).ToLocalTime();
            return true;
        }
        return false;
    }

    // ------------------------------------------------------------ user activity
    private static readonly Dictionary<int, (string Action, bool Alert)> SecurityActions = new()
    {
        [4625] = ("Failed sign-in", true),
        [4720] = ("Created user", true), [4722] = ("Enabled user", false), [4725] = ("Disabled user", false), [4726] = ("Deleted user", true),
        [4724] = ("Reset password", true), [4728] = ("Added to group", true), [4732] = ("Added to group", true), [4756] = ("Added to group", true),
        [4740] = ("Account locked out", true), [1102] = ("Cleared the Security log", true),
    };

    public static List<ActivityRow> ReadActivity(DateTime since, List<string> problems, CancellationToken stop)
    {
        var rows = new List<ActivityRow>();

        void Read(string name, string log, string where, Func<EventRecord, ActivityRow?> map)
        {
            try
            {
                var q = new EventLogQuery(log, PathType.LogName, $"*[System[({where}) and {Since(since)}]]") { ReverseDirection = true };
                using var reader = new EventLogReader(q);
                int n = 0;
                while (n < MaxRows && reader.ReadEvent() is { } ev)
                    using (ev)
                    {
                        stop.ThrowIfCancellationRequested();
                        if (map(ev) is { } row) { rows.Add(row); n++; }
                    }
            }
            catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException) { problems.Add($"{name}: {ex.Message}"); }
        }

        Read("Sign-ins", "Microsoft-Windows-TerminalServices-LocalSessionManager/Operational", "EventID=21 or EventID=23 or EventID=24 or EventID=25", ev =>
        {
            var d = Fields(ev);
            string from = d.GetValueOrDefault("Address", "");
            string action = ev.Id switch { 21 => "Signed in", 23 => "Signed out", 24 => "Disconnected", _ => "Reconnected" };
            return new ActivityRow(ev.TimeCreated ?? DateTime.MinValue, d.GetValueOrDefault("User", "-"), action,
                from is "" or "LOCAL" ? "Console" : from, "Session " + d.GetValueOrDefault("SessionID", "-"), false);
        });

        Read("Security log", "Security", string.Join(" or ", SecurityActions.Keys.Select(i => "EventID=" + i)), ev =>
        {
            var d = Fields(ev);
            string V(string k) => d.GetValueOrDefault(k, "") is "-" ? "" : d.GetValueOrDefault(k, "");
            string Who(string side) => V(side + "DomainName") == "" ? V(side + "UserName") : V(side + "DomainName") + "\\" + V(side + "UserName");
            var (action, alert) = SecurityActions[ev.Id];
            string target = Who("Target"), actor = Who("Subject"), member = V("MemberName") != "" ? V("MemberName") : V("MemberSid");
            return ev.Id switch
            {
                4625 => new ActivityRow(ev.TimeCreated!.Value, target, action, FailedFrom(V("IpAddress"), V("WorkstationName"), V("LogonType")),
                    FailReason(V("SubStatus"), V("Status")) + FailedBy(V("LogonType"), V("ProcessName")), alert),
                4740 => new ActivityRow(ev.TimeCreated!.Value, V("TargetUserName"), action, V("TargetDomainName"), "Too many wrong passwords", alert),
                4728 or 4732 or 4756 => new ActivityRow(ev.TimeCreated!.Value, actor, action, "", $"{member} added to {target}", alert),
                _ => new ActivityRow(ev.TimeCreated!.Value, actor, action, "", target, alert),
            };
        });

        Read("System log", "System", "EventID=1074 and Provider[@Name='User32']", ev =>
        {
            var p = ev.Properties;                         // process, computer, reason, code, type, comment, user
            string P(int i) => p.Count > i ? p[i].Value?.ToString() ?? "" : "";
            return new ActivityRow(ev.TimeCreated!.Value, P(6), "Restart / shutdown", "", $"{P(4)}: {P(2)} ({Path.GetFileName(P(0).Split(" (")[0])})", true);
        });

        return rows.OrderByDescending(r => r.Time).ToList();
    }

    private static Dictionary<string, string> Fields(EventRecord ev)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in XElement.Parse(ev.ToXml()).Elements().Where(e => e.Name.LocalName is "EventData" or "UserData").Descendants().Where(e => !e.HasElements))
            d[e.Attribute("Name")?.Value ?? e.Name.LocalName] = e.Value;
        return d;
    }

    /// <summary>IP address of a failed sign-in, or "This server" when it started here. Windows records no IP then.</summary>
    internal static string FailedFrom(string ip, string computer, string type)
    {
        if (ip is "127.0.0.1" or "::1" || (ip == "" && type is "2" or "4" or "5" or "7")) return "This server";
        return ip == "" ? computer : computer == "" ? ip : $"{ip} ({computer})";
    }

    internal static string FailedBy(string type, string process)
    {
        string by = type switch { "2" => "typed on this server or Run as", "3" => "network", "4" => "scheduled task", "5" => "service", "7" => "unlock", "10" => "Remote Desktop", _ => "" };
        string file = process[(process.LastIndexOf('\\') + 1)..];
        by = string.Join(", ", new[] { by, file }.Where(s => s != ""));
        return by == "" ? "" : $" ({by})";
    }

    internal static string FailReason(string sub, string status)
    {
        string code = sub is "" or "0x0" ? status : sub;
        return code.ToLowerInvariant() switch
        {
            "0xc0000064" => "User does not exist",
            "0xc000006a" => "Wrong password",
            "0xc000005e" => "Domain controller not available",
            "0xc0000234" => "Account is locked out",
            "0xc0000072" => "Account is disabled",
            "0xc0000071" => "Password has expired",
            "0xc0000193" => "Account has expired",
            "0xc000006f" => "Outside allowed hours",
            "0xc0000070" => "Not allowed from this computer",
            "0xc0000224" => "Password must be changed",
            "0xc000015b" => "Sign-in type not allowed",
            _ => "Failed " + code
        };
    }
}

using System.Text;

namespace ServerHub;

internal sealed class MainForm : Form
{
    private readonly Panel content = new() { Dock = DockStyle.Fill, BackColor = Ui.ContentBg, Padding = new Padding(Ui.S(20), Ui.S(16), Ui.S(20), Ui.S(16)) };
    private readonly Dictionary<string, (NavButton Nav, Control Page, Action? Opened)> pages = new();
    private readonly Label connection = Ui.Text("Checking JTKMS...", 9f, false, Color.FromArgb(190, 210, 235));
    private readonly CancellationTokenSource closing = new();
    private ScanResult? scan;
    private bool scanning;
    private readonly ServerKind kind = ServerKind.Detect();
    private readonly VmPage vm;
    private VmReport? vmReport;

    // Dashboard
    private readonly Stat health = new("Server health"), cpu = new("Processor"), memory = new("Memory"), disk = new("Fullest drive"), kaspersky = new("Kaspersky");
    private readonly Label scanTime = Ui.Text("", 9.5f, false, Ui.TextMuted);
    private readonly Table findings = new(0, ("Status", 100), ("What needs attention", 260), ("Detail", 0)), details = new(-1, ("Server", 150), ("", 0));
    private Button scanButton = null!;

    // Other pages
    private readonly Stat ramTotal = new("RAM installed"), ramUsed = new("RAM in use"), ramFree = new("RAM free"), commit = new("RAM + page file committed");
    private readonly Table drives = new(4, ("Drive", 70), ("Label", 0), ("Total", 110), ("Free", 110), ("Used", 90));
    private readonly Table services = new(2, ("Service", 0), ("Name", 220), ("Status", 100), ("Start type", 160), ("PID", 80)), kasperskyTable = new(1, ("Item", 220), ("Value", 0));
    private readonly ComboBox serviceFilter = Ui.Combo(200, "Needs attention", "Database and web", "Running", "All services");
    private readonly TextBox serviceSearch;

    public MainForm()
    {
        serviceSearch = Ui.Search("Search service", ShowServices);
        serviceFilter.SelectedIndex = 1;
        serviceFilter.SelectedIndexChanged += (_, _) => ShowServices();

        Text = "ServerHub";
        AutoScaleMode = AutoScaleMode.None;             // sizes already use Ui.S()
        Font = Ui.Font(9.5f);
        StartPosition = FormStartPosition.CenterScreen;
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        MinimumSize = new Size(Math.Min(Ui.S(900), area.Width), Math.Min(Ui.S(560), area.Height));
        Size = new Size(Math.Min(Ui.S(1240), area.Width), Math.Min(Ui.S(760), area.Height));
        using (var ico = typeof(MainForm).Assembly.GetManifestResourceStream("ServerHub.ico"))
            if (ico != null) Icon = new Icon(ico);

        var side = new Panel { Dock = DockStyle.Left, Width = Ui.S(224), BackColor = Ui.Navy };
        Controls.Add(content);
        Controls.Add(side);

        var logs = new LogsPage(closing.Token);
        var activity = new ActivityPage(closing.Token);
        var updates = new UpdatePage(SetConnection);
        var apps = new AppsPage(closing.Token);
        var tasks = new TasksPage(closing.Token);
        vm = new VmPage(kind, closing.Token, r => { vmReport = r; if (scan != null) ShowScan(scan); });

        AddPage(side, "\uE80F", "Dashboard", BuildDashboard());
        AddPage(side, "\uE9D9", "Running Apps", apps, apps.Opened);
        AddPage(side, "\uEDA2", "Capacity", BuildCapacity());
        AddPage(side, "\uE977", "VM and Backup", vm);
        AddPage(side, "\uE912", "Services", BuildServices());
        AddPage(side, "\uE823", "Scheduled Tasks", tasks, tasks.Opened);
        AddPage(side, "\uE8A5", "Server Logs", logs, logs.Opened);
        AddPage(side, "\uE716", "User Activity", activity, activity.Opened);
        AddPage(side, "\uE72E", "Kaspersky", Stack("Kaspersky", null, new Card(kasperskyTable)));
        AddPage(side, "\uE895", "Check for Updates", updates);

        var brand = new Panel { Dock = DockStyle.Top, Height = Ui.S(84), BackColor = Ui.Navy };
        var name = Ui.Text("ServerHub", 16f, true, Color.White);
        name.Location = new Point(Ui.S(72), Ui.S(18));
        var host = Ui.Text(Environment.MachineName, 9.5f, false, Color.FromArgb(120, 190, 255));
        host.Location = new Point(Ui.S(74), Ui.S(48));
        var logo = new PictureBox { Bounds = new Rectangle(Ui.S(18), Ui.S(20), Ui.S(46), Ui.S(46)), SizeMode = PictureBoxSizeMode.Zoom, BackColor = Ui.Navy };
        using (var ico = typeof(MainForm).Assembly.GetManifestResourceStream("ServerHub.ico"))
            if (ico != null) { using var big = new Icon(ico, 128, 128); logo.Image = big.ToBitmap(); }
        brand.Controls.AddRange(new Control[] { logo, name, host });
        side.Controls.Add(brand);                        // added last = docked first (top)

        var foot = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 1, BackColor = Ui.Navy, Padding = new Padding(Ui.S(20), 0, 0, Ui.S(14)) };
        foot.Controls.Add(connection);
        foot.Controls.Add(Ui.Text("Version " + Updater.CurrentVersion + (ApiConfig.IsProduction ? "" : " (LOCAL)"), 9f, false, Color.FromArgb(190, 210, 235)));
        side.Controls.Add(foot);

        Open("Dashboard");
        Shown += async (_, _) =>
        {
            var check = updates.CheckAsync(true);
            await ScanAsync();
            await check;
        };
        FormClosing += (_, _) => closing.Cancel();
    }

    // ------------------------------------------------------------ navigation
    private void AddPage(Panel side, string icon, string title, Control page, Action? opened = null)
    {
        var nav = new NavButton(icon, title);
        nav.Click += (_, _) => Open(title);
        page.Dock = DockStyle.Fill;
        page.Visible = false;
        content.Controls.Add(page);
        side.Controls.Add(nav);
        nav.BringToFront();                              // keeps the menu in the order added
        pages[title] = (nav, page, opened);
    }

    private void Open(string title)
    {
        foreach (var (key, p) in pages) { p.Nav.Active = key == title; p.Page.Visible = key == title; }
        pages[title].Opened?.Invoke();
    }

    private void SetConnection(bool online, bool update)
    {
        connection.Text = online ? "Connected to JTKMS" : "JTKMS not reachable";
        pages["Check for Updates"].Nav.Badge = update ? "1" : "";
    }

    /// <summary>Title, optional toolbar, then content that fills the page.</summary>
    internal static TableLayoutPanel Stack(string title, Control? bar, params Control[] body)
    {
        var t = new TableLayoutPanel { ColumnCount = 1, BackColor = Ui.ContentBg };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        void Add(Control c, RowStyle style) { t.RowStyles.Add(style); t.Controls.Add(c, 0, t.RowCount++); }
        t.RowCount = 0;
        var head = Ui.Text(title, 15f, true);
        head.Margin = new Padding(0, 0, 0, Ui.S(10));
        Add(head, new RowStyle(SizeType.AutoSize));
        if (bar != null) Add(bar, new RowStyle(SizeType.AutoSize));
        for (int i = 0; i < body.Length; i++)
        {
            if (i > 0) body[i].Margin = new Padding(0, Ui.S(12), 0, 0);
            Add(body[i], new RowStyle(SizeType.Percent, 100f / body.Length));
        }
        return t;
    }

    /// <summary>Row of equal cards.</summary>
    internal static TableLayoutPanel Cards(params Stat[] all)
    {
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = all.Length, RowCount = 1, Margin = new Padding(0) };
        for (int i = 0; i < all.Length; i++)
        {
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / all.Length));
            all[i].Margin = new Padding(0, 0, i < all.Length - 1 ? Ui.S(10) : 0, 0);
            t.Controls.Add(all[i], i, 0);
        }
        return t;
    }

    // ------------------------------------------------------------ pages
    private Control BuildDashboard()
    {
        scanButton = Ui.Button("Scan Server", true, async () => await ScanAsync());
        scanTime.Margin = new Padding(Ui.S(4), 0, 0, 0);

        var page = Stack("Dashboard", Ui.Bar(scanButton, scanTime), Cards(health, cpu, memory, disk, kaspersky), new Card(findings), new Card(details));
        page.RowStyles[2] = new RowStyle(SizeType.Absolute, Ui.S(118));
        page.RowStyles[3] = new RowStyle(SizeType.Percent, 50);
        page.RowStyles[4] = new RowStyle(SizeType.Percent, 50);
        return page;
    }

    private Control BuildCapacity()
    {
        var page = Stack("Capacity", Ui.Bar(Ui.Button("Scan Again", false, async () => await ScanAsync())), Cards(ramTotal, ramUsed, ramFree, commit), new Card(drives));
        page.RowStyles[2] = new RowStyle(SizeType.Absolute, Ui.S(118));
        page.RowStyles[3] = new RowStyle(SizeType.Percent, 100);
        return page;
    }

    private Control BuildServices() => Stack("Services",
        Ui.Bar(serviceFilter, serviceSearch, Ui.Button("Scan Again", false, async () => await ScanAsync())), new Card(services));

    // ------------------------------------------------------------ scan
    private async Task ScanAsync()
    {
        if (scanning) return;
        scanning = true;
        scanButton.Enabled = false;
        scanTime.Text = "Scanning...";
        var previous = scan;
        scan = null;
        foreach (var s in new[] { health, cpu, memory, disk, kaspersky, ramTotal, ramUsed, ramFree, commit }) s.Loading = true;
        foreach (var t in new[] { findings, details, drives, services, kasperskyTable }) t.Loading = true;
        try
        {
            var r = await Task.Run(ServerScanner.Run);
            if (closing.IsCancellationRequested) return;
            scan = r;
            ShowScan(r);
            _ = vm.LoadAsync();                          // slower, so the dashboard does not wait for it
        }
        catch (Exception ex) 
        {
            if (closing.IsCancellationRequested) return;
            if (previous != null) { scan = previous; ShowScan(previous); }
            else
            {
                foreach (var s in new[] { health, cpu, memory, disk, kaspersky, ramTotal, ramUsed, ramFree, commit }) s.Set("-", "Scan failed");
                foreach (var t in new[] { findings, details, drives, services, kasperskyTable }) t.SetRows(Array.Empty<Row>(), "Scan failed. Click Scan Server on the Dashboard to try again.");
            }
            scanTime.Text = "Scan failed: " + ex.Message;
        }
        finally
        {
            scanning = false;
            if (!IsDisposed) scanButton.Enabled = true;
        }
    }

    private void ShowScan(ScanResult r)
    {
        scanTime.Text = "Last scan " + Ui.Date(r.Time);
        var all = r.Findings.Concat(vmReport?.Findings ?? new()).OrderByDescending(f => f.Level).ToList();
        int bad = all.Count(f => f.Level == Level.Bad), warn = all.Count - bad;
        health.Set(bad > 0 ? "Critical" : warn > 0 ? "Warning" : "Healthy", all.Count == 0 ? "Nothing needs attention" : $"{bad} critical, {warn} warning",
            bad > 0 ? Level.Bad : warn > 0 ? Level.Warn : Level.Ok);
        cpu.Set(r.CpuPercent + "%", $"{r.Cores} logical processors", r.CpuPercent >= 90 ? Level.Warn : Level.Ok, r.CpuPercent);
        memory.Set(r.MemoryPercent + "%", $"{Ui.Size((long)r.MemoryFree)} free of {Ui.Size((long)r.MemoryTotal)}",
            r.MemoryPercent >= ApiConfig.MemoryWarnUsedPercent ? Level.Warn : Level.Ok, r.MemoryPercent);
        if (r.Drives.MinBy(d => d.FreePercent) is { } full)
            disk.Set($"{full.Name} {full.UsedPercent}%", $"{Ui.Size(full.Free)} free of {Ui.Size(full.Total)}", DriveLevel(full), full.UsedPercent);
        else disk.Set("-", "No drive found");
        var k = r.Kaspersky;
        kaspersky.Set(k.Version ?? "Not found", k.Main == null ? "No protection application" : "Protection: " + (k.Protection ?? "not reported"),
            r.Findings.Where(f => f.Title.StartsWith("Kaspersky")).Select(f => (Level?)f.Level).Max() ?? Level.Ok);

        findings.SetRows(all.Select(f => new Row(new[] { f.Level == Level.Bad ? "Critical" : "Warning", f.Title, f.Detail }, f.Level)).ToList(), "Nothing needs attention.");
        var info = Pairs(("Name", r.Server + (r.Domain == "" ? "" : "." + r.Domain)), ("Server type", kind.Text), ("IP address", r.Ip), ("Windows", r.Os), ("Processor", r.Cpu),
            ("Last restart", $"{Ui.Date(r.Boot)} (running for {Ui.Span(r.Time - r.Boot)})"));
        if (kind.Role == Role.Vm) info.InsertRange(2, Pairs(("Latest backup", vmReport?.LatestText ?? "Checking...")));
        details.SetRows(info, "");

        drives.SetRows(r.Drives.Select(d => new Row(new[] { d.Name, d.Label, Ui.Size(d.Total), Ui.Size(d.Free), d.UsedPercent + "%" }, DriveLevel(d))).ToList(), "No drive found.");
        var ramLevel = r.MemoryPercent >= ApiConfig.MemoryWarnUsedPercent ? Level.Warn : Level.Ok;
        long used = (long)(r.MemoryTotal - r.MemoryFree);
        ramTotal.Set(Ui.Size((long)r.MemoryTotal), "Available to Windows");
        ramUsed.Set(Ui.Size(used), $"{r.MemoryPercent}% used", ramLevel, r.MemoryPercent);
        ramFree.Set(Ui.Size((long)r.MemoryFree), $"{100 - r.MemoryPercent}% free", ramLevel);
        int promised = r.CommitLimit == 0 ? 0 : (int)(100 * r.CommitUsed / r.CommitLimit);
        commit.Set($"{promised}%", $"{Ui.Size((long)r.CommitUsed)} of {Ui.Size((long)r.CommitLimit)}", promised >= 90 ? Level.Bad : Level.Ok, promised);
        ShowServices();

        var rows = k.Products.Select(p => new Row(new[] { p.Name, p == k.Main && k.DisplayVersion != null && k.DisplayVersion != p.Version
            ? $"{k.DisplayVersion}  (internal number {p.Version})" : p.Version })).ToList();
        if (k.Protection != null)
        {
            bool on = k.Protection.StartsWith("Enabled") && k.Running != false;
            rows.Add(new Row(new[] { "Real-time protection", k.Protection }, on ? Level.Ok : Level.Bad));
            rows.Add(new Row(new[] { "Databases released", Ui.Date(k.Databases) },
                k.Databases is { } db && (DateTime.Now - db).TotalDays > ApiConfig.KasperskyDatabaseMaxDays ? Level.Warn : null));
            rows.AddRange(Pairs(("Last full scan", Ui.Date(k.LastFullScan)), ("Last connected to server", Ui.Date(k.LastConnected)),
                ("Administration server", k.AdminServer ?? "-"), ("Network Agent", k.AgentVersion ?? "-")));
        }
        rows.AddRange(k.Services.Select(s => new Row(new[] { s.DisplayName, s.State }, s.Running ? Level.Ok : s.AutoStart ? Level.Bad : null)));
        kasperskyTable.SetRows(rows, "Kaspersky is not installed on this server.");
    }

    private static Level DriveLevel(DriveRow d) =>
        d.FreePercent < ApiConfig.DiskBadFreePercent ? Level.Bad : d.FreePercent < ApiConfig.DiskWarnFreePercent ? Level.Warn : Level.Ok;

    private static List<Row> Pairs(params (string Key, string Value)[] items) => items.Select(i => new Row(new[] { i.Key, i.Value })).ToList();

    private static readonly string[] KeyServices = { "mysql", "mariadb", "apache", "w3svc", "mssql", "postgres", "nginx", "redis", "veeam", "vmms", "vmcompute", "ntds", "dns", "dhcpserver" };

    private void ShowServices()
    {
        if (scan == null) return;
        string find = serviceSearch.Text.Trim();
        var list = scan.Services.Where(s => serviceFilter.SelectedIndex switch
        {
            0 => ServerScanner.IsProblem(s) || (ServerScanner.IsDatabase(s) && !s.Running && s.StartMode != "Disabled"),
            1 => KeyServices.Any(k => s.Name.Contains(k, StringComparison.OrdinalIgnoreCase)) && s.Name != "Dnscache",
            2 => s.Running,
            _ => true
        } && (find == "" || s.Name.Contains(find, StringComparison.OrdinalIgnoreCase) || s.DisplayName.Contains(find, StringComparison.OrdinalIgnoreCase)));

        services.SetRows(list.Select(s => new Row(new[] { s.DisplayName, s.Name, s.State, s.StartMode, s.Pid == 0 ? "" : s.Pid.ToString() },
            s.Running ? Level.Ok : ServerScanner.IsProblem(s) || ServerScanner.IsDatabase(s) ? Level.Bad : null)).ToList(), "No service matches this filter.");
    }

    // ------------------------------------------------------------ export
    internal static void ExportCsv(IWin32Window owner, string name, IEnumerable<string> header, IEnumerable<Row> rows)
    {
        using var dlg = new SaveFileDialog { Filter = "CSV file|*.csv", FileName = $"{Environment.MachineName}_{name}_{DateTime.Now:yyyyMMdd_HHmm}.csv" };
        if (dlg.ShowDialog(owner) != DialogResult.OK) return;
        // Log text can come from outside: stop Excel from running it as a formula
        static string Cell(string v) => "\"" + (v.Length > 0 && "=+-@\t".Contains(v[0]) ? "'" + v : v).Replace("\"", "\"\"") + "\"";
        try
        {
            File.WriteAllLines(dlg.FileName, rows.Select(r => string.Join(",", r.Cells.Select(Cell))).Prepend(string.Join(",", header.Select(Cell))), new UTF8Encoding(true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MessageBox.Show(owner, ex.Message, "ServerHub", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }
}

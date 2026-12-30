namespace ServerHub;

/// <summary>Programs running now, with the biggest users of memory and CPU first.</summary>
internal sealed class AppsPage : UserControl
{
    private readonly Stat memory = new("Memory in use"), topMemory = new("Uses the most memory"), topCpu = new("Uses the most CPU"), total = new("Running now");
    private readonly ComboBox order = Ui.Combo(150, "Most memory", "Most CPU"), view = Ui.Combo(170, "One row per app", "Every process");
    private readonly CheckBox live = new() { Text = "Refresh every 5 seconds", Checked = true, AutoSize = true, Font = Ui.Font(9.5f), Anchor = AnchorStyles.Left, Margin = new Padding(Ui.S(4), 0, 0, 0) };
    private readonly TextBox search;
    private readonly Table table = new(3, ("App", 145), ("Description", 0), ("Count / PID", 95), ("Memory", 85), ("% of RAM", 85), ("CPU", 70), ("User", 160), ("Services", 140));
    private readonly Label status = Ui.Text("", 9f, false, Ui.TextMuted);
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 5000 };
    private readonly CancellationToken closing;
    private AppSnapshot? data;
    private bool loading;

    public AppsPage(CancellationToken closing)
    {
        this.closing = closing;
        search = Ui.Search("Search app, user or service", ShowRows);
        order.SelectedIndexChanged += (_, _) => ShowRows();
        view.SelectedIndexChanged += (_, _) => ShowRows();
        timer.Tick += async (_, _) => { if (Visible && live.Checked) await LoadAsync(); };
        Disposed += (_, _) => timer.Dispose();

        var bar = Ui.Bar(order, view, search, Ui.Button("Refresh", true, async () => await LoadAsync()),
            Ui.Button("Export CSV", false, () => MainForm.ExportCsv(this, "apps", table.Columns.Cast<DataGridViewColumn>().Select(c => c.HeaderText), table.Data)), live);
        var page = MainForm.Stack("Running Apps", bar, MainForm.Cards(memory, topMemory, topCpu, total), status, new Card(table));
        page.RowStyles[2] = new RowStyle(SizeType.Absolute, Ui.S(118));
        page.RowStyles[3] = new RowStyle(SizeType.AutoSize);
        page.RowStyles[4] = new RowStyle(SizeType.Percent, 100);
        page.Dock = DockStyle.Fill;
        Controls.Add(page);
    }

    public async void Opened() { timer.Start(); await LoadAsync(); }

    private async Task LoadAsync()
    {
        if (loading) return;
        loading = true;
        if (data == null)
        {
            status.Text = "Reading...";
            table.Loading = memory.Loading = topMemory.Loading = topCpu.Loading = total.Loading = true;
        }
        try
        {
            var d = await Task.Run(AppReader.Read);
            if (closing.IsCancellationRequested) return;
            data = d;
            ShowRows();
        }
        catch (Exception ex) 
        {
            if (closing.IsCancellationRequested) return;
            status.Text = "Could not read running apps: " + ex.Message;
            if (data != null) return;                          // keep showing the last good list
            table.SetRows(Array.Empty<Row>(), ex.Message);
            foreach (var s in new[] { memory, topMemory, topCpu, total }) s.Set("-", "Could not read");
        }
        finally { loading = false; }
    }

    private void ShowRows()
    {
        if (data == null) return;
        var apps = AppReader.Group(data.Processes);
        double ram = Math.Max(1, data.MemoryTotal);
        int used = (int)Math.Round(100 * (ram - data.MemoryFree) / ram);
        memory.Set(used + "%", $"{Ui.Size((long)data.MemoryFree)} free of {Ui.Size((long)data.MemoryTotal)}", used >= ApiConfig.MemoryWarnUsedPercent ? Level.Warn : Level.Ok, used);
        if (apps.MaxBy(a => a.Memory) is { } m) topMemory.Set(m.Name, $"{Ui.Size(m.Memory)}, {100 * m.Memory / ram:0.#}% of RAM", null, (int)(100 * m.Memory / ram));
        if (apps.MaxBy(a => a.Cpu) is { } c) topCpu.Set(c.Cpu < 0.1 ? "None" : c.Name, c.Cpu < 0.1 ? "Processor is idle" : $"{c.Cpu:0.#}% CPU", null, (int)c.Cpu);
        total.Set($"{apps.Count} apps", $"{data.Processes.Count} processes, {data.Cpu:0}% CPU");

        bool grouped = view.SelectedIndex == 0;
        string find = search.Text.Trim();
        var list = (grouped ? apps : data.Processes)
            .Where(a => find == "" || $"{a.Name} {a.Description} {a.User} {a.Services} {(grouped ? "" : a.Pid)}".Contains(find, StringComparison.OrdinalIgnoreCase));
        list = order.SelectedIndex == 0 ? list.OrderByDescending(a => a.Memory) : list.OrderByDescending(a => a.Cpu).ThenByDescending(a => a.Memory);
        var rows = list.Select(a =>
        {
            double part = 100 * a.Memory / ram;
            return new Row(new[] { a.Name, a.Description, grouped ? a.Count.ToString() : "PID " + a.Pid, Ui.Size(a.Memory), $"{part:0.0}%", $"{a.Cpu:0.0}%", a.User, a.Services },
                part >= 50 ? Level.Bad : part >= 25 ? Level.Warn : null, grouped ? a.Name : a.Pid.ToString());
        }).ToList();
        table.SetRows(rows, "No app matches this search.", true);
        status.Text = $"Showing {rows.Count:N0}. Updated {DateTime.Now:HH:mm:ss}";
    }
}

/// <summary>Tasks in Windows Task Scheduler, failed ones first.</summary>
internal sealed class TasksPage : UserControl
{
    private readonly ComboBox scope = Ui.Combo(210, "Server tasks", "Include Windows tasks"), filter = Ui.Combo(150, "All", "Failed", "Running", "Disabled");
    private readonly TextBox search, full = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, BackColor = Color.White, Font = new Font("Consolas", 9.5f), PlaceholderText = "Select a task to see what it runs" };
    private readonly Table table = new(4, ("Task", 0), ("Folder", 105), ("State", 80), ("Last run", 145), ("Last result", 190), ("Next run", 145), ("Run as", 115));
    private readonly Label status = Ui.Text("", 9f, false, Ui.TextMuted);
    private readonly CancellationToken closing;
    private List<TaskRow> tasks = new();
    private List<string> problems = new();
    private CancellationTokenSource? running;
    private bool opened;

    public TasksPage(CancellationToken closing)
    {
        this.closing = closing;
        search = Ui.Search("Search task", ShowRows);
        filter.SelectedIndexChanged += (_, _) => ShowRows();
        scope.SelectedIndexChanged += async (_, _) => await LoadAsync();
        table.SelectionChanged += (_, _) => full.Text = table.Selected?.Tag is TaskRow t
            ? $"Task:    {t.Folder.TrimEnd('\\')}\\{t.Name}\r\nRuns:    {t.Action}\r\nResult:  {t.Result}" : "";

        var bar = Ui.Bar(scope, filter, search, Ui.Button("Refresh", true, async () => await LoadAsync()),
            Ui.Button("Export CSV", false, () => MainForm.ExportCsv(this, "scheduled_tasks", table.Columns.Cast<DataGridViewColumn>().Select(c => c.HeaderText), table.Data)));
        var page = MainForm.Stack("Scheduled Tasks", bar, status, new Card(table), new Card(full, Ui.S(10)));
        page.RowStyles[2] = new RowStyle(SizeType.AutoSize);
        page.RowStyles[3] = new RowStyle(SizeType.Percent, 78);
        page.RowStyles[4] = new RowStyle(SizeType.Percent, 22);
        page.Dock = DockStyle.Fill;
        Controls.Add(page);
    }

    public async void Opened()
    {
        if (opened) return;
        opened = true;
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        running?.Cancel();
        using var mine = CancellationTokenSource.CreateLinkedTokenSource(closing);
        running = mine;
        bool windows = scope.SelectedIndex == 1;
        var found = new List<string>();
        tasks = new();
        problems = found;
        table.Loading = true;
        status.Text = "Reading...";
        try
        {
            var token = mine.Token;
            var data = await Task.Run(() => TaskReader.Read(windows, found, token), token);
            if (running != mine || closing.IsCancellationRequested) return;
            tasks = data;
            table.Loading = false;
            ShowRows();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (running != mine || closing.IsCancellationRequested) return;
            status.Text = "Could not read Task Scheduler.";
            table.SetRows(Array.Empty<Row>(), ex.Message);
        }
        finally { if (running == mine) running = null; }
    }

    private void ShowRows()
    {
        if (table.Loading) return;
        string find = search.Text.Trim();
        var rows = tasks.Where(t => filter.SelectedIndex switch { 1 => t.Failed, 2 => t.State == "Running", 3 => t.State == "Disabled", _ => true }
                && (find == "" || $"{t.Name} {t.Folder} {t.Action} {t.RunAs}".Contains(find, StringComparison.OrdinalIgnoreCase)))
            .Select(t => new Row(new[] { t.Name, t.Folder, t.State, Ui.Date(t.LastRun), t.Result, Ui.Date(t.NextRun), t.RunAs }, t.Mark, t)).ToList();
        table.SetRows(rows, "No task matches this filter.");
        int failed = tasks.Count(t => t.Failed);
        status.Text = $"Tasks: {rows.Count:N0}. Failed on last run: {failed}" + (problems.Count > 0 ? $". Could not read {problems.Count} ({problems[0]})" : "");
    }
}

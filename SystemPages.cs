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

/// <summary>Tasks in Windows Task Scheduler, problems first. Create, edit, run, enable and disable.</summary>
internal sealed class TasksPage : UserControl
{
    private readonly ComboBox scope = Ui.Combo(210, "Server tasks", "Include Windows tasks"), filter = Ui.Combo(150, "All", "Failed", "Overdue", "Running", "Disabled");
    private readonly TextBox search, full = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, BackColor = Color.White, Font = new Font("Consolas", 9.5f), PlaceholderText = "Select a task to see what it runs" };
    private readonly Table table = new(4, ("Task", 0), ("Folder", 105), ("State", 80), ("Last run", 145), ("Last result", 215), ("Next run", 145), ("Run as", 115));
    private readonly Label status = Ui.Text("", 9f, false, Ui.TextMuted), message = Ui.Text("", 9.5f, false, Ui.TextMuted);
    private readonly Button create, edit, run, toggle;
    private readonly CancellationToken closing;
    private List<TaskRow> tasks = new();
    private List<string> problems = new();
    private CancellationTokenSource? running;
    private string selected = "";                          // stays selected after a refresh
    private bool opened, busy;

    public TasksPage(CancellationToken closing)
    {
        this.closing = closing;
        search = Ui.Search("Search task", ShowRows);
        filter.SelectedIndexChanged += (_, _) => ShowRows();
        scope.SelectedIndexChanged += async (_, _) => await LoadAsync();
        table.CurrentCellChanged += (_, _) => ShowSelected();        // SelectionChanged comes too early: it still gives the row before
        create = Ui.Button("New Task", false, CreateTask);
        edit = Ui.Button("Edit", false, async () => await EditAsync());
        run = Ui.Button("Run Now", false, async () => await RunAsync());
        toggle = Ui.Button("Disable", false, async () => await ToggleAsync());

        var bar = Ui.Bar(scope, filter, search, Ui.Button("Refresh", true, async () => { Say(""); await LoadAsync(); }),
            Ui.Button("Export CSV", false, () => MainForm.ExportCsv(this, "scheduled_tasks", table.Columns.Cast<DataGridViewColumn>().Select(c => c.HeaderText), table.Data)));
        var actions = Ui.Bar(create, edit, run, toggle, message);
        var page = MainForm.Stack("Scheduled Tasks", bar, actions, status, new Card(table), new Card(full, Ui.S(10)));
        page.RowStyles[2] = new RowStyle(SizeType.AutoSize);
        page.RowStyles[3] = new RowStyle(SizeType.AutoSize);
        page.RowStyles[4] = new RowStyle(SizeType.Percent, 74);
        page.RowStyles[5] = new RowStyle(SizeType.Percent, 26);
        status.Margin = new Padding(0);
        page.Dock = DockStyle.Fill;
        Controls.Add(page);
        ShowSelected();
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
        ShowSelected();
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
        string find = search.Text.Trim(), keep = selected;
        var rows = tasks.Where(t => filter.SelectedIndex switch { 1 => t.Failed, 2 => t.Overdue, 3 => t.State == "Running", 4 => t.State == "Disabled", _ => true }
                && (find == "" || $"{t.Name} {t.Folder} {t.Action} {t.RunAs}".Contains(find, StringComparison.OrdinalIgnoreCase)))
            .Select(t => new Row(new[] { t.Name, t.Folder, t.State, Ui.Date(t.LastRun), t.Result, Ui.Date(t.NextRun), t.RunAs }, t.Mark, t)).ToList();
        table.SetRows(rows, "No task matches this filter.");
        int at = rows.FindIndex(r => Id((TaskRow)r.Tag!) == keep);
        if (at >= 0) table.CurrentCell = table[0, at];
        ShowSelected();
        status.Text = $"Tasks: {rows.Count:N0}. Failed on last run: {tasks.Count(t => t.Failed)}. Overdue: {tasks.Count(t => t.Overdue)}"
            + (problems.Count > 0 ? $". Could not read {problems.Count} ({problems[0]})" : "");
    }

    // ------------------------------------------------------------ selected task
    private static string Id(TaskRow t) => TaskManager.FullName(t.Folder, t.Name);
    private TaskRow? Current => table.Selected?.Tag as TaskRow;

    private void ShowSelected()
    {
        var t = Current;
        if (t != null) selected = Id(t);
        full.Text = t == null ? "" : $"Task:      {Id(t)}\r\nRuns:      {t.Action}\r\nSchedule:  {t.Schedule}\r\nRun as:    {t.RunAs}\r\nLast run:  {Ui.Date(t.LastRun)}, {t.LastResult}"
            + (t.Overdue ? (t.LastRun == null ? "\r\nOverdue:   its scheduled time has passed, but it never ran." : "\r\nOverdue:   it has missed its schedule since then. The result above is from that old run.") : "")
            + (t.Problem != "" ? "\r\nProblem:   " + t.Problem : "")
            + (TaskManager.IsWindows(t.Folder) ? "\r\nView only: this task belongs to Windows." : "");
        bool can = t != null && !busy && !TaskManager.IsWindows(t.Folder);
        create.Enabled = !busy;
        edit.Enabled = toggle.Enabled = can;
        run.Enabled = can && t!.State is not ("Running" or "Disabled");
        toggle.Text = t?.State == "Disabled" ? "Enable" : "Disable";
    }

    private void Say(string text, Level? level = null)
    {
        message.Text = text;
        message.ForeColor = level is { } l ? Ui.ColorOf(l) : Ui.TextMuted;
    }

    private bool Ask(string text) => MessageBox.Show(FindForm(), text, "ServerHub", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    /// <summary>Does the work without freezing the window, says how it went and reads the list again.</summary>
    private async Task DoAsync(string doing, Func<(string Text, Level Level)> work)
    {
        if (busy) return;
        busy = true;
        ShowSelected();
        Say(doing);
        (string Text, Level Level) result;
        try { result = await Task.Run(work); }
        catch (Exception ex) { result = (TaskManager.Explain(ex), Level.Bad); }
        busy = false;
        if (closing.IsCancellationRequested) return;
        Say(result.Text, result.Level);
        await LoadAsync();
    }

    private async void CreateTask()
    {
        if (busy) return;
        using var f = new TaskEditor(null, (form, password) => { TaskManager.Add(form, password); selected = TaskManager.FullName("\\", form.Name); return Task.CompletedTask; });
        string keep = selected;
        if (f.ShowDialog(FindForm()) != DialogResult.OK) { selected = keep; return; }
        Say("Task created. Click Run Now to test it.", Level.Ok);
        await LoadAsync();
    }

    private async Task EditAsync()
    {
        if (busy || Current is not { } t) return;
        busy = true;
        ShowSelected();
        Say("Opening...");
        try
        {
            var (old, xml) = await Task.Run(() => TaskManager.Load(t.Folder, t.Name));
            if (closing.IsCancellationRequested) return;
            Say("");
            using var f = new TaskEditor(old, (form, password) => { TaskManager.Save(t.Folder, old, form, xml, password); return Task.CompletedTask; });
            if (f.ShowDialog(FindForm()) != DialogResult.OK) return;
            Say("Task saved. Click Run Now to test it.", Level.Ok);
        }
        catch (Exception ex) { Say(TaskManager.Explain(ex), Level.Bad); return; }
        finally { busy = false; if (!closing.IsCancellationRequested) ShowSelected(); }
        await LoadAsync();
    }

    private async Task RunAsync()
    {
        if (busy || Current is not { } t || !Ask($"Run this task now?\n\n{t.Name}\n\nIt runs:\n{t.Action}")) return;
        await DoAsync($"Starting {t.Name}...", () => TaskManager.Run(t.Folder, t.Name)
            ? ($"{t.Name} started. Click Refresh to see its result.", Level.Ok)
            : ($"{t.Name} did not start. Click Edit and enter the account's password again.", Level.Bad));
    }

    private async Task ToggleAsync()
    {
        if (busy || Current is not { } t) return;
        bool on = t.State == "Disabled";
        if (!Ask(on ? $"Enable this task?\n\n{t.Name}\n\nIt will run on its schedule again: {t.Schedule}" : $"Disable this task?\n\n{t.Name}\n\nIt will not run until it is enabled again."
                + (t.State == "Running" ? " The run in progress continues." : ""))) return;
        await DoAsync(on ? "Enabling..." : "Disabling...", () => { TaskManager.Enable(t.Folder, t.Name, on); return ($"{t.Name} {(on ? "enabled" : "disabled")}.", Level.Ok); });
    }
}

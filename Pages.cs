namespace ServerHub;

internal static class Period
{
    public static readonly object[] Names = { "Last hour", "Today", "Last 24 hours", "Last 7 days", "Last 30 days" };
    public static DateTime Since(int i) => i switch
    {
        0 => DateTime.Now.AddHours(-1), 1 => DateTime.Today, 2 => DateTime.Now.AddDays(-1), 3 => DateTime.Now.AddDays(-7), _ => DateTime.Now.AddDays(-30)
    };
}

/// <summary>Windows event logs and log files as a table instead of text files.</summary>
internal sealed class LogsPage : UserControl
{
    private readonly ComboBox source = Ui.Combo(230), period = Ui.Combo(120, Period.Names), level = Ui.Combo(125, "Problems only", "All entries");
    private readonly TextBox search, full = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, BackColor = Color.White, Font = new Font("Consolas", 9.5f), PlaceholderText = "Select a row to see the full message" };
    private readonly Table table = new(1, ("Time", 160), ("Level", 85), ("Source", 190), ("ID", 70), ("Message", 0));
    private readonly Label status = Ui.Text("", 9f, false, Ui.TextMuted);
    private readonly CancellationToken closing;
    private CancellationTokenSource? running;
    private List<LogRow> rows = new();
    private bool opened;

    public LogsPage(CancellationToken closing)
    {
        this.closing = closing;
        period.SelectedIndex = 1;
        search = Ui.Search("Search", ShowRows, 150);
        source.DropDownWidth = Ui.S(420);
        table.SelectionChanged += (_, _) => full.Text = (table.Selected?.Tag as LogRow)?.Message.ReplaceLineEndings("\r\n") ?? "";

        var bar = Ui.Bar(source, period, level, search, Ui.Button("Refresh", true, async () => await LoadAsync()), Ui.Button("Open File", false, OpenFile),
            Ui.Button("Export CSV", false, () => MainForm.ExportCsv(this, "logs", new[] { "Time", "Level", "Source", "ID", "Message" },
                table.Data.Select(r => r with { Cells = Cells((LogRow)r.Tag!) }))));
        var page = MainForm.Stack("Server Logs", bar, status, new Card(table), new Card(full, Ui.S(10)));
        page.RowStyles[2] = new RowStyle(SizeType.AutoSize);
        page.RowStyles[3] = new RowStyle(SizeType.Percent, 70);
        page.RowStyles[4] = new RowStyle(SizeType.Percent, 30);
        page.Dock = DockStyle.Fill;
        Controls.Add(page);
    }

    public async void Opened()
    {
        if (opened) return;
        opened = true;
        source.Items.AddRange(LogReader.Sources().ToArray<object>());
        source.SelectedIndex = 0;
        foreach (var c in new[] { source, period, level }) c.SelectedIndexChanged += async (_, _) => await LoadAsync();
        await LoadAsync();
    }

    private async void OpenFile()
    {
        using var dlg = new OpenFileDialog { Filter = "Log files|*.log;*.txt;*.err|All files|*.*" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var item = new LogSource("File: " + Path.GetFileName(dlg.FileName), null, dlg.FileName);
        if (source.Items.IndexOf(item) < 0) source.Items.Add(item);
        if (Equals(source.SelectedItem, item)) await LoadAsync(); else source.SelectedItem = item;
    }

    private async Task LoadAsync()
    {
        if (source.SelectedItem is not LogSource s) return;
        running?.Cancel();                                // a newer choice replaces the older one
        using var mine = CancellationTokenSource.CreateLinkedTokenSource(closing);
        running = mine;
        var since = Period.Since(period.SelectedIndex);
        bool problems = level.SelectedIndex == 0;
        status.Text = "Reading...";
        table.Loading = true;
        try
        {
            var token = mine.Token;
            var data = await Task.Run(() => s.EventLog != null ? LogReader.ReadEvents(s.EventLog, since, problems, token) : LogReader.ReadFile(s.File!, since, problems), token);
            if (running != mine || closing.IsCancellationRequested) return;
            rows = data;
            table.Loading = false;
            ShowRows();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (running != mine || closing.IsCancellationRequested) return;
            status.Text = "Could not read this log.";
            table.SetRows(Array.Empty<Row>(), ex.Message);
        }
        finally { if (running == mine) running = null; }
    }

    private static string[] Cells(LogRow r) => new[] { Ui.Date(r.Time), r.Level, r.Source, r.Id, r.Message };

    private void ShowRows()
    {
        if (table.Loading) return;
        string find = search.Text.Trim();
        var list = rows.Where(r => find == "" || r.Message.Contains(find, StringComparison.OrdinalIgnoreCase) || r.Source.Contains(find, StringComparison.OrdinalIgnoreCase) || r.Id == find)
            .Select(r => new Row(Cells(r), r.Level switch { "Critical" or "Error" or "Failure" => Level.Bad, "Warning" => Level.Warn, _ => null }, r)).ToList();
        table.SetRows(list, "No entries for this period and filter.");
        status.Text = $"Entries: {list.Count:N0}" + (rows.Count >= LogReader.MaxRows ? $" (newest {LogReader.MaxRows:N0} only, choose a shorter period to see others)" : "");
    }
}

/// <summary>Who is signed in now, and what users did on this server.</summary>
internal sealed class ActivityPage : UserControl
{
    private readonly ComboBox who = Ui.Combo(150, "Other users", "Everyone"), period = Ui.Combo(130, Period.Names), kind = Ui.Combo(170, "All activity", "Sign-ins only", "Needs review");
    private readonly TextBox search;
    private readonly Table now = new(1, ("Signed-in user", 0), ("State", 120), ("From", 150), ("Computer", 170), ("Signed in", 170), ("Last active", 170));
    private readonly Table history = new(2, ("Time", 160), ("User", 230), ("Action", 180), ("From", 150), ("Detail", 0));
    private readonly Label status = Ui.Text("", 9f, false, Ui.TextMuted);
    private readonly CancellationToken closing;
    private List<SessionRow> sessions = new();
    private List<ActivityRow> rows = new();
    private List<string> problems = new();
    private bool opened, loading, again;

    public ActivityPage(CancellationToken closing)
    {
        this.closing = closing;
        period.SelectedIndex = 3;
        search = Ui.Search("Search user, IP or action", ShowRows);
        var bar = Ui.Bar(who, period, kind, search, Ui.Button("Refresh", true, async () => await LoadAsync()),
            Ui.Button("Export CSV", false, () => MainForm.ExportCsv(this, "user_activity", new[] { "Time", "User", "Action", "From", "Detail" }, history.Data)));
        var page = MainForm.Stack("User Activity", bar, status, new Card(now), new Card(history));
        page.RowStyles[2] = new RowStyle(SizeType.AutoSize);
        page.RowStyles[3] = new RowStyle(SizeType.Percent, 30);
        page.RowStyles[4] = new RowStyle(SizeType.Percent, 70);
        page.Dock = DockStyle.Fill;
        Controls.Add(page);
        who.SelectedIndexChanged += (_, _) => ShowRows();
        kind.SelectedIndexChanged += (_, _) => ShowRows();
        period.SelectedIndexChanged += async (_, _) => await LoadAsync();
    }

    public async void Opened()
    {
        if (opened) return;
        opened = true;
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        if (loading) { again = true; return; }
        loading = true;
        try
        {
            do
            {
                again = false;
                status.Text = "Reading...";
                now.Loading = history.Loading = true;
                var since = Period.Since(period.SelectedIndex);
                var found = new List<string>();
                var (s, a) = await Task.Run(() =>
                {
                    var list = new List<SessionRow>();
                    try { list = Native.Sessions(); } catch (Exception ex) { found.Add("Signed-in users: " + ex.Message); }
                    return (list, LogReader.ReadActivity(since, found, closing));
                });
                (sessions, rows, problems) = (s, a, found);
            } while (again && !closing.IsCancellationRequested);
            if (closing.IsCancellationRequested) return;
            now.Loading = history.Loading = false;
            ShowRows();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) 
        {
            if (closing.IsCancellationRequested) return;
            status.Text = "Could not read activity.";
            now.SetRows(Array.Empty<Row>(), ex.Message);
            history.SetRows(Array.Empty<Row>(), ex.Message);
        }
        finally { loading = false; }
    }

    private static bool IsMe(string user) => user[(user.LastIndexOf('\\') + 1)..].Equals(Environment.UserName, StringComparison.OrdinalIgnoreCase);

    private void ShowRows()
    {
        if (now.Loading) return;
        bool others = who.SelectedIndex == 0;
        string find = search.Text.Trim();
        now.SetRows(sessions.Where(s => !others || !IsMe(s.User))
            .Select(s => new Row(new[] { s.User, s.State, s.From, s.Computer, Ui.Date(s.SignedIn), Ui.Date(s.LastInput) }, s.State == "Active" ? Level.Ok : null)).ToList(),
            others ? "No other user is signed in now." : "No user is signed in now.");

        var list = rows.Where(r => (!others || !IsMe(r.User))
            && (kind.SelectedIndex == 0 || (kind.SelectedIndex == 2 ? r.Alert : r.Action is "Signed in" or "Signed out" or "Disconnected" or "Reconnected" or "Failed sign-in"))
            && (find == "" || $"{r.User} {r.Action} {r.From} {r.Detail}".Contains(find, StringComparison.OrdinalIgnoreCase)))
            .Select(r => new Row(new[] { Ui.Date(r.Time), r.User, r.Action, r.From, r.Detail }, r.Alert ? Level.Bad : null)).ToList();
        history.SetRows(list, "No activity for this period and filter.");
        status.Text = $"Activities: {list.Count:N0}" + (problems.Count > 0 ? ". Could not read " + string.Join("; ", problems) : "");
    }
}

/// <summary>Finds the latest version in JTKMS > Server Hub and installs it.</summary>
internal sealed class UpdatePage : UserControl
{
    private readonly Label state = Ui.Text("Checking...", 13f, true), notes = Ui.Text("", 10f);
    private readonly SkeletonLines skeleton = new();
    private readonly ProgressBar bar = new() { Visible = false, Height = Ui.S(16), Width = Ui.S(420), Margin = new Padding(0, Ui.S(16), 0, 0) };
    private readonly Button check, install;
    private readonly Action<bool, bool> connection;
    private UpdateInfo? info;
    private bool busy;

    public UpdatePage(Action<bool, bool> connection)
    {
        this.connection = connection;
        check = Ui.Button("Check Again", false, async () => await CheckAsync(false));
        install = Ui.Button("Update Now", true, async () => await InstallAsync());
        install.Visible = false;
        notes.Margin = new Padding(0, Ui.S(10), 0, Ui.S(18));
        notes.MaximumSize = new Size(Ui.S(760), 0);

        var box = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = Color.White };
        box.Controls.AddRange(new Control[] { state, skeleton, notes, Ui.Bar(install, check), bar });
        var page = MainForm.Stack("Check for Updates", null, new Card(box, Ui.S(22)));
        page.Dock = DockStyle.Fill;
        Controls.Add(page);
    }

    public async Task CheckAsync(bool ask)
    {
        if (busy) return;
        SetBusy(true);
        state.Text = "Checking...";
        notes.Text = "";
        notes.Visible = install.Visible = false;
        skeleton.Loading = true;
        try
        {
            info = await Updater.CheckAsync();
            if (IsDisposed) return;
            connection(true, info.Available);
            state.Text = info.Available ? $"Version {info.LatestVersion} is available" + (info.IsMandatory ? " (required)" : "") : "ServerHub is up to date";
            notes.Text = $"You have version {Updater.CurrentVersion}." + (info.Available && !string.IsNullOrWhiteSpace(info.Description) ? "\n\nWhat's new\n" + info.Description!.Trim() : "");
            if (info.Problem != null)
                notes.Text += $"\n\nChecked with {info.Server}, because the first address did not answer:\n{info.Problem}"
                    + (info.Available && !info.CanInstall ? "\n\nFix https to update from here, or install the new version by hand." : "");
            install.Visible = info.CanInstall;
        }
        catch (Exception ex)
        {
            if (IsDisposed) return;
            info = null;
            connection(false, false);
            state.Text = "Could not check for updates";
            notes.Text = Updater.Explain(ex);
        }
        finally
        {
            if (!IsDisposed)
            {
                skeleton.Loading = false;
                notes.Visible = true;
                SetBusy(false);
            }
        }

        // Never closes ServerHub when the user says No, even if required: it may be needed to fix the server
        if (ask && info is { CanInstall: true } && MessageBox.Show(FindForm(),
                $"ServerHub {info.LatestVersion} is available. You have {Updater.CurrentVersion}." + (info.IsMandatory ? "\nThis update is required." : "") + "\n\nUpdate now? ServerHub will close and reopen.",
                "ServerHub", MessageBoxButtons.YesNo, info.IsMandatory ? MessageBoxIcon.Warning : MessageBoxIcon.Question) == DialogResult.Yes)
            await InstallAsync();
    }

    private async Task InstallAsync()
    {
        if (busy || info is not { CanInstall: true }) return;
        SetBusy(true);
        bar.Value = 0;
        bar.Visible = true;
        state.Text = $"Downloading version {info.LatestVersion}...";
        try
        {
            string file = await Updater.DownloadAsync(info, new Progress<int>(p => { if (!IsDisposed) bar.Value = Math.Clamp(p, 0, 100); }));
            if (IsDisposed) return;
            state.Text = "Installing...";
            Updater.Install(file);
            Application.Exit();
        }
        catch (Exception ex)
        {
            if (IsDisposed) return;
            state.Text = "Update failed";
            notes.Text = Updater.Explain(ex);
            bar.Visible = false;
            SetBusy(false);
        }
    }

    private void SetBusy(bool on) { busy = on; check.Enabled = install.Enabled = !on; }
}

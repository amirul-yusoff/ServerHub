namespace ServerHub;

/// <summary>New task and Edit task.</summary>
internal sealed class TaskEditor : Form
{
    private static readonly (PlanKind Kind, string Text)[] Plans =
    {
        (PlanKind.Daily, "Every day"), (PlanKind.Weekly, "Every week"), (PlanKind.Monthly, "Every month"), (PlanKind.Repeat, "Repeat all day"),
        (PlanKind.Once, "One time"), (PlanKind.Startup, "When the server starts"), (PlanKind.None, "No schedule (run by hand)"),
    };
    private static readonly (RunAsKind Kind, string Text)[] Users =
    {
        (RunAsKind.System, "SYSTEM (no password)"), (RunAsKind.User, "A user account (needs password)"), (RunAsKind.ManagedAccount, "Managed service account, gMSA (no password)"),
        (RunAsKind.SignedIn, "A user, only while signed in"), (RunAsKind.LocalService, "LOCAL SERVICE"), (RunAsKind.NetworkService, "NETWORK SERVICE"),
    };

    private readonly TaskForm? old;
    private readonly Func<TaskForm, string, Task> save;
    private readonly List<PlanKind> planKinds = Plans.Select(p => p.Kind).ToList();
    private readonly List<RunAsKind> userKinds = Users.Select(u => u.Kind).ToList();

    private readonly TextBox name = Box(), description = Box(), program = Box(), arguments = Box(), startIn = Box(), account = Box(), password = Box();
    private readonly ComboBox plan = Ui.Combo(230, Plans.Select(p => p.Text).ToArray<object>()), user = Ui.Combo(330, Users.Select(u => u.Text).ToArray<object>());
    private readonly ComboBox day = Ui.Combo(110, Enumerable.Range(1, 28).Select(d => (object)("Day " + d)).Append("Last day").ToArray()), every = Ui.Combo(120, Plan.Repeats.Select(r => (object)Plan.EveryText(r)).ToArray());
    private readonly DateTimePicker time = Picker("HH:mm:ss", 100, true), date = Picker("dd/MM/yyyy", 130, false);
    private readonly CheckBox[] week = new[] { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" }.Select(d => Check(d)).ToArray();
    private readonly CheckBox highest = Check("Run with highest privileges"), catchUp = Check("If a run is missed, run it as soon as possible");
    private readonly Label at = Ui.Text("at"), accountLabel = Ui.Text("Account"), passwordLabel = Ui.Text("Password"), error = Ui.Text("", 9.5f, false, Ui.Red), note = Ui.Text("", 9f, false, Ui.TextMuted);
    private readonly FlowLayoutPanel days;
    private readonly Button ok, cancel, browse;
    private bool busy;

    /// <param name="old">Null for a new task.</param>
    /// <param name="save">Saves the task. When it throws, the form stays open and shows why.</param>
    public TaskEditor(TaskForm? old, Func<TaskForm, string, Task> save)
    {
        (this.old, this.save) = (old, save);
        Text = old == null ? "New Task" : "Edit Task";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = MaximizeBox = ShowInTaskbar = false;
        BackColor = Color.White;
        AutoScaleMode = AutoScaleMode.None;                // sizes already use Ui.S()
        Font = Ui.Font(9.5f);

        if (old?.Plan.Kind == PlanKind.Custom) { planKinds.Insert(0, PlanKind.Custom); plan.Items.Insert(0, "Keep the current schedule"); }
        if (old?.RunAs == RunAsKind.Group) { userKinds.Insert(0, RunAsKind.Group); user.Items.Insert(0, "Group: " + old.Account); }
        if (old?.RunAs == RunAsKind.NoPassword) { userKinds.Insert(0, RunAsKind.NoPassword); user.Items.Insert(0, "A user, password not stored"); }

        password.UseSystemPasswordChar = true;
        account.PlaceholderText = @"DS\name";
        program.PlaceholderText = @"C:\script\backup.bat";
        startIn.PlaceholderText = "Optional folder";
        browse = Ui.Button("Browse", false, Browse);
        browse.Margin = new Padding(Ui.S(8), 0, 0, 0);
        at.Margin = new Padding(0, 0, Ui.S(8), 0);
        ok = Ui.Button(old == null ? "Create Task" : "Save Changes", true, async () => await SaveAsync());
        cancel = Ui.Button("Cancel", false, () => { });
        cancel.DialogResult = DialogResult.Cancel;
        AcceptButton = ok;
        CancelButton = cancel;

        var grid = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Location = new Point(Ui.S(20), Ui.S(16)), Width = Ui.S(600) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Ui.S(100)));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Ui.S(500)));
        void Row(object label, Control field)
        {
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            field.Margin = new Padding(0, Ui.S(5), 0, Ui.S(5));
            if (field is TextBox) field.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            grid.Controls.Add(label as Label ?? Ui.Text((string)label), 0, grid.RowCount);
            grid.Controls.Add(field, 1, grid.RowCount++);
        }
        grid.RowCount = 0;
        program.Width = Ui.S(400);
        days = Line(week);
        Row("Name", name);
        Row("Description", description);
        Row("Program", Line(program, browse));
        Row("Arguments", arguments);
        Row("Start in", startIn);
        Row("Schedule", Line(plan, every, day, date, at, time));
        Row("", days);
        Row("Run as", Line(user));
        Row(accountLabel, account);
        Row(passwordLabel, password);
        Row("", highest);
        Row("", catchUp);
        Row("", note);
        Row("", error);
        Row("", Line(ok, cancel));
        note.MaximumSize = error.MaximumSize = new Size(Ui.S(495), 0);
        Controls.Add(grid);
        void Fit() => ClientSize = new Size(Ui.S(640), grid.Bottom + Ui.S(12));
        grid.SizeChanged += (_, _) => Fit();
        Fit();

        Fill();
        plan.SelectedIndexChanged += (_, _) => ShowFields();
        user.SelectedIndexChanged += (_, _) => ShowFields();
        ShowFields();
        if (old != null) ActiveControl = password.Visible || old.RunAs == RunAsKind.User ? password : description;
        FormClosing += (_, e) => e.Cancel = busy;          // wait for Windows to answer
        FormClosed += (_, _) => password.Clear();
    }

    private static TextBox Box() => new() { Font = Ui.Font(9.5f), Anchor = AnchorStyles.Left };
    private static CheckBox Check(string text) => new() { Text = text, AutoSize = true, Font = Ui.Font(9.5f), Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, Ui.S(6), 0) };
    private static DateTimePicker Picker(string format, int width, bool upDown) => new() { Format = DateTimePickerFormat.Custom, CustomFormat = format, ShowUpDown = upDown, Width = Ui.S(width), Font = Ui.Font(9.5f), Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, Ui.S(8), 0) };
    private static FlowLayoutPanel Line(params Control[] items)
    {
        var p = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false };
        p.Controls.AddRange(items);
        return p;
    }

    private PlanKind PlanNow => planKinds[plan.SelectedIndex];
    private RunAsKind UserNow => userKinds[user.SelectedIndex];

    private void Fill()
    {
        var f = old ?? new TaskForm("", "", "", "", "", new Plan(PlanKind.Daily, DateTime.Today.AddHours(23)), RunAsKind.System, "", true, false);
        name.Text = f.Name;
        name.ReadOnly = old != null;                       // Windows cannot rename a task
        description.Text = f.Description;
        program.Text = f.Program;
        arguments.Text = f.Arguments;
        startIn.Text = f.StartIn;
        program.ReadOnly = arguments.ReadOnly = startIn.ReadOnly = !f.CanEditProgram;
        browse.Enabled = f.CanEditProgram;
        plan.SelectedIndex = planKinds.IndexOf(f.Plan.Kind);
        user.SelectedIndex = userKinds.IndexOf(f.RunAs);
        account.Text = f.RunAs == RunAsKind.Group ? "" : f.Account;
        highest.Checked = f.Highest;
        catchUp.Checked = f.CatchUp;
        if (f.Plan.Start != default) { time.Value = DateTime.Today + f.Plan.Start.TimeOfDay; date.Value = f.Plan.Start.Date; }
        for (int i = 0; i < 7; i++) week[i].Checked = (f.Plan.Days & (1 << i)) != 0;
        day.SelectedIndex = f.Plan.Kind == PlanKind.Monthly && f.Plan.Day == 0 ? 28 : Math.Max(0, f.Plan.Day - 1);
        every.SelectedIndex = Math.Max(0, Array.IndexOf(Plan.Repeats, f.Plan.Every));
    }

    private void ShowFields()
    {
        var p = PlanNow;
        var u = UserNow;
        time.Visible = at.Visible = p is PlanKind.Daily or PlanKind.Weekly or PlanKind.Monthly or PlanKind.Repeat or PlanKind.Once;
        at.Text = p == PlanKind.Repeat ? "counted from" : "at";
        every.Visible = p == PlanKind.Repeat;
        day.Visible = p == PlanKind.Monthly;
        date.Visible = p == PlanKind.Once;
        days.Visible = p == PlanKind.Weekly;
        account.Visible = accountLabel.Visible = u is RunAsKind.User or RunAsKind.ManagedAccount or RunAsKind.SignedIn or RunAsKind.NoPassword;
        password.Visible = passwordLabel.Visible = u == RunAsKind.User;

        var notes = new List<string>();
        if (old is { CanEditProgram: false }) notes.Add("This task has several actions, or one that is not a program, so what it runs can only be changed in Windows Task Scheduler.");
        if (u == RunAsKind.User) notes.Add("The password goes straight to Windows. ServerHub does not save it." + (old != null ? " Windows needs it again for every change." : ""));
        if (u is RunAsKind.System or RunAsKind.LocalService or RunAsKind.NetworkService && old != null && old.RunAs != u) notes.Add("This account may not have the same access to network folders and databases as the account used before.");
        note.Text = string.Join("\n", notes);
        note.Visible = notes.Count > 0;
        error.Visible = error.Text != "";
    }

    private void Browse()
    {
        using var dlg = new OpenFileDialog { Filter = "Programs and scripts|*.exe;*.bat;*.cmd;*.ps1;*.vbs|All files|*.*" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        if (Path.GetExtension(dlg.FileName).Equals(".ps1", StringComparison.OrdinalIgnoreCase))
        {
            program.Text = "powershell.exe";               // a .ps1 cannot be started by itself
            arguments.Text = $"-NoProfile -ExecutionPolicy Bypass -File \"{dlg.FileName}\"";
        }
        else program.Text = dlg.FileName;
        if (startIn.Text.Trim() == "") startIn.Text = Path.GetDirectoryName(dlg.FileName) ?? "";
    }

    /// <summary>What was typed. Throws a message for the user when something is missing.</summary>
    internal TaskForm Read()
    {
        static Exception Stop(string text) => new InvalidOperationException(text);
        string n = name.Text.Trim(), exe = program.Text.Trim().Trim('"').Trim(), folder = startIn.Text.Trim().Trim('"').Trim(), who = account.Text.Trim();
        if (n == "") throw Stop("Type a name for the task.");
        if (old == null && (n.IndexOfAny("\\/:*?\"<>|".ToCharArray()) >= 0 || n.EndsWith('.'))) throw Stop("The name cannot contain \\ / : * ? \" < > | or end with a dot.");
        if (exe == "" && old is not { CanEditProgram: false }) throw Stop("Choose the program or script to run.");
        if (exe.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)) throw Stop("Use Browse to choose a .ps1 script. Windows runs it with powershell.exe.");

        var clock = time.Value.TimeOfDay;
        clock = new TimeSpan(clock.Hours, clock.Minutes, clock.Seconds);
        int mask = Enumerable.Range(0, 7).Where(i => week[i].Checked).Sum(i => 1 << i);
        var today = DateTime.Today + clock;
        var p = PlanNow switch
        {
            PlanKind.Weekly => mask == 0 ? throw Stop("Choose at least one day of the week.") : new Plan(PlanKind.Weekly, today, mask),
            PlanKind.Monthly => new Plan(PlanKind.Monthly, today, Day: day.SelectedIndex == 28 ? 0 : day.SelectedIndex + 1),
            PlanKind.Repeat => new Plan(PlanKind.Repeat, today, Every: Plan.Repeats[every.SelectedIndex]),
            PlanKind.Once => new Plan(PlanKind.Once, date.Value.Date + clock),
            PlanKind.Daily => new Plan(PlanKind.Daily, today),
            var other => new Plan(other)
        };
        if (p.Kind == PlanKind.Once && p.Start <= DateTime.Now && !(old != null && p.SameAs(old.Plan))) throw Stop("Choose a date and time that is still to come.");

        var u = UserNow;
        if (account.Visible)
        {
            if (who == "") throw Stop("Type the account that runs the task.");
            if (u == RunAsKind.ManagedAccount && !who.EndsWith('$')) throw Stop("The name of a managed service account ends with $, for example DS\\svc_backup$.");
            if (u == RunAsKind.User && password.Text == "") throw Stop("Type the password of this account.");
        }
        else who = u == RunAsKind.Group ? old!.Account : "";
        // Text that cannot be edited goes back exactly as it was
        bool can = old?.CanEditProgram ?? true;
        return new TaskForm(n, description.Text.Trim(), can ? exe : old!.Program, can ? arguments.Text.Trim() : old!.Arguments, can ? folder : old!.StartIn, p, u, who, highest.Checked, catchUp.Checked) { CanEditProgram = can };
    }

    private async Task SaveAsync()
    {
        if (busy) return;
        try
        {
            var f = Read();
            string missing = f.CanEditProgram ? Missing(f) : "";
            if (missing != "" && MessageBox.Show(this, missing + "\n\nSave anyway?", "ServerHub", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            SetBusy(true);
            ShowError("");
            string secret = password.Text;
            await Task.Run(async () =>
            {
                if (f.Account != "" && f.RunAs != RunAsKind.Group) f = f with { Account = Accounts.Check(f.Account) };
                await save(f, secret);
            });
            SetBusy(false);
            DialogResult = DialogResult.OK;
        }
        catch (Exception ex) { SetBusy(false); ShowError(TaskManager.Explain(ex)); }
    }

    private static string Missing(TaskForm f)
    {
        string exe = Environment.ExpandEnvironmentVariables(f.Program), folder = Environment.ExpandEnvironmentVariables(f.StartIn);
        // Network folders can be visible to the task's account only, so they are not checked
        if (Path.IsPathFullyQualified(exe) && !exe.StartsWith(@"\\") && !File.Exists(exe)) return "This program was not found:\n" + exe;
        if (folder != "" && !folder.StartsWith(@"\\") && !Directory.Exists(folder)) return "This \"Start in\" folder was not found:\n" + folder;
        return "";
    }

    private void ShowError(string text) { error.Text = text; error.Visible = text != ""; }
    private void SetBusy(bool on) { busy = on; ok.Enabled = cancel.Enabled = !on; UseWaitCursor = on; }
}

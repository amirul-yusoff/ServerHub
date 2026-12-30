using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace ServerHub;

internal enum Role { Physical, HyperVHost, VeeamServer, Vm }

/// <summary>A virtual machine on this Hyper-V host.</summary>
internal sealed class VmRow
{
    public string Name { get; set; } = "";
    public string State { get; set; } = "";
    public int Cpu { get; set; }
    public int Cores { get; set; }
    public long Memory { get; set; }
    public long Uptime { get; set; }
    public long Disk { get; set; }
    public int Checkpoints { get; set; }
    public DateTime? OldestCheckpoint { get; set; }
}

/// <summary>Latest Veeam backup of one VM. Times are UTC.</summary>
internal sealed class BackupRow
{
    public string Vm { get; set; } = "";
    public DateTime? Latest { get; set; }
    public string? Type { get; set; }
    public int Points { get; set; }
    public bool HasJob { get; set; }
    public string? JobResult { get; set; }
    public DateTime? JobRun { get; set; }
}

internal sealed class BackupList
{
    public string Server { get; set; } = "";
    public DateTime Collected { get; set; }
    public List<BackupRow> Vms { get; set; } = new();
}

/// <summary>VM or physical, read from the registry (instant).</summary>
internal sealed record ServerKind(Role Role, string Text, string VmName, string Host)
{
    public static ServerKind Detect()
    {
        string maker, model, vm = "", host = "";
        using (var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS"))
            (maker, model) = ((k?.GetValue("SystemManufacturer") as string ?? "").Trim(), (k?.GetValue("SystemProductName") as string ?? "").Trim());
        using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Virtual Machine\Guest\Parameters"))
            if (k != null) (vm, host) = (k.GetValue("VirtualMachineName") as string ?? "", k.GetValue("PhysicalHostName") as string ?? "");

        if (IsVirtual(maker, model))
            return new ServerKind(Role.Vm, host != "" ? "VM on " + host : $"VM ({maker} {model})", vm != "" ? vm : Environment.MachineName, host);

        string name = $"Physical ({maker} {model})".Replace("( ", "(").Replace(" )", ")");
        if (HasService("VeeamBackupSvc")) return new ServerKind(Role.VeeamServer, name + ", Veeam backup server", "", "");
        return HasService("vmms") ? new ServerKind(Role.HyperVHost, name + ", Hyper-V host", "", "") : new ServerKind(Role.Physical, name, "", "");
    }

    internal static bool IsVirtual(string maker, string model) =>
        model.Contains("Virtual", StringComparison.OrdinalIgnoreCase) || model.Contains("KVM", StringComparison.OrdinalIgnoreCase)
        || new[] { "VMware", "QEMU", "Xen", "innotek" }.Any(v => maker.StartsWith(v, StringComparison.OrdinalIgnoreCase));

    private static bool HasService(string name)
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name);
        return k != null;
    }
}

internal sealed class VmReport
{
    public ServerKind Kind = null!;
    public List<VmRow> Vms = new();
    public BackupList? Backups;                 // null = backup details are not available
    public string Note = "";
    public List<Finding> Findings = new();

    public BackupRow? BackupOf(string vm) => Backups?.Vms.FirstOrDefault(b => b.Vm.Equals(vm, StringComparison.OrdinalIgnoreCase));

    /// <summary>Latest backup of this VM, for the dashboard.</summary>
    public string LatestText => Backups == null ? "Not available: " + Note : BackupOf(Kind.VmName)?.Latest is { } t
        ? $"{Ui.Date(t.ToLocalTime())} ({VmReader.Age(t)} ago)" : "No Veeam backup found";
}

internal static class VmReader
{
    public static async Task<VmReport> ReadAsync(ServerKind kind, CancellationToken stop)
    {
        var r = new VmReport { Kind = kind };
        var problems = new List<string>();

        if (kind.Role == Role.HyperVHost)
            try { r.Vms = await Scripts.HyperVAsync(stop); }
            catch (Exception ex) when (!stop.IsCancellationRequested) { problems.Add("Hyper-V: " + ex.Message); }

        if (kind.Role == Role.VeeamServer)
            try { r.Backups = await Scripts.VeeamAsync(stop); }
            catch (Exception ex) when (!stop.IsCancellationRequested) { problems.Add("Veeam: " + ex.Message); }
        else if (kind.Role != Role.Physical)
            try { r.Backups = await BackupApi.GetAsync(stop); }
            catch (Exception ex) when (!stop.IsCancellationRequested) { problems.Add(Updater.Explain(ex)); }

        r.Note = string.Join(" ", problems);
        Evaluate(r, DateTime.UtcNow);
        return r;
    }

    public static string Age(DateTime utc) => Ui.Span(DateTime.UtcNow > utc ? DateTime.UtcNow - utc : TimeSpan.Zero);

    public static Level LevelOf(BackupRow? b, DateTime now) => b?.Latest is not { } t || (now - t).TotalDays > ApiConfig.BackupBadDays ? Level.Bad
        : (now - t).TotalDays > ApiConfig.BackupWarnDays || b.JobResult == "Failed" ? Level.Warn : Level.Ok;

    internal static void Evaluate(VmReport r, DateTime now)
    {
        foreach (var v in r.Vms.Where(v => v.OldestCheckpoint is { } t && (now - t).TotalDays > ApiConfig.CheckpointWarnDays))
            r.Findings.Add(new Finding(Level.Warn, "Old VM checkpoint", $"{v.Name}: {v.Checkpoints} checkpoint(s), oldest {Ui.Date(v.OldestCheckpoint!.Value.ToLocalTime())}. It keeps growing on the host drive."));

        if (r.Kind.Role != Role.Physical && r.Backups == null && r.Note != "" && r.Kind.Role != Role.Vm)
            r.Findings.Add(new Finding(Level.Warn, "VM or backup details not complete", r.Note));
        if (r.Backups == null) return;

        if ((now - r.Backups.Collected).TotalHours > ApiConfig.BackupListMaxHours)
            r.Findings.Add(new Finding(Level.Warn, "Backup list is not updated", $"{r.Backups.Server} last sent it {Ui.Date(r.Backups.Collected.ToLocalTime())}. Newer backups may exist."));

        // On the Veeam server, VMs without a job are old or retired: listed, but not a problem
        var names = r.Kind.Role switch
        {
            Role.Vm => new List<string> { r.Kind.VmName },
            Role.HyperVHost => r.Vms.Select(v => v.Name).ToList(),
            _ => r.Backups.Vms.Where(b => b.HasJob).Select(b => b.Vm).ToList()
        };
        foreach (string name in names)
        {
            var b = r.BackupOf(name);
            var level = LevelOf(b, now);
            if (level == Level.Ok) continue;
            r.Findings.Add(b?.Latest is not { } t ? new Finding(level, "No Veeam backup", $"{name} has no restore point in Veeam.")
                : (now - t).TotalDays > ApiConfig.BackupWarnDays ? new Finding(level, "Veeam backup is old", $"{name}: latest backup {Ui.Date(t.ToLocalTime())} ({Ui.Span(now - t)} ago)")
                : new Finding(level, "Last Veeam job failed", $"{name}: latest good backup {Ui.Date(t.ToLocalTime())}"));
        }
    }
}

/// <summary>Hyper-V and Veeam are read with their own PowerShell commands. Nothing is changed.</summary>
internal static class Scripts
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Use only single quotes in these scripts
    internal const string HyperV = @"
$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'; $WarningPreference = 'SilentlyContinue'
try {
    Import-Module Hyper-V
    $list = foreach ($v in @(Get-VM)) {
        $disk = [long]0
        try {
            foreach ($d in @($v.HardDrives)) {
                $path = $d.Path
                while ($path) { $h = Get-VHD -Path $path; $disk += $h.FileSize; $path = $h.ParentPath }
            }
        } catch { }
        $cp = @(Get-VMSnapshot -VM $v | Sort-Object CreationTime)
        $old = $null; if ($cp.Count -gt 0) { $old = $cp[0].CreationTime.ToUniversalTime().ToString('o') }
        @{ name = $v.Name; state = [string]$v.State; cpu = [int]$v.CPUUsage; cores = [int]$v.ProcessorCount; memory = [long]$v.MemoryAssigned
           uptime = [long]$v.Uptime.TotalSeconds; disk = $disk; checkpoints = $cp.Count; oldestCheckpoint = $old }
    }
    [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
    [Console]::Out.Write('<<<SH' + (ConvertTo-Json @{ vms = @($list) } -Depth 4 -Compress) + 'SH>>>')
} catch { [Console]::Error.Write('SHERR:' + $_.Exception.Message); exit 1 }";

    internal const string Veeam = @"
$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'; $WarningPreference = 'SilentlyContinue'
try {
    Import-Module Veeam.Backup.PowerShell -DisableNameChecking
    $map = @{}
    function Get-Row($n) {
        if (-not $map.ContainsKey($n)) { $map[$n] = @{ vm = $n; latest = $null; type = ''; points = 0; hasJob = $false; jobResult = ''; jobRun = $null } }
        $map[$n]
    }
    foreach ($p in @(Get-VBRRestorePoint)) {
        $n = [string]$p.VmName; if (-not $n) { $n = [string]$p.Name }
        if (-not $n -or $p.IsCorrupted) { continue }
        $r = Get-Row $n
        $r.points++
        if ($null -eq $r.latest -or $p.CreationTime -gt $r.latest) { $r.latest = $p.CreationTime; $r.type = [string]$p.Type }
    }
    foreach ($j in @(Get-VBRJob | Where-Object { [string]$_.JobType -eq 'Backup' })) {
        $names = @(); $result = ''; $run = $null
        try { $names = @(Get-VBRJobObject -Job $j | ForEach-Object { [string]$_.Name } | Where-Object { $_ }) } catch { }
        if ($names.Count -eq 0) { $names = @([string]$j.Name) }
        try { $result = [string]$j.GetLastResult() } catch { }
        try { $s = $j.FindLastSession(); if ($s) { $run = $s.CreationTime } } catch { }
        foreach ($n in $names) { $r = Get-Row $n; $r.hasJob = $true; $r.jobResult = $result; $r.jobRun = $run }
    }
    foreach ($r in $map.Values) {
        foreach ($k in 'latest', 'jobRun') { if ($null -ne $r[$k]) { $r[$k] = $r[$k].ToUniversalTime().ToString('o') } }
    }
    [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
    [Console]::Out.Write('<<<SH' + (ConvertTo-Json @{ vms = @($map.Values) } -Depth 4 -Compress) + 'SH>>>')
} catch { [Console]::Error.Write('SHERR:' + $_.Exception.Message); exit 1 }";

    private sealed class VmList { public List<VmRow> Vms { get; set; } = new(); }

    public static async Task<List<VmRow>> HyperVAsync(CancellationToken stop) =>
        JsonSerializer.Deserialize<VmList>(await RunAsync(false, HyperV, stop), Json)!.Vms.OrderBy(v => v.Name).ToList();

    public static async Task<BackupList> VeeamAsync(CancellationToken stop)
    {
        var list = JsonSerializer.Deserialize<BackupList>(await RunAsync(true, Veeam, stop), Json)!;
        list.Server = Environment.MachineName;
        list.Collected = DateTime.UtcNow;
        list.Vms = list.Vms.OrderBy(v => v.Vm).ToList();
        return list;
    }

    private static async Task<string> RunAsync(bool seven, string script, CancellationToken stop)
    {
        // Veeam 13 works only in PowerShell 7
        string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"PowerShell\7\pwsh.exe");
        if (!seven || !File.Exists(exe)) exe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");

        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
        foreach (string a in new[] { "-NoProfile", "-NonInteractive", "-Command", script }) info.ArgumentList.Add(a);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        using var p = Process.Start(info) ?? throw new InvalidOperationException("PowerShell did not start.");
        try
        {
            var output = p.StandardOutput.ReadToEndAsync(limit.Token);
            var error = p.StandardError.ReadToEndAsync(limit.Token);
            await p.WaitForExitAsync(limit.Token);
            return Extract(await output, await error);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { /* already closed */ }
            stop.ThrowIfCancellationRequested();
            throw new InvalidOperationException("No answer after 3 minutes.");
        }
    }

    internal static string Extract(string output, string error)
    {
        int from = output.IndexOf("<<<SH", StringComparison.Ordinal), to = output.LastIndexOf("SH>>>", StringComparison.Ordinal);
        if (from >= 0 && to > from) return output[(from + 5)..to];
        int at = error.IndexOf("SHERR:", StringComparison.Ordinal);
        string text = (at >= 0 ? error[(at + 6)..] : error).Trim();
        throw new InvalidOperationException(text == "" ? "PowerShell sent no result." : text.Length > 400 ? text[..400] : text);
    }
}

/// <summary>Shares the backup list through JTKMS. The Veeam server sends it, the other servers read it.</summary>
internal static class BackupApi
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly string KeyFile = Path.Combine(AppContext.BaseDirectory, "jtkms.key"), LogFile = Path.Combine(AppContext.BaseDirectory, "backup.log");

    private sealed class Answer { public bool Success { get; set; } public string? Message { get; set; } public BackupList? Data { get; set; } }

    public static bool HasKey => File.Exists(KeyFile);

    /// <summary>Only administrators and Windows can read the key file.</summary>
    public static void SaveKey(string key)
    {
        var acl = new FileSecurity();
        acl.SetAccessRuleProtection(true, false);
        foreach (var who in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(who, null), FileSystemRights.FullControl, AccessControlType.Allow));
        File.Delete(KeyFile);
        using var f = new FileInfo(KeyFile).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, acl);
        f.Write(Encoding.ASCII.GetBytes(key));
    }

    public static async Task<BackupList?> GetAsync(CancellationToken stop) =>
        (await SendAsync(HttpMethod.Get, null, stop)).Data ?? throw new InvalidOperationException("The Veeam server has not sent its backup list to JTKMS yet.");

    public static async Task PostAsync(BackupList list, CancellationToken stop) => await SendAsync(HttpMethod.Post, list, stop);

    private static async Task<Answer> SendAsync(HttpMethod method, BackupList? body, CancellationToken stop)
    {
        if (!HasKey) throw new InvalidOperationException("Click JTKMS Key to connect this server.");
        Exception? first = null;
        foreach (string server in ApiConfig.BackupServers)
        {
            try { return await SendAsync(server, method, body, stop); }
            catch (Exception ex) when (!stop.IsCancellationRequested && (first != null || ex is HttpRequestException or OperationCanceledException)) { first ??= ex; }
        }
        throw first!;
    }

    private static async Task<Answer> SendAsync(string server, HttpMethod method, BackupList? body, CancellationToken stop)
    {
        using var req = new HttpRequestMessage(method, server + ApiConfig.BackupPath);
        req.Headers.Add("Accept", "application/json");
        req.Headers.Add("X-ServerHub-Key", (await File.ReadAllTextAsync(KeyFile, stop)).Trim());
        if (body != null) req.Content = JsonContent.Create(body);
        using var res = await Http.SendAsync(req, stop);
        int code = (int)res.StatusCode;
        if (code is 401 or 403) throw new InvalidOperationException(method == HttpMethod.Get ? "JTKMS did not accept the key." : "JTKMS did not accept the key. The Veeam server needs the WRITE key.");
        if (code == 404) throw new InvalidOperationException("JTKMS does not have the backup routes yet (404).");
        if (code == 503) throw new InvalidOperationException("The backup keys are not set in the JTKMS .env file, or JTKMS is in maintenance.");
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"JTKMS answered with error {code} for the backup list.");
        return await res.Content.ReadFromJsonAsync<Answer>(stop) ?? new Answer();
    }

    /// <summary>ServerHub.exe /backup, started every hour by Task Scheduler. No window.</summary>
    public static int RunTask()
    {
        try
        {
            var list = Scripts.VeeamAsync(CancellationToken.None).GetAwaiter().GetResult();
            PostAsync(list, CancellationToken.None).GetAwaiter().GetResult();
            Log($"Sent {list.Vms.Count} VMs to JTKMS");
            return 0;
        }
        catch (Exception ex) { Log("FAILED: " + ex.Message); return 1; }
    }

    private static void Log(string text)
    {
        try
        {
            var old = File.Exists(LogFile) ? File.ReadAllLines(LogFile).TakeLast(200) : Array.Empty<string>();
            File.WriteAllLines(LogFile, old.Append($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text.ReplaceLineEndings(" ")}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the exit code still shows the result */ }
    }

    public static void CreateTask()
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (string a in new[] { "/Create", "/F", "/TN", @"ServerHub\SendBackupList", "/TR", $"\"{Environment.ProcessPath}\" /backup", "/SC", "HOURLY", "/RU", "SYSTEM", "/RL", "HIGHEST" }) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        string error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException(error.Trim());
    }
}

/// <summary>VM or physical, all VMs on a Hyper-V host, and the latest Veeam backups.</summary>
internal sealed class VmPage : UserControl
{
    private readonly Stat kindCard = new("This server"), countCard = new("Virtual machines"), backupCard = new("Latest backup"), alertCard = new("Backup status");
    private readonly Table table = new(7, ("VM", 0), ("State", 75), ("CPU", 50), ("Memory", 75), ("Running for", 100), ("Disk", 75), ("Checkpoints", 125), ("Latest backup", 135), ("Age", 95), ("Last job", 80));
    private readonly Label status = Ui.Text("", 9f, false, Ui.TextMuted);
    private readonly ServerKind kind;
    private readonly CancellationToken closing;
    private readonly Action<VmReport> loaded;
    private readonly Button key, send, hourly;
    private bool loading;

    public VmPage(ServerKind kind, CancellationToken closing, Action<VmReport> loaded)
    {
        (this.kind, this.closing, this.loaded) = (kind, closing, loaded);
        key = Ui.Button("JTKMS Key", false, AskKey);
        send = Ui.Button("Send to JTKMS", false, async () => await SendAsync());
        hourly = Ui.Button("Send Every Hour", false, Hourly);
        key.Visible = kind.Role != Role.Physical;
        send.Visible = hourly.Visible = kind.Role == Role.VeeamServer;

        var bar = Ui.Bar(Ui.Button("Refresh", true, async () => await LoadAsync()), send, hourly, key,
            Ui.Button("Export CSV", false, () => MainForm.ExportCsv(this, "vm_backup", table.Columns.Cast<DataGridViewColumn>().Select(c => c.HeaderText), table.Data)));
        status.MaximumSize = new Size(Ui.S(1000), 0);
        var page = MainForm.Stack("VM and Backup", bar, MainForm.Cards(kindCard, countCard, backupCard, alertCard), status, new Card(table));
        page.RowStyles[2] = new RowStyle(SizeType.Absolute, Ui.S(118));
        page.RowStyles[3] = new RowStyle(SizeType.AutoSize);
        page.RowStyles[4] = new RowStyle(SizeType.Percent, 100);
        page.Dock = DockStyle.Fill;
        Controls.Add(page);
    }

    public async Task LoadAsync()
    {
        if (loading) return;
        loading = true;
        status.Text = "Reading...";
        table.Loading = kindCard.Loading = countCard.Loading = backupCard.Loading = alertCard.Loading = true;
        try
        {
            var r = await Task.Run(() => VmReader.ReadAsync(kind, closing), closing);
            if (closing.IsCancellationRequested) return;
            Show(r);
            loaded(r);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (closing.IsCancellationRequested) return;
            foreach (var s in new[] { kindCard, countCard, backupCard, alertCard }) s.Set("-", "Could not read");
            table.SetRows(Array.Empty<Row>(), ex.Message);
            status.Text = "Could not read VM and backup details.";
        }
        finally { loading = false; }
    }

    private void Show(VmReport r)
    {
        var now = DateTime.UtcNow;
        var names = kind.Role switch
        {
            Role.Vm => new List<string> { kind.VmName },
            Role.HyperVHost => r.Vms.Select(v => v.Name).ToList(),
            Role.VeeamServer => r.Backups?.Vms.Select(b => b.Vm).ToList() ?? new(),
            _ => new()
        };
        var rows = names.Select(n =>
        {
            var v = r.Vms.FirstOrDefault(x => x.Name == n);
            var b = r.BackupOf(n);
            bool judge = r.Backups != null && (kind.Role != Role.VeeamServer || b!.HasJob);
            string points = v == null ? "-" : v.Checkpoints == 0 ? "None" : $"{v.Checkpoints}, {v.OldestCheckpoint?.ToLocalTime():dd/MM/yyyy}";
            return new Row(new[]
            {
                n, v?.State ?? "-", v == null ? "-" : v.Cpu + "%", v == null ? "-" : Ui.Size(v.Memory), v == null || v.Uptime == 0 ? "-" : Ui.Span(TimeSpan.FromSeconds(v.Uptime)),
                v == null || v.Disk == 0 ? "-" : Ui.Size(v.Disk), points,
                r.Backups == null ? "Not available" : b?.Latest?.ToLocalTime().ToString("dd/MM/yyyy HH:mm") ?? "No backup",
                b?.Latest is { } t ? VmReader.Age(t) : "-",
                b == null ? "-" : !b.HasJob ? "No job" : b.JobResult is null or "" or "None" ? "-" : b.JobResult
            }, judge ? VmReader.LevelOf(b, now) : null);
        }).ToList();
        table.SetRows(rows, kind.Role == Role.Physical ? "This physical server has no Hyper-V and no Veeam." : r.Note == "" ? "No VM found." : r.Note);

        kindCard.Set(kind.Role == Role.Vm ? "VM" : "Physical", kind.Text);
        if (kind.Role == Role.Vm) countCard.Set(kind.VmName, "Name in Hyper-V");
        else if (kind.Role == Role.HyperVHost && r.Vms.Count > 0)
            countCard.Set(r.Vms.Count.ToString(), $"{r.Vms.Count(v => v.State == "Running")} running, {Ui.Size(r.Vms.Sum(v => v.Memory))} RAM assigned");
        else countCard.Set(names.Count > 0 ? names.Count.ToString() : "-", names.Count > 0 ? "In Veeam" : "None found");

        var newest = names.Select(r.BackupOf).Where(b => b?.Latest != null).MaxBy(b => b!.Latest);
        backupCard.Set(newest == null ? "-" : VmReader.Age(newest.Latest!.Value) + " ago", newest == null ? "Not available" : $"{newest.Vm} {newest.Latest!.Value.ToLocalTime():dd/MM/yyyy HH:mm}");
        int bad = rows.Count(x => x.Mark == Level.Bad), warn = rows.Count(x => x.Mark == Level.Warn);
        if (r.Backups == null) alertCard.Set("-", "Not available");
        else alertCard.Set(bad + warn == 0 ? "OK" : (bad + warn) + " need attention", $"{bad} critical, {warn} warning", bad > 0 ? Level.Bad : warn > 0 ? Level.Warn : Level.Ok);

        status.Text = r.Note != "" ? r.Note : r.Backups is { } l ? $"Veeam details from {l.Server}, {Ui.Date(l.Collected.ToLocalTime())}" : "";
    }

    private async Task SendAsync()
    {
        send.Enabled = false;
        status.Text = "Reading Veeam and sending to JTKMS...";
        try
        {
            var list = await Task.Run(async () => { var l = await Scripts.VeeamAsync(closing); await BackupApi.PostAsync(l, closing); return l; }, closing);
            if (!closing.IsCancellationRequested) status.Text = $"Sent {list.Vms.Count} VMs to JTKMS at {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex) { if (!closing.IsCancellationRequested) status.Text = "Not sent. " + Updater.Explain(ex); }
        finally { if (!IsDisposed) send.Enabled = true; }
    }

    private void Hourly()
    {
        if (!BackupApi.HasKey) { status.Text = "Click JTKMS Key first."; return; }
        if (MessageBox.Show(FindForm(), "Create a Windows scheduled task that sends the backup list to JTKMS every hour?", "ServerHub", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        try { BackupApi.CreateTask(); status.Text = @"Task created: ServerHub\SendBackupList. Run it once in Task Scheduler, then check its result in Scheduled Tasks."; }
        catch (Exception ex) { status.Text = "Task not created. " + ex.Message; }
    }

    private async void AskKey()
    {
        using var f = new Form { Text = "JTKMS Key", FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false, BackColor = Color.White, AutoScaleMode = AutoScaleMode.None, ClientSize = new Size(Ui.S(480), Ui.S(150)) };
        var hint = Ui.Text(kind.Role == Role.VeeamServer ? "Paste the WRITE key from the JTKMS .env file:" : "Paste the READ key from the JTKMS .env file:");
        var box = new TextBox { UseSystemPasswordChar = true, Font = Ui.Font(9.5f), Bounds = new Rectangle(Ui.S(20), Ui.S(48), Ui.S(440), Ui.S(28)) };
        hint.Location = new Point(Ui.S(20), Ui.S(18));
        var ok = Ui.Button("Save", true, () => { });
        ok.DialogResult = DialogResult.OK;
        ok.Location = new Point(Ui.S(20), Ui.S(94));
        f.Controls.AddRange(new Control[] { hint, box, ok });
        f.AcceptButton = ok;
        if (f.ShowDialog(FindForm()) != DialogResult.OK) return;
        string text = box.Text.Trim();
        if (text.Length < 32 || !text.All(char.IsAsciiLetterOrDigit)) { status.Text = "Key not saved: it must be at least 32 letters and numbers."; return; }
        try { BackupApi.SaveKey(text); }
        catch (Exception ex) { status.Text = "Key not saved. " + ex.Message; return; }
        await LoadAsync();
        if (kind.Role == Role.VeeamServer) status.Text = "Key saved. Click Send to JTKMS to test it.";
    }
}

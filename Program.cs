namespace ServerHub;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("/backup")) return BackupApi.RunTask();      // scheduled task on the Veeam server, no window

        using var single = new Mutex(true, @"Local\JatiTinggi.ServerHub", out bool first);
        if (!first)
        {
            MessageBox.Show("ServerHub is already open.", "ServerHub", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.ThreadException += (_, e) =>
            MessageBox.Show(e.Exception.Message, "ServerHub", MessageBoxButtons.OK, MessageBoxIcon.Error);
        Application.Run(new MainForm());
        return 0;
    }
}

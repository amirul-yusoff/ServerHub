namespace ServerHub;

/// <summary>JTKMS addresses and warning limits. Change settings only here.</summary>
internal static class ApiConfig
{
    // =============================================================
    //  THE SWITCH
    //  false = LOCAL       http://jtkms (test on your PC)
    //  true  = PRODUCTION  set this before building for the servers
    // =============================================================
    public static readonly bool IsProduction = true;

    public const string ApiLocal      = "http://jtkms";
    public const string ApiProduction = "https://jtkms.ds.jatitinggi.com";   // keep https: updates install as Administrator

    // Second https address, used for everything when the first cannot be reached
    public const string ApiProductionExternal = "https://jtkms-app.ddns.net:10079";

    // Tried last. http: version check ONLY.
    // Never used to download an installer or send the backup key, because http can be changed on the way.
    public const string ApiProduction2 = "http://jtkms.ds.jatitinggi.com";
    public const string ApiProduction3 = "http://jtkms-app.ddns.net:10089";

    public static string BaseUrl => IsProduction ? ApiProduction : ApiLocal;

    public const string ApiPath = "/server-hub-api-serverhub";

    public static string[] CheckServers => IsProduction ? new[] { ApiProduction, ApiProductionExternal, ApiProduction2, ApiProduction3 } : new[] { ApiLocal };
    public static bool CanInstallFrom(string server) => !IsProduction || server.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    public static string CheckVersionUrl(string version) => CheckVersionUrl(BaseUrl, version);
    public static string CheckVersionUrl(string server, string version) => $"{server}{ApiPath}/check-version?version={version}";
    public static string DownloadUrl(string server, string version) => $"{server}{ApiPath}/download/{version}";

    // Outside the login: protected by a key (JTKMS .env)
    public const string BackupPath = "/api/server-hub-backup";
    public static string[] BackupServers => CheckServers.Where(CanInstallFrom).ToArray();     // https only

    // ---- When to warn ----
    public const int DiskWarnFreePercent = 15;
    public const int DiskBadFreePercent = 8;
    public const int MemoryWarnUsedPercent = 90;
    public const int KasperskyDatabaseMaxDays = 3;
    public const int BackupWarnDays = 2;
    public const int BackupBadDays = 4;
    public const int BackupListMaxHours = 24;
    public const int CheckpointWarnDays = 3;

    // ---- Log files shown in "Server Logs" (newest file of each pattern) ----
    public static readonly (string Name, string Folder, string Pattern)[] LogFiles =
    {
        ("ServerHub task changes", AppContext.BaseDirectory, TaskManager.LogName),
        ("JTKMS Security Monitor", @"C:\script", "security-monitor*.log"),
        ("MySQL",                  @"C:\wamp64\logs", "mysql*.log"),
        ("MariaDB",                @"C:\wamp64\logs", "mariadb*.log"),
        ("Apache errors",          @"C:\wamp64\logs", "apache_error*.log"),
        ("PHP errors",             @"C:\wamp64\logs", "php_error*.log"),
        ("JTKMS Laravel",          @"C:\production\laravel\jtkms\storage\logs", "*.log"),
    };
}

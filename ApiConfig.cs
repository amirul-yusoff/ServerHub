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

    public static string BaseUrl => IsProduction ? ApiProduction : ApiLocal;

    public const string ApiPath = "/server-hub-api-serverhub";

    public static string CheckVersionUrl(string version) => $"{BaseUrl}{ApiPath}/check-version?version={version}";
    public static string DownloadUrl(string version) => $"{BaseUrl}{ApiPath}/download/{version}";

    // ---- When to warn ----
    public const int DiskWarnFreePercent = 15;
    public const int DiskBadFreePercent = 8;
    public const int MemoryWarnUsedPercent = 90;
    public const int KasperskyDatabaseMaxDays = 3;

    // ---- Log files shown in "Server Logs" (newest file of each pattern) ----
    public static readonly (string Name, string Folder, string Pattern)[] LogFiles =
    {
        ("JTKMS Security Monitor", @"C:\script", "security-monitor*.log"),
        ("MySQL",                  @"C:\wamp64\logs", "mysql*.log"),
        ("MariaDB",                @"C:\wamp64\logs", "mariadb*.log"),
        ("Apache errors",          @"C:\wamp64\logs", "apache_error*.log"),
        ("PHP errors",             @"C:\wamp64\logs", "php_error*.log"),
        ("JTKMS Laravel",          @"C:\production\laravel\jtkms\storage\logs", "*.log"),
    };
}

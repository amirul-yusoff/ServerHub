using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ServerHub;

internal sealed class UpdateInfo
{
    [JsonPropertyName("success")] public bool Success { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("latest_version")] public string? LatestVersion { get; set; }
    [JsonPropertyName("is_mandatory")] public bool IsMandatory { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
    public bool Available => Status == "update_available";

    [JsonIgnore] public string Server { get; set; } = "";
    /// <summary>Why the https address failed, when another address answered.</summary>
    [JsonIgnore] public string? Problem { get; set; }
    [JsonIgnore] public bool CanInstall => Available && ApiConfig.CanInstallFrom(Server);
}

/// <summary>Checks JTKMS > Server Hub, downloads, verifies SHA-256, then installs silently.</summary>
internal static class Updater
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(10) };

    public static string CurrentVersion { get; } = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>Tries each address in ApiConfig.CheckServers. If all fail, the first error is shown.</summary>
    public static async Task<UpdateInfo> CheckAsync()
    {
        Exception? first = null;
        foreach (string server in ApiConfig.CheckServers)
        {
            try
            {
                var info = await CheckAsync(server, first == null ? 15 : 6);
                info.Server = server;
                info.Problem = first == null ? null : Explain(first);
                return info;
            }
            catch (Exception ex) when (first != null || ex is HttpRequestException or OperationCanceledException) { first ??= ex; }
        }
        throw first!;
    }

    private static async Task<UpdateInfo> CheckAsync(string server, int seconds)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        using var req = new HttpRequestMessage(HttpMethod.Get, ApiConfig.CheckVersionUrl(server, CurrentVersion));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var res = await Http.SendAsync(req, limit.Token);
        int code = (int)res.StatusCode;
        if (code is >= 300 and < 400)
            throw new InvalidOperationException($"JTKMS sent ServerHub to another page: {res.Headers.Location}\nIf that is the login page, move the check-version and download routes OUTSIDE the auth group in routes/web.php.");
        if (code == 401)
            throw new InvalidOperationException("JTKMS asked ServerHub to log in.\nMove the check-version and download routes OUTSIDE the auth group in routes/web.php.");
        if (code == 404)
            throw new InvalidOperationException($"JTKMS does not have the ServerHub routes yet (404).\nAdd them in routes/web.php, then run: php artisan route:clear\n{req.RequestUri}");
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"JTKMS answered with error {code}. Check the Laravel log.\n{req.RequestUri}");
        if (res.Content.Headers.ContentType?.MediaType != "application/json")
            throw new InvalidOperationException($"JTKMS sent a web page instead of the version. Open this address in a browser to see it:\n{req.RequestUri}");
        var info = await res.Content.ReadFromJsonAsync<UpdateInfo>(limit.Token);
        if (info is not { Success: true }) throw new InvalidOperationException("JTKMS sent an unexpected answer.");
        return info;
    }

    public static async Task<string> DownloadAsync(UpdateInfo info, IProgress<int> progress)
    {
        // Never trust the answer for a path or URL: build both from a checked version number
        if (!info.CanInstall) throw new InvalidOperationException("Updates are only installed from an https address.");
        string version = info.LatestVersion ?? "";
        if (!Regex.IsMatch(version, @"^\d+\.\d+\.\d+\z")) throw new InvalidOperationException("Invalid version number from JTKMS.");
        if (!Regex.IsMatch(info.Sha256 ?? "", @"^[0-9a-fA-F]{64}\z")) throw new InvalidOperationException("JTKMS did not send the file fingerprint (SHA-256).");

        // Next to the exe: in Program Files only administrators can change files
        string folder = Path.Combine(AppContext.BaseDirectory, "updates");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, $"ServerHub_Setup_{version}.exe");

        using (var res = await Http.GetAsync(ApiConfig.DownloadUrl(info.Server, version), HttpCompletionOption.ResponseHeadersRead))
        {
            if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"Download failed with error {(int)res.StatusCode}.");
            long total = res.Content.Headers.ContentLength ?? 0, done = 0;
            await using var from = await res.Content.ReadAsStreamAsync();
            await using var to = File.Create(file);
            var buf = new byte[81920];
            for (int n; (n = await from.ReadAsync(buf)) > 0;)
            {
                await to.WriteAsync(buf.AsMemory(0, n));
                done += n;
                if (total > 0) progress.Report((int)(100 * done / total));
            }
        }

        string hash;
        await using (var fs = File.OpenRead(file)) hash = Convert.ToHexString(await SHA256.HashDataAsync(fs));
        if (!hash.Equals(info.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(file);
            throw new InvalidOperationException("The downloaded file does not match JTKMS, so it was deleted. Please try again.");
        }
        return file;
    }

    public static void Install(string file)
    {
        string log = Path.Combine(Path.GetDirectoryName(file)!, "update.log");
        Process.Start(new ProcessStartInfo(file, $"/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /LOG=\"{log}\"") { UseShellExecute = false })?.Dispose();
    }

    public static string Explain(Exception ex) => ex switch
    {
        HttpRequestException { InnerException: AuthenticationException } =>
            "This server does not trust the JTKMS certificate. Install the JTKMS certificate in Trusted Root Certification Authorities.",
        System.Text.Json.JsonException => $"JTKMS sent extra text with the version, usually PHP warnings. Open this address in a browser to see it:\n{ApiConfig.CheckVersionUrl(CurrentVersion)}",
        HttpRequestException => "JTKMS cannot be reached. ServerHub still works without it.",
        OperationCanceledException => "JTKMS did not answer in time.",
        _ => ex.Message
    };
}

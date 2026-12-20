using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace CampusRelayClient.App;

public sealed record ClientUpdateInfo(Version Version, string Tag, string DownloadUrl)
{
    public string VersionText => Version.ToString(3);
}

public static class ClientUpdater
{
    private const string LatestReleaseApi = "https://api.github.com/repos/CampusRelay/CampusRelayClient/releases/latest";
    public static Version CurrentVersion { get; } = Normalize(Assembly.GetExecutingAssembly().GetName().Version ?? new Version(1, 0, 0));
    public static string CurrentVersionText => CurrentVersion.ToString(3);
    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"CampusRelayClient/{CurrentVersionText}");
        return client;
    }

    private static Version Normalize(Version version) => new(version.Major, version.Minor, Math.Max(version.Build, 0));

    private static bool TryParseVersion(string tag, out Version version)
    {
        var clean = tag.Trim().TrimStart('v', 'V').Split('-', '+')[0];
        if (!Version.TryParse(clean, out var parsed)) { version = new Version(1, 0, 0); return false; }
        version = Normalize(parsed);
        return true;
    }

    public static async Task<ClientUpdateInfo?> CheckLatestAsync(CancellationToken ct = default)
    {
        using var response = await Http.GetAsync(LatestReleaseApi, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = document.RootElement;
        var tag = root.TryGetProperty("tag_name", out var tagElement) && tagElement.ValueKind == JsonValueKind.String ? tagElement.GetString() : null;
        if (string.IsNullOrWhiteSpace(tag) || !TryParseVersion(tag, out var version) || version.CompareTo(CurrentVersion) <= 0) return null;
        string? downloadUrl = null;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                if (!string.IsNullOrWhiteSpace(url) && name is not null && name.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase))
                {
                    downloadUrl = url;
                    break;
                }
            }
        }
        return string.IsNullOrWhiteSpace(downloadUrl) ? null : new ClientUpdateInfo(version, tag, downloadUrl);
    }

    public static async Task<string> DownloadAsync(ClientUpdateInfo update, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CampusRelay", "updates");
        Directory.CreateDirectory(directory);
        var safeTag = update.Tag.Replace("/", "_").Replace("\\", "_");
        var path = Path.Combine(directory, $"CampusRelayClient-{safeTag}-win-x64.zip");
        using var response = await Http.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? -1;
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var output = File.Create(path);
        var buffer = new byte[81920];
        long readTotal = 0;
        int read;
        while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            readTotal += read;
            if (total > 0) progress?.Report((double)readTotal / total);
        }
        if (total > 0 && readTotal != total) throw new IOException("更新包下载不完整");
        return path;
    }

    private static string PsQuote(string value) => value.Replace("'", "''");

    public static void StartApply(string zipPath)
    {
        var appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var exePath = Path.Combine(appDir, "CampusRelayClient.App.exe");
        var scriptPath = Path.Combine(Path.GetTempPath(), $"campusrelay-update-{Guid.NewGuid():N}.ps1");
        var logPath = Path.Combine(Path.GetTempPath(), "campusrelay-update.log");
        var script = string.Join(Environment.NewLine, new[]
        {
            "$ErrorActionPreference = 'Stop'",
            "Start-Sleep -Milliseconds 1500",
            "try {",
            $"  Expand-Archive -LiteralPath '{PsQuote(zipPath)}' -DestinationPath '{PsQuote(appDir)}' -Force",
            $"  Start-Process -FilePath '{PsQuote(exePath)}' -WorkingDirectory '{PsQuote(appDir)}'",
            "} catch {",
            $"  $_ | Out-File -LiteralPath '{PsQuote(logPath)}' -Append -Encoding utf8",
            "}",
        });
        File.WriteAllText(scriptPath, script, new UTF8Encoding(true));
        var info = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-ExecutionPolicy");
        info.ArgumentList.Add("Bypass");
        info.ArgumentList.Add("-WindowStyle");
        info.ArgumentList.Add("Hidden");
        info.ArgumentList.Add("-File");
        info.ArgumentList.Add(scriptPath);
        Process.Start(info);
    }
}
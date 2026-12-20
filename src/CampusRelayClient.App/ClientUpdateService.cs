using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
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

    private sealed record DownloadCandidate(string Label, string Url);

    private const string ServerDownloadBase = "https://download.orlyn.top/files/";
    private static readonly string[] MirrorPrefixes =
    {
        "https://gh-proxy.com/",
        "https://gh.ddlc.top/",
        "https://gh-proxy.org/",
        "https://ghfile.geekertao.top/",
    };

    private static IReadOnlyList<DownloadCandidate> GetDownloadCandidates(ClientUpdateInfo update)
    {
        var candidates = new List<DownloadCandidate>();
        var fileName = Uri.UnescapeDataString(Path.GetFileName(new Uri(update.DownloadUrl).LocalPath));
        candidates.Add(new DownloadCandidate("本站直链", ServerDownloadBase + Uri.EscapeDataString(fileName)));
        candidates.Add(new DownloadCandidate("GitHub 官方", update.DownloadUrl));
        foreach (var prefix in MirrorPrefixes)
        {
            candidates.Add(new DownloadCandidate(new Uri(prefix).Host, prefix + update.DownloadUrl));
        }
        return candidates;
    }

    private static async Task<long> ProbeAsync(DownloadCandidate candidate, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        var stopwatch = Stopwatch.StartNew();
        using var request = new HttpRequestMessage(HttpMethod.Get, candidate.Url);
        request.Headers.Range = new RangeHeaderValue(0, 262143);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode) return 0;
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        var buffer = new byte[65536];
        var first = new byte[4];
        var firstCount = 0;
        long total = 0;
        while (total < 262144)
        {
            var want = (int)Math.Min(buffer.Length, 262144 - total);
            var read = await stream.ReadAsync(buffer.AsMemory(0, want), timeout.Token);
            if (read <= 0) break;
            for (var i = 0; i < read && firstCount < 4; i++) first[firstCount++] = buffer[i];
            total += read;
        }
        stopwatch.Stop();
        if (firstCount < 4 || first[0] != 0x50 || first[1] != 0x4b) return 0;
        return (long)(total * 1000.0 / Math.Max(1, stopwatch.ElapsedMilliseconds));
    }

    public static async Task<string> DownloadAsync(ClientUpdateInfo update, IProgress<double>? progress = null, IProgress<string>? status = null, CancellationToken ct = default)
    {
        var candidates = GetDownloadCandidates(update);
        status?.Report("正在测试下载线路…");
        var probes = candidates.Select(async candidate =>
        {
            try { return (Candidate: candidate, Speed: await ProbeAsync(candidate, ct)); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { return (Candidate: candidate, Speed: 0L); }
        }).ToArray();
        var ranked = (await Task.WhenAll(probes)).Where(x => x.Speed > 0).OrderByDescending(x => x.Speed).Select(x => x.Candidate).ToList();
        if (ranked.Count == 0) ranked = candidates.ToList();
        status?.Report($"已选出下载线路：{ranked[0].Label}");
        Exception? lastError = null;
        foreach (var candidate in ranked)
        {
            try
            {
                status?.Report($"正在从 {candidate.Label} 下载…");
                var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CampusRelay", "updates");
                Directory.CreateDirectory(directory);
                var fileTag = update.Tag.Replace("/", "_").Replace("\\", "_");
                var path = Path.Combine(directory, $"CampusRelayClient-{fileTag}-win-x64.zip");
                using var response = await Http.GetAsync(candidate.Url, HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength ?? -1;
                await using var input = await response.Content.ReadAsStreamAsync(ct);
                await using var output = File.Create(path);
                var buffer = new byte[81920];
                var first = new byte[4];
                var firstCount = 0;
                long readTotal = 0;
                int read;
                while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
                {
                    for (var i = 0; i < read && firstCount < 4; i++) first[firstCount++] = buffer[i];
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    readTotal += read;
                    if (total > 0) progress?.Report((double)readTotal / total);
                }
                if (total > 0 && readTotal != total) throw new IOException("更新包下载不完整");
                if (firstCount < 4 || first[0] != 0x50 || first[1] != 0x4b) throw new IOException("下载内容不是有效的更新包");
                return path;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception error) { lastError = error; }
        }
        throw new IOException("所有下载线路均失败：" + (lastError?.Message ?? "未知错误"), lastError);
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
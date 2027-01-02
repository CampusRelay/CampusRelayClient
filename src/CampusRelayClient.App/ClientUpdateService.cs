using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CampusRelayClient.App;

public sealed record ClientUpdateInfo(
    Version Version,
    string Tag,
    string DownloadUrl,
    string FileName = "",
    string Sha256 = "",
    long Size = 0,
    string? File = null,
    string? Channel = null,
    string? MinVersion = null)
{
    public string VersionText => Version.ToString(3);
}

/// <summary>已通过 RSA-PSS 签名校验的发布清单（releases.json 的 latest 节点）。</summary>
public sealed record ClientReleaseManifest(
    Version Version,
    string Tag,
    string DownloadUrl,
    string FileName,
    string Sha256,
    long Size,
    string? File,
    string? Channel,
    string? MinVersion)
{
    public string VersionText => Version.ToString(3);
}

public sealed record ClientUpdateCheckResult(ClientUpdateInfo? Update, bool WaitingForTarget, string? TargetVersion, string Message);

/// <summary>自动安装时间窗：start/end 为本地时间 "HH:MM"；未设置或格式无效时不限制；支持跨夜窗口。</summary>
public static class UpdateSchedule
{
    public static bool TryParseClock(string? text, out TimeSpan time)
    {
        time = default;
        var value = (text ?? "").Trim();
        if (value.Length == 0) return false;
        if (!TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)) return false;
        time = parsed.ToTimeSpan();
        return true;
    }

    public static bool IsWithinWindow(string? startText, string? endText, TimeOnly now)
    {
        var hasStart = TryParseClock(startText, out var start);
        var hasEnd = TryParseClock(endText, out var end);
        if (!hasStart && !hasEnd) return true;
        var current = now.ToTimeSpan();
        if (hasStart && hasEnd)
        {
            if (start <= end) return current >= start && current < end;
            return current >= start || current < end;
        }
        if (hasStart) return current >= start;
        return current < end;
    }
}

public static class ClientUpdater
{
    private const string ReleasesManifestUrl = "https://download.orlyn.top/releases.json";
    private const string ServerDownloadBase = "https://download.orlyn.top/files/";
    private const string DownloadSiteRoot = "https://download.orlyn.top";

    // 占位常量：主代理随后替换为发布签名 RSA 公钥（SubjectPublicKeyInfo / PEM 主体 Base64）。
    // 校验算法固定为 RSA-PSS + SHA-256；未替换前签名校验必定失败，客户端不会接受任何更新清单。
    public const string UpdateSignaturePublicKeyBase64 = "MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEA25VLcIfG9FLAZMiSEWnNViLce5J8tZ2mKI5M1lO2VGAZUypiEPztVnLbQvGibSG/ErPiGbmUL0v3Jg25dQUK7OdFX1/v7YdzM55JosLUUGsbD2bK53p/J7/6P2s/vXJJYbtOO/9AhqdvByDh95SoXdTbP9XO8ZJI8TMamm28d2aSsIQK+ljlYXJWhAvQAKrXk8d8af+6vV+U047Woy3QBZAJ8HwDZVSjzYgYPQZdIE8f50avZgOUr3I8BGoMWM+iLgyVcH5tMVdYifim0UPtA2U/9HNT0mYHlcJ/O78oYzfbKNUcU6zK/10A1qK56IeHNftc9grUapeCVaYy/kAGpvwxY8dlw9oHX+jh14v2ugHF0Aqie8osjL0/b7UUJ9sNt2I6h5KavgsmYl2Y461Pnp68O96tf+56175oFuC0QKfpJ8I8uCkQTnUO+nBgDDbd2qpgJbCJ3JBG0lvrxhiaPwW7tUzfB36OF2Ah6danULFeX5m/orMz3XYOLChPVKTfAgMBAAE=";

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

    public static bool TryParseVersion(string? text, out Version version)
    {
        var clean = (text ?? "").Trim().TrimStart('v', 'V').Split('-', '+')[0];
        if (!Version.TryParse(clean, out var parsed)) { version = new Version(1, 0, 0); return false; }
        version = Normalize(parsed);
        return true;
    }

    private static byte[] NormalizeSignature(byte[] signature)
    {
        try
        {
            var text = Encoding.ASCII.GetString(signature).Trim();
            if (text.Length < 64) return signature;
            foreach (var ch in text)
            {
                var ok = char.IsLetterOrDigit(ch) || ch == '+' || ch == '/' || ch == '=' || ch == '\n' || ch == '\r' || ch == ' ';
                if (!ok) return signature;
            }
            var decoded = Convert.FromBase64String(text);
            return decoded.Length >= 128 ? decoded : signature;
        }
        catch (FormatException) { return signature; }
    }

    /// <summary>验证 releases.json 原始字节的 RSA-PSS(SHA-256) 签名；signature 可为原始二进制或 Base64 文本。</summary>
    public static bool VerifyManifestSignature(byte[] manifestBytes, byte[] signature, string publicKeyBase64)
    {
        if (manifestBytes.Length == 0 || signature.Length == 0 || string.IsNullOrWhiteSpace(publicKeyBase64)) return false;
        try
        {
            var keyText = publicKeyBase64
                .Replace("-----BEGIN PUBLIC KEY-----", "")
                .Replace("-----END PUBLIC KEY-----", "")
                .Replace("\r", "")
                .Replace("\n", "")
                .Trim();
            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(keyText), out _);
            return rsa.VerifyData(manifestBytes, NormalizeSignature(signature), HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        }
        catch (Exception) { return false; }
    }

    public static ClientReleaseManifest? ParseManifest(string manifestJson) => ParseManifestBytes(Encoding.UTF8.GetBytes(manifestJson.TrimStart('\uFEFF')));

    public static ClientReleaseManifest? ParseManifestBytes(byte[] manifestBytes)
    {
        try
        {
            using var document = JsonDocument.Parse(manifestBytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("latest", out var latest) && latest.ValueKind == JsonValueKind.Object) root = latest;
            var tag = GetString(root, "tag");
            var versionText = GetString(root, "version");
            if (string.IsNullOrWhiteSpace(versionText)) versionText = tag;
            if (string.IsNullOrWhiteSpace(versionText) || !TryParseVersion(versionText, out var version)) return null;
            var sha256 = GetString(root, "sha256")?.Trim().ToLowerInvariant();
            if (sha256 is null || sha256.Length != 64 || !sha256.All(Uri.IsHexDigit)) return null;
            if (!root.TryGetProperty("size", out var sizeElement) || sizeElement.ValueKind != JsonValueKind.Number || !sizeElement.TryGetInt64(out var size) || size <= 0) return null;
            var file = GetString(root, "file");
            var fileName = GetString(root, "filename");
            var githubUrl = GetString(root, "github_url");
            if (string.IsNullOrWhiteSpace(fileName) && !string.IsNullOrWhiteSpace(file)) fileName = Path.GetFileName(file);
            if (string.IsNullOrWhiteSpace(fileName) && !string.IsNullOrWhiteSpace(githubUrl) && Uri.TryCreate(githubUrl, UriKind.Absolute, out var parsedGithub)) fileName = Path.GetFileName(parsedGithub.LocalPath);
            if (string.IsNullOrWhiteSpace(fileName)) return null;
            string downloadUrl;
            if (!string.IsNullOrWhiteSpace(githubUrl) && Uri.TryCreate(githubUrl, UriKind.Absolute, out var github) && (github.Scheme == Uri.UriSchemeHttps || github.Scheme == Uri.UriSchemeHttp)) downloadUrl = githubUrl!;
            else if (!string.IsNullOrWhiteSpace(file) && file!.StartsWith("/", StringComparison.Ordinal) && !file.StartsWith("//", StringComparison.Ordinal)) downloadUrl = DownloadSiteRoot + file;
            else downloadUrl = ServerDownloadBase + Uri.EscapeDataString(fileName!);
            var channel = GetString(root, "channel");
            if (string.IsNullOrWhiteSpace(channel)) channel = null;
            var minVersionText = GetString(root, "min_version");
            string? minVersion = null;
            if (!string.IsNullOrWhiteSpace(minVersionText) && TryParseVersion(minVersionText, out var minVersionValue)) minVersion = minVersionValue.ToString(3);
            return new ClientReleaseManifest(version, string.IsNullOrWhiteSpace(tag) ? "v" + version.ToString(3) : tag!, downloadUrl, fileName!, sha256, size, file, channel, minVersion);
        }
        catch (JsonException) { return null; }
    }

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>根据策略的 target_version / update_channel 判定签名清单是否可用。</summary>
    public static ClientUpdateCheckResult EvaluateManifest(ClientReleaseManifest manifest, Version currentVersion, string? targetVersion, string? channel)
    {
        if (!string.IsNullOrWhiteSpace(channel) && !string.IsNullOrWhiteSpace(manifest.Channel) && !string.Equals(channel.Trim(), manifest.Channel.Trim(), StringComparison.OrdinalIgnoreCase))
            return new ClientUpdateCheckResult(null, false, null, $"当前更新渠道为 {channel.Trim()}，签名清单渠道为 {manifest.Channel.Trim()}，暂不更新。");
        if (!string.IsNullOrWhiteSpace(targetVersion) && TryParseVersion(targetVersion, out var target))
        {
            if (manifest.Version.CompareTo(target) != 0)
                return new ClientUpdateCheckResult(null, true, target.ToString(3), $"等待目标版本 v{target.ToString(3)} 发布（签名清单当前为 v{manifest.VersionText}），保持当前版本 v{currentVersion.ToString(3)}。");
            if (target.CompareTo(currentVersion) <= 0) return new ClientUpdateCheckResult(null, false, null, "");
        }
        else if (manifest.Version.CompareTo(currentVersion) <= 0)
        {
            return new ClientUpdateCheckResult(null, false, null, "");
        }
        if (manifest.MinVersion is not null && TryParseVersion(manifest.MinVersion, out var minVersion) && currentVersion.CompareTo(minVersion) < 0)
            return new ClientUpdateCheckResult(null, false, null, $"当前版本 v{currentVersion.ToString(3)} 低于该更新包要求的最低版本 v{minVersion.ToString(3)}，请手动下载完整安装包。");
        var info = new ClientUpdateInfo(manifest.Version, manifest.Tag, manifest.DownloadUrl, manifest.FileName, manifest.Sha256, manifest.Size, manifest.File, manifest.Channel, manifest.MinVersion);
        return new ClientUpdateCheckResult(info, false, null, "");
    }

    private static async Task<byte[]> FetchSignedManifestAsync(CancellationToken ct)
    {
        var manifestBytes = await GetBytesAsync(ReleasesManifestUrl, ct);
        byte[] signature;
        try
        {
            signature = await GetBytesAsync(ReleasesManifestUrl + ".sig", ct);
        }
        catch (InvalidOperationException error)
        {
            throw new InvalidOperationException("更新清单缺少签名，已拒绝未签名清单：" + error.Message, error);
        }
        if (!VerifyManifestSignature(manifestBytes, signature, UpdateSignaturePublicKeyBase64))
            throw new InvalidOperationException("更新清单签名校验失败，已拒绝该清单");
        return manifestBytes;
    }

    private static async Task<byte[]> GetBytesAsync(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var response = await Http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"请求失败（HTTP {(int)response.StatusCode}）");
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>只接受带有效 RSA-PSS 签名的 releases.json；返回可更新版本或等待目标版本状态。</summary>
    public static async Task<ClientUpdateCheckResult> CheckForUpdateAsync(string? targetVersion = null, string? channel = null, CancellationToken ct = default)
    {
        var manifestBytes = await FetchSignedManifestAsync(ct);
        var manifest = ParseManifestBytes(manifestBytes) ?? throw new InvalidDataException("更新清单格式无效");
        return EvaluateManifest(manifest, CurrentVersion, targetVersion, channel);
    }

    public static async Task<ClientUpdateInfo?> CheckLatestAsync(CancellationToken ct = default) => (await CheckForUpdateAsync(null, null, ct)).Update;

    private sealed record DownloadCandidate(string Label, string Url);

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
        var fileName = string.IsNullOrWhiteSpace(update.FileName) ? Uri.UnescapeDataString(Path.GetFileName(new Uri(update.DownloadUrl).LocalPath)) : update.FileName;
        if (!string.IsNullOrWhiteSpace(update.File) && update.File.StartsWith("/", StringComparison.Ordinal) && !update.File.StartsWith("//", StringComparison.Ordinal))
            candidates.Add(new DownloadCandidate("本站直链", DownloadSiteRoot + update.File));
        else
            candidates.Add(new DownloadCandidate("本站直链", ServerDownloadBase + Uri.EscapeDataString(fileName)));
        if (!string.IsNullOrWhiteSpace(update.DownloadUrl) && Uri.TryCreate(update.DownloadUrl, UriKind.Absolute, out var github) && (github.Scheme == Uri.UriSchemeHttps || github.Scheme == Uri.UriSchemeHttp))
        {
            candidates.Add(new DownloadCandidate("GitHub 官方", update.DownloadUrl));
            foreach (var prefix in MirrorPrefixes)
                candidates.Add(new DownloadCandidate(new Uri(prefix).Host, prefix + update.DownloadUrl));
        }
        return candidates.GroupBy(c => c.Url, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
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

    private static string Sha256OfFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>测速选择线路 → 下载到临时路径 → 校验 size 与 SHA-256 → 移入更新目录。任一线路校验失败会尝试下一线路。</summary>
    public static async Task<string> DownloadAsync(ClientUpdateInfo update, IProgress<double>? progress = null, IProgress<string>? status = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(update.Sha256) || update.Sha256.Trim().Length != 64) throw new InvalidDataException("更新清单缺少有效的 SHA-256，已拒绝下载");
        if (update.Size <= 0) throw new InvalidDataException("更新清单缺少有效的文件大小，已拒绝下载");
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
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CampusRelay", "updates");
        Directory.CreateDirectory(directory);
        var tempDirectory = Path.Combine(Path.GetTempPath(), "CampusRelay", "updates");
        Directory.CreateDirectory(tempDirectory);
        var fileTag = update.Tag.Replace("/", "_").Replace("\\", "_");
        var finalPath = Path.Combine(directory, $"CampusRelayClient-{fileTag}-win-x64.zip");
        Exception? lastError = null;
        foreach (var candidate in ranked)
        {
            var tempPath = Path.Combine(tempDirectory, $"CampusRelayClient-{fileTag}-{Guid.NewGuid():N}.part");
            try
            {
                status?.Report($"正在从 {candidate.Label} 下载…");
                using var response = await Http.GetAsync(candidate.Url, HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength ?? -1;
                await using (var input = await response.Content.ReadAsStreamAsync(ct))
                await using (var output = File.Create(tempPath))
                {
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
                        if (total > 0) progress?.Report(Math.Min(1.0, (double)readTotal / total));
                    }
                    if (firstCount < 4 || first[0] != 0x50 || first[1] != 0x4b) throw new IOException("下载内容不是有效的更新包");
                    if (readTotal != update.Size) throw new IOException($"更新包大小不匹配（期望 {update.Size} 字节，实际 {readTotal} 字节）");
                }
                var actualHash = Sha256OfFile(tempPath);
                if (!string.Equals(actualHash, update.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("更新包 SHA-256 校验失败");
                status?.Report("更新包校验通过，正在准备安装…");
                File.Move(tempPath, finalPath, overwrite: true);
                return finalPath;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                TryDelete(tempPath);
                throw;
            }
            catch (Exception error)
            {
                lastError = error;
                TryDelete(tempPath);
            }
        }
        throw new IOException("所有下载线路均失败：" + (lastError?.Message ?? "未知错误"), lastError);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
    }

    private static string PsQuote(string value) => value.Replace("'", "''");

    /// <summary>
    /// 启动外部更新助手：等待旧进程退出 → 备份旧程序目录到 LocalAppData 更新目录 → 展开并覆盖 → 启动新版本；
    /// 任一步骤失败都会从备份恢复旧目录并重新启动旧版本。调用前由 UI 保证当前没有等待确认的通知。
    /// </summary>
    public static void StartApply(string zipPath)
    {
        var appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var exePath = Path.Combine(appDir, "CampusRelayClient.App.exe");
        var scriptPath = Path.Combine(Path.GetTempPath(), $"campusrelay-update-{Guid.NewGuid():N}.ps1");
        var currentProcessId = Environment.ProcessId;
        var script = string.Join(Environment.NewLine, new[]
        {
            "$ErrorActionPreference = 'Stop'",
            "function Write-UpdateLog([string]$message) { try { \"$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $message\" | Out-File -LiteralPath $logPath -Append -Encoding utf8 } catch { } }",
            "$backupRoot = Join-Path $env:LOCALAPPDATA 'CampusRelay\\updates'",
            "New-Item -ItemType Directory -Force -Path $backupRoot | Out-Null",
            "$logPath = Join-Path $backupRoot 'update.log'",
            $"$appDir = '{PsQuote(appDir)}'",
            $"$zipPath = '{PsQuote(zipPath)}'",
            $"$exePath = '{PsQuote(exePath)}'",
            $"$oldProcessId = {currentProcessId}",
            "$stamp = Get-Date -Format 'yyyyMMdd-HHmmss-fff'",
            "$backup = Join-Path $backupRoot \"backup-$stamp\"",
            "$stage = Join-Path $backupRoot \"stage-$stamp\"",
            "try {",
            "  Write-UpdateLog \"开始更新，程序目录：$appDir\"",
            "  $deadline = (Get-Date).AddSeconds(90)",
            "  while ($null -ne (Get-Process -Id $oldProcessId -ErrorAction SilentlyContinue)) {",
            "    if ((Get-Date) -gt $deadline) { throw '等待旧进程退出超时，已放弃本次更新' }",
            "    Start-Sleep -Milliseconds 300",
            "  }",
            "  if (-not (Test-Path -LiteralPath $zipPath)) { throw '更新包不存在' }",
            "  New-Item -ItemType Directory -Force -Path $backup | Out-Null",
            "  Copy-Item -Path (Join-Path $appDir '*') -Destination $backup -Recurse -Force",
            "  Write-UpdateLog \"已备份旧版本到 $backup\"",
            "  New-Item -ItemType Directory -Force -Path $stage | Out-Null",
            "  Expand-Archive -LiteralPath $zipPath -DestinationPath $stage -Force",
            "  $newExe = Get-ChildItem -LiteralPath $stage -Filter 'CampusRelayClient.App.exe' -Recurse -File | Select-Object -First 1",
            "  if ($null -eq $newExe) { throw '更新包中缺少 CampusRelayClient.App.exe' }",
            "  $sourceDir = $newExe.DirectoryName",
            "  Copy-Item -Path (Join-Path $sourceDir '*') -Destination $appDir -Recurse -Force",
            "  Write-UpdateLog '已覆盖程序目录，正在启动新版本'",
            "  Start-Process -FilePath $exePath -WorkingDirectory $appDir",
            "  Write-UpdateLog '更新完成'",
            "} catch {",
            "  Write-UpdateLog \"更新失败：$($_.Exception.Message)，正在恢复旧版本\"",
            "  try {",
            "    if (Test-Path -LiteralPath $backup) { Copy-Item -Path (Join-Path $backup '*') -Destination $appDir -Recurse -Force; Write-UpdateLog '已从备份恢复旧版本' }",
            "  } catch { Write-UpdateLog \"恢复旧版本失败：$($_.Exception.Message)\" }",
            "  try { if (Test-Path -LiteralPath $exePath) { Start-Process -FilePath $exePath -WorkingDirectory $appDir; Write-UpdateLog '已重新启动旧版本' } } catch { Write-UpdateLog \"重新启动旧版本失败：$($_.Exception.Message)\" }",
            "} finally {",
            "  try { if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force } } catch { }",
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

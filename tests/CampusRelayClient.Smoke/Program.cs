using CampusRelayClient.App;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

if (args.Contains("--version-check")) { Console.WriteLine("CLIENT_VERSION " + ClientUpdater.CurrentVersionText); return; }

if (args.Contains("--title-check"))
{
    foreach (var (type, expected) in new[] { ("text", "普通通知"), ("notice", "重要通知"), ("reminder", "紧急通知") })
    {
        var title = new DeviceMessage(1, "放假通知", "正文", type, null, SenderName: "张老师").DisplayTitle();
        Console.WriteLine("TITLE " + title);
        if (title != $"张老师 - 放假通知（{expected}）") throw new Exception("unexpected title: " + title);
    }
    Console.WriteLine("TITLE_EMPTY " + new DeviceMessage(1, null, "正文", "text", null, SenderName: "张老师").DisplayTitle());
    return;
}

if (args.Contains("--signed-manifest-check"))
{
    // 仅用本地测试密钥验证签名校验的成功/失败路径（不代表发布公钥）。
    using var testKey = RSA.Create(2048);
    var manifestJson = "{\"generated_at\":\"2027-01-01T00:00:00Z\",\"latest\":{\"version\":\"9.9.9\",\"tag\":\"v9.9.9\",\"file\":\"/files/CampusRelayClient-v9.9.9-win-x64.zip\",\"filename\":\"CampusRelayClient-v9.9.9-win-x64.zip\",\"size\":123,\"sha256\":\"" + new string('a', 64) + "\",\"github_url\":\"https://github.com/CampusRelay/CampusRelayClient/releases/download/v9.9.9/CampusRelayClient-v9.9.9-win-x64.zip\",\"channel\":\"stable\",\"min_version\":\"1.0.0\"}}";
    var manifestBytes = Encoding.UTF8.GetBytes(manifestJson);
    var signature = testKey.SignData(manifestBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
    var testPublicKey = Convert.ToBase64String(testKey.ExportSubjectPublicKeyInfo());
    if (!ClientUpdater.VerifyManifestSignature(manifestBytes, signature, testPublicKey)) throw new Exception("valid signature rejected");
    var tampered = (byte[])manifestBytes.Clone(); tampered[10] ^= 0xFF;
    if (ClientUpdater.VerifyManifestSignature(tampered, signature, testPublicKey)) throw new Exception("tampered manifest accepted");
    using (var otherKey = RSA.Create(2048))
    {
        if (ClientUpdater.VerifyManifestSignature(manifestBytes, signature, Convert.ToBase64String(otherKey.ExportSubjectPublicKeyInfo()))) throw new Exception("wrong public key accepted");
    }
    if (!ClientUpdater.VerifyManifestSignature(manifestBytes, Encoding.ASCII.GetBytes(Convert.ToBase64String(signature)), testPublicKey)) throw new Exception("base64 signature rejected");
    if (ClientUpdater.VerifyManifestSignature(manifestBytes, new byte[16], testPublicKey)) throw new Exception("truncated signature accepted");
    if (ClientUpdater.VerifyManifestSignature(manifestBytes, signature, ClientUpdater.UpdateSignaturePublicKeyBase64)) throw new Exception("placeholder public key accepted a signature");
    var manifest = ClientUpdater.ParseManifest(manifestJson) ?? throw new Exception("manifest parse failed");
    if (manifest.VersionText != "9.9.9" || manifest.Channel != "stable" || manifest.MinVersion != "1.0.0" || manifest.Size != 123 || manifest.Sha256 != new string('a', 64) || manifest.FileName != "CampusRelayClient-v9.9.9-win-x64.zip") throw new Exception("manifest fields wrong");
    var current = new Version(1, 2, 3);
    var plain = ClientUpdater.EvaluateManifest(manifest, current, null, null);
    if (plain.Update is null || plain.Update.VersionText != "9.9.9" || plain.WaitingForTarget) throw new Exception("untargeted evaluation wrong");
    var waiting = ClientUpdater.EvaluateManifest(manifest, current, "9.9.10", null);
    if (waiting.Update is not null || !waiting.WaitingForTarget || waiting.TargetVersion != "9.9.10") throw new Exception("target waiting evaluation wrong");
    var matched = ClientUpdater.EvaluateManifest(manifest, current, "9.9.9", "stable");
    if (matched.Update is null || matched.WaitingForTarget) throw new Exception("target match evaluation wrong");
    var mismatch = ClientUpdater.EvaluateManifest(manifest, current, null, "beta");
    if (mismatch.Update is not null) throw new Exception("channel mismatch not rejected");
    var manifestTooNew = manifest with { MinVersion = "9.0.0" };
    var blockedByMin = ClientUpdater.EvaluateManifest(manifestTooNew, current, null, null);
    if (blockedByMin.Update is not null || blockedByMin.WaitingForTarget || string.IsNullOrEmpty(blockedByMin.Message)) throw new Exception("min_version gate wrong");
    if (ClientUpdater.ParseManifest("not json") is not null) throw new Exception("invalid manifest accepted");
    Console.WriteLine("SIGNED_MANIFEST_CHECK_OK");
    return;
}

if (args.Contains("--install-window-check"))
{
    static bool In(string? start, string? end, string now) => UpdateSchedule.IsWithinWindow(start, end, TimeOnly.Parse(now));
    if (!In(null, null, "12:00")) throw new Exception("empty window should be unrestricted");
    if (!In("22:00", "06:00", "23:30") || !In("22:00", "06:00", "05:59") || In("22:00", "06:00", "06:00") || In("22:00", "06:00", "12:00")) throw new Exception("overnight window wrong");
    if (!In("08:00", "18:00", "08:00") || In("08:00", "18:00", "18:00") || In("08:00", "18:00", "07:59")) throw new Exception("day window wrong");
    if (In("08:00", "18:00", "07:00") || !In("08:00", null, "08:00") || !In(null, "18:00", "17:59") || In(null, "18:00", "18:00")) throw new Exception("one-sided window wrong");
    if (!In("not-a-time", "also-bad", "12:00")) throw new Exception("invalid window should be unrestricted");
    Console.WriteLine("INSTALL_WINDOW_CHECK_OK");
    return;
}

if (args.Contains("--policy-check"))
{
    var policy = DevicePolicy.Parse("{\"status\":\"ok\",\"revision\":7,\"policy\":{\"telemetry_interval_minutes\":5,\"auto_update_enabled\":true,\"update_channel\":\"stable\",\"target_version\":\"1.3.0\",\"auto_install_enabled\":true,\"install_window_start\":\"22:00\",\"install_window_end\":\"06:00\",\"log_level\":\"info\",\"diagnostics_upload_enabled\":false}}") ?? throw new Exception("policy parse failed");
    if (policy.Revision != 7 || policy.TelemetryIntervalMinutes != 5 || policy.AutoUpdateEnabled != true || policy.UpdateChannel != "stable" || policy.TargetVersion != "1.3.0" || policy.AutoInstallEnabled != true || policy.InstallWindowStart != "22:00" || policy.InstallWindowEnd != "06:00" || policy.LogLevel != "info" || policy.DiagnosticsUploadEnabled != false) throw new Exception("policy fields wrong");
    var partial = DevicePolicy.Parse("{\"status\":\"ok\",\"revision\":8,\"policy\":{\"auto_update_enabled\":false}}") ?? throw new Exception("partial policy parse failed");
    if (partial.Revision != 8 || partial.TelemetryIntervalMinutes is not null || partial.AutoUpdateEnabled != false || partial.TargetVersion is not null) throw new Exception("partial policy wrong");
    if (DevicePolicy.Parse("not json") is not null) throw new Exception("invalid policy accepted");
    Console.WriteLine("POLICY_CHECK_OK");
    return;
}

if (args.Contains("--telemetry-check"))
{
    var json = new DeviceTelemetry("1.2.3", "Windows 10", 12, true, 3, 1, "ready", "1.3.0", 4).ToJson();
    foreach (var expected in new[] { "\"app_version\":\"1.2.3\"", "\"os_version\":\"Windows 10\"", "\"uptime_seconds\":12", "\"ws_connected\":true", "\"notifications_received\":3", "\"notifications_failed\":1", "\"update_status\":\"ready\"", "\"pending_version\":\"1.3.0\"", "\"policy_revision\":4" })
        if (!json.Contains(expected, StringComparison.Ordinal)) throw new Exception("telemetry missing " + expected + " in " + json);
    foreach (var forbidden in new[] { "content", "title", "sender", "logs", "secret", "token", "message" })
        if (json.Contains(forbidden, StringComparison.OrdinalIgnoreCase)) throw new Exception("telemetry leaked forbidden field " + forbidden);
    Console.WriteLine("TELEMETRY_CHECK_OK " + json);
    return;
}

if (args.Contains("--protocol-check"))
{
    await CampusRelayClient.Smoke.ProtocolCheck.RunAsync();
    return;
}

if (args.Contains("--ui-preview"))
{
    var kind = args.FirstOrDefault(a => a.StartsWith("--type="))?.Split('=', 2)[1] ?? "notice";
    Exception? failure = null;
    var thread = new Thread(() =>
    {
        try
        {
            var app = new System.Windows.Application();
            var window = new NotificationWindow(new DeviceMessage(0, "通知预览", "请各班同学注意：这是一次通知窗口预览。", kind, DateTime.Now.ToString("o"), SenderName: "预览老师"));
            window.Loaded += (_, _) => Console.WriteLine($"PREVIEW_SHOWN {kind} {window.ActualWidth}x{window.ActualHeight}");
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (_, _) => { timer.Stop(); window.Close(); app.Shutdown(); };
            timer.Start();
            window.Show();
            app.Run();
            Console.WriteLine($"PREVIEW_OK {kind}");
        }
        catch (Exception ex) { failure = ex; }
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start(); thread.Join();
    if (failure != null) throw new Exception("UI preview failed: " + failure);
    return;
}

if (args.Contains("--startup-check"))
{
    Console.WriteLine("STARTUP_ENABLED " + StartupRegistration.IsEnabled());
    var build = typeof(StartupRegistration).GetMethod("BuildCommand", BindingFlags.NonPublic | BindingFlags.Static);
    Console.WriteLine("STARTUP_COMMAND " + build?.Invoke(null, null));
    return;
}

if (args.Contains("--config-check"))
{
    var server = new Uri("http://127.0.0.1:8000");
    var enrollmentCode = args.FirstOrDefault(a => a.StartsWith("--enrollment-code="))?.Split('=', 2)[1]
        ?? Environment.GetEnvironmentVariable("CAMPUSRELAY_ENROLLMENT_CODE")
        ?? throw new InvalidOperationException("Set --enrollment-code=<one-time school code> or CAMPUSRELAY_ENROLLMENT_CODE.");
    var provisioned = await DeviceMessageApi.ProvisionAsync(server, enrollmentCode, "客户端配置验收班");
    Console.WriteLine($"PROVISIONED id={provisioned.DeviceId} serialPrefix={provisioned.SerialNumber[..5]} name={provisioned.Name} school={provisioned.SchoolName}");
    await using var checkConnection = new DeviceConnection(new Uri($"ws://127.0.0.1:8000/devices/{provisioned.DeviceId}/ws"), provisioned.DeviceSecret, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
    var checkOnline = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    checkConnection.OnlineChanged += value => { if (value) checkOnline.TrySetResult(true); };
    checkConnection.Start();
    await checkOnline.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Console.WriteLine("AUTHENTICATED_WS_ONLINE");
    await checkConnection.DisposeAsync();
    using var configApi = new DeviceMessageApi(server, provisioned.DeviceId, provisioned.DeviceSecret);
    var readBack = await configApi.GetConfigurationAsync();
    Console.WriteLine($"CONFIG_READBACK configured={readBack.Configured} school={readBack.SchoolName} class={readBack.ClassroomName}");
    var saved = await configApi.SaveConfigurationAsync("客户端配置验收班");
    Console.WriteLine($"CONFIG_SAVED school={saved.SchoolName} class={saved.ClassroomName} classId={saved.ClassroomId}");
    var again = await configApi.SaveConfigurationAsync("客户端配置验收班");
    Console.WriteLine($"CONFIG_IDEMPOTENT classId={again.ClassroomId} same={again.ClassroomId == saved.ClassroomId}");
    try
    {
        using var badApi = new DeviceMessageApi(server, provisioned.DeviceId, "invalid-device-secret");
        await badApi.GetConfigurationAsync();
        Console.WriteLine("DEVICE_SECRET_GUARD_FAILED");
    }
    catch (InvalidOperationException error) { Console.WriteLine("DEVICE_SECRET_REJECTED " + error.Message); }
    return;
}
var deviceId = int.TryParse(Environment.GetEnvironmentVariable("CAMPUSRELAY_DEVICE_ID"), out var smokeId) ? smokeId : 1;
var deviceSecret = Environment.GetEnvironmentVariable("CAMPUSRELAY_DEVICE_SECRET") ?? "";
if (deviceSecret.Length == 0) { Console.WriteLine("SMOKE_SKIPPED set CAMPUSRELAY_DEVICE_SECRET"); return; }
var uri = new Uri($"ws://127.0.0.1:8000/devices/{deviceId}/ws");
var online = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var pong = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
await using var connection = new DeviceConnection(uri, deviceSecret, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
connection.OnlineChanged += value => { if (value) online.TrySetResult(true); };
connection.TextReceived += text => { Console.WriteLine("RECV " + text); if (text.Contains("\"pong\"")) pong.TrySetResult(true); };
connection.Start();
await online.Task.WaitAsync(TimeSpan.FromSeconds(5));
await pong.Task.WaitAsync(TimeSpan.FromSeconds(4));
Console.WriteLine("SMOKE_OK connected_and_pong");
using var messageApi = new DeviceMessageApi(new Uri("http://127.0.0.1:8000"), deviceId, deviceSecret);
var pending = await messageApi.PullAsync();
Console.WriteLine($"PENDING {pending.Count}");
foreach (var item in pending)
{
    Console.WriteLine($"MESSAGE #{item.MessageId} {item.Title} | {item.Content}");
    await messageApi.AcknowledgeAsync(item.MessageId);
}
var remaining = await messageApi.PullAsync();
Console.WriteLine($"REMAINING {remaining.Count}");
await connection.DisposeAsync();
Console.WriteLine("SMOKE_OK disposed");

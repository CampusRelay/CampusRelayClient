using CampusRelayClient.App;
using System.Reflection;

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

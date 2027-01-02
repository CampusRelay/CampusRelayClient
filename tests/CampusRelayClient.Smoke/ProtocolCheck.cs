using CampusRelayClient.App;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CampusRelayClient.Smoke;

/// <summary>用本地回环的最小 HTTP 服务验证 Device Protocol v1 客户端请求体与响应解析（不依赖真实服务端）。</summary>
public static class ProtocolCheck
{
    public static async Task RunAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = new Uri($"http://127.0.0.1:{port}");
        var requests = new ConcurrentQueue<(string Method, string Path, string Body, string Authorization)>();
        using var cts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(cts.Token); }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { break; }
                _ = Task.Run(() => ServeAsync(client, requests));
            }
        });
        try
        {
            var provisioned = await DeviceMessageApi.ProvisionAsync(server, "abc123", "TestClass1", default, DeviceMessageApi.DefaultClientType, "TEST-PC");
            if (provisioned.DeviceId != 11 || provisioned.ClientType != "campusrelay_client" || provisioned.RegistrationSource != "enrollment_code" || provisioned.ClassroomName != "测试班" || provisioned.SchoolName != "测试学校")
                throw new Exception("provision response parse wrong");

            var auto = await DeviceMessageApi.AutoProvisionAsync(server, "auto-token-xyz", "TEST-PC");
            if (auto.DeviceId != 12 || auto.RegistrationSource != "auto_enroll" || auto.ClientType != "campusrelay_client" || auto.DeviceSecret != "crdev_auto_secret" || auto.SchoolName != "测试学校")
                throw new Exception("auto-provision response parse wrong");

            using var api = new DeviceMessageApi(server, 12, "crdev_auto_secret");
            var policy = await api.GetPolicyAsync();
            if (policy.Revision != 5 || policy.TelemetryIntervalMinutes != 2 || policy.TargetVersion != "9.9.9" || policy.AutoUpdateEnabled != true || policy.AutoInstallEnabled != false || policy.InstallWindowStart != "22:00" || policy.InstallWindowEnd != "06:00" || policy.LogLevel != "info" || policy.DiagnosticsUploadEnabled != true)
                throw new Exception("policy parse wrong");

            var telemetry = new DeviceTelemetry("1.2.3", "Windows", 5, true, 1, 0, "idle", "", 5);
            await api.SendTelemetryAsync(telemetry);

            var all = requests.ToArray();
            if (all.Length != 4) throw new Exception("unexpected request count " + all.Length);
            var provisionBody = all.Single(r => r.Path == "/devices/provision").Body;
            foreach (var expected in new[] { "\"enrollment_code\":\"abc123\"", "\"class_name\":\"TestClass1\"", "\"client_type\":\"campusrelay_client\"", "\"reported_name\":\"TEST-PC\"" })
                if (!provisionBody.Contains(expected, StringComparison.Ordinal)) throw new Exception("provision body missing " + expected + " in " + provisionBody);
            var autoBody = all.Single(r => r.Path == "/devices/auto-provision").Body;
            foreach (var expected in new[] { "\"enrollment_token\":\"auto-token-xyz\"", "\"client_type\":\"campusrelay_client\"", "\"reported_name\":\"TEST-PC\"" })
                if (!autoBody.Contains(expected, StringComparison.Ordinal)) throw new Exception("auto-provision body missing " + expected + " in " + autoBody);
            var telemetryRequest = all.Single(r => r.Path == "/devices/12/telemetry");
            if (telemetryRequest.Method != "POST") throw new Exception("telemetry method wrong");
            if (telemetryRequest.Authorization != "Bearer crdev_auto_secret") throw new Exception("device bearer auth missing");
            var telemetryBody = telemetryRequest.Body;
            foreach (var expected in new[] { "\"app_version\":\"1.2.3\"", "\"ws_connected\":true", "\"notifications_received\":1", "\"notifications_failed\":0", "\"update_status\":\"idle\"", "\"pending_version\":\"\"", "\"policy_revision\":5" })
                if (!telemetryBody.Contains(expected, StringComparison.Ordinal)) throw new Exception("telemetry body missing " + expected + " in " + telemetryBody);
            foreach (var forbidden in new[] { "content", "title", "sender", "logs", "secret", "token" })
                if (telemetryBody.Contains(forbidden, StringComparison.OrdinalIgnoreCase)) throw new Exception("telemetry body leaked " + forbidden);
            if (!all.Single(r => r.Path == "/devices/12/policy").Authorization.StartsWith("Bearer ", StringComparison.Ordinal)) throw new Exception("policy auth missing");
            Console.WriteLine("PROTOCOL_CHECK_OK requests=" + all.Length);
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { await serverTask; } catch (Exception) { }
        }
    }

    private static async Task ServeAsync(TcpClient client, ConcurrentQueue<(string Method, string Path, string Body, string Authorization)> requests)
    {
        using var _ = client;
        try
        {
            using var stream = client.GetStream();
            var buffer = new byte[65536];
            var total = 0;
            var headerEnd = -1;
            while (headerEnd < 0 && total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total));
                if (read <= 0) break;
                total += read;
                headerEnd = Encoding.ASCII.GetString(buffer, 0, total).IndexOf("\r\n\r\n", StringComparison.Ordinal);
            }
            if (headerEnd < 0) return;
            var head = Encoding.ASCII.GetString(buffer, 0, headerEnd);
            var headers = head.Split("\r\n");
            var first = headers[0].Split(' ');
            var method = first[0];
            var path = first[1];
            var contentLength = 0;
            var authorization = "";
            foreach (var header in headers.Skip(1))
            {
                if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) contentLength = int.Parse(header["Content-Length:".Length..].Trim());
                if (header.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)) authorization = header["Authorization:".Length..].Trim();
            }
            var bodyStart = headerEnd + 4;
            while (total - bodyStart < contentLength)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total));
                if (read <= 0) break;
                total += read;
            }
            var body = Encoding.UTF8.GetString(buffer, bodyStart, Math.Max(0, Math.Min(contentLength, total - bodyStart)));
            requests.Enqueue((method, path, body, authorization));
            var status = "200 OK";
            string responseJson;
            if (path == "/devices/provision")
            {
                status = "201 Created";
                responseJson = @"{""device_id"":11,""serial_number"":""AUTO-TESTSERIAL"",""name"":""教室终端 tests"",""device_secret"":""crdev_test_secret"",""school_name"":""测试学校"",""classroom_id"":3,""classroom_name"":""测试班"",""client_type"":""campusrelay_client"",""registration_source"":""enrollment_code""}";
            }
            else if (path == "/devices/auto-provision")
            {
                status = "201 Created";
                responseJson = @"{""configured"":false,""device_id"":12,""serial_number"":""AUTO-AUTOENROLL"",""name"":""自动接入终端"",""device_secret"":""crdev_auto_secret"",""school_name"":""测试学校"",""device_type"":""display"",""client_type"":""campusrelay_client"",""registration_source"":""auto_enroll""}";
            }
            else if (path == "/devices/12/policy")
            {
                responseJson = @"{""status"":""ok"",""revision"":5,""policy"":{""telemetry_interval_minutes"":2,""auto_update_enabled"":true,""update_channel"":""stable"",""target_version"":""9.9.9"",""auto_install_enabled"":false,""install_window_start"":""22:00"",""install_window_end"":""06:00"",""log_level"":""info"",""diagnostics_upload_enabled"":true}}";
            }
            else if (method == "POST" && path == "/devices/12/telemetry")
            {
                responseJson = @"{""status"":""ok""}";
            }
            else
            {
                status = "404 Not Found";
                responseJson = @"{""detail"":""not found""}";
            }
            var payload = Encoding.UTF8.GetBytes(responseJson);
            var headerBytes = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(headerBytes);
            await stream.WriteAsync(payload);
            await stream.FlushAsync();
        }
        catch (Exception) { }
    }
}

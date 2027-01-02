using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace CampusRelayClient.App;

public sealed record DeviceMessage(int MessageId, string? Title, string Content, string MessageType, string? CreatedAt, int DurationSeconds = 5, string? SenderName = null, bool RequiresConfirmation = false)
{
    public string DisplayTitle()
    {
        var levelName = LevelName(MessageType);
        var title = string.IsNullOrWhiteSpace(Title) ? "新通知" : Title.Trim();
        var sender = string.IsNullOrWhiteSpace(SenderName) ? "未知发送人" : SenderName.Trim();
        return $"{sender} - {title}（{levelName}）";
    }

    public static string LevelName(string? messageType) => (messageType ?? "").Trim().ToLowerInvariant() switch
    {
        "text" => "普通通知",
        "notice" => "重要通知",
        "reminder" => "紧急通知",
        _ => "新通知",
    };
}
public sealed record DeviceConfiguration(bool Configured, string? SchoolName, string? SchoolAddress, int? ClassroomId, string? ClassroomName);
public sealed record ProvisionedDevice(int DeviceId, string SerialNumber, string Name, string DeviceSecret, string? SchoolName, int? ClassroomId, string? ClassroomName, string? ClientType = null, string? RegistrationSource = null);

/// <summary>远程策略（GET /devices/{id}/policy）：字段均可缺省，缺省表示沿用上一版。</summary>
public sealed record DevicePolicy(
    string Status,
    int Revision,
    int? TelemetryIntervalMinutes,
    bool? AutoUpdateEnabled,
    string? UpdateChannel,
    string? TargetVersion,
    bool? AutoInstallEnabled,
    string? InstallWindowStart,
    string? InstallWindowEnd,
    string? LogLevel,
    bool? DiagnosticsUploadEnabled)
{
    public static DevicePolicy? Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json.TrimStart('\uFEFF'));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var hasPolicy = root.TryGetProperty("policy", out var policy) && policy.ValueKind == JsonValueKind.Object;
            if (!hasPolicy) policy = root;
            var status = GetString(root, "status") ?? "ok";
            var revision = GetInt(root, "revision") ?? GetInt(policy, "revision") ?? 0;
            return new DevicePolicy(
                status,
                revision,
                GetInt(policy, "telemetry_interval_minutes"),
                GetBool(policy, "auto_update_enabled"),
                GetString(policy, "update_channel"),
                GetString(policy, "target_version"),
                GetBool(policy, "auto_install_enabled"),
                GetString(policy, "install_window_start"),
                GetString(policy, "install_window_end"),
                GetString(policy, "log_level"),
                GetBool(policy, "diagnostics_upload_enabled"));
        }
        catch (JsonException) { return null; }
    }

    private static string? GetString(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static int? GetInt(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    private static bool? GetBool(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.True) return true;
        if (value.ValueKind == JsonValueKind.False) return false;
        if (value.ValueKind == JsonValueKind.String && bool.TryParse(value.GetString(), out var parsed)) return parsed;
        return null;
    }
}

/// <summary>设备遥测：只包含运行状态字段，绝不包含消息正文/标题/发送人/日志文本/密钥。</summary>
public sealed record DeviceTelemetry(
    string AppVersion,
    string OsVersion,
    long UptimeSeconds,
    bool WsConnected,
    long NotificationsReceived,
    long NotificationsFailed,
    string UpdateStatus,
    string PendingVersion,
    int PolicyRevision)
{
    public string ToJson() => JsonSerializer.Serialize(new
    {
        app_version = AppVersion,
        os_version = OsVersion,
        uptime_seconds = UptimeSeconds,
        ws_connected = WsConnected,
        notifications_received = NotificationsReceived,
        notifications_failed = NotificationsFailed,
        update_status = UpdateStatus,
        pending_version = PendingVersion,
        policy_revision = PolicyRevision
    });
}

/// <summary>设备消息与班级配置接口：拉取/确认消息，以及提交学校与班级名称。</summary>
public sealed class DeviceMessageApi : IDisposable
{
    private readonly HttpClient _http;
    private readonly int _deviceId;

    private static HttpClient CreateHttpClient(Uri serverUri) => new() { BaseAddress = new Uri(serverUri.ToString().TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(15) };

    public const string DefaultClientType = "campusrelay_client";

    public static async Task<ProvisionedDevice> ProvisionAsync(Uri serverUri, string enrollmentCode, string className, CancellationToken ct = default, string? clientType = DefaultClientType, string? reportedName = null)
    {
        var body = new Dictionary<string, object?>
        {
            ["enrollment_code"] = enrollmentCode,
            ["class_name"] = className,
            ["client_type"] = string.IsNullOrWhiteSpace(clientType) ? DefaultClientType : clientType!.Trim(),
        };
        if (!string.IsNullOrWhiteSpace(reportedName)) body["reported_name"] = reportedName!.Trim();
        using var http = CreateHttpClient(serverUri);
        using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var response = await http.PostAsync("devices/provision", content, ct);
        await EnsureSuccessAsync(response, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return ParseProvisionedDevice(document.RootElement);
    }

    /// <summary>Device Protocol v1 自动接入：使用学校自动接入令牌注册一个“已接入、待认领”的设备。</summary>
    public static async Task<ProvisionedDevice> AutoProvisionAsync(Uri serverUri, string enrollmentToken, string? reportedName = null, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["enrollment_token"] = enrollmentToken.Trim().ToUpperInvariant(),
            ["client_type"] = DefaultClientType,
            ["reported_name"] = string.IsNullOrWhiteSpace(reportedName) ? Environment.MachineName : reportedName!.Trim(),
        };
        using var http = CreateHttpClient(serverUri);
        using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var response = await http.PostAsync("devices/auto-provision", content, ct);
        await EnsureSuccessAsync(response, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return ParseProvisionedDevice(document.RootElement);
    }

    private static ProvisionedDevice ParseProvisionedDevice(JsonElement root)
    {
        var schoolName = root.TryGetProperty("school_name", out var sn) && sn.ValueKind == JsonValueKind.String ? sn.GetString() : null;
        var classroomId = root.TryGetProperty("classroom_id", out var cid) && cid.ValueKind == JsonValueKind.Number ? cid.GetInt32() : (int?)null;
        var classroomName = root.TryGetProperty("classroom_name", out var cn) && cn.ValueKind == JsonValueKind.String ? cn.GetString() : null;
        var clientType = root.TryGetProperty("client_type", out var ctValue) && ctValue.ValueKind == JsonValueKind.String ? ctValue.GetString() : null;
        var registrationSource = root.TryGetProperty("registration_source", out var rs) && rs.ValueKind == JsonValueKind.String ? rs.GetString() : null;
        return new ProvisionedDevice(
            root.GetProperty("device_id").GetInt32(),
            root.TryGetProperty("serial_number", out var serial) && serial.ValueKind == JsonValueKind.String ? serial.GetString() ?? "" : "",
            root.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() ?? "教室终端" : "教室终端",
            root.GetProperty("device_secret").GetString() ?? "",
            schoolName,
            classroomId,
            classroomName,
            clientType,
            registrationSource);
    }

    public DeviceMessageApi(Uri serverUri, int deviceId, string deviceSecret)
    {
        _http = CreateHttpClient(serverUri);
        _deviceId = deviceId;
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", deviceSecret);
    }

    public async Task<IReadOnlyList<DeviceMessage>> PullAsync(CancellationToken ct = default)
    {
        using var response = await _http.GetAsync($"devices/{_deviceId}/messages?limit=20", ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var result = new List<DeviceMessage>();
        foreach (var item in document.RootElement.GetProperty("messages").EnumerateArray())
        {
            result.Add(new DeviceMessage(
                item.GetProperty("message_id").GetInt32(),
                item.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String ? title.GetString() : null,
                item.GetProperty("content").GetString() ?? "",
                item.TryGetProperty("message_type", out var type) ? type.GetString() ?? "text" : "text",
                item.TryGetProperty("created_at", out var created) && created.ValueKind == JsonValueKind.String ? created.GetString() : null,
                item.TryGetProperty("duration_seconds", out var duration) && duration.ValueKind == JsonValueKind.Number ? duration.GetInt32() : 5,
                item.TryGetProperty("sender_name", out var senderName) && senderName.ValueKind == JsonValueKind.String ? senderName.GetString() : null,
                item.TryGetProperty("requires_confirmation", out var required) && required.ValueKind == JsonValueKind.True));
        }
        return result;
    }

    public async Task AcknowledgeAsync(int messageId, CancellationToken ct = default)
    {
        using var response = await _http.PostAsync($"devices/{_deviceId}/messages/{messageId}/ack", content: null, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task ConfirmAsync(int messageId, CancellationToken ct = default)
    {
        using var response = await _http.PostAsync($"devices/{_deviceId}/messages/{messageId}/confirm", content: null, ct);
        await EnsureSuccessAsync(response, ct);
    }

    public async Task UploadDiagnosticsAsync(string appVersion, string logs, CancellationToken ct = default)
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { app_version = appVersion, logs }), Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync($"devices/{_deviceId}/diagnostics", content, ct);
        await EnsureSuccessAsync(response, ct);
    }

    public async Task<DevicePolicy> GetPolicyAsync(CancellationToken ct = default)
    {
        using var response = await _http.GetAsync($"devices/{_deviceId}/policy", ct);
        await EnsureSuccessAsync(response, ct);
        var json = await response.Content.ReadAsStringAsync(ct);
        return DevicePolicy.Parse(json) ?? throw new InvalidOperationException("远程策略响应格式无效");
    }

    public async Task SendTelemetryAsync(DeviceTelemetry telemetry, CancellationToken ct = default)
    {
        using var content = new StringContent(telemetry.ToJson(), Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync($"devices/{_deviceId}/telemetry", content, ct);
        await EnsureSuccessAsync(response, ct);
    }


    public async Task<DeviceConfiguration> GetConfigurationAsync(CancellationToken ct = default)
    {
        using var response = await _http.GetAsync($"devices/{_deviceId}/configuration", ct);
        await EnsureSuccessAsync(response, ct);
        return await ParseConfigurationAsync(response, ct);
    }

    public async Task<DeviceConfiguration> SaveConfigurationAsync(string className, CancellationToken ct = default)
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { class_name = className }), Encoding.UTF8, "application/json");
        using var response = await _http.PutAsync($"devices/{_deviceId}/configuration", content, ct);
        await EnsureSuccessAsync(response, ct);
        return await ParseConfigurationAsync(response, ct);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var detail = $"请求失败（HTTP {(int)response.StatusCode}）";
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (document.RootElement.TryGetProperty("detail", out var value) && value.GetString() is { Length: > 0 } message) detail = message;
        }
        catch (JsonException) { }
        throw new InvalidOperationException(detail);
    }

    private static async Task<DeviceConfiguration> ParseConfigurationAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = document.RootElement;
        int? classroomId = root.TryGetProperty("classroom_id", out var classroom) && classroom.ValueKind == JsonValueKind.Number ? classroom.GetInt32() : null;
        string? schoolName = root.TryGetProperty("school_name", out var sn) && sn.ValueKind == JsonValueKind.String ? sn.GetString() : null;
        string? schoolAddress = root.TryGetProperty("school_address", out var sa) && sa.ValueKind == JsonValueKind.String ? sa.GetString() : null;
        string? classroomName = root.TryGetProperty("classroom_name", out var cn) && cn.ValueKind == JsonValueKind.String ? cn.GetString() : null;
        return new DeviceConfiguration(root.GetProperty("configured").GetBoolean(), schoolName, schoolAddress, classroomId, classroomName);
    }

    public void Dispose() => _http.Dispose();
}

using System.Net.Http;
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
public sealed record DeviceConfiguration(bool Configured, string? SchoolToken, string? SchoolName, string? SchoolAddress, int? ClassroomId, string? ClassroomName);
public sealed record SchoolOption(string SetupToken, string Name, string Address)
{
    public string Display => string.IsNullOrWhiteSpace(Address) ? Name : $"{Name} · {Address}";
}
public sealed record ProvisionedDevice(int DeviceId, string SerialNumber, string Name);

/// <summary>设备消息与班级配置接口：拉取/确认消息，以及提交学校与班级名称。</summary>
public sealed class DeviceMessageApi : IDisposable
{
    private readonly HttpClient _http;
    private readonly int _deviceId;
    private readonly string _serialNumber;

    private static HttpClient CreateHttpClient(Uri serverUri) => new() { BaseAddress = new Uri(serverUri.ToString().TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(15) };

    public static async Task<ProvisionedDevice> ProvisionAsync(Uri serverUri, CancellationToken ct = default)
    {
        using var http = CreateHttpClient(serverUri);
        using var response = await http.PostAsync("devices/provision", content: null, ct);
        await EnsureSuccessAsync(response, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = document.RootElement;
        return new ProvisionedDevice(root.GetProperty("device_id").GetInt32(), root.GetProperty("serial_number").GetString() ?? "", root.TryGetProperty("name", out var name) ? name.GetString() ?? "教室终端" : "教室终端");
    }

    public DeviceMessageApi(Uri serverUri, int deviceId, string serialNumber)
    {
        _http = CreateHttpClient(serverUri);
        _deviceId = deviceId;
        _serialNumber = serialNumber;
    }

    private string Query => $"serial_number={Uri.EscapeDataString(_serialNumber)}";

    public async Task<IReadOnlyList<DeviceMessage>> PullAsync(CancellationToken ct = default)
    {
        using var response = await _http.GetAsync($"devices/{_deviceId}/messages?{Query}&limit=20", ct);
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
        using var response = await _http.PostAsync($"devices/{_deviceId}/messages/{messageId}/ack?{Query}", content: null, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task ConfirmAsync(int messageId, CancellationToken ct = default)
    {
        using var response = await _http.PostAsync($"devices/{_deviceId}/messages/{messageId}/confirm?{Query}", content: null, ct);
        await EnsureSuccessAsync(response, ct);
    }

    public async Task UploadDiagnosticsAsync(string appVersion, string logs, CancellationToken ct = default)
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { app_version = appVersion, logs }), Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync($"devices/{_deviceId}/diagnostics?{Query}", content, ct);
        await EnsureSuccessAsync(response, ct);
    }

    public async Task<IReadOnlyList<SchoolOption>> GetSchoolsAsync(CancellationToken ct = default)
    {
        using var response = await _http.GetAsync("devices/schools", ct);
        await EnsureSuccessAsync(response, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var result = new List<SchoolOption>();
        foreach (var item in document.RootElement.GetProperty("schools").EnumerateArray())
        {
            result.Add(new SchoolOption(
                item.GetProperty("setup_token").GetString() ?? "",
                item.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "",
                item.TryGetProperty("address", out var address) && address.ValueKind == JsonValueKind.String ? address.GetString() ?? "" : ""));
        }
        return result;
    }

    public async Task<DeviceConfiguration> GetConfigurationAsync(CancellationToken ct = default)
    {
        using var response = await _http.GetAsync($"devices/{_deviceId}/configuration?{Query}", ct);
        await EnsureSuccessAsync(response, ct);
        return await ParseConfigurationAsync(response, ct);
    }

    public async Task<DeviceConfiguration> SaveConfigurationAsync(string setupToken, string password, string className, CancellationToken ct = default)
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { setup_token = setupToken, password, class_name = className }), Encoding.UTF8, "application/json");
        using var response = await _http.PutAsync($"devices/{_deviceId}/configuration?{Query}", content, ct);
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
        string? schoolToken = root.TryGetProperty("school_token", out var school) && school.ValueKind == JsonValueKind.String ? school.GetString() : null;
        int? classroomId = root.TryGetProperty("classroom_id", out var classroom) && classroom.ValueKind == JsonValueKind.Number ? classroom.GetInt32() : null;
        string? schoolName = root.TryGetProperty("school_name", out var sn) && sn.ValueKind == JsonValueKind.String ? sn.GetString() : null;
        string? schoolAddress = root.TryGetProperty("school_address", out var sa) && sa.ValueKind == JsonValueKind.String ? sa.GetString() : null;
        string? classroomName = root.TryGetProperty("classroom_name", out var cn) && cn.ValueKind == JsonValueKind.String ? cn.GetString() : null;
        return new DeviceConfiguration(root.GetProperty("configured").GetBoolean(), schoolToken, schoolName, schoolAddress, classroomId, classroomName);
    }

    public void Dispose() => _http.Dispose();
}
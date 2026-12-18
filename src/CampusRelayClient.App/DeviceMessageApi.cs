using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace CampusRelayClient.App;

public sealed record DeviceMessage(int MessageId, string? Title, string Content, string MessageType, string? CreatedAt);
public sealed record DeviceConfiguration(bool Configured, int? SchoolId, string? SchoolName, string? SchoolAddress, int? ClassroomId, string? ClassroomName);

/// <summary>设备消息与班级配置接口：拉取/确认消息，以及提交学校与班级名称。</summary>
public sealed class DeviceMessageApi : IDisposable
{
    private readonly HttpClient _http;
    private readonly int _deviceId;
    private readonly string _serialNumber;

    public DeviceMessageApi(Uri serverUri, int deviceId, string serialNumber)
    {
        _http = new HttpClient { BaseAddress = new Uri(serverUri.ToString().TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(15) };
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
                item.TryGetProperty("created_at", out var created) && created.ValueKind == JsonValueKind.String ? created.GetString() : null));
        }
        return result;
    }

    public async Task AcknowledgeAsync(int messageId, CancellationToken ct = default)
    {
        using var response = await _http.PostAsync($"devices/{_deviceId}/messages/{messageId}/ack?{Query}", content: null, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task<DeviceConfiguration> GetConfigurationAsync(CancellationToken ct = default)
    {
        using var response = await _http.GetAsync($"devices/{_deviceId}/configuration?{Query}", ct);
        await EnsureSuccessAsync(response, ct);
        return await ParseConfigurationAsync(response, ct);
    }

    public async Task<DeviceConfiguration> SaveConfigurationAsync(string school, string className, string? schoolAddress = null, CancellationToken ct = default)
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { school, school_address = schoolAddress, class_name = className }), Encoding.UTF8, "application/json");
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
        int? schoolId = root.TryGetProperty("school_id", out var school) && school.ValueKind == JsonValueKind.Number ? school.GetInt32() : null;
        int? classroomId = root.TryGetProperty("classroom_id", out var classroom) && classroom.ValueKind == JsonValueKind.Number ? classroom.GetInt32() : null;
        string? schoolName = root.TryGetProperty("school_name", out var sn) && sn.ValueKind == JsonValueKind.String ? sn.GetString() : null;
        string? schoolAddress = root.TryGetProperty("school_address", out var sa) && sa.ValueKind == JsonValueKind.String ? sa.GetString() : null;
        string? classroomName = root.TryGetProperty("classroom_name", out var cn) && cn.ValueKind == JsonValueKind.String ? cn.GetString() : null;
        return new DeviceConfiguration(root.GetProperty("configured").GetBoolean(), schoolId, schoolName, schoolAddress, classroomId, classroomName);
    }

    public void Dispose() => _http.Dispose();
}
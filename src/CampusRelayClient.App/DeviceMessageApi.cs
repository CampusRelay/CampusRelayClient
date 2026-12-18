using System.Net.Http;
using System.Text.Json;

namespace CampusRelayClient.App;

public sealed record DeviceMessage(int MessageId, string? Title, string Content, string MessageType, string? CreatedAt);

/// <summary>从服务器拉取待收消息并回传 ACK。</summary>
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

    public async Task<IReadOnlyList<DeviceMessage>> PullAsync(CancellationToken ct = default)
    {
        var query = $"serial_number={Uri.EscapeDataString(_serialNumber)}&limit=20";
        using var response = await _http.GetAsync($"devices/{_deviceId}/messages?{query}", ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var result = new List<DeviceMessage>();
        var messages = document.RootElement.GetProperty("messages");
        foreach (var item in messages.EnumerateArray())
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
        var query = $"serial_number={Uri.EscapeDataString(_serialNumber)}";
        using var response = await _http.PostAsync($"devices/{_deviceId}/messages/{messageId}/ack?{query}", content: null, ct);
        response.EnsureSuccessStatusCode();
    }

    public void Dispose() => _http.Dispose();
}

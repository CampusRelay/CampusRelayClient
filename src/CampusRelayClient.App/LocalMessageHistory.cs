using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CampusRelayClient.App;

public sealed class LocalMessageRecord
{
    public int MessageId { get; set; }
    public string? Title { get; set; }
    public string Content { get; set; } = "";
    public string MessageType { get; set; } = "text";
    public string? CreatedAt { get; set; }
    public int DurationSeconds { get; set; } = 5;
    public string? SenderName { get; set; }
    public bool RequiresConfirmation { get; set; }
    public DateTime ReceivedAt { get; set; } = DateTime.Now;

    [JsonIgnore]
    public string Header => $"{ReceivedAt:MM-dd HH:mm} · {SenderName ?? "未知发送人"} · {Title ?? "无标题消息"} · {DeviceMessage.LevelName(MessageType)}{(RequiresConfirmation ? " · 需确认" : "")}";

    [JsonIgnore]
    public string Body => Content;
}

public static class LocalMessageHistory
{
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    public static string StorePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CampusRelay", "message-history.json");

    public static IReadOnlyList<LocalMessageRecord> Load()
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(StorePath)) return [];
                return JsonSerializer.Deserialize<List<LocalMessageRecord>>(File.ReadAllText(StorePath)) ?? [];
            }
            catch (Exception) { return []; }
        }
    }

    public static void Append(DeviceMessage message)
    {
        lock (Gate)
        {
            try
            {
                var records = new List<LocalMessageRecord>();
                if (File.Exists(StorePath))
                {
                    try { records = JsonSerializer.Deserialize<List<LocalMessageRecord>>(File.ReadAllText(StorePath)) ?? []; }
                    catch (Exception) { records = []; }
                }
                if (records.Any(item => item.MessageId == message.MessageId)) return;
                records.Add(new LocalMessageRecord
                {
                    MessageId = message.MessageId,
                    Title = message.Title,
                    Content = message.Content,
                    MessageType = message.MessageType,
                    CreatedAt = message.CreatedAt,
                    DurationSeconds = message.DurationSeconds,
                    SenderName = message.SenderName,
                    RequiresConfirmation = message.RequiresConfirmation,
                    ReceivedAt = DateTime.Now,
                });
                Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
                File.WriteAllText(StorePath, JsonSerializer.Serialize(records, JsonOptions));
            }
            catch (Exception) { /* 本地消息记录失败不能阻止接收通知 */ }
        }
    }
}

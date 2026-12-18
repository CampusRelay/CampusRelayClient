using System.Media;
using System.IO;

namespace CampusRelayClient.App;

public static class NotificationSound
{
    private static readonly SoundPlayer Player = new();
    private static readonly bool Available;

    static NotificationSound()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "notification.wav");
            if (File.Exists(path))
            {
                Player.SoundLocation = path;
                Player.Load();
                Available = true;
            }
        }
        catch (Exception) { /* 提示音缺失不应影响消息显示 */ }
    }

    public static void Play()
    {
        if (!Available) return;
        try { Player.Play(); }
        catch (Exception) { /* 音频设备不可用时静默 */ }
    }
}

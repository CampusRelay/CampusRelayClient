using System.IO;
using System.Windows.Media;

namespace CampusRelayClient.App;

public static class NotificationSound
{
    private static readonly MediaPlayer Player = new();
    private static readonly bool Available;

    static NotificationSound()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "notification.wav");
            if (File.Exists(path))
            {
                Player.Open(new Uri(path, UriKind.Absolute));
                Available = true;
            }
        }
        catch (Exception) { /* 提示音缺失不应影响消息显示 */ }
    }

    public static void Play(double volume)
    {
        if (!Available) return;
        try
        {
            Player.Stop();
            Player.Volume = Math.Clamp(volume, 0, 1);
            Player.Position = TimeSpan.Zero;
            Player.Play();
        }
        catch (Exception) { /* 音频设备不可用时静默 */ }
    }
}
using System.IO;
using System.Text.Json;

namespace CampusRelayClient.App;

public sealed class ClientSettings
{
    public string ServerUrl { get; set; } = "https://cr.orlyn.top/";
    public string DeviceId { get; set; } = "";
    public string DeviceServerUrl { get; set; } = "";
    public string SerialNumber { get; set; } = "";
    public string DeviceSecret { get; set; } = "";
    public bool SoundEnabled { get; set; } = true;
    public double SoundVolume { get; set; } = 0.8;
    public string SchoolName { get; set; } = "";
    public string SchoolAddress { get; set; } = "";
    public string ClassName { get; set; } = "";
    public bool FadeAnimationEnabled { get; set; } = true;
    public int NotificationOpacityNormal { get; set; } = 75;
    public int NotificationOpacityOther { get; set; } = 65;

    public static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "CampusRelay", "client-settings.json");

    public static ClientSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
                return JsonSerializer.Deserialize<ClientSettings>(File.ReadAllText(SettingsPath)) ?? new ClientSettings();
        }
        catch (Exception) { /* 配置文件损坏时回退到默认值 */ }
        return new ClientSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception) { /* 本轮先不因配置写入失败阻止连接 */ }
    }
}
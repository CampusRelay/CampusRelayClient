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
    public string ClientType { get; set; } = "";
    public string RegistrationSource { get; set; } = "";
    // 自动接入（--auto-enroll / 预置令牌）：成功后立即清空，不得写入日志或诊断信息。
    public string AutoEnrollToken { get; set; } = "";
    public bool AutoEnrolled { get; set; }
    public bool SoundEnabled { get; set; } = true;
    public double SoundVolume { get; set; } = 0.8;
    public string SchoolName { get; set; } = "";
    public string SchoolAddress { get; set; } = "";
    public string ClassName { get; set; } = "";
    public bool FadeAnimationEnabled { get; set; } = true;
    public int NotificationOpacityNormal { get; set; } = 75;
    public int NotificationOpacityOther { get; set; } = 65;
    // 诊断隐私：关闭后停止自动上报（手动上传保留）。
    public bool DiagnosticsUploadEnabled { get; set; } = true;

    // 远程策略缓存（GET /devices/{id}/policy）。
    public int PolicyRevision { get; set; }
    public bool AutoUpdateEnabled { get; set; }
    public string UpdateChannel { get; set; } = "stable";
    public string TargetVersion { get; set; } = "";
    public bool AutoInstallEnabled { get; set; }
    public string InstallWindowStart { get; set; } = "";
    public string InstallWindowEnd { get; set; } = "";
    public int TelemetryIntervalMinutes { get; set; } = 5;
    public string LogLevel { get; set; } = "";

    // 升级状态（安装前排空写入，下次启动上报升级结果）。
    public string UpdateStatus { get; set; } = "";
    public string PendingVersion { get; set; } = "";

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

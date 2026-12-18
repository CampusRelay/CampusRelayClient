using System.IO;
using System.Reflection;
using Microsoft.Win32;

namespace CampusRelayClient.App;

/// <summary>通过当前用户的 Run 注册表项登记开机启动，不需要管理员权限。</summary>
public static class StartupRegistration
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "CampusRelayClient";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) is string value && !string.IsNullOrWhiteSpace(value);
        }
        catch (Exception) { return false; }
    }

    public static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true)
            ?? throw new InvalidOperationException("无法打开当前用户的启动项注册表");
        if (enabled) key.SetValue(ValueName, BuildCommand(), RegistryValueKind.String);
        else key.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    private static string BuildCommand()
    {
        var processPath = Environment.ProcessPath
            ?? throw new InvalidOperationException("无法取得客户端程序路径");
        if (string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var assemblyPath = Assembly.GetEntryAssembly()?.Location;
            if (string.IsNullOrWhiteSpace(assemblyPath)) throw new InvalidOperationException("无法取得客户端程序集路径");
            return $"\"{processPath}\" \"{assemblyPath}\" --autostart";
        }
        return $"\"{processPath}\" --autostart";
    }
}

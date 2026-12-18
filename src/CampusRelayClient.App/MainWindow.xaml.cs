using System.Windows;
using System.Windows.Media;

namespace CampusRelayClient.App;

public partial class MainWindow : Window
{
    private DeviceConnection? _connection;
    private readonly ClientSettings _settings;

    public MainWindow()
    {
        InitializeComponent();
        _settings = ClientSettings.Load();
        ServerUrlBox.Text = _settings.ServerUrl;
        DeviceIdBox.Text = _settings.DeviceId;
        SerialNumberBox.Text = _settings.SerialNumber;
        Closed += async (_, _) => await DisconnectAsync();
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_connection is not null) return;
        if (!TryBuildUri(out var uri, out var error))
        {
            AppendLog(error);
            return;
        }

        _settings.ServerUrl = ServerUrlBox.Text.Trim();
        _settings.DeviceId = DeviceIdBox.Text.Trim();
        _settings.SerialNumber = SerialNumberBox.Text.Trim();
        _settings.Save();

        var connection = new DeviceConnection(uri!, TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(30));
        connection.OnlineChanged += OnOnlineChanged;
        connection.TextReceived += OnTextReceived;
        _connection = connection;
        ConnectButton.IsEnabled = false;
        DisconnectButton.IsEnabled = true;
        AppendLog($"正在连接 {uri!.GetLeftPart(UriPartial.Authority)} …");
        connection.Start();
        await Task.CompletedTask;
    }

    private async void DisconnectButton_Click(object sender, RoutedEventArgs e)
    {
        await DisconnectAsync();
    }

    private async Task DisconnectAsync()
    {
        var connection = _connection;
        _connection = null;
        if (connection is not null)
        {
            connection.OnlineChanged -= OnOnlineChanged;
            connection.TextReceived -= OnTextReceived;
            await connection.DisposeAsync();
            AppendLog("已断开连接");
        }
        ConnectButton.IsEnabled = true;
        DisconnectButton.IsEnabled = false;
        SetOnline(false, "尚未连接");
    }

    private bool TryBuildUri(out Uri? uri, out string error)
    {
        uri = null;
        error = "";
        if (!Uri.TryCreate(ServerUrlBox.Text.Trim(), UriKind.Absolute, out var server)
            || (server.Scheme != Uri.UriSchemeHttp && server.Scheme != Uri.UriSchemeHttps))
        {
            error = "服务器地址必须是以 http:// 或 https:// 开头的完整地址";
            return false;
        }
        if (!int.TryParse(DeviceIdBox.Text.Trim(), out var deviceId) || deviceId <= 0)
        {
            error = "设备 ID 必须是正整数";
            return false;
        }
        var serial = SerialNumberBox.Text.Trim();
        if (serial.Length == 0)
        {
            error = "请输入设备序列号";
            return false;
        }
        var scheme = server.Scheme == Uri.UriSchemeHttps ? "wss" : "ws";
        var path = server.AbsolutePath.TrimEnd('/');
        uri = new Uri($"{scheme}://{server.Authority}{path}/devices/{deviceId}/ws?serial_number={Uri.EscapeDataString(serial)}");
        return true;
    }

    private void OnOnlineChanged(bool online)
    {
        Dispatcher.Invoke(() =>
        {
            SetOnline(online, online ? "在线" : "离线，正在重连…");
            AppendLog(online ? "WebSocket 已连接" : "WebSocket 已断开");
        });
    }

    private void OnTextReceived(string text)
    {
        Dispatcher.Invoke(() => AppendLog(text));
    }

    private void SetOnline(bool online, string label)
    {
        StatusText.Text = label;
        StatusDot.Fill = new SolidColorBrush(online
            ? Color.FromRgb(32, 163, 107)
            : Color.FromRgb(154, 165, 181));
    }

    private void AppendLog(string text)
    {
        if (LogBox.Text.Length > 9000) LogBox.Text = LogBox.Text[^4000..];
        if (LogBox.Text.Length > 0) LogBox.AppendText(Environment.NewLine);
        LogBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {text}");
        LogBox.ScrollToEnd();
    }
}

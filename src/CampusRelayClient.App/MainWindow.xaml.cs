using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CampusRelayClient.App;

public partial class MainWindow : Window
{
    private DeviceConnection? _connection;
    private DeviceMessageApi? _messageApi;
    private readonly SemaphoreSlim _messageGate = new(1, 1);
    private readonly Queue<DeviceMessage> _notificationQueue = new();
    private NotificationWindow? _notificationWindow;
    private readonly HashSet<int> _shownAwaitingAck = new();
    private CancellationTokenSource? _messagePollCts;
    private Task? _messagePollTask;
    private readonly ClientSettings _settings;

    public MainWindow()
    {
        _settings = ClientSettings.Load();
        InitializeComponent();
        ServerUrlBox.Text = _settings.ServerUrl;
        DeviceIdBox.Text = _settings.DeviceId;
        SerialNumberBox.Text = _settings.SerialNumber;
        SchoolNameBox.Text = _settings.SchoolName;
        SchoolAddressBox.Text = _settings.SchoolAddress;
        ClassNameBox.Text = _settings.ClassName;
        SoundCheckBox.IsChecked = _settings.SoundEnabled;
        VolumeSlider.Value = Math.Clamp(_settings.SoundVolume, 0.2, 1.0);
        VolumeSlider.IsEnabled = _settings.SoundEnabled;
        VolumeLabel.Text = $"{Math.Round(VolumeSlider.Value * 100):0}%";
        VolumeSlider.ValueChanged += VolumeSlider_ValueChanged;
        AutoStartCheckBox.IsChecked = StartupRegistration.IsEnabled();
        Loaded += (_, _) =>
        {
            if (_connection is null && int.TryParse(DeviceIdBox.Text.Trim(), out var id) && id > 0 && !string.IsNullOrWhiteSpace(SerialNumberBox.Text))
                ConnectButton_Click(this, new RoutedEventArgs());
        };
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
        _settings.SoundEnabled = SoundCheckBox.IsChecked == true;
        _settings.SoundVolume = VolumeSlider.Value;
        _settings.Save();

        var connection = new DeviceConnection(uri!, TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(30));
        connection.OnlineChanged += OnOnlineChanged;
        connection.TextReceived += OnTextReceived;
        _messageApi = new DeviceMessageApi(new Uri(ServerUrlBox.Text.Trim()), int.Parse(DeviceIdBox.Text.Trim()), SerialNumberBox.Text.Trim());
        _shownAwaitingAck.Clear();
        _messagePollCts = new CancellationTokenSource();
        _messagePollTask = RunMessagePollingAsync(_messagePollCts.Token);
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
        if (_messagePollCts is not null)
        {
            _messagePollCts.Cancel();
            if (_messagePollTask is not null)
            {
                try { await _messagePollTask; } catch (OperationCanceledException) { }
                _messagePollTask = null;
            }
            _messagePollCts.Dispose();
            _messagePollCts = null;
        }
        _messageApi?.Dispose();
        _messageApi = null;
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

    private void SoundCheckBox_Click(object sender, RoutedEventArgs e)
    {
        _settings.SoundEnabled = SoundCheckBox.IsChecked == true;
        VolumeSlider.IsEnabled = _settings.SoundEnabled;
        _settings.Save();
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        VolumeLabel.Text = $"{Math.Round(e.NewValue * 100):0}%";
        _settings.SoundVolume = e.NewValue;
        _settings.Save();
    }

    private void AutoStartCheckBox_Click(object sender, RoutedEventArgs e)
    {
        var enabled = AutoStartCheckBox.IsChecked == true;
        try
        {
            StartupRegistration.SetEnabled(enabled);
            AppendLog(enabled ? "已开启开机启动（登录 Windows 后自动连接）" : "已关闭开机启动");
        }
        catch (Exception error)
        {
            AppendLog("设置开机启动失败：" + error.Message);
            AutoStartCheckBox.IsChecked = StartupRegistration.IsEnabled();
        }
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
            if (online)
            {
                _ = ProcessPendingMessagesAsync(_messagePollCts?.Token ?? CancellationToken.None);
                _ = LoadDeviceConfigurationAsync();
            }
        });
    }

    private void OnTextReceived(string text)
    {
        Dispatcher.Invoke(() =>
        {
            AppendLog(text);
            if (text.Contains("\"new_message\"")) _ = ProcessPendingMessagesAsync(_messagePollCts?.Token ?? CancellationToken.None);
        });
    }

    private async Task RunMessagePollingAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
                await ProcessPendingMessagesAsync(ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task ProcessPendingMessagesAsync(CancellationToken ct = default)
    {
        var api = _messageApi;
        if (api is null) return;
        try { if (!await _messageGate.WaitAsync(0, ct)) return; }
        catch (OperationCanceledException) { return; }
        try
        {
            foreach (var message in await api.PullAsync(ct))
            {
                if (_shownAwaitingAck.Add(message.MessageId)) Dispatcher.Invoke(() => ShowMessage(message));
                await api.AcknowledgeAsync(message.MessageId, ct);
                _shownAwaitingAck.Remove(message.MessageId);
                Dispatcher.Invoke(() => AppendLog($"已确认消息 #{message.MessageId}"));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            Dispatcher.Invoke(() => AppendLog("拉取或确认消息失败：" + error.Message));
        }
        finally { _messageGate.Release(); }
    }

    private async Task LoadDeviceConfigurationAsync()
    {
        var api = _messageApi;
        if (api is null) return;
        try
        {
            var config = await api.GetConfigurationAsync(_messagePollCts?.Token ?? CancellationToken.None);
            ApplyConfiguration(config);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { AppendLog("读取班级配置失败：" + error.Message); }
    }

    private void ApplyConfiguration(DeviceConfiguration config)
    {
        if (!config.Configured) { ConfigStatusText.Text = "尚未提交学校与班级名称，请填写后保存。"; return; }
        SchoolNameBox.Text = config.SchoolName ?? "";
        SchoolAddressBox.Text = config.SchoolAddress ?? "";
        ClassNameBox.Text = config.ClassroomName ?? "";
        _settings.SchoolName = SchoolNameBox.Text;
        _settings.SchoolAddress = SchoolAddressBox.Text;
        _settings.ClassName = ClassNameBox.Text;
        _settings.Save();
        ConfigStatusText.Text = $"已生效：{config.SchoolName} · {config.ClassroomName}";
    }

    private async void SaveClassConfigButton_Click(object sender, RoutedEventArgs e)
    {
        var api = _messageApi;
        if (api is null) { ConfigStatusText.Text = "请先连接服务器后再提交。"; return; }
        var school = SchoolNameBox.Text.Trim();
        var address = SchoolAddressBox.Text.Trim();
        var className = ClassNameBox.Text.Trim();
        if (school.Length == 0 || className.Length == 0) { ConfigStatusText.Text = "请填写学校和班级名称。"; return; }
        SaveClassConfigButton.IsEnabled = false;
        ConfigStatusText.Text = "正在提交配置…";
        try
        {
            var config = await api.SaveConfigurationAsync(school, className, address.Length == 0 ? null : address, _messagePollCts?.Token ?? CancellationToken.None);
            ApplyConfiguration(config);
            AppendLog($"班级配置已提交：{config.SchoolName} · {config.ClassroomName}");
        }
        catch (OperationCanceledException) { ConfigStatusText.Text = "已取消提交。"; }
        catch (Exception error) { ConfigStatusText.Text = error.Message; AppendLog("提交班级配置失败：" + error.Message); }
        finally { SaveClassConfigButton.IsEnabled = true; }
    }

    private void TestNotificationButton_Click(object sender, RoutedEventArgs e)
    {
        var content = TestContentBox.Text.Trim();
        if (content.Length == 0) { TestStatusText.Text = "请填写通知内容。"; return; }
        var level = (TestLevelBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "text";
        var title = TestTitleBox.Text.Trim();
        try
        {
            var window = new NotificationWindow(new DeviceMessage(0, title.Length == 0 ? null : title, content, level, null), TimeSpan.FromSeconds(3));
            window.Show();
            if (_settings.SoundEnabled) NotificationSound.Play(_settings.SoundVolume);
            TestStatusText.Text = "已播放测试通知，仅显示 3 秒。";
        }
        catch (Exception error) { TestStatusText.Text = "播放失败：" + error.Message; }
    }

    private void ShowMessage(DeviceMessage message)
    {
        MessageTitle.Text = string.IsNullOrWhiteSpace(message.Title) ? "新通知" : message.Title;
        MessageBody.Text = message.Content;
        MessagePanel.Visibility = Visibility.Visible;
        MessageEmptyText.Visibility = Visibility.Collapsed;
        AppendLog($"收到消息 #{message.MessageId}：{(message.Title ?? "无标题")}");
        EnqueueNotification(message);
    }

    private void EnqueueNotification(DeviceMessage message)
    {
        _notificationQueue.Enqueue(message);
        if (_notificationWindow is null) ShowNextNotification();
    }

    private void ShowNextNotification()
    {
        if (_notificationQueue.Count == 0) { _notificationWindow = null; return; }
        var next = _notificationQueue.Dequeue();
        try
        {
            var window = new NotificationWindow(next);
            _notificationWindow = window;
            window.Closed += (_, _) => { _notificationWindow = null; ShowNextNotification(); };
            window.Show();
            if (_settings.SoundEnabled) NotificationSound.Play(_settings.SoundVolume);
        }
        catch (Exception error)
        {
            _notificationWindow = null;
            AppendLog("显示醒目通知失败：" + error.Message);
            ShowNextNotification();
        }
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
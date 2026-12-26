using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.IO;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;

namespace CampusRelayClient.App;

public partial class MainWindow : Window
{
    private DeviceConnection? _connection;
    private CancellationTokenSource? _connectTimeoutCts;
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(15);
    private DeviceMessageApi? _messageApi;
    private readonly SemaphoreSlim _messageGate = new(1, 1);
    private readonly Queue<DeviceMessage> _notificationQueue = new();
    private NotificationWindow? _notificationWindow;
    private readonly HashSet<int> _shownAwaitingAck = new();
    private CancellationTokenSource? _messagePollCts;
    private Task? _messagePollTask;
    private readonly ClientSettings _settings;
    private Forms.NotifyIcon? _trayIcon;
    private bool _allowExit;
    private bool _trayTipShown;
    private bool _startupNoticeShown;
    private static string LogsRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CampusRelay", "logs");
    private static string DiagnosticLogPath => Path.Combine(LogsRoot, DateTime.Now.ToString("yyyy-MM"), DateTime.Now.ToString("yyyy-MM-dd") + ".log");
    private DateTime _lastDiagnosticsUploadAt = DateTime.MinValue;
    private ClientUpdateInfo? _pendingUpdate;
    private string? _downloadedUpdatePath;
    private bool _updateCheckRunning;

    public MainWindow()
    {
        _settings = ClientSettings.Load();
        InitializeComponent();
        RefreshDeviceInfo();
        RefreshMessageHistory();
        ServerUrlBox.Text = _settings.ServerUrl;
        ClassNameBox.Text = _settings.ClassName;
        ServerUrlBox.TextChanged += ConnectionInput_TextChanged;
        EnrollmentCodeBox.TextChanged += ConnectionInput_TextChanged;
        ClassNameBox.TextChanged += ConnectionInput_TextChanged;
        SoundCheckBox.IsChecked = _settings.SoundEnabled;
        VolumeSlider.Value = Math.Clamp(_settings.SoundVolume, 0.2, 1.0);
        VolumeSlider.IsEnabled = _settings.SoundEnabled;
        VolumeLabel.Text = $"{Math.Round(VolumeSlider.Value * 100):0}%";
        VolumeSlider.ValueChanged += VolumeSlider_ValueChanged;
        NormalOpacitySlider.Value = Math.Clamp(_settings.NotificationOpacityNormal, 60, 95);
        OtherOpacitySlider.Value = Math.Clamp(_settings.NotificationOpacityOther, 60, 95);
        NormalOpacityLabel.Text = $"{NormalOpacitySlider.Value:0}%";
        OtherOpacityLabel.Text = $"{OtherOpacitySlider.Value:0}%";
        NormalOpacitySlider.ValueChanged += NormalOpacitySlider_ValueChanged;
        OtherOpacitySlider.ValueChanged += OtherOpacitySlider_ValueChanged;
        AutoStartCheckBox.IsChecked = StartupRegistration.IsEnabled();
        FadeAnimationCheckBox.IsChecked = _settings.FadeAnimationEnabled;
        RefreshConnectionForm();
        Loaded += (_, _) =>
        {
            Hide();
            if (_connection is null) ConnectButton_Click(this, new RoutedEventArgs());
            _ = CheckForUpdatesAsync(silent: true);
        };
        Closing += OnMainWindowClosing;
        Closed += (_, _) => { _trayIcon?.Dispose(); _trayIcon = null; };
        InitializeTrayIcon();
        VersionText.Text = $"当前版本 v{ClientUpdater.CurrentVersionText}";
        AppendLog($"CampusRelay 教室端 v{ClientUpdater.CurrentVersionText} 已启动");
    }

    private bool HasDeviceIdentity()
    {
        return int.TryParse(_settings.DeviceId, out var id) && id > 0 && !string.IsNullOrWhiteSpace(_settings.DeviceSecret);
    }

    private void RefreshConnectionForm()
    {
        var firstRun = !HasDeviceIdentity();
        var visibility = firstRun ? Visibility.Visible : Visibility.Collapsed;
        EnrollmentCodeLabel.Visibility = visibility;
        EnrollmentCodeBox.Visibility = visibility;
        ConnectButton.Content = firstRun ? "连接并绑定" : "连接设备";
        ResetDeviceButton.Visibility = firstRun ? Visibility.Collapsed : Visibility.Visible;
        if (firstRun) SaveClassConfigButton.Visibility = Visibility.Collapsed;
    }

    private bool _connectionMessageIsError;

    private void BeginConnectionTimeoutWatchdog()
    {
        StopConnectionTimeoutWatchdog();
        if (_connection is null) return;
        var connection = _connection;
        var timeout = ConnectionTimeout.TotalSeconds;
        var cts = new CancellationTokenSource();
        _connectTimeoutCts = cts;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(ConnectionTimeout, cts.Token); }
            catch (OperationCanceledException) { return; }
            Dispatcher.Invoke(() =>
            {
                if (cts.IsCancellationRequested || !ReferenceEquals(_connection, connection) || connection.IsOnline) return;
                SetConnectionMessage($"连接服务器超时（{timeout:0} 秒），正在自动重试…请检查网络或服务器地址。", true);
                AppendLog($"连接服务器超时（{timeout:0} 秒），正在自动重试。");
            });
        });
    }

    private void StopConnectionTimeoutWatchdog()
    {
        var cts = _connectTimeoutCts;
        _connectTimeoutCts = null;
        if (cts is null) return;
        try { cts.Cancel(); cts.Dispose(); } catch (ObjectDisposedException) { }
    }

    private static bool IsTimeoutException(Exception error) =>
        error is OperationCanceledException or TimeoutException
        || error.InnerException is TimeoutException or OperationCanceledException;

    private void SetConnectionMessage(string text, bool error = false)
    {
        _connectionMessageIsError = error;
        ConfigStatusText.Text = text;
        ConfigStatusText.Foreground = new SolidColorBrush(error ? Color.FromRgb(190, 54, 54) : Color.FromRgb(117, 133, 156));
    }

    private void ConnectionInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_connectionMessageIsError && _connection != null) SetConnectionMessage("修改完成后，点击「更新班级绑定」。", false);
        else if (_connectionMessageIsError && _connection == null) SetConnectionMessage("修改完成后，点击「连接并绑定」。", false);
    }

    private void InitializeTrayIcon()
    {
        try
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "tray.ico");
            _trayIcon = new Forms.NotifyIcon
            {
                Icon = File.Exists(iconPath) ? new Drawing.Icon(iconPath) : Drawing.SystemIcons.Application,
                Text = "CampusRelay 教室端",
                Visible = true,
            };
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("显示教室端", null, (_, _) => RestoreMainWindow());
            menu.Items.Add("退出", null, (_, _) => ExitApplication());
            _trayIcon.ContextMenuStrip = menu;
            _trayIcon.DoubleClick += (_, _) => RestoreMainWindow();
            _trayIcon.BalloonTipClicked += (_, _) => RestoreMainWindow();
        }
        catch (Exception) { _trayIcon = null; }
    }

    private void OnMainWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowExit) return;
        e.Cancel = true;
        Hide();
        if (!_trayTipShown)
        {
            _trayTipShown = true;
            _trayIcon?.ShowBalloonTip(2000, "CampusRelay", "教室端已在后台待机，有新通知时会直接弹窗。", Forms.ToolTipIcon.Info);
        }
    }

    public void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void RestoreMainWindow()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private async void ExitApplication()
    {
        if (_allowExit) return;
        _allowExit = true;
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        await DisconnectAsync();
        Close();
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_connection is not null) return;
        var serverText = ServerUrlBox.Text.Trim();
        if (!Uri.TryCreate(serverText, UriKind.Absolute, out var server)
            || (server.Scheme != Uri.UriSchemeHttp && server.Scheme != Uri.UriSchemeHttps))
        {
            SetConnectionMessage("服务器地址必须是以 http:// 或 https:// 开头的完整地址。", true);
            ServerUrlBox.Focus();
            AppendLog("服务器地址必须是以 http:// 或 https:// 开头的完整地址");
            return;
        }
        var serverKey = serverText.TrimEnd('/');
        if (!string.Equals(_settings.ServerUrl.TrimEnd('/'), serverKey, StringComparison.OrdinalIgnoreCase))
        {
            _settings.DeviceId = "";
            _settings.SerialNumber = "";
            _settings.DeviceSecret = "";
            _settings.DeviceServerUrl = "";
            _settings.SchoolName = "";
            _settings.SchoolAddress = "";
            _settings.ClassName = "";
            ClassNameBox.Text = "";
            EnrollmentCodeBox.Text = "";
            RefreshConnectionForm();
            SetConnectionMessage("服务器地址已变更，请使用新学校的设备安装码重新绑定。", false);
        }
        _settings.ServerUrl = serverText;
        _settings.Save();
        if (!int.TryParse(_settings.DeviceId, out var deviceId) || deviceId <= 0 || string.IsNullOrWhiteSpace(_settings.DeviceSecret))
        {
            ConnectButton.IsEnabled = false;
            try
            {
                var enrollmentCode = EnrollmentCodeBox.Text.Trim().ToUpperInvariant();
                var className = ClassNameBox.Text.Trim();
                if (enrollmentCode.Length == 0)
                {
                    SetConnectionMessage("请填写学校成员生成的 6 位设备安装码（字母和数字混合）。", true);
                    EnrollmentCodeBox.Focus();
                    ConnectButton.IsEnabled = true;
                    return;
                }
                if (enrollmentCode.Length != 6 || !enrollmentCode.All(char.IsAsciiLetterOrDigit) || !enrollmentCode.Any(char.IsAsciiLetter) || !enrollmentCode.Any(char.IsAsciiDigit))
                {
                    SetConnectionMessage("设备安装码应为 6 位字母和数字混合，不区分大小写。", true);
                    EnrollmentCodeBox.Focus();
                    ConnectButton.IsEnabled = true;
                    return;
                }
                if (className.Length == 0)
                {
                    SetConnectionMessage("请填写班级名称，再点击「连接并绑定」。", true);
                    ClassNameBox.Focus();
                    ConnectButton.IsEnabled = true;
                    return;
                }
                SetConnectionMessage("正在用设备安装码注册并绑定班级…", false);
                AppendLog("正在使用一次性设备安装码注册设备…");
                var provisioned = await DeviceMessageApi.ProvisionAsync(server, enrollmentCode, className);
                deviceId = provisioned.DeviceId;
                _settings.DeviceId = deviceId.ToString();
                _settings.SerialNumber = provisioned.SerialNumber;
                _settings.DeviceSecret = provisioned.DeviceSecret;
                _settings.DeviceServerUrl = serverKey;
                _settings.SchoolName = provisioned.SchoolName ?? "";
                _settings.ClassName = provisioned.ClassroomName ?? className;
                ClassNameBox.Text = _settings.ClassName;
                EnrollmentCodeBox.Text = "";
                _settings.Save();
                RefreshConnectionForm();
                SetConnectionMessage("设备注册并绑定成功，正在连接服务器…", false);
                AppendLog($"设备注册成功并已绑定班级：{_settings.SchoolName} · {_settings.ClassName}");
            }
            catch (Exception error) when (IsTimeoutException(error))
            {
                ConnectButton.IsEnabled = true;
                _settings.DeviceId = "";
                _settings.SerialNumber = "";
                _settings.DeviceSecret = "";
                _settings.DeviceServerUrl = "";
                _settings.SchoolName = "";
                _settings.SchoolAddress = "";
                _settings.Save();
                EnrollmentCodeBox.Text = "";
                RefreshConnectionForm();
                SetConnectionMessage("绑定超时：已自动切换到「重新绑定设备」，请重新生成并输入新的 6 位设备安装码后再试。若提示班级被占用，请先在网页设备管理删除刚才超时的设备。", true);
                EnrollmentCodeBox.Focus();
                AppendLog("设备绑定超时，已清空安装码并要求重新输入。");
                return;
            }
            catch (Exception error)
            {
                ConnectButton.IsEnabled = true;
                SetConnectionMessage("注册失败：" + error.Message, true);
                AppendLog("设备注册失败：" + error.Message);
                return;
            }
            if (_connection is not null) return;
        }
        if (_connection is not null) return;
        SetConnectionMessage("正在连接服务器…", false);
        _settings.SoundEnabled = SoundCheckBox.IsChecked == true;
        _settings.SoundVolume = VolumeSlider.Value;
        _settings.Save();
        var scheme = server.Scheme == Uri.UriSchemeHttps ? "wss" : "ws";
        var path = server.AbsolutePath.TrimEnd('/');
        var uri = new Uri($"{scheme}://{server.Authority}{path}/devices/{deviceId}/ws");
        var connection = new DeviceConnection(uri, _settings.DeviceSecret, TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(30));
        connection.OnlineChanged += OnOnlineChanged;
        connection.TextReceived += OnTextReceived;
        _messageApi = new DeviceMessageApi(server, deviceId, _settings.DeviceSecret);
        _shownAwaitingAck.Clear();
        _messagePollCts = new CancellationTokenSource();
        _messagePollTask = RunMessagePollingAsync(_messagePollCts.Token);
        _connection = connection;
        ConnectButton.IsEnabled = false;
        DisconnectButton.IsEnabled = true;
        AppendLog($"正在连接 {server.Authority} …");
        connection.Start();
        BeginConnectionTimeoutWatchdog();
        _ = UploadDiagnosticsAsync("连接设备", force: true);
    }

    private async void DisconnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_connection is null) return;
        var answer = System.Windows.MessageBox.Show(
            this,
            "确定要断开与服务器的连接吗？\n断开后将停止接收新的教室通知，但不会清除本机保存的设备身份。",
            "断开连接",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;
        await DisconnectAsync();
    }

    private async Task DisconnectAsync()
    {
        var connection = _connection;
        _connection = null;
        StopConnectionTimeoutWatchdog();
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
        SaveClassConfigButton.Visibility = Visibility.Collapsed;
        SetConnectionMessage("已断开连接。可修改信息后重新连接。", false);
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

    private void NormalOpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _settings.NotificationOpacityNormal = (int)Math.Round(e.NewValue);
        NormalOpacityLabel.Text = $"{_settings.NotificationOpacityNormal}%";
        _settings.Save();
    }

    private void OtherOpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _settings.NotificationOpacityOther = (int)Math.Round(e.NewValue);
        OtherOpacityLabel.Text = $"{_settings.NotificationOpacityOther}%";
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

    private void OnOnlineChanged(bool online)
    {
        Dispatcher.Invoke(() =>
        {
            SetOnline(online, online ? "在线" : "离线，正在重连…");
            AppendLog(online ? "WebSocket 已连接" : "WebSocket 已断开");
            if (online)
            {
                StopConnectionTimeoutWatchdog();
                SaveClassConfigButton.Visibility = Visibility.Visible;
                SetConnectionMessage("已连接服务器，正在读取班级绑定…", false);
                _ = ProcessPendingMessagesAsync(_messagePollCts?.Token ?? CancellationToken.None);
                _ = LoadDeviceSetupAsync();
            }
            else if (_connection is not null)
            {
                SetConnectionMessage("连接已断开，正在自动重连…", true);
                BeginConnectionTimeoutWatchdog();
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
                _ = UploadDiagnosticsAsync("定时上报");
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
            var unauthorized = error.Message.Contains("(401");
            Dispatcher.Invoke(() =>
            {
                AppendLog("拉取或确认消息失败：" + error.Message);
                if (unauthorized) SetConnectionMessage("设备身份已失效（可能已在后台被删除或停用）。请点击「重新绑定设备」，再填写新的 6 位设备安装码。", true);
            });
        }
        finally { _messageGate.Release(); }
    }

    private async Task LoadDeviceSetupAsync()
    {
        var api = _messageApi;
        if (api is null) return;
        var ct = _messagePollCts?.Token ?? CancellationToken.None;
        try
        {
            var config = await api.GetConfigurationAsync(ct);
            Dispatcher.Invoke(() => { ApplyConfiguration(config); ShowStartupNotification(config); });
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            AppendLog("读取班级配置失败：" + error.Message);
            SetConnectionMessage("读取班级配置失败：" + error.Message, true);
        }
    }

    private void ApplyConfiguration(DeviceConfiguration config)
    {
        if (!config.Configured)
        {
            SaveClassConfigButton.Visibility = Visibility.Visible;
            SetConnectionMessage("服务器已连接，但设备尚未绑定班级。请填写班级名称并点击「更新班级绑定」。", true);
            return;
        }
        ClassNameBox.Text = config.ClassroomName ?? "";
        _settings.ClassName = ClassNameBox.Text;
        _settings.SchoolName = config.SchoolName ?? "";
        _settings.SchoolAddress = config.SchoolAddress ?? "";
        _settings.Save();
        var trayText = $"CampusRelay · {config.SchoolName} · {config.ClassroomName}";
        if (_trayIcon is not null) _trayIcon.Text = trayText.Length > 63 ? trayText[..63] : trayText;
        SetConnectionMessage($"已连接并绑定：{config.SchoolName} · {config.ClassroomName}");
        ConfigStatusText.Foreground = new SolidColorBrush(Color.FromRgb(19, 132, 95));
        RefreshDeviceInfo();
    }

    private void ShowStartupNotification(DeviceConfiguration config)
    {
        if (_startupNoticeShown) return;
        _startupNoticeShown = true;
        if (_trayIcon is null) return;
        try
        {
            if (config.Configured && !string.IsNullOrWhiteSpace(config.SchoolName))
                _trayIcon.ShowBalloonTip(6000, "CampusRelay已启动", $"当前学校：{config.SchoolName}\n当前班级：{config.ClassroomName}", Forms.ToolTipIcon.Info);
            else
                _trayIcon.ShowBalloonTip(6000, "CampusRelay已启动", "当前尚未配置学校，请打开应用界面进行首次配置", Forms.ToolTipIcon.Info);
        }
        catch (Exception) { }
    }

    private async void SaveClassConfigButton_Click(object sender, RoutedEventArgs e)
    {
        var api = _messageApi;
        if (api is null) { SetConnectionMessage("请先连接设备，再更新班级绑定。", true); return; }
        var className = ClassNameBox.Text.Trim();
        if (className.Length == 0) { SetConnectionMessage("请填写班级名称。", true); ClassNameBox.Focus(); return; }
        if (string.Equals(className, _settings.ClassName.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            SetConnectionMessage($"该设备已是「{className}」班，无需重复绑定。", false);
            return;
        }
        SaveClassConfigButton.IsEnabled = false;
        SetConnectionMessage("正在保存班级配置…", false);
        try
        {
            var config = await api.SaveConfigurationAsync(className, _messagePollCts?.Token ?? CancellationToken.None);
            ApplyConfiguration(config);
            AppendLog($"班级配置已提交：{config.SchoolName} · {config.ClassroomName}");
            _ = UploadDiagnosticsAsync("班级配置已提交", force: true);
        }
        catch (OperationCanceledException) { SetConnectionMessage("已取消提交。", true); }
        catch (Exception error) { SetConnectionMessage(error.Message, true); AppendLog("提交班级配置失败：" + error.Message); _ = UploadDiagnosticsAsync("班级配置提交失败", force: true); }
        finally { SaveClassConfigButton.IsEnabled = true; }
    }

    private async void ResetDeviceButton_Click(object sender, RoutedEventArgs e)
    {
        var answer = System.Windows.MessageBox.Show(
            this,
            "将清除本机保存的设备身份和密钥，并断开当前连接。之后必须使用新的 6 位设备安装码重新绑定，继续吗？",
            "重新绑定设备",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;
        if (_connection is not null) await DisconnectAsync();
        _settings.DeviceId = "";
        _settings.SerialNumber = "";
        _settings.DeviceSecret = "";
        _settings.DeviceServerUrl = "";
        _settings.SchoolName = "";
        _settings.SchoolAddress = "";
        _settings.ClassName = "";
        _settings.Save();
        EnrollmentCodeBox.Text = "";
        ClassNameBox.Text = "";
        RefreshConnectionForm();
        SetConnectionMessage("旧设备身份已清除。请输入学校成员生成的 6 位设备安装码和班级名称，再点击「连接并绑定」。", false);
        EnrollmentCodeBox.Focus();
    }

    private void FadeAnimationCheckBox_Click(object sender, RoutedEventArgs e)
    {
        _settings.FadeAnimationEnabled = FadeAnimationCheckBox.IsChecked == true;
        _settings.Save();
    }

    private void TestNotificationButton_Click(object sender, RoutedEventArgs e)
    {
        var content = TestContentBox.Text.Trim();
        if (content.Length == 0) { TestStatusText.Text = "请填写通知内容。"; return; }
        var level = (TestLevelBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "text";
        var title = TestTitleBox.Text.Trim();
        try
        {
            var window = new NotificationWindow(new DeviceMessage(0, title.Length == 0 ? null : title, content, level, null, SenderName: "本机测试"), TimeSpan.FromSeconds(3), _settings.FadeAnimationEnabled, level == "text" ? _settings.NotificationOpacityNormal : _settings.NotificationOpacityOther, enforceFullScreenRules: false);
            window.Show();
            if (_settings.SoundEnabled) NotificationSound.Play(_settings.SoundVolume);
            TestStatusText.Text = "已播放测试通知，仅显示 3 秒。";
        }
        catch (Exception error) { TestStatusText.Text = "播放失败：" + error.Message; }
    }

    private void ShowMessage(DeviceMessage message)
    {
        MessageTitle.Text = message.DisplayTitle();
        MessageBody.Text = message.Content;
        var messageOpacity = message.MessageType == "text" ? _settings.NotificationOpacityNormal : _settings.NotificationOpacityOther;
        MessagePanel.Background = new SolidColorBrush(Color.FromArgb((byte)Math.Round(Math.Clamp(messageOpacity, 60, 95) * 2.55), 30, 46, 82));
        MessagePanel.Visibility = Visibility.Visible;
        MessageEmptyText.Visibility = Visibility.Collapsed;
        AppendLog($"收到消息 #{message.MessageId}：{message.DisplayTitle()}");
        LocalMessageHistory.Append(message);
        RefreshMessageHistory();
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
            Func<Task>? confirmAction = next.RequiresConfirmation && next.MessageType != "text" && _messageApi is not null
                ? () => _messageApi!.ConfirmAsync(next.MessageId, _messagePollCts?.Token ?? CancellationToken.None)
                : null;
            var window = new NotificationWindow(next, null, _settings.FadeAnimationEnabled, next.MessageType == "text" ? _settings.NotificationOpacityNormal : _settings.NotificationOpacityOther, confirmAction);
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
        try
        {
            var logPath = DiagnosticLogPath;
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {text}{Environment.NewLine}");
        }
        catch (Exception) { /* 日志写入失败不能阻止消息接收 */ }
    }

    private async Task UploadDiagnosticsAsync(string reason, bool force = false)
    {
        var api = _messageApi;
        if (api is null) return;
        if (!force && DateTime.UtcNow - _lastDiagnosticsUploadAt < TimeSpan.FromMinutes(5)) return;
        _lastDiagnosticsUploadAt = DateTime.UtcNow;
        try
        {
            var currentLog = Dispatcher.CheckAccess() ? LogBox.Text : Dispatcher.Invoke(() => LogBox.Text);
            if (currentLog.Length > 48000) currentLog = currentLog[^48000..];
            var logs = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] 上报原因：{reason}{Environment.NewLine}设备：{_settings.SchoolName} · {_settings.ClassName}{Environment.NewLine}{currentLog}";
            await api.UploadDiagnosticsAsync(ClientUpdater.CurrentVersionText, logs, _messagePollCts?.Token ?? CancellationToken.None);
            if (force) Dispatcher.Invoke(() => DiagnosticsStatusText.Text = $"诊断日志已上传 · {DateTime.Now:HH:mm:ss}");
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (force) Dispatcher.Invoke(() => DiagnosticsStatusText.Text = "上传失败：" + error.Message);
        }
    }

    private async void UploadDiagnosticsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_messageApi is null) { DiagnosticsStatusText.Text = "请先连接服务器。"; return; }
        UploadDiagnosticsButton.IsEnabled = false;
        DiagnosticsStatusText.Text = "正在上传诊断日志…";
        try { await UploadDiagnosticsAsync("手动上传", force: true); }
        finally { UploadDiagnosticsButton.IsEnabled = true; }
    }

    private void ClearLogsButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Directory.Exists(LogsRoot)) Directory.Delete(LogsRoot, true);
            Directory.CreateDirectory(LogsRoot);
            LogBox.Clear();
            DiagnosticsStatusText.Text = "本地日志已清除。";
            AppendLog("本地日志已清除");
            RefreshDeviceInfo();
        }
        catch (Exception error) { DiagnosticsStatusText.Text = "清除日志失败：" + error.Message; }
    }

    private void RefreshDeviceInfo()
    {
        if (DeviceInfoText is null) return;
        DeviceInfoText.Text = $"客户端版本：v{ClientUpdater.CurrentVersionText}\n服务器地址：{_settings.ServerUrl}\n设备 ID：{_settings.DeviceId}\n设备序列号：{_settings.SerialNumber}\n学校：{_settings.SchoolName}\n班级：{_settings.ClassName}\n配置文件：{ClientSettings.SettingsPath}\n日志目录：{LogsRoot}";
    }

    private void RefreshMessageHistory()
    {
        var records = LocalMessageHistory.Load().OrderByDescending(item => item.ReceivedAt).ToList();
        MessageHistoryList.ItemsSource = records;
        MessageHistorySummary.Text = $"共 {records.Count} 条";
        MessageHistoryEmptyText.Visibility = records.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task CheckForUpdatesAsync(bool silent)
    {
        if (_updateCheckRunning) return;
        _updateCheckRunning = true;
        CheckUpdateButton.IsEnabled = false;
        if (!silent) UpdateStatusText.Text = "正在检查更新…";
        try
        {
            var update = await ClientUpdater.CheckLatestAsync();
            if (update is null)
            {
                _pendingUpdate = null;
                _downloadedUpdatePath = null;
                InstallUpdateButton.IsEnabled = false;
                UpdateStatusText.Text = $"当前已是最新版本 v{ClientUpdater.CurrentVersionText}。";
                return;
            }
            _pendingUpdate = update;
            UpdateStatusText.Text = $"发现新版本 v{update.VersionText}，正在下载…";
            var progress = new Progress<double>(value => UpdateStatusText.Text = $"正在下载 v{update.VersionText}… {value:P0}");
            var downloadStatus = new Progress<string>(text => UpdateStatusText.Text = text);
            _downloadedUpdatePath = await ClientUpdater.DownloadAsync(update, progress, downloadStatus);
            UpdateStatusText.Text = $"新版本 v{update.VersionText} 已下载，点击“重启并更新”完成安装。";
            InstallUpdateButton.IsEnabled = true;
            if (silent) _trayIcon?.ShowBalloonTip(4000, "CampusRelay 新版本", $"v{update.VersionText} 已下载，打开设置可重启更新。", Forms.ToolTipIcon.Info);
        }
        catch (Exception error)
        {
            UpdateStatusText.Text = "检查更新失败：" + error.Message;
        }
        finally
        {
            _updateCheckRunning = false;
            CheckUpdateButton.IsEnabled = true;
        }
    }

    private async void CheckUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        await CheckForUpdatesAsync(silent: false);
    }

    private async void InstallUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate is null || _downloadedUpdatePath is null || !File.Exists(_downloadedUpdatePath))
        {
            UpdateStatusText.Text = "更新包不存在，请重新检查更新。";
            return;
        }
        InstallUpdateButton.IsEnabled = false;
        try
        {
            var zipPath = _downloadedUpdatePath;
            _allowExit = true;
            if (_trayIcon is not null) { _trayIcon.Visible = false; _trayIcon.Dispose(); _trayIcon = null; }
            await DisconnectAsync();
            ClientUpdater.StartApply(zipPath);
            Close();
        }
        catch (Exception error)
        {
            _allowExit = false;
            UpdateStatusText.Text = "启动更新失败：" + error.Message;
            InstallUpdateButton.IsEnabled = true;
        }
    }
}
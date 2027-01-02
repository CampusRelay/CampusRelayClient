using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.IO;
using System.Text.Json;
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
    private bool _updateCheckRequested;
    private bool _waitingForTarget;
    private bool _installingUpdate;
    private DateTime _lastUpdateCheckAt = DateTime.MinValue;
    private readonly DateTime _startedAtUtc = DateTime.UtcNow;
    private bool _wsConnected;
    private long _notificationsReceived;
    private long _notificationsFailed;
    private bool _deviceReady = true;
    private DateTime _lastTelemetryAt = DateTime.MinValue;
    private DateTime _lastPolicyFetchAt = DateTime.MinValue;
    private int _policyRevision;
    private bool _policyAutoUpdateEnabled;
    private bool _policyAutoInstallEnabled;
    private string _policyUpdateChannel = "stable";
    private string _policyTargetVersion = "";
    private string _policyInstallWindowStart = "";
    private string _policyInstallWindowEnd = "";
    private int _policyTelemetryIntervalMinutes = 5;
    private string _policyLogLevel = "";
    private string _updateStatus = "idle";

    public MainWindow()
    {
        _settings = ClientSettings.Load();
        InitializeComponent();
        ApplyStartupArguments();
        LoadPolicyStateFromSettings();
        ResolveStartupUpdateState();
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
        DiagnosticsUploadCheckBox.IsChecked = _settings.DiagnosticsUploadEnabled;
        RefreshConnectionForm();
        UpdatePolicyStatusText();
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
        var hasIdentity = HasDeviceIdentity();
        // 自动接入设备（含尚未完成自动接入的预置令牌）：不提供客户端自行填写/修改班级绑定的入口。
        var autoMode = _settings.AutoEnrolled || (!hasIdentity && !string.IsNullOrWhiteSpace(_settings.AutoEnrollToken));
        var showManualEnrollment = !hasIdentity && !autoMode;
        var manualVisibility = showManualEnrollment ? Visibility.Visible : Visibility.Collapsed;
        EnrollmentCodeLabel.Visibility = manualVisibility;
        EnrollmentCodeBox.Visibility = manualVisibility;
        ClassNameLabel.Visibility = manualVisibility;
        ClassNameBox.Visibility = manualVisibility;
        ConnectButton.Content = hasIdentity ? "连接设备" : (autoMode ? "自动接入" : "连接并绑定");
        ResetDeviceButton.Visibility = hasIdentity && !autoMode ? Visibility.Visible : Visibility.Collapsed;
        SaveClassConfigButton.Visibility = hasIdentity && !autoMode && _connection is not null && _connection.IsOnline
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>解析 --auto-enroll &lt;token&gt; [--server &lt;url&gt;]；令牌绝不写入日志或设备信息。</summary>
    private void ApplyStartupArguments()
    {
        try
        {
            var args = Environment.GetCommandLineArgs();
            string? token = null;
            string? serverArgument = null;
            for (var i = 1; i < args.Length; i++)
            {
                var arg = args[i];
                if (arg.Equals("--auto-enroll", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) token = args[++i];
                else if (arg.StartsWith("--auto-enroll=", StringComparison.OrdinalIgnoreCase)) token = arg["--auto-enroll=".Length..];
                else if (arg.Equals("--server", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) serverArgument = args[++i];
                else if (arg.StartsWith("--server=", StringComparison.OrdinalIgnoreCase)) serverArgument = arg["--server=".Length..];
            }
            if (!string.IsNullOrWhiteSpace(serverArgument)
                && Uri.TryCreate(serverArgument.Trim(), UriKind.Absolute, out var server)
                && (server.Scheme == Uri.UriSchemeHttp || server.Scheme == Uri.UriSchemeHttps))
            {
                var serverText = serverArgument.Trim();
                if (!string.Equals(_settings.ServerUrl.TrimEnd('/'), serverText.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                {
                    if (HasDeviceIdentity()) ClearDeviceIdentity();
                }
                _settings.ServerUrl = serverText;
            }
            if (!string.IsNullOrWhiteSpace(token))
            {
                if (HasDeviceIdentity())
                {
                    AppendLog("本机已有设备身份，忽略启动参数中的自动接入令牌");
                }
                else
                {
                    _settings.AutoEnrollToken = token.Trim().ToUpperInvariant();
                    AppendLog("收到自动接入启动参数，将自动接入学校设备");
                }
            }
            _settings.Save();
        }
        catch (Exception) { /* 启动参数异常不能阻止客户端启动 */ }
    }

    private void LoadPolicyStateFromSettings()
    {
        _policyRevision = _settings.PolicyRevision;
        _policyAutoUpdateEnabled = _settings.AutoUpdateEnabled;
        _policyAutoInstallEnabled = _settings.AutoInstallEnabled;
        _policyUpdateChannel = string.IsNullOrWhiteSpace(_settings.UpdateChannel) ? "stable" : _settings.UpdateChannel.Trim();
        _policyTargetVersion = (_settings.TargetVersion ?? "").Trim();
        _policyInstallWindowStart = (_settings.InstallWindowStart ?? "").Trim();
        _policyInstallWindowEnd = (_settings.InstallWindowEnd ?? "").Trim();
        _policyTelemetryIntervalMinutes = _settings.TelemetryIntervalMinutes <= 0 ? 5 : Math.Clamp(_settings.TelemetryIntervalMinutes, 1, 60);
        _policyLogLevel = _settings.LogLevel ?? "";
    }

    /// <summary>上次安装前写入的 installing 状态：成功则上报 updated，失败/回滚则上报 failed。</summary>
    private void ResolveStartupUpdateState()
    {
        if (!string.Equals(_settings.UpdateStatus, "installing", StringComparison.OrdinalIgnoreCase)) return;
        var pending = _settings.PendingVersion ?? "";
        if (ClientUpdater.TryParseVersion(pending, out var pendingVersion) && ClientUpdater.CurrentVersion.CompareTo(pendingVersion) >= 0)
        {
            _updateStatus = "updated";
            _settings.PendingVersion = "";
        }
        else
        {
            _updateStatus = "failed";
        }
        _settings.UpdateStatus = "";
        _settings.Save();
    }

    private void ClearDeviceIdentity(bool keepClassName = false)
    {
        _settings.DeviceId = "";
        _settings.SerialNumber = "";
        _settings.DeviceSecret = "";
        _settings.DeviceServerUrl = "";
        _settings.SchoolName = "";
        _settings.SchoolAddress = "";
        _settings.ClientType = "";
        _settings.RegistrationSource = "";
        _settings.AutoEnrolled = false;
        if (!keepClassName) _settings.ClassName = "";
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
            ClearDeviceIdentity();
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
            var autoEnroll = !string.IsNullOrWhiteSpace(_settings.AutoEnrollToken);
            try
            {
                ProvisionedDevice provisioned;
                if (autoEnroll)
                {
                    SetConnectionMessage("正在使用自动接入令牌注册设备…", false);
                    AppendLog("正在使用自动接入令牌自动接入设备…");
                    provisioned = await DeviceMessageApi.AutoProvisionAsync(server, _settings.AutoEnrollToken, Environment.MachineName);
                    if (provisioned.DeviceId <= 0 || string.IsNullOrWhiteSpace(provisioned.DeviceSecret)) throw new InvalidOperationException("自动接入响应缺少设备身份");
                    deviceId = provisioned.DeviceId;
                    _settings.DeviceId = deviceId.ToString();
                    _settings.SerialNumber = provisioned.SerialNumber;
                    _settings.DeviceSecret = provisioned.DeviceSecret;
                    _settings.DeviceServerUrl = serverKey;
                    _settings.SchoolName = provisioned.SchoolName ?? "";
                    _settings.ClassName = "";
                    _settings.ClientType = provisioned.ClientType ?? DeviceMessageApi.DefaultClientType;
                    _settings.RegistrationSource = provisioned.RegistrationSource ?? "";
                    _settings.AutoEnrolled = true;
                    _settings.AutoEnrollToken = "";
                    _settings.Save();
                    ClassNameBox.Text = "";
                    EnrollmentCodeBox.Text = "";
                    RefreshConnectionForm();
                    SetConnectionMessage("已接入，等待管理员认领并绑定班级", false);
                    AppendLog("设备自动接入成功，等待管理员认领并绑定班级");
                }
                else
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
                    provisioned = await DeviceMessageApi.ProvisionAsync(server, enrollmentCode, className, default, DeviceMessageApi.DefaultClientType, Environment.MachineName);
                    deviceId = provisioned.DeviceId;
                    _settings.DeviceId = deviceId.ToString();
                    _settings.SerialNumber = provisioned.SerialNumber;
                    _settings.DeviceSecret = provisioned.DeviceSecret;
                    _settings.DeviceServerUrl = serverKey;
                    _settings.SchoolName = provisioned.SchoolName ?? "";
                    _settings.ClassName = provisioned.ClassroomName ?? className;
                    _settings.ClientType = provisioned.ClientType ?? DeviceMessageApi.DefaultClientType;
                    _settings.RegistrationSource = provisioned.RegistrationSource ?? "";
                    _settings.AutoEnrolled = false;
                    ClassNameBox.Text = _settings.ClassName;
                    EnrollmentCodeBox.Text = "";
                    _settings.Save();
                    RefreshConnectionForm();
                    SetConnectionMessage("设备注册并绑定成功，正在连接服务器…", false);
                    AppendLog($"设备注册成功并已绑定班级：{_settings.SchoolName} · {_settings.ClassName}");
                }
            }
            catch (Exception error) when (IsTimeoutException(error))
            {
                ConnectButton.IsEnabled = true;
                ClearDeviceIdentity(keepClassName: true);
                _settings.Save();
                RefreshConnectionForm();
                if (autoEnroll)
                {
                    SetConnectionMessage("自动接入超时：请检查网络或服务器地址后重试（自动接入令牌已保留）。", true);
                    AppendLog("自动接入超时，稍后可使用同一令牌重试。");
                }
                else
                {
                    EnrollmentCodeBox.Text = "";
                    SetConnectionMessage("绑定超时：已自动切换到「重新绑定设备」，请重新生成并输入新的 6 位设备安装码后再试。若提示班级被占用，请先在网页设备管理删除刚才超时的设备。", true);
                    EnrollmentCodeBox.Focus();
                    AppendLog("设备绑定超时，已清空安装码并要求重新输入。");
                }
                return;
            }
            catch (Exception error)
            {
                ConnectButton.IsEnabled = true;
                if (autoEnroll)
                {
                    SetConnectionMessage("自动接入失败：" + error.Message, true);
                    AppendLog("自动接入失败：" + DescribeError(error));
                }
                else
                {
                    SetConnectionMessage("注册失败：" + error.Message, true);
                    AppendLog("设备注册失败：" + error.Message);
                }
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
        _wsConnected = false;
        _deviceReady = !_settings.AutoEnrolled;
        _lastPolicyFetchAt = DateTime.MinValue;
        _lastTelemetryAt = DateTime.MinValue;
        _messagePollCts = new CancellationTokenSource();
        _messagePollTask = RunDeviceLoopAsync(_messagePollCts.Token);
        _connection = connection;
        ConnectButton.IsEnabled = false;
        DisconnectButton.IsEnabled = true;
        RefreshConnectionForm();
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
        _wsConnected = false;
        _deviceReady = false;
        if (_messageApi is not null) await ReportTelemetryAsync(force: true);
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
            _wsConnected = online;
            SetOnline(online, online ? "在线" : "离线，正在重连…");
            AppendLog(online ? "WebSocket 已连接" : "WebSocket 已断开");
            if (online)
            {
                StopConnectionTimeoutWatchdog();
                if (_settings.AutoEnrolled) SaveClassConfigButton.Visibility = Visibility.Collapsed;
                SetConnectionMessage(_settings.AutoEnrolled ? "已接入，等待管理员认领并绑定班级" : "已连接服务器，正在读取班级绑定…", false);
                RefreshConnectionForm();
                _ = LoadDeviceSetupAsync();
                _ = RefreshPolicyAsync(force: true);
                _ = ReportTelemetryAsync(force: true);
                if (_deviceReady) _ = ProcessPendingMessagesAsync(_messagePollCts?.Token ?? CancellationToken.None);
            }
            else if (_connection is not null)
            {
                SetConnectionMessage("连接已断开，正在自动重连…", true);
                BeginConnectionTimeoutWatchdog();
                _ = ReportTelemetryAsync(force: true);
            }
        });
    }

    private void OnTextReceived(string text)
    {
        // 隐私：只解析并记录事件类型，绝不记录 WebSocket JSON 原文（可能含消息正文/标题/发送人）。
        var eventType = ParseEventType(text);
        Dispatcher.Invoke(() =>
        {
            AppendLog($"收到 WebSocket 事件：{eventType ?? "未知"}");
            switch (eventType)
            {
                case "new_message":
                    _ = ProcessPendingMessagesAsync(_messagePollCts?.Token ?? CancellationToken.None);
                    break;
                case "policy_changed":
                    _ = RefreshPolicyAsync(force: true);
                    break;
                case "configuration_changed":
                    _ = ReloadConfigurationAsync();
                    break;
            }
        });
    }

    private static string? ParseEventType(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String)
                return type.GetString();
        }
        catch (JsonException) { }
        return null;
    }

    private async Task ReloadConfigurationAsync()
    {
        await LoadDeviceSetupAsync();
        _ = ReportTelemetryAsync(force: true);
        if (_deviceReady) _ = ProcessPendingMessagesAsync(_messagePollCts?.Token ?? CancellationToken.None);
        _ = RefreshPolicyAsync(force: true);
    }

    private async Task RunDeviceLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
                if (_deviceReady) await ProcessPendingMessagesAsync(ct);
                if (!ct.IsCancellationRequested && DateTime.UtcNow - _lastPolicyFetchAt >= TimeSpan.FromMinutes(5)) await RefreshPolicyAsync(force: false, ct);
                if (!ct.IsCancellationRequested) await ReportTelemetryAsync(force: false, ct);
                if (!ct.IsCancellationRequested) _ = UploadDiagnosticsAsync("定时上报");
                var updateInterval = _waitingForTarget ? TimeSpan.FromMinutes(5) : TimeSpan.FromMinutes(30);
                if (!ct.IsCancellationRequested && _policyAutoUpdateEnabled && !_updateCheckRunning && _pendingUpdate is null && DateTime.UtcNow - _lastUpdateCheckAt >= updateInterval)
                    _ = CheckForUpdatesAsync(silent: true);
                TryAutoInstallIfReady();
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task ProcessPendingMessagesAsync(CancellationToken ct = default)
    {
        var api = _messageApi;
        if (api is null || !_deviceReady) return;
        try { if (!await _messageGate.WaitAsync(0, ct)) return; }
        catch (OperationCanceledException) { return; }
        try
        {
            foreach (var message in await api.PullAsync(ct))
            {
                _notificationsReceived++;
                if (_shownAwaitingAck.Add(message.MessageId)) Dispatcher.Invoke(() => ShowMessage(message));
                await api.AcknowledgeAsync(message.MessageId, ct);
                _shownAwaitingAck.Remove(message.MessageId);
                Dispatcher.Invoke(() => AppendLog($"已确认消息 #{message.MessageId}"));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            _notificationsFailed++;
            var unauthorized = error.Message.Contains("(401");
            Dispatcher.Invoke(() =>
            {
                AppendLog("拉取或确认消息失败：" + DescribeError(error));
                if (unauthorized) SetConnectionMessage(_settings.AutoEnrolled
                    ? "设备身份已失效（可能已在后台被删除或停用）。请联系管理员在网页端重新接入该设备。"
                    : "设备身份已失效（可能已在后台被删除或停用）。请点击「重新绑定设备」，再填写新的 6 位设备安装码。", true);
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
            _deviceReady = false;
            RefreshConnectionForm();
            if (_settings.AutoEnrolled)
            {
                SetConnectionMessage("已接入，等待管理员认领并绑定班级", false);
            }
            else
            {
                SetConnectionMessage("服务器已连接，但设备尚未绑定班级。请填写班级名称并点击「更新班级绑定」。", true);
            }
            return;
        }
        _deviceReady = true;
        ClassNameBox.Text = config.ClassroomName ?? "";
        _settings.ClassName = ClassNameBox.Text;
        _settings.SchoolName = config.SchoolName ?? "";
        _settings.SchoolAddress = config.SchoolAddress ?? "";
        _settings.Save();
        RefreshConnectionForm();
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
            else if (_settings.AutoEnrolled)
                _trayIcon.ShowBalloonTip(6000, "CampusRelay已启动", "设备已接入，等待管理员认领并绑定班级", Forms.ToolTipIcon.Info);
            else
                _trayIcon.ShowBalloonTip(6000, "CampusRelay已启动", "当前尚未配置学校，请打开应用界面进行首次配置", Forms.ToolTipIcon.Info);
        }
        catch (Exception) { }
    }

    private async void SaveClassConfigButton_Click(object sender, RoutedEventArgs e)
    {
        var api = _messageApi;
        if (api is null) { SetConnectionMessage("请先连接设备，再更新班级绑定。", true); return; }
        if (_settings.AutoEnrolled)
        {
            SetConnectionMessage("自动接入设备由管理员在网页端认领并绑定班级，客户端不提供修改班级入口。", true);
            return;
        }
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
        ClearDeviceIdentity();
        _settings.AutoEnrollToken = "";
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
        // 隐私：日志只保留消息 ID 与类型，不写标题、发送人与正文。
        AppendLog($"收到消息 #{message.MessageId}（类型：{message.MessageType}）");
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
            window.Closed += (_, _) => { _notificationWindow = null; ShowNextNotification(); TryAutoInstallIfReady(); };
            window.Show();
            if (_settings.SoundEnabled) NotificationSound.Play(_settings.SoundVolume);
        }
        catch (Exception error)
        {
            _notificationsFailed++;
            _notificationWindow = null;
            AppendLog("显示醒目通知失败：" + DescribeError(error));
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

    private async Task UploadDiagnosticsAsync(string reason, bool force = false, bool manual = false)
    {
        var api = _messageApi;
        if (api is null) return;
        if (!manual)
        {
            // 隐私设置关闭时停止自动诊断上报；手动上传不受影响。
            if (!_settings.DiagnosticsUploadEnabled) return;
            if (!force && DateTime.UtcNow - _lastDiagnosticsUploadAt < TimeSpan.FromMinutes(5)) return;
        }
        _lastDiagnosticsUploadAt = DateTime.UtcNow;
        try
        {
            var currentLog = Dispatcher.CheckAccess() ? LogBox.Text : Dispatcher.Invoke(() => LogBox.Text);
            if (currentLog.Length > 48000) currentLog = currentLog[^48000..];
            var logs = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] 上报原因：{reason}{Environment.NewLine}设备：{_settings.SchoolName} · {_settings.ClassName}{Environment.NewLine}{currentLog}";
            await api.UploadDiagnosticsAsync(ClientUpdater.CurrentVersionText, logs, manual ? CancellationToken.None : (_messagePollCts?.Token ?? CancellationToken.None));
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
        try { await UploadDiagnosticsAsync("手动上传", force: true, manual: true); }
        finally { UploadDiagnosticsButton.IsEnabled = true; }
    }

    private void DiagnosticsUploadCheckBox_Click(object sender, RoutedEventArgs e)
    {
        _settings.DiagnosticsUploadEnabled = DiagnosticsUploadCheckBox.IsChecked == true;
        _settings.Save();
        AppendLog(_settings.DiagnosticsUploadEnabled ? "已开启自动诊断日志上传" : "已关闭自动诊断日志上传（手动上传仍可用）");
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
        DeviceInfoText.Text = $"客户端版本：v{ClientUpdater.CurrentVersionText}\n接入方式：{(_settings.AutoEnrolled ? "自动接入（等待管理员认领时可无班级）" : "设备安装码")}\n服务器地址：{_settings.ServerUrl}\n设备 ID：{_settings.DeviceId}\n设备序列号：{_settings.SerialNumber}\n学校：{_settings.SchoolName}\n班级：{_settings.ClassName}\n配置文件：{ClientSettings.SettingsPath}\n日志目录：{LogsRoot}";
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
        if (_updateCheckRunning) { _updateCheckRequested = true; return; }
        _updateCheckRunning = true;
        _lastUpdateCheckAt = DateTime.UtcNow;
        CheckUpdateButton.IsEnabled = false;
        if (!silent) UpdateStatusText.Text = "正在检查更新…";
        try
        {
            // 只接受带有效 RSA-PSS 签名的 releases.json。
            var result = await ClientUpdater.CheckForUpdateAsync(_policyTargetVersion, _policyUpdateChannel);
            _waitingForTarget = result.WaitingForTarget;
            if (result.WaitingForTarget)
            {
                _pendingUpdate = null;
                _downloadedUpdatePath = null;
                InstallUpdateButton.IsEnabled = false;
                _settings.PendingVersion = result.TargetVersion ?? "";
                _settings.Save();
                SetUpdateState("waiting_target", result.Message);
                return;
            }
            if (result.Update is null)
            {
                _pendingUpdate = null;
                _downloadedUpdatePath = null;
                InstallUpdateButton.IsEnabled = false;
                if (!string.Equals(_updateStatus, "installing", StringComparison.OrdinalIgnoreCase))
                {
                    _settings.PendingVersion = "";
                    _settings.Save();
                }
                SetUpdateState("idle", string.IsNullOrEmpty(result.Message) ? $"当前已是最新版本 v{ClientUpdater.CurrentVersionText}。" : result.Message);
                return;
            }
            var update = result.Update;
            if (_pendingUpdate is not null && _downloadedUpdatePath is not null && File.Exists(_downloadedUpdatePath) && update.Version.CompareTo(_pendingUpdate.Version) == 0)
            {
                // 同一版本已下载完成：不重复下载，保留手动安装按钮。
                _pendingUpdate = update;
                InstallUpdateButton.IsEnabled = true;
                SetUpdateState("ready", $"新版本 v{update.VersionText} 已下载，点击“重启并更新”完成安装。");
                TryAutoInstallIfReady();
                return;
            }
            _pendingUpdate = update;
            _settings.PendingVersion = update.VersionText;
            _settings.Save();
            SetUpdateState("downloading", $"发现新版本 v{update.VersionText}，正在下载…");
            var progress = new Progress<double>(value => UpdateStatusText.Text = $"正在下载 v{update.VersionText}… {value:P0}");
            var downloadStatus = new Progress<string>(text => UpdateStatusText.Text = text);
            var downloadedPath = await ClientUpdater.DownloadAsync(update, progress, downloadStatus);
            if (!ReferenceEquals(_pendingUpdate, update) || !IsUpdateStillEligible(update))
            {
                // 下载期间策略变化（例如 target_version 被修改）：丢弃该更新包并按最新策略重新判定。
                _pendingUpdate = null;
                _downloadedUpdatePath = null;
                InstallUpdateButton.IsEnabled = false;
                TryDeleteFile(downloadedPath);
                _ = CheckForUpdatesAsync(silent: true);
                return;
            }
            _downloadedUpdatePath = downloadedPath;
            SetUpdateState("ready", $"新版本 v{update.VersionText} 已下载，点击“重启并更新”完成安装。");
            InstallUpdateButton.IsEnabled = true;
            if (silent && !_policyAutoUpdateEnabled) _trayIcon?.ShowBalloonTip(4000, "CampusRelay 新版本", $"v{update.VersionText} 已下载，打开设置可重启更新。", Forms.ToolTipIcon.Info);
            TryAutoInstallIfReady();
        }
        catch (Exception error)
        {
            _waitingForTarget = false;
            SetUpdateState("failed", "检查更新失败：" + error.Message);
        }
        finally
        {
            _updateCheckRunning = false;
            CheckUpdateButton.IsEnabled = true;
            if (_updateCheckRequested)
            {
                _updateCheckRequested = false;
                _ = CheckForUpdatesAsync(silent: true);
            }
        }
    }

    private bool IsUpdateStillEligible(ClientUpdateInfo update)
    {
        if (update.Version.CompareTo(ClientUpdater.CurrentVersion) <= 0) return false;
        if (!string.IsNullOrWhiteSpace(_policyTargetVersion) && ClientUpdater.TryParseVersion(_policyTargetVersion, out var target) && update.Version.CompareTo(target) != 0) return false;
        if (!string.IsNullOrWhiteSpace(_policyUpdateChannel) && !string.IsNullOrWhiteSpace(update.Channel) && !string.Equals(_policyUpdateChannel.Trim(), update.Channel.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
    }

    private void SetUpdateState(string code, string uiText)
    {
        _updateStatus = code;
        UpdateStatusText.Text = uiText;
        _ = ReportTelemetryAsync(force: true);
    }

    private bool IsWithinInstallWindow() => UpdateSchedule.IsWithinWindow(_policyInstallWindowStart, _policyInstallWindowEnd, TimeOnly.FromDateTime(DateTime.Now));

    private bool HasPendingNotifications() => _notificationWindow is not null || _notificationQueue.Count > 0;

    private bool HasPendingConfirmation()
    {
        if (_notificationWindow is { RequiresConfirmation: true }) return true;
        return _notificationQueue.Any(item => item.RequiresConfirmation && item.MessageType != "text");
    }

    /// <summary>自动安装门禁：策略允许自动更新+自动安装、处于安装时间窗、且没有显示中的通知/待确认消息。</summary>
    private void TryAutoInstallIfReady()
    {
        if (_installingUpdate) return;
        var update = _pendingUpdate;
        if (update is null || string.IsNullOrEmpty(_downloadedUpdatePath) || !File.Exists(_downloadedUpdatePath)) return;
        if (!IsUpdateStillEligible(update))
        {
            _pendingUpdate = null;
            _downloadedUpdatePath = null;
            InstallUpdateButton.IsEnabled = false;
            _ = CheckForUpdatesAsync(silent: true);
            return;
        }
        if (!_policyAutoUpdateEnabled || !_policyAutoInstallEnabled) return;
        if (!IsWithinInstallWindow())
        {
            if (_updateStatus == "ready") UpdateStatusText.Text = $"新版本 v{update.VersionText} 已下载，等待安装时段（{_policyInstallWindowStart}-{_policyInstallWindowEnd}）后自动安装。";
            return;
        }
        if (HasPendingNotifications())
        {
            if (_updateStatus == "ready") UpdateStatusText.Text = $"新版本 v{update.VersionText} 已下载，等待当前通知全部处理完成后自动安装。";
            return;
        }
        _ = StartUpdateInstallAsync(manual: false);
    }

    private async Task StartUpdateInstallAsync(bool manual)
    {
        if (_installingUpdate) return;
        var update = _pendingUpdate;
        var zipPath = _downloadedUpdatePath;
        if (update is null || string.IsNullOrEmpty(zipPath) || !File.Exists(zipPath))
        {
            UpdateStatusText.Text = "更新包不存在，请重新检查更新。";
            return;
        }
        _installingUpdate = true;
        InstallUpdateButton.IsEnabled = false;
        try
        {
            UpdateStatusText.Text = $"正在安装 v{update.VersionText}，应用即将重启…";
            AppendLog(manual ? "开始手动安装更新…" : "满足自动更新条件，开始自动安装更新…");
            _updateStatus = "installing";
            // 安装前持久化升级状态，下次启动据此上报 updated / failed。
            _settings.UpdateStatus = "installing";
            _settings.PendingVersion = update.VersionText;
            _settings.Save();
            await ReportTelemetryAsync(force: true, CancellationToken.None);
            _allowExit = true;
            if (_trayIcon is not null) { _trayIcon.Visible = false; _trayIcon.Dispose(); _trayIcon = null; }
            await DisconnectAsync();
            ClientUpdater.StartApply(zipPath);
            Close();
        }
        catch (Exception error)
        {
            _allowExit = false;
            _installingUpdate = false;
            _updateStatus = "failed";
            _settings.UpdateStatus = "";
            _settings.Save();
            UpdateStatusText.Text = "启动更新失败：" + error.Message;
            InstallUpdateButton.IsEnabled = true;
        }
    }

    private async Task RefreshPolicyAsync(bool force, CancellationToken ct = default)
    {
        var api = _messageApi;
        if (api is null) return;
        if (!force && DateTime.UtcNow - _lastPolicyFetchAt < TimeSpan.FromMinutes(5)) return;
        _lastPolicyFetchAt = DateTime.UtcNow;
        try
        {
            var policy = await api.GetPolicyAsync(ct);
            if (ct.IsCancellationRequested) return;
            Dispatcher.Invoke(() => ApplyPolicy(policy));
            AppendLog($"已获取远程策略 rev {policy.Revision}");
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            // 失败保留上一版策略（内存与 ClientSettings 均不改动）。
            AppendLog("获取远程策略失败：" + DescribeError(error));
        }
    }

    private void ApplyPolicy(DevicePolicy policy)
    {
        var beforeKey = $"{_policyAutoUpdateEnabled}|{_policyTargetVersion}|{_policyUpdateChannel}";
        _policyRevision = policy.Revision;
        _settings.PolicyRevision = policy.Revision;
        if (policy.TelemetryIntervalMinutes is int minutes)
        {
            _policyTelemetryIntervalMinutes = Math.Clamp(minutes <= 0 ? 5 : minutes, 1, 60);
            _settings.TelemetryIntervalMinutes = _policyTelemetryIntervalMinutes;
        }
        if (policy.AutoUpdateEnabled is bool autoUpdate) { _policyAutoUpdateEnabled = autoUpdate; _settings.AutoUpdateEnabled = autoUpdate; }
        if (policy.AutoInstallEnabled is bool autoInstall) { _policyAutoInstallEnabled = autoInstall; _settings.AutoInstallEnabled = autoInstall; }
        if (policy.UpdateChannel is not null) { _policyUpdateChannel = policy.UpdateChannel.Trim(); _settings.UpdateChannel = _policyUpdateChannel; }
        if (policy.TargetVersion is not null) { _policyTargetVersion = policy.TargetVersion.Trim(); _settings.TargetVersion = _policyTargetVersion; }
        if (policy.InstallWindowStart is not null) { _policyInstallWindowStart = NormalizeWindowTime(policy.InstallWindowStart); _settings.InstallWindowStart = _policyInstallWindowStart; }
        if (policy.InstallWindowEnd is not null) { _policyInstallWindowEnd = NormalizeWindowTime(policy.InstallWindowEnd); _settings.InstallWindowEnd = _policyInstallWindowEnd; }
        if (policy.LogLevel is not null) { _policyLogLevel = policy.LogLevel.Trim(); _settings.LogLevel = _policyLogLevel; }
        if (policy.DiagnosticsUploadEnabled is bool diagnosticsUpload)
        {
            _settings.DiagnosticsUploadEnabled = diagnosticsUpload;
            DiagnosticsUploadCheckBox.IsChecked = diagnosticsUpload;
        }
        _settings.Save();
        UpdatePolicyStatusText();
        AppendLog($"远程策略已应用：rev {_policyRevision}，自动更新{(_policyAutoUpdateEnabled ? "开" : "关")}，自动安装{(_policyAutoInstallEnabled ? "开" : "关")}，遥测间隔 {_policyTelemetryIntervalMinutes} 分钟");
        if (!string.Equals(beforeKey, $"{_policyAutoUpdateEnabled}|{_policyTargetVersion}|{_policyUpdateChannel}", StringComparison.Ordinal))
            _ = CheckForUpdatesAsync(silent: true);
        TryAutoInstallIfReady();
    }

    private static string NormalizeWindowTime(string? value)
    {
        var text = (value ?? "").Trim();
        return UpdateSchedule.TryParseClock(text, out _) ? text : "";
    }

    private void UpdatePolicyStatusText()
    {
        if (PolicyStatusText is null) return;
        if (_policyRevision <= 0)
        {
            PolicyStatusText.Text = "远程策略：尚未获取（连接服务器后自动获取）。";
            return;
        }
        var parts = new List<string>
        {
            $"远程策略 rev {_policyRevision}",
            _policyAutoUpdateEnabled ? "自动更新：开" : "自动更新：关",
            _policyAutoInstallEnabled ? "自动安装：开" : "自动安装：关",
            $"遥测间隔：{_policyTelemetryIntervalMinutes} 分钟",
        };
        if (!string.IsNullOrWhiteSpace(_policyUpdateChannel)) parts.Add("渠道：" + _policyUpdateChannel);
        if (!string.IsNullOrWhiteSpace(_policyTargetVersion)) parts.Add("目标版本：v" + _policyTargetVersion.TrimStart('v', 'V'));
        if (!string.IsNullOrWhiteSpace(_policyLogLevel)) parts.Add("日志级别：" + _policyLogLevel);
        if (!string.IsNullOrWhiteSpace(_policyInstallWindowStart) || !string.IsNullOrWhiteSpace(_policyInstallWindowEnd))
            parts.Add($"安装时段：{(_policyInstallWindowStart.Length == 0 ? "不限" : _policyInstallWindowStart)}-{(_policyInstallWindowEnd.Length == 0 ? "不限" : _policyInstallWindowEnd)}");
        if (!_settings.DiagnosticsUploadEnabled) parts.Add("自动诊断上传：关");
        PolicyStatusText.Text = string.Join(" · ", parts);
    }

    /// <summary>遥测只上报运行状态字段（不含消息内容/标题/发送人/日志文本/密钥）。force=true 用于状态变化，平时按策略间隔节流（最小 1 分钟）。</summary>
    private async Task ReportTelemetryAsync(bool force, CancellationToken ct = default)
    {
        var api = _messageApi;
        if (api is null) return;
        var interval = TimeSpan.FromMinutes(Math.Clamp(_policyTelemetryIntervalMinutes <= 0 ? 5 : _policyTelemetryIntervalMinutes, 1, 60));
        var now = DateTime.UtcNow;
        if (!force && now - _lastTelemetryAt < interval) return;
        _lastTelemetryAt = now;
        try
        {
            var telemetry = new DeviceTelemetry(
                ClientUpdater.CurrentVersionText,
                Environment.OSVersion.VersionString,
                (long)Math.Max(0, (now - _startedAtUtc).TotalSeconds),
                _wsConnected && (_connection?.IsOnline ?? false),
                _notificationsReceived,
                _notificationsFailed,
                string.IsNullOrWhiteSpace(_updateStatus) ? "idle" : _updateStatus,
                _settings.PendingVersion ?? "",
                _policyRevision);
            await api.SendTelemetryAsync(telemetry, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (Dispatcher.CheckAccess()) AppendLog("遥测上报失败：" + DescribeError(error));
        }
    }

    /// <summary>日志安全描述：只记录异常类型与 HTTP 状态码，不写响应正文/服务器细节。</summary>
    private static string DescribeError(Exception error)
    {
        var message = error.Message ?? "";
        var index = message.IndexOf("HTTP ", StringComparison.OrdinalIgnoreCase);
        if (index >= 0)
        {
            var digits = new string(message.Skip(index + 5).Take(3).TakeWhile(char.IsDigit).ToArray());
            if (digits.Length == 3) return $"{error.GetType().Name} (HTTP {digits})";
        }
        return error.GetType().Name;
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
        if (HasPendingConfirmation())
        {
            UpdateStatusText.Text = "当前有通知正在等待确认，请先处理通知后再安装更新。";
            return;
        }
        await StartUpdateInstallAsync(manual: true);
    }
}

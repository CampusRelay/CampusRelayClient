using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;

namespace CampusRelayClient.App;

public partial class NotificationWindow : Window
{
    private readonly CancellationTokenSource _closeCts = new();
    private readonly bool _fadeAnimation;
    private readonly bool _fullScreenRules;
    private readonly bool _requiresConfirm;
    private readonly Func<Task>? _confirmAction;
    private bool _closing;
    private bool _ready;
    private bool _confirming;
    private ScaleTransform? _cardScale;
    private TranslateTransform? _cardTranslate;

    /// <summary>当前通知是否在等待“确认收到”（用于更新安装前避免打断待确认消息）。</summary>
    public bool RequiresConfirmation => _requiresConfirm;

    public NotificationWindow(DeviceMessage message, TimeSpan? displayDuration = null, bool fadeAnimation = true, int opacityPercent = -1, Func<Task>? confirmAction = null, bool enforceFullScreenRules = true)
    {
        _fadeAnimation = fadeAnimation;
        _confirmAction = confirmAction;
        _fullScreenRules = enforceFullScreenRules && (message.MessageType ?? "").Trim().ToLowerInvariant() != "text";
        InitializeComponent();
        var type = (message.MessageType ?? "").Trim().ToLowerInvariant();
        var banner = type == "text";
        var levelName = DeviceMessage.LevelName(type);
        KindText.Text = "CampusRelay · " + levelName;
        KindText.Foreground = new SolidColorBrush(type switch
        {
            "notice" => Color.FromRgb(75, 96, 214),
            "reminder" => Color.FromRgb(177, 101, 15),
            _ => Color.FromRgb(16, 126, 90),
        });
        TitleText.Text = message.DisplayTitle();
        BodyText.Text = message.Content;
        var seconds = displayDuration?.TotalSeconds ?? Math.Clamp(message.DurationSeconds, 5, 10);
        _requiresConfirm = _fullScreenRules && message.RequiresConfirmation && confirmAction is not null;
        ConfirmButton.Visibility = _requiresConfirm ? Visibility.Visible : Visibility.Collapsed;
        if (_requiresConfirm)
        {
            ConfirmButton.IsEnabled = false;
            ConfirmButton.Content = $"等待 {seconds:0.#} 秒…";
            HintText.Text = $"强制展示倒计时中，{seconds:0.#} 秒后可以确认";
        }
        else if (_fullScreenRules)
        {
            HintText.Text = $"强制展示 {seconds:0.#} 秒，之后点击屏幕关闭";
        }
        else
        {
            HintText.Text = banner ? $"{levelName} · {seconds:0.#} 秒后自动关闭" : $"{levelName} · {seconds:0.#} 秒后自动关闭";
        }
        var opacity = Math.Clamp(opacityPercent >= 60 ? opacityPercent : (banner ? 75 : 65), 60, 95);
        Card.Background = new SolidColorBrush(Color.FromArgb((byte)Math.Round(opacity * 2.55), 255, 255, 255));
        if (banner) ConfigureBanner();
        else ConfigureFullScreen();

        if (_fadeAnimation)
        {
            Opacity = 0;
            Card.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
            _cardScale = new ScaleTransform(_fullScreenRules ? 0.90 : 0.94, _fullScreenRules ? 0.90 : 0.94);
            _cardTranslate = new TranslateTransform(0, _fullScreenRules ? 30 : -24);
            var transform = new TransformGroup();
            transform.Children.Add(_cardScale);
            transform.Children.Add(_cardTranslate);
            Card.RenderTransform = transform;
        }
        Loaded += async (_, _) =>
        {
            if (_fadeAnimation)
            {
                PlayEntranceAnimation();
            }
            try
            {
                if (_requiresConfirm)
                {
                    for (var remaining = Math.Max(1, (int)Math.Ceiling(seconds)); remaining > 0; remaining--)
                    {
                        ConfirmButton.Content = $"等待 {remaining} 秒…";
                        HintText.Text = $"强制展示倒计时中，{remaining} 秒后可以确认";
                        await Task.Delay(TimeSpan.FromSeconds(1), _closeCts.Token);
                    }
                }
                else
                {
                    await Task.Delay(TimeSpan.FromSeconds(seconds), _closeCts.Token);
                }
                if (!IsVisible) return;
                if (!_fullScreenRules)
                {
                    BeginClose();
                    return;
                }
                _ready = true;
                if (_requiresConfirm)
                {
                    ConfirmButton.Content = "确认收到";
                    ConfirmButton.IsEnabled = true;
                    HintText.Text = "请点击「确认收到」；确认网页端将显示已确认";
                }
                else
                {
                    HintText.Text = "强制展示已结束，点击屏幕关闭通知";
                }
            }
            catch (OperationCanceledException) { }
        };
        Closed += (_, _) => _closeCts.Cancel();
    }

    private void PlayEntranceAnimation()
    {
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
        if (_cardScale is not null)
        {
            var ease = new BackEase { Amplitude = 0.07, EasingMode = EasingMode.EaseOut };
            var duration = TimeSpan.FromMilliseconds(430);
            _cardScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(_cardScale.ScaleX, 1, duration) { EasingFunction = ease });
            _cardScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(_cardScale.ScaleY, 1, duration) { EasingFunction = ease });
        }
        if (_cardTranslate is not null)
        {
            var duration = TimeSpan.FromMilliseconds(460);
            _cardTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(_cardTranslate.Y, 0, duration) { EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseOut } });
        }
        var index = 0;
        foreach (var element in new UIElement[] { KindText, TitleText, BodyText })
        {
            element.Opacity = 0;
            element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240)) { BeginTime = TimeSpan.FromMilliseconds(70 + index * 75), EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
            index++;
        }
    }

    private void ConfigureFullScreen()
    {
        WindowState = WindowState.Normal;
        SizeToContent = SizeToContent.Manual;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = 0;
        Top = 0;
        Width = SystemParameters.PrimaryScreenWidth;
        Height = SystemParameters.PrimaryScreenHeight;
        Card.Width = Math.Min(960, SystemParameters.PrimaryScreenWidth * 0.78);
    }

    private void ConfigureBanner()
    {
        WindowState = WindowState.Normal;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.Manual;
        var width = Math.Min(1100, Math.Max(460, SystemParameters.WorkArea.Width * 0.72));
        Width = width;
        Left = SystemParameters.WorkArea.Left + (SystemParameters.WorkArea.Width - width) / 2;
        Top = SystemParameters.WorkArea.Top + 26;
        OverlayRoot.Background = Brushes.Transparent;
        Card.Margin = new Thickness(0);
        Card.Width = width;
        Card.Padding = new Thickness(30, 20, 30, 20);
        Card.CornerRadius = new CornerRadius(16);
        TitleText.FontSize = 30;
        TitleText.Margin = new Thickness(0, 8, 0, 6);
        BodyText.FontSize = 26;
        BodyText.LineHeight = 38;
        BodyText.MaxHeight = 180;
        HintText.Margin = new Thickness(0, 12, 0, 0);
    }

    private void Window_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_fullScreenRules && (!_ready || _requiresConfirm)) return;
        BeginClose();
    }

    private async void ConfirmButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready || !_requiresConfirm || _confirming || _confirmAction is null) return;
        _confirming = true;
        ConfirmButton.IsEnabled = false;
        try
        {
            await _confirmAction();
            HintText.Text = "已确认收到，正在关闭通知";
            await Task.Delay(450, _closeCts.Token);
            BeginClose();
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            HintText.Text = "确认失败：" + error.Message;
            ConfirmButton.IsEnabled = true;
        }
        finally { _confirming = false; }
    }

    private void BeginClose()
    {
        if (_closing) return;
        _closing = true;
        _closeCts.Cancel();
        if (!_fadeAnimation || !IsVisible)
        {
            Close();
            return;
        }
        var fadeOut = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } };
        fadeOut.Completed += (_, _) => Close();
        BeginAnimation(OpacityProperty, fadeOut);
        if (_cardScale is not null)
        {
            var duration = TimeSpan.FromMilliseconds(180);
            _cardScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(_cardScale.ScaleX, 0.97, duration) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } });
            _cardScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(_cardScale.ScaleY, 0.97, duration) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } });
        }
        if (_cardTranslate is not null)
        {
            _cardTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(_cardTranslate.Y, _fullScreenRules ? 18 : -14, TimeSpan.FromMilliseconds(180)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } });
        }
    }
}

using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace CampusRelayClient.App;

public partial class NotificationWindow : Window
{
    private readonly CancellationTokenSource _closeCts = new();

    public NotificationWindow(DeviceMessage message)
    {
        InitializeComponent();
        var type = (message.MessageType ?? "").Trim().ToLowerInvariant();
        var banner = type == "text";
        KindText.Text = type switch { "text" => "校讯桥 · 文本通知", "notice" => "校讯桥 · 公告", "reminder" => "校讯桥 · 提醒", _ => "校讯桥 · 新通知" };
        KindText.Foreground = new SolidColorBrush(type switch
        {
            "notice" => Color.FromRgb(75, 96, 214),
            "reminder" => Color.FromRgb(177, 101, 15),
            _ => Color.FromRgb(16, 126, 90),
        });
        TitleText.Text = string.IsNullOrWhiteSpace(message.Title) ? "新通知" : message.Title;
        BodyText.Text = message.Content;
        var seconds = banner ? 6 : 8;
        HintText.Text = banner ? "文本通知 · 6 秒后自动关闭" : $"{(type == "reminder" ? "提醒" : "公告")} · 8 秒后自动关闭 · 点击屏幕关闭";
        if (banner) ConfigureBanner();
        else ConfigureFullScreen();

        Loaded += async (_, _) =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds), _closeCts.Token);
                if (IsVisible) Close();
            }
            catch (OperationCanceledException) { }
        };
        Closed += (_, _) => _closeCts.Cancel();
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
        _closeCts.Cancel();
        Close();
    }
}
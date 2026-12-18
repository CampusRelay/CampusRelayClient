using System.Windows;
using System.Windows.Input;

namespace CampusRelayClient.App;

public partial class NotificationWindow : Window
{
    private readonly CancellationTokenSource _closeCts = new();

    public NotificationWindow(DeviceMessage message)
    {
        InitializeComponent();
        Card.Width = Math.Min(960, SystemParameters.PrimaryScreenWidth * 0.78);
        TitleText.Text = string.IsNullOrWhiteSpace(message.Title) ? "新通知" : message.Title;
        BodyText.Text = message.Content;
        Loaded += async (_, _) =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(8), _closeCts.Token);
                if (IsVisible) Close();
            }
            catch (OperationCanceledException) { }
        };
        Closed += (_, _) => _closeCts.Cancel();
    }

    private void Window_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _closeCts.Cancel();
        Close();
    }
}

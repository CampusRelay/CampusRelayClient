using System.Threading;
using System.Windows;

namespace CampusRelayClient.App;

public partial class App : System.Windows.Application
{
    private const string InstanceMutexName = @"Local\CampusRelay.Client.SingleInstance";
    private const string ShowEventName = @"Local\CampusRelay.Client.ShowWindow";
    private Mutex? _instanceMutex;
    private bool _ownsMutex;
    private EventWaitHandle? _showEvent;
    private RegisteredWaitHandle? _showRegistration;

    protected override void OnStartup(StartupEventArgs e)
    {
        _instanceMutex = new Mutex(initiallyOwned: true, InstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            try { EventWaitHandle.OpenExisting(ShowEventName).Set(); } catch (Exception) { }
            Shutdown();
            return;
        }
        _ownsMutex = true;

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _showRegistration = ThreadPool.RegisterWaitForSingleObject(
            _showEvent,
            (_, _) => Dispatcher.BeginInvoke(new Action(ShowExistingWindow)),
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);
        base.OnStartup(e);
    }

    private void ShowExistingWindow()
    {
        if (MainWindow is MainWindow main) main.RestoreFromTray();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _showRegistration?.Unregister(null);
        _showEvent?.Dispose();
        if (_ownsMutex) _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
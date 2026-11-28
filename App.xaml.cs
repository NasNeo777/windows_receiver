using System.Windows;
using Ant.MobileCamera.Receiver.Services;

namespace Ant.MobileCamera.Receiver;

public partial class App : Application
{
    private Mutex? _instanceMutex;
    private EventWaitHandle? _showWindow;
    private RegisteredWaitHandle? _showRegistration;
    public static bool IsPrimaryInstance { get; private set; } = true;

    protected override void OnStartup(StartupEventArgs e)
    {
        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        _instanceMutex = new Mutex(false, @"Local\AntCamera.Primary." + user);
        try { IsPrimaryInstance = _instanceMutex.WaitOne(0); }
        catch (AbandonedMutexException) { IsPrimaryInstance = true; }
        _showWindow = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\AntCamera.Show." + user);
        if (!IsPrimaryInstance && !new CaptureSaveService().Load().AllowMultipleInstances)
        {
            _showWindow.Set();
            Shutdown();
            return;
        }
        if (IsPrimaryInstance)
            _showRegistration = ThreadPool.RegisterWaitForSingleObject(_showWindow, (_, _) =>
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(() =>
                {
                    if (MainWindow is not { } window) return;
                    window.Show(); window.WindowState = WindowState.Normal; window.Activate();
                })), null, Timeout.Infinite, false);
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _showRegistration?.Unregister(null);
        _showWindow?.Dispose();
        if (IsPrimaryInstance) _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}


using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;

namespace UUUsbRedirector.App;

public partial class App : Application
{
    private Mutex? _instanceMutex;
    private bool _ownsInstanceMutex;
    private EventWaitHandle? _showRequest;
    private RegisteredWaitHandle? _showWait;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length == 2 && e.Args[0] == "--repair-imported-android")
        {
            int code = ImportedAndroidRepair.RunElevated(e.Args[1]);
            Shutdown(code);
            return;
        }
        _instanceMutex = new Mutex(true, @"Local\UUUsbRedirector.Desktop", out _ownsInstanceMutex);
        if (!_ownsInstanceMutex)
        {
            // Second launch: bring the running window forward instead of a message box.
            var self = Process.GetCurrentProcess();
            // A window hidden in the tray has no MainWindowHandle, so ask the running instance to restore itself.
            foreach (var other in Process.GetProcessesByName(self.ProcessName).Where(p => p.Id != self.Id && p.SessionId == self.SessionId))
                AllowSetForegroundWindow(other.Id);
            if (EventWaitHandle.TryOpenExisting(ShowEventName, out var show)) using (show) show.Set();
            Shutdown();
            return;
        }
        _showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _showWait = ThreadPool.RegisterWaitForSingleObject(_showRequest, (_, _) =>
            Dispatcher.BeginInvoke(() => (MainWindow as MainWindow)?.RestoreRelayWindow()), null, Timeout.Infinite, false);
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            if (MainWindow is MainWindow window && window.IsLoaded)
            {
                window.ReportUnexpected(args.Exception);
                return;
            }
            // Startup failed. XAML wraps the real reason, and staying alive without a window would keep the
            // instance mutex, so every later launch would silently do nothing.
            var cause = args.Exception;
            while (cause.InnerException is not null) cause = cause.InnerException;
            MessageBox.Show("USB Relay could not start.\n\n" + cause.Message, "USB Relay", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        };
        // Created here, not through StartupUri: that would also open a window and a second controller in the
        // helper and second-launch paths above, and WPF throws when StartupUri is cleared.
        MainWindow = new MainWindow();
        MainWindow.Show();
    }

    private const string ShowEventName = @"Local\UUUsbRedirector.Show";
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);

    protected override void OnExit(ExitEventArgs e)
    {
        _showWait?.Unregister(null);
        _showRequest?.Dispose();
        if (_ownsInstanceMutex) _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}

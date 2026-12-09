using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;

namespace UUUsbRedirector.App;

public partial class App : Application
{
    private Mutex? _instanceMutex;
    private bool _ownsInstanceMutex;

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
            // Second launch: bring the running window forward instead of a message box, and never create
            // another controller (StartupUri would otherwise still construct MainWindow).
            StartupUri = null;
            var self = Process.GetCurrentProcess();
            foreach (var other in Process.GetProcessesByName(self.ProcessName).Where(p => p.Id != self.Id))
            {
                var handle = other.MainWindowHandle;
                if (handle == IntPtr.Zero) continue;
                if (IsIconic(handle)) ShowWindow(handle, 9 /* SW_RESTORE */);
                SetForegroundWindow(handle);
                break;
            }
            Shutdown();
            return;
        }
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            if (MainWindow is MainWindow window && window.IsLoaded) window.ShowNotice("Unexpected application error", args.Exception.Message, false);
            else MessageBox.Show(args.Exception.Message, "USB Relay", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);

    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsInstanceMutex) _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}

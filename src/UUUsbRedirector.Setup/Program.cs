using System;
using System.Linq;
using System.Windows;

namespace UUUsbRedirector.Setup;

public static class Program
{
    private static readonly string[] WithoutWindow = { "/VERYSILENT", "/?", "/HELP" };

    [STAThread]
    public static int Main(string[] args)
    {
#if UNINSTALLER
        if (!args.Contains("/COPY", StringComparer.OrdinalIgnoreCase)) { SetupWindow.StartUninstallCopy(); return 0; }
        try { return Show(() => new SetupWindow(null, true)); }
        finally { SetupWindow.DeleteUninstallCopy(); }
#else
        // /SILENT shows this window and installs without a click. /VERYSILENT, and /SILENT where nobody
        // can see a window (a service), go to the Inno Setup package unchanged.
        var silent = args.Contains("/SILENT", StringComparer.OrdinalIgnoreCase);
        if (args.Any(a => WithoutWindow.Contains(a, StringComparer.OrdinalIgnoreCase)) || (silent && !Environment.UserInteractive))
        {
            using var engine = Engine.Extract();
            return engine.Run(args);
        }
        return Show(() => new SetupWindow(silent ? args : null, false));
#endif
    }

    private static int Show(Func<SetupWindow> create)
    {
        // Same reason as in the app: the touch stack can swallow a button-up and then ignore clicks.
        AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.DisableStylusAndTouchSupport", true);
        var app = new Application();
        app.Resources = new ResourceDictionary { Source = new Uri("Theme.xaml", UriKind.Relative) };
        app.DispatcherUnhandledException += (_, e) =>
        {
            e.Handled = true;
            if (app.MainWindow is SetupWindow { IsLoaded: true } window) window.ShowFailure(e.Exception.Message);
            else { MessageBox.Show("USB Relay Setup could not start.\n\n" + e.Exception.Message, "USB Relay Setup", MessageBoxButton.OK, MessageBoxImage.Error); app.Shutdown(1); }
        };
        var setup = create();
        app.Run(setup);
        return setup.ExitCode;
    }
}

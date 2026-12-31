using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Microsoft.Win32;
using Path = System.IO.Path;

namespace UUUsbRedirector.Setup;

public partial class SetupWindow : Window
{
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{FF38AF85-B886-4913-85FA-747E0D59DAC9}_is1";
    private const string AppExe = "UUUsbRedirector.exe";
    // Numbers shared with installer/UUUsbRedirector.iss.
    private const int RestartNeeded = 3010;
    private const int MessagePhase = 1, MessageProgress = 2, MessageFailure = 3;
    private const int PhaseSecure = 1, PhaseFiles = 2, PhaseDrivers = 3, PhaseAndroid = 4, PhaseDocuments = 5;

    private enum Page { Ready, Remove, Notes, Working, Done, RestartNeeded, Failed }

    private readonly int _engineMessage = RegisterWindowMessage("UUUsbRedirector.Setup.Progress");
    private const int FirewallOff = 10; // Exit code of Install-Drivers.ps1.
    private string _log = "";
    private readonly string? _installed;
    private readonly string _version;
    private readonly string[]? _unattended; // Command line of a /SILENT run.
    private readonly List<Step> _steps = new();
    private string _location;
    private Page _page = Page.Ready;
    private int _phase, _failedPhase, _failedCode;

    public int ExitCode { get; private set; } = 2; // Same as Inno Setup: cancelled before installing.

    public SetupWindow(string[]? unattended, bool uninstall)
    {
        InitializeComponent();
        _uninstall = uninstall;
        _unattended = unattended;
        _version = Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
        var defaultLocation = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "UU USB Redirector", "app");
        _location = defaultLocation;
        using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        using (var key = machine.OpenSubKey(UninstallKey))
        {
            _installed = key?.GetValue("DisplayVersion") as string;
            if (key?.GetValue("Inno Setup: App Path") is string { Length: > 0 } previous) _location = previous;
        }
        VersionText.Text = "Version " + _version;
        if (_installed is null)
            ReadyText.Text = "Share a phone or USB device from one PC and use it on another.";
        else
        {
            var same = _installed == _version;
            ReadyTitle.Text = same ? "Reinstall USB Relay" : "Update USB Relay";
            ReadyText.Text = same ? $"Version {_version} is already installed. Installing again repairs it and keeps your settings."
                : $"Version {_installed} is installed. Your settings and paired PCs are kept.";
            PrimaryAction.Content = same ? "Reinstall" : "Update";
            DesktopSwitch.IsChecked = HasDesktopShortcut();
            ChangeButton.Visibility = Visibility.Collapsed;
            // Installed before means accepted before; an update then renews them too.
            AndroidSwitch.IsChecked = File.Exists(Path.Combine(_location, "platform-tools", "adb.exe"));
        }
        ShowLocation();
        SourceInitialized += (_, _) => InitializeNative();
        Activated += (_, _) => { if (_page == Page.Ready) RunningText.Visibility = IsAppRunning() ? Visibility.Visible : Visibility.Collapsed;
            else if (_page == Page.Remove) RemoveRunning.Visibility = IsAppRunning() ? Visibility.Visible : Visibility.Collapsed; };
        if (_unattended is null) Loaded += (_, _) => PrimaryAction.Focus();
        else
        {
            if (Argument("DIR") is { Length: > 0 } folder) _location = folder;
            ShowActivated = false; // Nobody clicked, so do not take the keyboard from what the user is doing.
            ResetProgress(Argument("ANDROID") == "1");
            Show(Page.Working);
            Loaded += async (_, _) => await InstallAsync();
        }
        if (_uninstall) PrepareUninstall();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && _page == Page.Notes) { Show(Page.Ready); e.Handled = true; } };
    }

    private bool HasSwitch(string name) => _unattended!.Contains("/" + name, StringComparer.OrdinalIgnoreCase);

    private string? Argument(string name) => _unattended!
        .LastOrDefault(a => a.StartsWith("/" + name + "=", StringComparison.OrdinalIgnoreCase))?.Substring(name.Length + 2).Trim('"');

    private static bool HasDesktopShortcut()
    {
        foreach (var folder in new[] { Environment.SpecialFolder.CommonDesktopDirectory, Environment.SpecialFolder.DesktopDirectory })
            if (File.Exists(Path.Combine(Environment.GetFolderPath(folder), "USB Relay.lnk"))) return true;
        return false;
    }

    private static bool IsAppRunning()
    {
        var found = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(AppExe));
        foreach (var process in found) process.Dispose();
        return found.Length > 0;
    }

    private void ShowLocation() { LocationText.Text = _location; LocationText.ToolTip = _location; }

    // ---- Pages -------------------------------------------------------------------------------------------

    private void Show(Page page)
    {
        _page = page;
        var work = page is not (Page.Ready or Page.Remove or Page.Notes);
        Reveal(ReadyPage, page == Page.Ready);
        Reveal(RemovePage, page == Page.Remove);
        Reveal(NotesPage, page == Page.Notes);
        Reveal(WorkPage, work);
        NotesButton.Visibility = work || _uninstall ? Visibility.Collapsed : Visibility.Visible;
        NotesButton.Content = page == Page.Notes ? "Back" : "License and notes";
        AgreeText.Visibility = page == Page.Ready ? Visibility.Visible : Visibility.Collapsed;
        var closesItself = _unattended is not null && page != Page.RestartNeeded;
        PrimaryAction.Visibility = closesItself || page is Page.Working or Page.Notes ? Visibility.Collapsed : Visibility.Visible;
        SecondaryButton.Visibility = !closesItself && (_uninstall ? page is Page.Remove or Page.Failed : page is Page.Done or Page.RestartNeeded or Page.Failed) ? Visibility.Visible : Visibility.Collapsed;
        CloseButton.IsEnabled = page != Page.Working;
        CloseButton.Opacity = page == Page.Working ? .35 : 1;
        (SecondaryButton.Content, PrimaryAction.Content) = page switch
        {
            Page.Remove => ("Cancel", "Uninstall"),
            Page.Done when _uninstall => ("", "Close"),
            Page.Done => ("Close", "Open USB Relay"),
            Page.RestartNeeded => ("Later", "Restart now"),
            Page.Failed => ("Close", "Try again"),
            _ => (SecondaryButton.Content, PrimaryAction.Content)
        };
        if (PrimaryAction.IsVisible) PrimaryAction.Focus();
    }

    private static void Reveal(FrameworkElement page, bool visible)
    {
        if (!visible) { page.Visibility = Visibility.Collapsed; return; }
        if (page.Visibility == Visibility.Visible) return;
        page.Visibility = Visibility.Visible;
        if (!SystemParameters.ClientAreaAnimation) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        page.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
        ((TranslateTransform)page.RenderTransform).BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
    }

    private void Notes_Click(object sender, RoutedEventArgs e)
    {
        if (_page == Page.Notes) { Show(Page.Ready); return; }
        if (NotesText.Text.Length == 0) NotesText.Text = ReadText("notes") + "\n\n\n" + ReadText("licenses");
        NotesScroll.ScrollToTop();
        Show(Page.Notes);
        NotesScroll.Focus();
    }

    private static string ReadText(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Trim();
    }

    private void Change_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Choose where to create the USB Relay folder.",
            SelectedPath = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
        };
        if (dialog.ShowDialog(new DialogOwner(new WindowInteropHelper(this).Handle)) != System.Windows.Forms.DialogResult.OK) return;
        // Always a folder of its own: setup restricts write access to the folder that it installs into.
        _location = Path.Combine(dialog.SelectedPath, "UU USB Redirector", "app");
        ShowLocation();
    }

    private sealed class DialogOwner(IntPtr handle) : System.Windows.Forms.IWin32Window { public IntPtr Handle => handle; }

    private void Android_Changed(object sender, RoutedEventArgs e) =>
        AndroidTerms.Visibility = AndroidSwitch.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

    private void AndroidLicense_Click(object sender, RoutedEventArgs e) => Open("https://developer.android.com/studio/terms");

    private void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose(); }
        catch (Win32Exception) { }
    }

    // ---- Installing --------------------------------------------------------------------------------------

    private async void Primary_Click(object sender, RoutedEventArgs e)
    {
        switch (_page)
        {
            case Page.Remove:
            case Page.Failed when _uninstall:
                await UninstallAsync();
                break;
            case Page.Done when _uninstall:
                Close();
                break;
            case Page.Ready or Page.Failed:
                await InstallAsync();
                break;
            case Page.Done:
                // Started without administrator rights; the app asks for them itself, as it does from its shortcut.
                try { Process.Start(new ProcessStartInfo(Path.Combine(_location, AppExe)) { UseShellExecute = true, WorkingDirectory = _location })?.Dispose(); }
                catch (Win32Exception error)
                {
                    WorkText.Text = error.NativeErrorCode == 1223 ? "Permission was not given. Open USB Relay again when you are ready." : "USB Relay could not be opened: " + error.Message;
                    return;
                }
                Close();
                break;
            case Page.RestartNeeded:
                try { Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 0") { UseShellExecute = false, CreateNoWindow = true })?.Dispose(); Close(); }
                catch (Win32Exception) { WorkText.Text = "Windows could not restart by itself. Restart it from the Start menu."; }
                break;
        }
    }

    private void Secondary_Click(object sender, RoutedEventArgs e) => Close();

    private async Task InstallAsync()
    {
        var android = _unattended is null ? AndroidSwitch.IsChecked == true : Argument("ANDROID") == "1";
        var arguments = new List<string>
        {
            "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/RESTARTEXITCODE=" + RestartNeeded,
            "/NOTIFY=" + new WindowInteropHelper(this).Handle.ToInt64()
        };
        if (_unattended is null) arguments.AddRange(new[]
        {
            "/DIR=" + _location,
            "/TASKS=" + (DesktopSwitch.IsChecked == true ? "desktopicon" : ""),
            "/ANDROID=" + (android ? "1" : "0")
        });
        // Everything else the script asked for, such as /DIR, /TASKS, /ANDROID and /LOG, applies unchanged.
        else arguments.AddRange(_unattended.Where(a => !new[] { "/SILENT", "/SUPPRESSMSGBOXES", "/NORESTART" }.Contains(a, StringComparer.OrdinalIgnoreCase)
            && !a.StartsWith("/RESTARTEXITCODE=", StringComparison.OrdinalIgnoreCase) && !a.StartsWith("/NOTIFY=", StringComparison.OrdinalIgnoreCase)));
        if (_unattended is null && _page == Page.Ready && Diagnosis.IsFirewallOff())
        {
            ShowReadyError("Windows Firewall is off. USB Relay needs it on for every network, so that nobody else can reach your USB devices. Turn it on in Windows Security, then select " + PrimaryAction.Content + " again.");
            Open("windowsdefender://network");
            return;
        }
        var log = _unattended is null ? null : Argument("LOG");
        if (string.IsNullOrEmpty(log))
        {
            arguments.RemoveAll(a => a.Equals("/LOG", StringComparison.OrdinalIgnoreCase));
            log = Path.Combine(Path.GetTempPath(), $"USB Relay Setup {DateTime.Now:yyyy-MM-dd HHmmss}.log");
            arguments.Add("/LOG=" + log);
        }
        _log = Path.GetFullPath(log);
        _phase = _failedPhase = _failedCode = 0;
        ResetProgress(android);
        Show(Page.Working);
        int code;
        try { code = await Task.Run(() => { using var engine = Engine.Extract(); return engine.Run(arguments); }); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            ShowFailure(error.Message);
            return;
        }
        ExitCode = code;
        if (code is 0 or RestartNeeded) ShowSuccess(code == RestartNeeded);
        else if (_phase == 0 && _failedPhase == 0 && code is (1 or 2 or 5) && !Diagnosis.WasElevated(_log))
        {
            // The administrator prompt was declined.
            ExitCode = 2;
            if (_unattended is not null) { ShowFailure("Permission was not given, so nothing was installed."); ExitCode = 2; return; }
            Show(Page.Ready);
            ShowReadyError("Permission was not given, so nothing was installed.");
        }
        else ShowFailure(Explain(code));
    }

    private void ShowReadyError(string text) { ReadyError.Text = text; ReadyError.Visibility = Visibility.Visible; }

    private string Explain(int code)
    {
        var logs = Path.Combine(Path.GetDirectoryName(_location) ?? _location, "logs");
        var detail = _failedCode != 0 ? $" (code {_failedCode})" : "";
        return _failedPhase switch
        {
            PhaseSecure => $"The install folder could not be protected{detail}. Choose a folder on an NTFS drive.",
            PhaseDrivers when _failedCode == FirewallOff => "The app was copied, but not the USB drivers, because Windows Firewall is off. Turn it on for every network in Windows Security, then try again.",
            PhaseDrivers => $"The app was copied, but the USB drivers could not be installed{detail}. Details are in {logs}.",
            PhaseAndroid => $"USB Relay and its drivers are installed, but the Android tools are not{detail}. Check the Internet connection, or add them later in the app's settings.",
            _ when _phase == 0 && Diagnosis.SuppressedMessage(_log) is { } message => message + " Nothing was installed.",
            _ => code is 7 or 8 ? "USB Relay could not be closed or Windows must restart first. Quit USB Relay, or restart Windows, and try again."
                : $"Setup stopped before it finished (code {code}). Try again; if it repeats, restart Windows first. Details are in {_log}."
        };
    }

    private IntPtr EngineMessages(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != _engineMessage || _page != Page.Working) return IntPtr.Zero;
        handled = true;
        var value = unchecked((int)lParam.ToInt64());
        switch (wParam.ToInt64())
        {
            case MessagePhase when _uninstall: EnterUninstallPhase(value); break;
            case MessagePhase: EnterPhase(value); break;
            case MessageProgress when _phase == PhaseFiles: MoveBar(.06 + .54 * Math.Min(1000, Math.Max(0, value)) / 1000, 250); break;
            case MessageFailure: _failedPhase = value >> 16; _failedCode = value & 0xFFFF; break;
        }
        return IntPtr.Zero;
    }

    private void EnterPhase(int phase)
    {
        _phase = phase;
        var android = _steps.Count == 3;
        switch (phase)
        {
            case PhaseSecure: WorkText.Text = "Protecting the install folder…"; MoveBar(.06, 400); Mark(0); break;
            case PhaseFiles: WorkText.Text = "Copying files…"; Mark(0); break;
            // No percentage exists for the next phases, so the bar slows down towards their end and never reaches it.
            case PhaseDrivers: WorkText.Text = "Installing USB drivers. This can take a minute…"; Mark(1); MoveBar(android ? .74 : .95, 45000); break;
            case PhaseAndroid: WorkText.Text = "Downloading Android tools from Google…"; Mark(2); MoveBar(.94, 60000); break;
            case PhaseDocuments: WorkText.Text = "Finishing…"; MoveBar(.97, 1500); break;
        }
    }

    // ---- Progress and result -----------------------------------------------------------------------------

    private sealed class Step
    {
        public readonly StackPanel Row = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 4) };
        private readonly Ellipse _dot = new() { Width = 16, Height = 16, StrokeThickness = 1.6 };
        private readonly System.Windows.Shapes.Path _check = new() { Data = Geometry.Parse("M 4.5,8.3 L 7,10.8 L 11.6,5.6"), Stroke = Brushes.White, StrokeThickness = 1.6, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round };
        private readonly TextBlock _text;

        public Step(string text)
        {
            _text = new TextBlock { Text = text, Margin = new Thickness(10, 0, 0, 0) };
            var mark = new Grid { Width = 16, Height = 16 };
            mark.Children.Add(_dot); mark.Children.Add(_check);
            Row.Children.Add(mark); Row.Children.Add(_text);
            Set(false, false);
        }

        public void Set(bool active, bool done)
        {
            _dot.Fill = done ? Paint("#34C77B") : Brushes.Transparent;
            _dot.Stroke = Paint(done ? "#34C77B" : active ? "#8DC5FF" : "#4A5160");
            _check.Visibility = done ? Visibility.Visible : Visibility.Hidden;
            _text.Foreground = Paint(active ? "#F5F5F7" : done ? "#C4CAD4" : "#8A919E");
        }
    }

    private static SolidColorBrush Paint(string color) => new((Color)ColorConverter.ConvertFromString(color));

    private void ResetProgress(bool android)
    {
        var title = _installed is null ? "Installing USB Relay" : "Updating USB Relay";
        if (android) ResetProgress(title, "USB Relay", "USB drivers and firewall rules", "Android tools");
        else ResetProgress(title, "USB Relay", "USB drivers and firewall rules");
    }

    private void ResetProgress(string title, params string[] steps)
    {
        ReadyError.Visibility = Visibility.Collapsed;
        _steps.Clear();
        Steps.Children.Clear();
        _steps.AddRange(steps.Select(text => new Step(text)));
        foreach (var step in _steps) Steps.Children.Add(step.Row);
        Bar.BeginAnimation(WidthProperty, null);
        Bar.Width = 0;
        ProgressArea.Visibility = Visibility.Visible;
        WorkLogo.Visibility = Visibility.Visible;
        ResultBadge.BeginAnimation(OpacityProperty, null);
        ResultBadge.Opacity = 0;
        WorkTitle.Text = title;
        WorkText.Text = "Preparing. Windows will ask for permission…";
    }

    private void Mark(int active)
    {
        for (var i = 0; i < _steps.Count; i++) _steps[i].Set(i == active, i < active);
    }

    private void MoveBar(double fraction, int milliseconds)
    {
        var width = Track.ActualWidth * fraction;
        if (width <= Bar.ActualWidth) return;
        Bar.BeginAnimation(WidthProperty, new DoubleAnimation(Bar.ActualWidth, width, TimeSpan.FromMilliseconds(milliseconds)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    private void ShowSuccess(bool restart)
    {
        ShowResult("#34C77B", "M 23,37 L 32,46 L 50,27");
        WorkTitle.Text = restart ? "Restart to finish" : "USB Relay is ready";
        WorkText.Text = restart ? "Everything is installed. Windows must restart once to load the USB drivers."
            : "Install it on the other PC too, in the same Radmin VPN network.";
        if (_failedPhase == PhaseDocuments) WorkText.Text += "\nThe Android driver is installed; only its spare copy in Documents could not be updated.";
        if (_unattended is not null && restart)
        {
            // As Inno Setup documents it: /NORESTART never asks, and only /RESTARTEXITCODE changes the exit code.
            ExitCode = int.TryParse(Argument("RESTARTEXITCODE"), out var code) ? code : 0;
            restart = !HasSwitch("NORESTART");
        }
        Show(restart ? Page.RestartNeeded : Page.Done);
        if (_unattended is null) Activate();
        else if (!restart) CloseAfter(3);
    }

    private async void CloseAfter(int seconds)
    {
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        Close();
    }

    internal void ShowFailure(string reason)
    {
        if (ExitCode is 0 or 2) ExitCode = 4;
        ShowResult("#E5606C", "M 26,26 L 46,46 M 46,26 L 26,46");
        WorkTitle.Text = _uninstall ? "USB Relay is not uninstalled" : "Setup could not finish";
        WorkText.Text = reason;
        Show(Page.Failed);
        if (_unattended is null) Activate();
        else CloseAfter(8);
    }

    private void ShowResult(string color, string mark)
    {
        ProgressArea.Visibility = Visibility.Collapsed;
        WorkLogo.Visibility = Visibility.Hidden;
        ResultCircle.Fill = Paint(color);
        ResultMark.Data = Geometry.Parse(mark);
        ResultBadge.Opacity = 1;
        if (!SystemParameters.ClientAreaAnimation) return;
        var pop = new DoubleAnimation(.6, 1, TimeSpan.FromMilliseconds(380)) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = .5 } };
        ResultBadge.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)));
        ResultBadge.RenderTransform.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
        ResultBadge.RenderTransform.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
    }

    // ---- Window ------------------------------------------------------------------------------------------

    protected override void OnClosing(CancelEventArgs e)
    {
        // The package cannot be interrupted safely while it replaces files and drivers.
        if (_page == Page.Working) e.Cancel = true;
        base.OnClosing(e);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void TitleDrag(object sender, MouseButtonEventArgs e) { if (e.LeftButton == MouseButtonState.Pressed) DragMove(); }

    // Same material as MainWindow.SetNativeAppearance in the app.
    private void InitializeNative()
    {
        var handle = new WindowInteropHelper(this).Handle;
        var source = HwndSource.FromHwnd(handle)!;
        source.AddHook(EngineMessages);
        int on = 1, rounded = 2, none = 1, acrylic = 3;
        _ = DwmSetWindowAttribute(handle, 20, ref on, sizeof(int));
        _ = DwmSetWindowAttribute(handle, 33, ref rounded, sizeof(int));
        source.CompositionTarget.BackgroundColor = Colors.Transparent;
        var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        _ = DwmExtendFrameIntoClientArea(handle, ref margins);
        _ = DwmSetWindowAttribute(handle, 38, ref none, sizeof(int));
        if (TryTintedAcrylic(handle)) return;
        GlassShell.Background = DwmSetWindowAttribute(handle, 38, ref acrylic, sizeof(int)) == 0 ? new SolidColorBrush(Color.FromArgb(160, 17, 20, 27)) : Paint("#181B22");
    }

    private static bool TryTintedAcrylic(IntPtr handle)
    {
        var policy = new AccentPolicy { State = 4, GradientColor = unchecked((int)0x99201912) };
        var memory = Marshal.AllocHGlobal(Marshal.SizeOf<AccentPolicy>());
        try
        {
            Marshal.StructureToPtr(policy, memory, false);
            var data = new CompositionAttribute { Attribute = 19, Data = memory, Size = (UIntPtr)(uint)Marshal.SizeOf<AccentPolicy>() };
            return SetWindowCompositionAttribute(handle, ref data) != 0;
        }
        catch (EntryPointNotFoundException) { return false; }
        finally { Marshal.FreeHGlobal(memory); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Margins { public int Left, Right, Top, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct AccentPolicy { public int State, Flags, GradientColor, AnimationId; }
    [StructLayout(LayoutKind.Sequential)] private struct CompositionAttribute { public int Attribute; public IntPtr Data; public UIntPtr Size; }
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmExtendFrameIntoClientArea(IntPtr window, ref Margins margins);
    [DllImport("user32.dll")] private static extern int SetWindowCompositionAttribute(IntPtr window, ref CompositionAttribute data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int RegisterWindowMessage(string name);
}

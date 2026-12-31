using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using UUUsbRedirector.Core;

namespace UUUsbRedirector.App;

internal enum SetupAction { None, InstallVpn, OpenVpn, Usb, Android }

/// <summary>One line of the "Drivers and setup" list.</summary>
internal sealed class SetupRow(string title) : Observable
{
    private string _detail = "Checking…", _badge = "Checking", _tone = "idle", _button = "";
    public string Title { get; } = title;
    public SetupAction Action { get; private set; }
    public string Detail { get => _detail; private set => Set(ref _detail, value); }
    public string Badge { get => _badge; private set => Set(ref _badge, value); }
    public string Button { get => _button; private set { if (Set(ref _button, value)) { Raise(nameof(HasButton)); Raise(nameof(AccessibleAction)); } } }
    public bool HasButton => Button.Length > 0;
    public string AccessibleAction => Button + ": " + Title;
    public string BadgeForeground => _tone switch { "good" => "#7BE0B0", "warn" => "#F6C27E", _ => "#B4BCC8" };
    public string BadgeBackground => _tone switch { "good" => "#2244C08A", "warn" => "#22F0A848", _ => "#14FFFFFF" };
    public void Show(string detail, string badge, bool good, string button = "", SetupAction action = SetupAction.None)
    {
        Detail = detail; Badge = badge; Action = action; Button = button;
        if (Set(ref _tone, good ? "good" : "warn", nameof(BadgeForeground))) Raise(nameof(BadgeBackground));
    }
}

public partial class MainWindow
{
    private SetupStatus? _setup;
    private bool _setupBusy, _restartNeeded;
    private SetupAction _vpnAction, _driverAction;

    /// <summary>Looks at what is installed. Runs every few seconds, so a finished installation appears by itself.</summary>
    private async Task CheckSetupAsync()
    {
        if (_closing || _setupBusy) return;
        _setupBusy = true;
        try
        {
            _setup = await Task.Run(SetupCheck.Inspect);
            if (!_closing) ShowSetup();
        }
        catch (Exception ex) { if (!_closing) ReportBackground(ex); }
        finally { _setupBusy = false; }
    }

    private void ShowSetup()
    {
        var vpn = _controller.Vpn;
        if (_setup is not { } setup) return;
        var rows = _state.SetupRows;

        _vpnAction = vpn is not null ? SetupAction.None : setup.RadminInstalled ? SetupAction.OpenVpn : SetupAction.InstallVpn;
        _state.VpnIndicator = vpn is null ? "#D9AA69" : "#69BC98";
        _state.VpnLabel = vpn is not null ? "Radmin VPN connected" : setup.RadminInstalled ? "Radmin VPN not connected" : "Radmin VPN not installed";
        _state.VpnAddress = vpn?.Address ?? "";
        _state.VpnButton = _vpnAction switch { SetupAction.InstallVpn => "Install", SetupAction.OpenVpn when setup.RadminApp is not null => "Open", _ => "" };
        rows[0].Show(vpn is not null ? "Connected as " + vpn.Address
            : setup.RadminInstalled ? "Installed. Turn it on and join the same network as the other PC."
            : "Needed to reach the other PC. Opens the official download page.",
            vpn is not null ? "Connected" : setup.RadminInstalled ? "Not connected" : "Not installed", vpn is not null, _state.VpnButton, _vpnAction);

        ShowEngine(rows[1], setup.Sharing, "Lets this PC share its USB devices.");
        ShowEngine(rows[2], setup.Receiving, "Lets this PC use a USB device from another PC.");
        var tools = setup.Adb && setup.Fastboot;
        var android = "Needed on the PC that receives a phone.";
        rows[3].Show(tools ? "Command-line tools for Android phones." : (setup.Adb ? "Fastboot is missing. " : setup.Fastboot ? "ADB is missing. " : "") + android,
            tools ? "Installed" : "Not installed", tools, tools ? "" : "Install", SetupAction.Android);
        rows[4].Show(setup.AndroidDriver ? "Used by phones in ADB and Fastboot mode." : android,
            setup.AndroidDriver ? "Installed" : "Not installed", setup.AndroidDriver, setup.AndroidDriver ? "" : "Install", SetupAction.Android);

        _driverAction = !setup.UsbReady ? SetupAction.Usb : !setup.AndroidReady ? SetupAction.Android : SetupAction.None;
        var ready = setup.DriversReady && !_restartNeeded;
        _state.DriversReady = ready;
        _state.SetupSummary = _restartNeeded ? "Drivers are installed. Restart Windows to finish."
            : ready ? "All drivers are installed and ready to use."
            : !setup.UsbReady ? "Some USB drivers are missing or need repair. Install them to share or receive devices."
            : "USB sharing is ready. Install the Android items if this PC will receive a phone.";
        _state.DriverIndicator = ready ? "#69BC98" : "#D9AA69";
        _state.DriverLabel = _restartNeeded ? "Restart Windows to finish driver setup"
            : ready ? "All drivers installed · ready"
            : setup.Sharing == SetupState.Missing || setup.Receiving == SetupState.Missing ? "USB drivers not installed"
            : !setup.UsbReady ? "USB drivers need repair"
            : tools ? "USB ready · Android driver missing" : setup.AndroidDriver ? "USB ready · ADB + Fastboot missing" : "USB ready · Android drivers missing";
        _state.DriverButton = _restartNeeded || ready ? "" : setup.UsbReady || setup.Sharing == SetupState.Missing || setup.Receiving == SetupState.Missing ? "Install" : "Repair";
    }

    private static void ShowEngine(SetupRow row, SetupState state, string purpose)
    {
        var (detail, badge, button) = state switch
        {
            SetupState.Ready => (purpose, "Installed", ""),
            SetupState.Missing => (purpose, "Not installed", "Install"),
            SetupState.Stopped => ("Installed, but its Windows service is not running.", "Stopped", "Repair"),
            _ => ("Installed, but part of the driver is missing or disabled.", "Needs repair", "Repair")
        };
        row.Show(detail, badge, state == SetupState.Ready, button, SetupAction.Usb);
    }

    private async void VpnAction_Click(object sender, RoutedEventArgs e) => await RunSetupActionAsync(_vpnAction);
    private async void DriverAction_Click(object sender, RoutedEventArgs e) => await RunSetupActionAsync(_driverAction, everything: true);
    private async void SetupRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: SetupRow row }) await RunSetupActionAsync(row.Action);
    }
    private async void CheckSetup_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync("Checking drivers…", async () => { await CheckSetupAsync(); await _controller.RefreshAsync(); },
            "Driver check finished. See the result in Drivers and setup.");

    private async Task RunSetupActionAsync(SetupAction action, bool everything = false)
    {
        switch (action)
        {
            case SetupAction.InstallVpn:
                try
                {
                    OpenAsUser(SetupCheck.RadminDownloadPage);
                    SetActivity("Radmin VPN website opened. Install it and join your network; this window updates by itself.", "#9AC8FF");
                }
                catch (Exception ex) { ReportError(ex); }
                break;
            case SetupAction.OpenVpn:
                try
                {
                    if (_setup?.RadminApp is not { } app) return;
                    OpenAsUser(app);
                    SetActivity("Opening Radmin VPN…", "#9AC8FF");
                }
                catch (Exception ex) { ReportError(ex); }
                break;
            case SetupAction.Usb: await InstallAsync(usb: true, android: everything && _setup is { AndroidReady: false }); break;
            case SetupAction.Android: await InstallAsync(usb: false, android: true); break;
        }
    }

    // This process is elevated. Explorer hands the request to the signed-in desktop, so the browser and
    // Radmin VPN start with normal rights.
    private static void OpenAsUser(string target)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")) { UseShellExecute = false };
        start.ArgumentList.Add(target);
        using var process = Process.Start(start);
    }

    private async Task InstallAsync(bool usb, bool android)
    {
        if (_controller.HasActiveSession)
        {
            ShowNotice("Disconnect USB devices first", "Installing drivers now would interrupt the USB device that is in use.", false);
            return;
        }
        if (android && !ShowNotice("Install Android tools?",
            "ADB, Fastboot and the Google USB driver will be downloaded from Google. Internet access is required.\n\nBy continuing you accept the Android SDK License Agreement: developer.android.com/studio/terms",
            true, "Accept and install", destructive: false))
        {
            if (!usb) return;
            android = false; // The USB drivers are bundled and do not depend on this license.
        }
        await RunOperationAsync(usb ? "Installing USB drivers… This can take a few minutes." : "Downloading and installing Android tools…", async () =>
        {
            if (usb) await RunSetupScriptAsync("Install-Drivers.ps1", "USB driver setup");
            if (android)
            {
                SetActivity("Downloading and installing Android tools…", "#8CBFF8");
                await RunSetupScriptAsync("Install-AndroidTools.ps1", "Android setup");
            }
            // Trust what is on the PC now, not the exit code.
            _setup = await Task.Run(SetupCheck.Inspect);
            await _controller.RefreshAsync();
            if (!_restartNeeded && (usb && !_setup.UsbReady || android && !_setup.AndroidReady))
                throw new IOException("Setup finished, but the check still finds a problem. See Drivers and setup in Settings, or open the logs.");
        }, "Installation finished.");
        if (_restartNeeded) SetActivity("Drivers installed. Restart Windows before connecting USB devices.", "#D9AA69");
        else if (_state.DriversReady) SetActivity("All drivers are installed and ready to use.", "#69BC98");
    }

    private async Task RunSetupScriptAsync(string name, string label)
    {
        var appDirectory = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        var projectDirectory = Path.GetDirectoryName(appDirectory)!;
        var scripts = Path.Combine(appDirectory, "scripts");
        var dependencies = Path.Combine(appDirectory, "dependencies");
        if (!File.Exists(Path.Combine(scripts, name)))
        {
            projectDirectory = Path.GetFullPath(Path.Combine(appDirectory, "..", ".."));
            scripts = Path.Combine(projectDirectory, "scripts");
            dependencies = Path.Combine(projectDirectory, "dependencies");
        }
        var script = Path.Combine(scripts, name);
        var usb = name == "Install-Drivers.ps1";
        if (!File.Exists(script) || usb && !Directory.Exists(dependencies))
            throw new IOException("Setup files are missing. Install USB Relay with its installer and try again.");
        var arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{script}\" -AppDirectory \"{appDirectory}\"";
        if (usb) arguments += $" -ProjectDirectory \"{projectDirectory}\" -DependencyDirectory \"{dependencies}\"";
        var startInfo = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden, Arguments = arguments,
            Verb = new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator) ? "open" : "runas"
        };
        Process? process;
        try { process = Process.Start(startInfo); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        { throw new OperationCanceledException("Windows administrator approval was canceled. Setup did not run.", ex); }
        using (process)
        {
            if (process is null) throw new IOException("Windows did not start " + label + ".");
            await process.WaitForExitAsync();
            AppendLog($"{label} finished (exit {process.ExitCode}).");
            if (process.ExitCode == 3010) _restartNeeded = true;
            else if (usb && process.ExitCode == 10) // From Install-Drivers.ps1.
                throw new IOException("Windows Firewall is off. Turn it on for every network in Windows Security, then try again.");
            else if (process.ExitCode != 0)
                throw new IOException($"{label} failed (exit {process.ExitCode}). " + (usb ? "" : "Check your internet connection. ")
                    + "Details are in the newest setup log in " + Path.Combine(usb ? projectDirectory : Path.GetDirectoryName(appDirectory)!, "logs") + ".");
        }
    }
}

internal sealed partial class DesktopState
{
    private string _vpnButton = "", _driverButton = "", _setupSummary = "Checking what is installed…";
    private bool _driversReady;
    public ObservableCollection<SetupRow> SetupRows { get; } =
        [new("Radmin VPN"), new("USB sharing driver"), new("USB receiving driver"), new("ADB and Fastboot"), new("Android USB driver")];
    public string VpnButton { get => _vpnButton; set => Set(ref _vpnButton, value); }
    public string DriverButton { get => _driverButton; set => Set(ref _driverButton, value); }
    public string SetupSummary { get => _setupSummary; set => Set(ref _setupSummary, value); }
    public bool DriversReady { get => _driversReady; set => Set(ref _driversReady, value); }
}

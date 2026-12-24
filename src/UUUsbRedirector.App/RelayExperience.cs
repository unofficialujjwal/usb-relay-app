using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using UUUsbRedirector.Core;

namespace UUUsbRedirector.App;

public partial class MainWindow
{
    private readonly DispatcherTimer _readinessTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly Dictionary<string, string> _androidReadiness = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _previousStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _repairResults = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _missingSince = new(StringComparer.OrdinalIgnoreCase);
    private bool _readinessBusy;
    private bool _historyInitialized;
    private string _toolsLabel = "Checking Android tools";
    private const int TrayCallback = 0x8000 + 0x61;
    private uint _taskbarCreated;
    private IntPtr _trayIcon;
    private HwndSource? _traySource;
    private bool _trayAdded;
    private ContextMenu? _trayMenu;
    private string HistoryPath => Path.Combine(_controller.LogDirectory, "relay-history.txt");

    private void InitializeRelayExperience()
    {
        LoadRelayHistory();
        _readinessTimer.Tick += async (_, _) => await ProbeAndroidAsync();
        _readinessTimer.Start();
        _ = ProbeAndroidAsync();
        InitializeTray();
    }

    private void LoadRelayHistory()
    {
        try
        {
            _state.HistoryText = File.Exists(HistoryPath)
                ? string.Join(Environment.NewLine, File.ReadLines(HistoryPath).TakeLast(60))
                : "No connections recorded yet.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _state.HistoryText = "History is currently unavailable."; }
    }

    private void RecordHistory(string message)
    {
        try
        {
            Directory.CreateDirectory(_controller.LogDirectory);
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message.Replace('\r', ' ').Replace('\n', ' ')}";
            var history = File.Exists(HistoryPath) ? File.ReadLines(HistoryPath).TakeLast(199).ToList() : new List<string>();
            history.Add(line);
            File.WriteAllLines(HistoryPath, history);
            _state.HistoryText = string.Join(Environment.NewLine, history.TakeLast(60));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void RecordTransitions()
    {
        var current = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in _controller.Connections)
            current["Receive " + item.Host + " / " + item.BusId] = item.State;
        foreach (var item in _controller.LocalDevices.Where(d => d.IsShared))
            current["Share " + (_controller.SharingTarget ?? "receiver") + " / " + item.BusId] =
                string.IsNullOrWhiteSpace(item.ClientAddress) ? "Authorized" : "Remote import";
        if (_historyInitialized)
            foreach (var prior in _previousStates.Where(x => !current.ContainsKey(x.Key)))
                RecordHistory(prior.Key + " — ended");
        foreach (var entry in current)
            if (!_previousStates.TryGetValue(entry.Key, out var old) || old != entry.Value)
                RecordHistory(entry.Key + " — " + entry.Value);
        _previousStates.Clear();
        foreach (var entry in current) _previousStates[entry.Key] = entry.Value;
        _historyInitialized = true;
    }

    private async Task ProbeAndroidAsync()
    {
        if (_closing || _readinessBusy) return;
        _readinessBusy = true;
        try
        {
            var adb = Engine.FindAndroidTool("adb");
            var fastboot = Engine.FindAndroidTool("fastboot");
            _toolsLabel = adb is not null && fastboot is not null ? "ADB + Fastboot tools found"
                : adb is not null ? "Fastboot tools missing" : fastboot is not null ? "ADB tools missing" : "Android tools optional on sharing PC";
            // Do not open ADB/Fastboot endpoints from the background. The external
            // servicing tool must have exclusive access; enumeration alone is not readiness.
            var results = new Dictionary<string, string>(StringComparer.Ordinal);
            var targets = _controller.RemoteDevices.Where(d => !string.IsNullOrWhiteSpace(d.Serial)
                && _controller.Connections.Any(c => c.BusId == d.BusId && c.State == "Attached")).ToArray();
            var candidates = await Task.Run(() =>
            {
                var missing = new List<(RemoteUsbDevice Device, ImportedAndroidRepair.Target Target)>();
                foreach (var d in targets)
                {
                    var target = ImportedAndroidRepair.Inspect(d);
                    var key = d.BusId + "|" + d.Serial;
                    if (target is not null)
                    {
                        results[key] = target.Problem == 0 ? target.Kind + " driver detected - command untested"
                            : target.Kind + " driver error (code " + target.Problem + ")";
                        if (target.Problem == 28) missing.Add((d, target));
                    }
                    else
                    {
                        var status = PassiveAndroidStatus.Inspect(d);
                        if (status is not null) results[key] = status;
                    }
                }
                return missing;
            });
            var active = candidates.Select(c => c.Target.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var key in _missingSince.Keys.Where(k => !active.Contains(k)).ToArray()) _missingSince.Remove(key);
            foreach (var key in _repairResults.Keys.Where(k => !active.Contains(k)).ToArray()) _repairResults.Remove(key);
            foreach (var item in candidates)
            {
                var key = item.Device.BusId + "|" + item.Device.Serial;
                var id = item.Target.InstanceId;
                if (_repairResults.TryGetValue(id, out var prior)) { results[key] = prior; continue; }
                if (!_missingSince.TryGetValue(id, out var since)) { _missingSince[id] = DateTime.UtcNow; continue; }
                if (DateTime.UtcNow - since < TimeSpan.FromSeconds(4) || _closing || _state.IsBusy) continue;
                // One attempt per missing-device episode; no repeated UAC prompts.
                _repairResults[id] = "Checking compatible Android driver";
                _androidReadiness[key] = _repairResults[id];
                SynchronizeState();
                if (!_controller.Connections.Any(c => c.BusId == item.Device.BusId && c.State == "Attached")) continue;
                var outcome = await ImportedAndroidRepair.RepairAsync(item.Target);
                _repairResults[id] = outcome;
                results[key] = outcome;
                AppendLog("Android auto driver setup: " + outcome);
            }
            _androidReadiness.Clear();
            foreach (var pair in results) _androidReadiness[pair.Key] = pair.Value;
            if (!_closing && !_state.IsBusy) SynchronizeState();
        }
        // Runs from a timer: an escaping device-query fault would open a dialog every five seconds.
        catch (Exception ex) { if (!_closing) ReportBackground(ex); }
        finally { _readinessBusy = false; }
    }

    private string? AndroidStatus(RemoteUsbDevice? device)
        => device?.Serial is not null && _androidReadiness.TryGetValue(device.BusId + "|" + device.Serial, out var status) ? status : null;

    private void OpenHistory_Click(object sender, RoutedEventArgs e)
    {
        LoadRelayHistory();
        if (File.Exists(HistoryPath)) OpenPath(HistoryPath);
        else SetActivity("No connection history yet.", "#A6B0BE");
    }
    private void Tray_Click(object sender, RoutedEventArgs e)
    {
        if (!_trayAdded) InitializeTray();
        if (!_trayAdded) { SetActivity("System tray unavailable.", "#F5BC72"); return; }
        Hide(); ShowInTaskbar = false;
    }

    internal void RestoreRelayWindow()
    {
        if (_closing) return;
        ShowInTaskbar = true;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void InitializeTray()
    {
        if (_traySource is null)
        {
            _traySource = PresentationSource.FromVisual(this) as HwndSource;
            if (_traySource is null) return;
            _traySource.AddHook(TrayHook);
            _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
            // This window is elevated, so Windows drops these messages from the normal-privilege shell unless
            // allowed. Without them the tray icon never returns after an Explorer restart.
            ChangeWindowMessageFilterEx(_traySource.Handle, _taskbarCreated, 1, IntPtr.Zero);
            ChangeWindowMessageFilterEx(_traySource.Handle, TrayCallback, 1, IntPtr.Zero);
        }
        if (_trayIcon == IntPtr.Zero)
        {
            var large = new IntPtr[1];
            var small = new IntPtr[1];
            if (ExtractIconEx(Environment.ProcessPath!, 0, large, small, 1) > 0)
            {
                _trayIcon = small[0] != IntPtr.Zero ? small[0] : large[0];
                if (large[0] != IntPtr.Zero && large[0] != _trayIcon) DestroyIcon(large[0]);
                if (small[0] != IntPtr.Zero && small[0] != _trayIcon) DestroyIcon(small[0]);
            }
        }
        if (_trayIcon == IntPtr.Zero) return;
        var data = TrayData();
        _trayAdded = Shell_NotifyIcon(0, ref data);
    }

    private void NotifyTray(string title, string text)
    {
        if (!_trayAdded) return;
        var data = TrayData();
        data.uFlags = 0x10; /* NIF_INFO */ data.szInfoTitle = title; data.szInfo = text; data.dwInfoFlags = 1;
        Shell_NotifyIcon(1, ref data);
    }

    private NotifyIconData TrayData() => new() {
        cbSize = (uint)Marshal.SizeOf<NotifyIconData>(), hWnd = _traySource?.Handle ?? IntPtr.Zero,
        uID = 1, uFlags = 7, uCallbackMessage = TrayCallback, hIcon = _trayIcon,
        szTip = "USB Relay", szInfo = "", szInfoTitle = ""
    };

    private IntPtr TrayHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreated != 0 && msg == _taskbarCreated) { _trayAdded = false; InitializeTray(); }
        if (msg != TrayCallback) return IntPtr.Zero;
        switch ((int)lParam.ToInt64())
        {
            case 0x0202 or 0x0203 or 0x0405 /* click, double click, notification click */: RestoreRelayWindow(); break;
            case 0x0205:
                SetForegroundWindow(hwnd); // Otherwise the menu does not close when clicking elsewhere.
                _trayMenu = new ContextMenu { Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };
                var open = new MenuItem { Header = "Open USB Relay" };
                open.Click += (_, _) => RestoreRelayWindow();
                var exit = new MenuItem { Header = "Exit and disconnect" };
                exit.Click += (_, _) => { _exitConfirmed = true; RestoreRelayWindow(); Close(); };
                _trayMenu.Items.Add(open); _trayMenu.Items.Add(exit); _trayMenu.IsOpen = true;
                break;
        }
        handled = true;
        return IntPtr.Zero;
    }

    private void DisposeRelayExperience()
    {
        _readinessTimer.Stop();
        if (_trayAdded) { var data = TrayData(); Shell_NotifyIcon(2, ref data); _trayAdded = false; }
        if (_traySource is not null) { _traySource.RemoveHook(TrayHook); _traySource = null; }
        if (_trayIcon != IntPtr.Zero) { DestroyIcon(_trayIcon); _trayIcon = IntPtr.Zero; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize; public IntPtr hWnd; public uint uID, uFlags, uCallbackMessage; public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=128)] public string szTip;
        public uint dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=64)] public string szInfoTitle;
        public uint dwInfoFlags; public Guid guidItem; public IntPtr hBalloonIcon;
    }
    [DllImport("shell32.dll", CharSet=CharSet.Unicode)] private static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);
    [DllImport("shell32.dll", CharSet=CharSet.Unicode)] private static extern uint ExtractIconEx(string file, int index, IntPtr[] large, IntPtr[] small, uint count);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ChangeWindowMessageFilterEx(IntPtr window, uint message, uint action, IntPtr status);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern uint RegisterWindowMessage(string message);
}

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using UUUsbRedirector.Core;

namespace UUUsbRedirector.App;

public partial class MainWindow : Window
{
    private readonly ApplicationController _controller = new();
    private readonly DesktopState _state = new();
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer _countdownTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly Queue<string> _logLines = new();
    private bool _closing;
    private bool _closed;
    private bool _backgroundRefreshing;
    private bool _exitConfirmed;
    private bool _keepingAwake;
    private string _lastBackgroundError = "";
    private DateTime _lastBackgroundErrorUtc;

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(Mouse.PreviewMouseWheelEvent, new MouseWheelEventHandler(HandleWheel), true);
        DataContext = _state;
        _controller.LogMessage += OnControllerLog;
        _state.AutoReconnect = _controller.AutoReconnect;
        _state.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DesktopState.AutoReconnect))
                _controller.AutoReconnect = _state.AutoReconnect;
        };
        _refreshTimer.Tick += async (_, _) => await RefreshQuietlyAsync();
        _countdownTimer.Tick += (_, _) => { foreach (var view in _state.Invitations) view.Tick(); };
        Application.Current.SessionEnding += (_, _) => _exitConfirmed = true; // Never block Windows sign-out.
        SourceInitialized += (_, _) =>
        {
            SetNativeAppearance();
            if (PresentationSource.FromVisual(this) is HwndSource source) source.AddHook(NativeWheel);
        };
    }

    private int _lastMode;
    private void SettingsNav_Click(object sender, RoutedEventArgs e) { if (ModeTabs.SelectedIndex != 2) { _lastMode = ModeTabs.SelectedIndex; ModeTabs.SelectedIndex = 2; } else ModeTabs.SelectedIndex = _lastMode; }
    private void BackNav_Click(object sender, RoutedEventArgs e) => ModeTabs.SelectedIndex = _lastMode;
    private bool _restoringReceiver;
    private void TargetSelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_restoringReceiver || TargetCombo is null) return;
        if (ShareHint is not null) ShareHint.Text = TargetCombo.SelectedItem is PeerRow peer ? $"Send to {peer.Name}" : "Select a receiver, then share a device";
        if (_controller.IsHosting && TargetCombo.SelectedItem is PeerRow selected && selected.Address != _controller.SharingTarget)
        {
            _restoringReceiver = true;
            try { TargetCombo.SelectedItem = _state.Peers.FirstOrDefault(p => p.Address == _controller.SharingTarget); }
            finally { _restoringReceiver = false; }
            SetActivity("Stop sharing before changing the receiver.", "#D9AA69");
            return;
        }
        if (TargetCombo.SelectedItem is PeerRow && TargetIp is not null && !_controller.IsHosting) TargetIp.Clear();
    }
    private IntPtr NativeWheel(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_MOUSEWHEEL = 0x020A, WM_POINTERWHEEL = 0x024E;
        if (msg != WM_MOUSEWHEEL && msg != WM_POINTERWHEEL) return IntPtr.Zero;
        var packed = lParam.ToInt64();
        var point = PointFromScreen(new Point(unchecked((short)(packed & 0xffff)), unchecked((short)((packed >> 16) & 0xffff))));
        var delta = unchecked((short)((wParam.ToInt64() >> 16) & 0xffff));
        var hit = InputHitTest(point) as DependencyObject;
        if (ScrollFrom(hit, delta) || ScrollFrom(Mouse.DirectlyOver as DependencyObject, delta)) handled = true;
        return IntPtr.Zero;
    }
    private void HandleWheel(object sender, MouseWheelEventArgs e)
    {
        if (ScrollFrom(e.OriginalSource as DependencyObject, e.Delta)) e.Handled = true;
    }
    private bool ScrollFrom(DependencyObject? start, int delta)
    {
        // Route to the nearest scrollable ancestor, then allow its parent to scroll at either boundary.
        for (DependencyObject? node = start; node is not null; node = node is Visual or Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
        {
            if (node is not ScrollViewer sc || sc.ScrollableHeight <= 0) continue;
            var offset = Math.Clamp(sc.VerticalOffset - delta * 0.65, 0, sc.ScrollableHeight);
            if (Math.Abs(offset - sc.VerticalOffset) < 0.01) continue;
            sc.ScrollToVerticalOffset(offset); return true;
        }
        return false;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        AppendLog("USB Relay 0.1.0. Physical Android passthrough has not yet been validated.");
        await RunOperationAsync("Checking Radmin VPN and USB drivers…", async () => await _controller.RefreshAsync(), "Ready. Select a mode to begin.");
        if (_closing) return; // Closed during the first check: do not restart timers or the tray icon.
        _refreshTimer.Start();
        _countdownTimer.Start();
        InitializeRelayExperience();
    }

    private void SetNativeAppearance()
    {
        var handle = new WindowInteropHelper(this).Handle;
        var enabled = 1;
        _ = DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int));
        var rounded = 2;
        _ = DwmSetWindowAttribute(handle, 33, ref rounded, sizeof(int));
        if (HwndSource.FromHwnd(handle) is HwndSource source)
            source.CompositionTarget.BackgroundColor = Colors.Transparent;
        var margins = new GlassMargins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        var glassHr = DwmExtendFrameIntoClientArea(handle, ref margins);
        // Use the tint-adjustable compositor acrylic where available; keep documented DWM fallback.
        var none = 1;
        _ = DwmSetWindowAttribute(handle, 38, ref none, sizeof(int));
        var custom = TryTintedAcrylic(handle);
        var hr = 0;
        if (!custom)
        {
            var acrylic = 3;
            hr = DwmSetWindowAttribute(handle, 38, ref acrylic, sizeof(int));
            GlassShell.Background = new SolidColorBrush(Color.FromArgb(160, 17, 20, 27));
            if (hr != 0) GlassShell.Background = new SolidColorBrush(Color.FromRgb(24, 27, 34));
        }
        try { System.IO.File.WriteAllText(Path.Combine(_controller.LogDirectory, "mac-backdrop.log"),
            $"Custom acrylic={custom}; fallback HRESULT=0x{hr:X8}; frame HRESULT=0x{glassHr:X8}"); } catch { }
    }
    private static bool TryTintedAcrylic(nint handle)
    {
        // Legacy compositor entry point: optional and not a stable public Windows API.
        var policy = new AccentPolicy { State = 4, Flags = 0, GradientColor = unchecked((int)0x99201912) };
        var memory = Marshal.AllocHGlobal(Marshal.SizeOf<AccentPolicy>());
        try
        {
            Marshal.StructureToPtr(policy, memory, false);
            var data = new CompositionAttribute { Attribute = 19, Data = memory, Size = (nuint)Marshal.SizeOf<AccentPolicy>() };
            return SetWindowCompositionAttribute(handle, ref data) != 0;
        }
        catch (EntryPointNotFoundException) { return false; }
        catch (DllNotFoundException) { return false; }
        finally { Marshal.FreeHGlobal(memory); }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy { public int State, Flags, GradientColor, AnimationId; }
    [StructLayout(LayoutKind.Sequential)]
    private struct CompositionAttribute { public int Attribute; public nint Data; public nuint Size; }
    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(nint hwnd, ref CompositionAttribute data);
    private void TitleDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject node)
        {
            for (var current = node; current is not null; current = current is Visual or Visual3D ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current))
                if (current is Button) return;
        }
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }
    private int _previousVisualMode;
    private void ModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ModeTabs is null || !ReferenceEquals(e.Source, ModeTabs) || !IsLoaded) return;
        var index = ModeTabs.SelectedIndex;
        if (index < 0) return;
        var direction = index >= _previousVisualMode ? 1 : -1;
        _previousVisualMode = index;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (ModeTabs.SelectedIndex != index || ModeTabs.Template is null) return;
            if (ModeTabs.Template.FindName("SegmentPill", ModeTabs) is Border pill)
            {
                pill.Visibility = index < 2 ? Visibility.Visible : Visibility.Hidden;
                if (index < 2) AnimateLiquidPill(pill, index);
            }
            if (ModeTabs.Template.FindName("PART_SelectedContentHost", ModeTabs) is ContentPresenter content)
            {
                var shift = MutableTranslation(content);
                var anim = new System.Windows.Media.Animation.DoubleAnimation(7 * direction, 0, TimeSpan.FromMilliseconds(220))
                { EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut } };
                shift.BeginAnimation(TranslateTransform.XProperty, anim);
                content.BeginAnimation(UIElement.OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(.91, 1, TimeSpan.FromMilliseconds(160)));
            }
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }
    private static (ScaleTransform scale, TranslateTransform move) LiquidTransforms(Border pill)
    {
        if (pill.RenderTransform is TransformGroup current && !current.IsFrozen &&
            current.Children.Count == 2 && current.Children[0] is ScaleTransform scale && !scale.IsFrozen &&
            current.Children[1] is TranslateTransform move && !move.IsFrozen)
            return (scale, move);
        var localScale = new ScaleTransform(1, 1);
        var localMove = new TranslateTransform();
        pill.RenderTransform = new TransformGroup { Children = new TransformCollection { localScale, localMove } };
        return (localScale, localMove);
    }
    private void AnimateLiquidPill(Border pill, int index)
    {
        var (scale, move) = LiquidTransforms(pill);
        var distance = Math.Max(0, (pill.Parent is FrameworkElement parent ? parent.ActualWidth : 290) - pill.Width);
        var destination = index == 0 ? 0 : distance;
        var duration = TimeSpan.FromMilliseconds(330);
        var ease = new System.Windows.Media.Animation.QuinticEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
        var x = move.X;
        move.BeginAnimation(TranslateTransform.XProperty, new System.Windows.Media.Animation.DoubleAnimation(x, destination, duration) { EasingFunction = ease });
        // Only stretch when crossing the track; rapid reversals continue from the current scale.
        if (Math.Abs(destination - x) > 2)
        {
            var amount = Math.Clamp(Math.Abs(destination - x) / Math.Max(1, distance), 0, 1);
            AnimateLiquidScale(scale, ScaleTransform.ScaleXProperty, scale.ScaleX, 1 + .075 * amount, .992, 1);
            AnimateLiquidScale(scale, ScaleTransform.ScaleYProperty, scale.ScaleY, 1 - .065 * amount, 1.014, 1);
        }
        else
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new System.Windows.Media.Animation.DoubleAnimation(scale.ScaleX, 1, duration) { EasingFunction = ease });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new System.Windows.Media.Animation.DoubleAnimation(scale.ScaleY, 1, duration) { EasingFunction = ease });
        }
        if (ModeTabs.Template.FindName("LiquidGlint", ModeTabs) is Border glint)
        {
            var brush = glint.Background as RadialGradientBrush;
            if (brush is null) return;
            if (brush.IsFrozen || glint.ReadLocalValue(Border.BackgroundProperty) != brush)
            {
                brush = brush.CloneCurrentValue();
                glint.Background = brush;
            }
            var start = brush.Center;
            var sweep = new Point(index == 0 ? .17 : .83, .025);
            var pointAnim = new System.Windows.Media.Animation.PointAnimation(start, sweep, duration) { EasingFunction = ease };
            brush.BeginAnimation(RadialGradientBrush.CenterProperty, pointAnim);
            brush.BeginAnimation(RadialGradientBrush.GradientOriginProperty, new System.Windows.Media.Animation.PointAnimation(brush.GradientOrigin, sweep, duration) { EasingFunction = ease });
        }
    }
    private static void AnimateLiquidScale(ScaleTransform scale, DependencyProperty property, double start, double stretch, double rebound, double end)
    {
        var frames = new System.Windows.Media.Animation.DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(330) };
        frames.KeyFrames.Add(new System.Windows.Media.Animation.LinearDoubleKeyFrame(start, System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.Zero)));
        frames.KeyFrames.Add(new System.Windows.Media.Animation.EasingDoubleKeyFrame(stretch, System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(95)), new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }));
        frames.KeyFrames.Add(new System.Windows.Media.Animation.EasingDoubleKeyFrame(rebound, System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(235)), new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut }));
        frames.KeyFrames.Add(new System.Windows.Media.Animation.EasingDoubleKeyFrame(end, System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(330)), new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }));
        scale.BeginAnimation(property, frames);
    }
    private void LiquidEnter(object sender, MouseEventArgs e) => SetLiquidReflection(.85, 150);
    private void LiquidLeave(object sender, MouseEventArgs e) => SetLiquidReflection(.62, 220);
    private void LiquidPress(object sender, MouseButtonEventArgs e) => SetLiquidReflection(1, 85);
    private void LiquidRelease(object sender, MouseButtonEventArgs e) => SetLiquidReflection(.85, 180);
    private void SetLiquidReflection(double opacity, int ms)
    {
        if (ModeTabs?.Template?.FindName("LiquidGlint", ModeTabs) is not Border glint) return;
        glint.BeginAnimation(UIElement.OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(glint.Opacity, opacity, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut } });
    }
    // Template/style Freezables can be shared and frozen by WPF. Never animate them directly.
    private static TranslateTransform MutableTranslation(UIElement element)
    {
        if (element.RenderTransform is TranslateTransform current && !current.IsFrozen && element.ReadLocalValue(UIElement.RenderTransformProperty) == current)
            return current;
        var local = element.RenderTransform is TranslateTransform source
            ? new TranslateTransform(source.X, source.Y) : new TranslateTransform();
        element.RenderTransform = local;
        return local;
    }
    private void DeviceRowEnter(object sender, MouseEventArgs e) => AnimateDeviceRow(sender, 1.5, 160);
    private void DeviceRowLeave(object sender, MouseEventArgs e) => AnimateDeviceRow(sender, 0, 210);
    private static void AnimateDeviceRow(object sender, double target, int ms)
    {
        if (sender is not Border row) return;
        var current = row.Background is SolidColorBrush brush ? brush.Color : Colors.Transparent;
        var local = new SolidColorBrush(current);
        row.Background = local;
        var destination = Color.FromArgb(target > 0 ? (byte)22 : (byte)0, 255, 255, 255);
        local.BeginAnimation(SolidColorBrush.ColorProperty, new System.Windows.Media.Animation.ColorAnimation(current, destination, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut } });
    }
    private void MacClose(object sender, RoutedEventArgs e) => Close();
    private void MacMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    [StructLayout(LayoutKind.Sequential)]
    private struct GlassMargins { public int Left, Right, Top, Bottom; }
    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(nint hwnd, ref GlassMargins margins);


    private async Task RefreshQuietlyAsync()
    {
        // Background refresh must never hold the user-operation gate: a slow remote browse
        // (up to 8 s over Radmin) would otherwise silently drop Accept/Connect clicks.
        // The controller serializes its own state with separate locks.
        if (_closing || _backgroundRefreshing) return;
        _backgroundRefreshing = true;
        try
        {
            await _controller.RefreshAsync();
            if (!_closing) SynchronizeState();
        }
        catch (Exception ex)
        {
            if (!_closing) ReportBackground(ex);
        }
        finally { _backgroundRefreshing = false; }
    }

    private async Task RunOperationAsync(string progress, Func<Task> operation, string completion)
    {
        if (_closing) return;
        if (!await _operationGate.WaitAsync(0))
        {
            // Only another user operation can hold the gate now; queue briefly instead of dropping the click.
            SetActivity("Waiting for the previous operation to finish…", "#B7C6DA");
            if (!await _operationGate.WaitAsync(TimeSpan.FromSeconds(30)) || _closing)
            {
                SetActivity("The previous operation is still running. Try again shortly.", "#D9AA69");
                return;
            }
        }
        try
        {
            _state.IsBusy = true; SetActivity(progress, "#8CBFF8");
            await operation();
            SynchronizeState();
            SetActivity(completion, "#B4C6DC");
        }
        catch (Exception ex) { ReportError(ex); if (!_closing) ShowNotice("Operation could not complete", Explain(ex), false); }
        finally { _state.IsBusy = false; _operationGate.Release(); }
    }

    private void SynchronizeState()
    {
        KeepAwake(_controller.HasActiveSession);
        var vpn = _controller.Vpn;
        _state.VpnLabel = vpn is null ? "Radmin VPN unavailable" : "Radmin VPN connected";
        _state.VpnAddress = vpn?.Address ?? "Open Radmin VPN and join your network";
        _state.VpnIndicator = vpn is null ? "#D9AA69" : "#69BC98";
        var missing = new List<string>();
        if (!_controller.HostInstalled) missing.Add("host");
        if (!_controller.ClientInstalled) missing.Add("receiver");
        _state.DriverLabel = missing.Count == 0 ? $"USB/IP detected · {_toolsLabel}" : $"Setup needed: {string.Join(" + ", missing)}";
        _state.DriverIndicator = missing.Count == 0 ? "#A7B5C6" : "#D9AA69";
        _state.HostingLabel = _controller.IsHosting ? $"Sharing only with {_controller.SharingTarget}" : "Select a receiver, then share a USB device";
        TargetCombo.IsEnabled = true;
        TargetIp.IsEnabled = !_controller.IsHosting;
        ShareSession.Visibility = _controller.IsHosting ? Visibility.Visible : Visibility.Collapsed;
        _state.HostingAction = _controller.IsHosting ? "Stop sharing" : "Start sharing";
        _state.LocalEmptyTitle = _controller.HostInstalled ? "No USB devices detected" : "Install the USB/IP host driver";
        _state.LocalEmptyDetail = _controller.HostInstalled
            ? "Plug in your Android device. Use Refresh if it does not appear."
            : "Select Driver setup to configure signed drivers and protected networking.";

        SyncRows(_state.LocalRows, _controller.LocalDevices.Select(d =>
        {
            var inUse = !string.IsNullOrWhiteSpace(d.ClientAddress);
            var (badge, tone) = !d.IsShared ? ("Private", "idle") : inUse ? ("In use", "good") : ("Waiting", "warn");
            var extra = inUse ? $"Connected to {_controller.SharingTarget ?? "remote receiver"}" : d.IsShared ? "Waiting for the receiver to accept" : "";
            return new DeviceRowData(d.BusId, d.Description, $"Port {d.BusId}  ·  {d.HardwareId}", badge, tone, extra, 0,
                d.IsShared ? "Stop" : "Share", d.IsShared, d.IsShared && !inUse);
        }));

        var devices = _controller.RemoteDevices.ToDictionary(d => d.BusId);
        var connections = _controller.Connections.ToDictionary(c => c.BusId);
        var remoteRows = devices.Keys.Concat(connections.Keys).Distinct().Select(busId =>
        {
            devices.TryGetValue(busId, out var device);
            connections.TryGetValue(busId, out var connection);
            var attached = connection?.State == "Attached";
            var android = attached ? AndroidStatus(device) : null;
            var (badge, tone, busy) = RemoteBadge(connection?.State, android);
            var detail = device is null ? $"Port {busId}  ·  {connection?.Host}" : $"Port {busId}  ·  {device.HardwareId}";
            // Smooth the round-trip time so the number does not jump on every refresh.
            int bars = 0; var extra = new List<string>();
            if (attached && connection?.LatencyMs is long ms)
            {
                var smooth = _latency.TryGetValue(busId, out var prior) ? prior * 0.7 + ms * 0.3 : ms;
                _latency[busId] = smooth;
                bars = smooth < 40 ? 4 : smooth < 90 ? 3 : smooth < 180 ? 2 : 1;
                extra.Add($"{smooth:0} ms");
            }
            else _latency.Remove(busId);
            if (attached) { if (!_attachedSince.ContainsKey(busId)) _attachedSince[busId] = DateTime.Now; extra.Add("connected " + Ago(_attachedSince[busId])); }
            else _attachedSince.Remove(busId);
            if (!string.IsNullOrWhiteSpace(device?.Serial)) extra.Insert(0, "Serial " + device.Serial);
            if (connection is not null && !attached) extra.Add(connection.State);
            return new DeviceRowData(busId, device?.Description ?? connection?.Description ?? "USB device", detail, badge, tone,
                string.Join("  ·  ", extra), bars, connection is not null ? "Disconnect" : "Connect", connection is not null, busy);
        });
        SyncRows(_state.RemoteRows, remoteRows);
        RecordTransitions();
        if (!_state.IsBusy && _controller.Connections.Any(c => c.State != "Attached")) SetActivity("USB not attached · check connection status", "#F5BC72");

        var pending = _controller.IncomingInvitations;
        var newRequest = pending.Any(i => !_state.Invitations.Any(old => old.Nonce == i.Nonce));
        // Keep a card that is being accepted on screen until the operation finishes.
        foreach (var gone in _state.Invitations.Where(v => !v.Accepting && !pending.Any(i => i.Nonce == v.Nonce)).ToArray()) _state.Invitations.Remove(gone);
        foreach (var invite in pending.Where(i => !_state.Invitations.Any(v => v.Nonce == i.Nonce))) _state.Invitations.Add(new InvitationView(invite));
        InviteEmpty.Visibility = _state.Invitations.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (newRequest && (!IsVisible || !IsActive)) NotifyTray("USB request from " + pending[^1].Name, pending[^1].Device + " — open USB Relay to review and accept.");
        if (newRequest && !_controller.IsHosting) { ModeTabs.SelectedIndex = 1; SetActivity("Incoming USB request. Review the sender and accept.", "#9AC8FF"); }
        // Only show peers that have actually responded to live application discovery.
        var peers = vpn is null ? new List<PeerRow>() : _controller.DiscoveredPeers
            .Where(p => p.Address != vpn.Address)
            .Select(p => new PeerRow(p.Name, p.Address, true))
            .OrderBy(p => p.Name).ThenBy(p => p.Address).ToList();
        if (!_state.Peers.SequenceEqual(peers))
        {
            var target = (TargetCombo.SelectedItem as PeerRow)?.Address;
            var host = (PeersCombo.SelectedItem as PeerRow)?.Address;
            _restoringReceiver = true;
            try
            {
                _state.Peers.Clear();
                foreach (var peer in peers) _state.Peers.Add(peer);
                TargetCombo.SelectedItem = _state.Peers.FirstOrDefault(p => p.Address == target);
                PeersCombo.SelectedItem = _state.Peers.FirstOrDefault(p => p.Address == host);
            }
            finally { _restoringReceiver = false; }
            if (ShareHint is not null) ShareHint.Text = TargetCombo.SelectedItem is PeerRow selected ? $"Send to {selected.Name}" : "Select a receiver, then share a device";
        }
    }

    private readonly Dictionary<string, double> _latency = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _attachedSince = new(StringComparer.Ordinal);
    private static string Ago(DateTime since)
    {
        var t = DateTime.Now - since;
        return t.TotalMinutes < 1 ? "just now" : t.TotalHours < 1 ? $"{(int)t.TotalMinutes} min ago" : $"{(int)t.TotalHours} h {t.Minutes} min ago";
    }
    private static (string Badge, string Tone, bool Busy) RemoteBadge(string? state, string? android)
    {
        switch (state)
        {
            case null: return ("Available", "idle", false);
            case "Connecting": return ("Connecting", "info", true);
            case "Waiting for host": return ("Host offline", "warn", true);
            case "Waiting for USB mode": return ("Reconnecting", "warn", true);
            case "Reconnect paused": return ("Paused", "bad", false);
            case "Disconnected": return ("Disconnected", "bad", false);
            case "Attached": break;
            default: return (state, "warn", false);
        }
        if (android is null) return ("Attached", "info", false);
        var a = android.ToLowerInvariant();
        if (a.Contains("restart")) return ("Restart needed", "warn", false);
        if (a.Contains("checking") || a.Contains("driver installed")) return ("Installing driver", "warn", true);
        if (a.Contains("error") || a.Contains("not ready") || a.Contains("no compatible") || a.Contains("failed") || a.Contains("requires") || a.Contains("restart"))
            return ("Driver needed", "warn", false);
        if (a.Contains("fastboot")) return ("Fastboot", "good", false);
        if (a.Contains("adb")) return ("ADB", "good", false);
        if (a.Contains("detected")) return ("Ready", "good", false);
        return ("Attached", "info", false);
    }
    // Update rows in place, keyed by bus ID, so containers, hover state and running animations survive refreshes.
    private static void SyncRows(ObservableCollection<DeviceRow> target, IEnumerable<DeviceRowData> rows)
    {
        var incoming = rows.ToArray();
        foreach (var stale in target.Where(r => !incoming.Any(d => d.BusId == r.BusId)).ToArray()) target.Remove(stale);
        for (var i = 0; i < incoming.Length; i++)
        {
            var existing = target.FirstOrDefault(r => r.BusId == incoming[i].BusId);
            if (existing is null) { existing = new DeviceRow(incoming[i].BusId); target.Insert(i, existing); }
            else if (target.IndexOf(existing) != i) target.Move(target.IndexOf(existing), i);
            existing.Update(incoming[i]);
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync("Refreshing devices…", async () => await _controller.RefreshAsync(), "Devices and connection status refreshed.");

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        var host = HostInput.Text.Trim();
        var code = PairingInput.Password.Trim();
        if (code.StartsWith("UU2|", StringComparison.Ordinal))
        {
            var fields = code.Split('|');
            if (fields.Length != 3) { SetActivity("Invalid connection code. Copy it again from the host.", "#D9AA69"); return; }
            host = fields[1]; code = fields[2];
        }
        if (host.Length == 0 || code.Length == 0)
        {
            SetActivity("Paste a full connection code, or choose a nearby PC with its legacy pairing code.", "#D9AA69");
            PairingInput.Focus();
            return;
        }
        await RunOperationAsync("Authenticating with the sharing PC…", async () => await _controller.BrowseRemoteAsync(host, code), "Remote USB device list updated.");
    }

    private async void RemoteAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DeviceRow row }) return;
        if (row.Active)
            await RunOperationAsync("Detaching remote USB device…", () => _controller.DisconnectAsync(row.BusId), "Disconnect request completed. Check the device status.");
        else
            await RunOperationAsync("Attaching remote USB device…", () => _controller.ConnectAsync(row.BusId), "Attachment request completed. Check connection status and Device Manager.");
    }

    private async void LocalAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DeviceRow row }) return;
        if (row.Active)
            await RunOperationAsync("Revoking USB port sharing…", () => _controller.UnshareDeviceAsync(row.BusId), "Port sharing revoked.");
        else
            await RunOperationAsync("Sharing USB device…", async () =>
            {
                var started = !_controller.IsHosting;
                if (started)
                {
                    var receiver = SelectedTarget();
                    if (!ProtocolValidation.IsRadminAddress(receiver)) throw new IOException("Choose a receiver PC or enter its Radmin IP first.");
                    await _controller.StartSharingAsync(receiver);
                }
                try { await _controller.ShareDeviceAsync(row.BusId); }
                catch { if (started) await _controller.StopSharingAsync(); throw; }
                if (!await _controller.InviteReceiverAsync(row.BusId)) throw new IOException("USB shared, but request could not be sent. Use Resend request or Copy code.");
            }, "USB request sent. Waiting for receiver approval.");
    }

    private async void Hosting_Click(object sender, RoutedEventArgs e)
    {
        if (_controller.IsHosting)
        {
            if (!ShowNotice("Stop sharing?", "All USB devices shared in this session will be disconnected from the receiver.", true)) return;
            await RunOperationAsync("Stopping sharing and closing remote sessions…", () => _controller.StopSharingAsync(), "Sharing stopped. Port authorizations revoked.");
        }
        else
            await RunOperationAsync("Starting secure Radmin VPN listener…", () => _controller.StartSharingAsync(SelectedTarget()), "Sharing listener started. Authorize a USB port to make it available.");
    }

    private string SelectedTarget()
    {
        var manual = TargetIp.Text.Trim();
        if (manual.Length != 0) return manual;
        return (TargetCombo.SelectedItem as PeerRow)?.Address ?? "";
    }

    private async void ResendInvite_Click(object sender, RoutedEventArgs e)
    {
        await RunOperationAsync("Sending USB request...", async () =>
        {
            var devices = _controller.LocalDevices.Where(d => d.IsShared).ToArray();
            if (devices.Length == 0) throw new IOException("Share a USB device first.");
            devices = devices.Where(d => string.IsNullOrWhiteSpace(d.ClientAddress)).ToArray();
            if (devices.Length == 0) throw new IOException("Every shared device is already connected to the receiver.");
            foreach (var device in devices) if (!await _controller.InviteReceiverAsync(device.BusId)) throw new IOException("Request could not be sent. Use manual pairing.");
        }, "USB request sent. Waiting for receiver approval.");
    }
    private void DeclineInvite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: InvitationView view }) { _controller.DismissInvitation(view.Invitation); _state.Invitations.Remove(view); SynchronizeState(); SetActivity("Request declined.", "#A6B0BE"); }
    }
    private async void AcceptInvite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: InvitationView view } || view.Accepting) return;
        view.Accepting = true; view.Step = "Verifying sender…";
        try { await RunOperationAsync("Accepting USB request…", () => _controller.AcceptInvitationAsync(view.Invitation), "USB device connected."); }
        finally { view.Accepting = false; SynchronizeState(); }
    }
    private void CopyCode_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_controller.Vpn is null || !_controller.IsHosting) throw new IOException("Share a USB device first.");
            Clipboard.SetText($"UU2|{_controller.Vpn.Address}|{_controller.PairingCode}");
            SetActivity("Connection code copied. Send it only to an authorized operator.", "#B4C6DC");
        }
        catch (Exception ex) { ReportError(ex); }
    }

    private void Peers_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PeersCombo.SelectedItem is PeerRow peer) HostInput.Text = peer.Address;
    }

    private async void Diagnostics_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync("Running non-destructive USB and Android diagnostics…", async () => AppendLog(await _controller.RunDiagnosticsAsync()), "Diagnostics completed. Review the log for actual results.");

    private async void Setup_Click(object sender, RoutedEventArgs e)
    {
        var rebootRequired = false;
        var completed = false;
        await RunOperationAsync("Installing signed drivers and firewall rules…", async () =>
        {
            var appDirectory = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            var projectDirectory = Path.GetDirectoryName(appDirectory)!;
            var script = Path.Combine(appDirectory, "scripts", "Install-Drivers.ps1");
            var dependencies = Path.Combine(appDirectory, "dependencies");
            if (!File.Exists(script))
            {
                projectDirectory = Path.GetFullPath(Path.Combine(appDirectory, "..", ".."));
                script = Path.Combine(projectDirectory, "scripts", "Install-Drivers.ps1");
                dependencies = Path.Combine(projectDirectory, "dependencies");
            }
            if (!File.Exists(script) || !Directory.Exists(dependencies))
                throw new IOException("Driver setup payload missing. Run the app from the project build/publish folder.");
            var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            var startInfo = new ProcessStartInfo(powershell)
            {
                UseShellExecute = true,
                Verb = new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator) ? "open" : "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -AppDirectory \"{appDirectory}\" -ProjectDirectory \"{projectDirectory}\" -DependencyDirectory \"{dependencies}\""
            };
            Process? process;
            try { process = Process.Start(startInfo); }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            { throw new OperationCanceledException("Windows administrator approval was canceled. Driver setup did not run.", ex); }
            using (process)
            {
                if (process is null) throw new IOException("Windows did not start driver setup.");
                await process.WaitForExitAsync();
                if (process.ExitCode != 0 && process.ExitCode != 3010)
                    throw new IOException($"Driver setup failed (exit {process.ExitCode}). Open the prerequisites log for details.");
                rebootRequired = process.ExitCode == 3010;
            }
            await _controller.RefreshAsync();
            completed = true;
        }, "Signed driver packages and secure firewall rules installed. Engine status refreshed.");
        if (completed && rebootRequired)
        {
            AppendLog("Driver setup requested a Windows restart before USB passthrough can be used.");
            SetActivity("Signed drivers installed. Restart Windows before connecting USB devices.", "#D9AA69");
        }
    }

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try { OpenPath(_controller.LogDirectory); }
        catch (Exception ex) { ReportError(ex); }
    }

    private void CopyLog_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(_state.LogText); SetActivity("Connection log copied.", "#B4C6DC"); }
        catch (Exception ex) { ReportError(ex); }
    }

    private static void OpenPath(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    private void UpdateAcceptSteps(string message)
    {
        var step = message.Contains("Authenticated peer", StringComparison.Ordinal) ? "Attaching USB device…"
            : message.Contains("USB/IP driver confirmed", StringComparison.Ordinal) ? "Connected · preparing driver…"
            : message.Contains("did not attach", StringComparison.Ordinal) ? "Could not attach" : null;
        if (step is null) return;
        foreach (var view in _state.Invitations.Where(v => v.Accepting)) view.Step = step;
    }
    private void OnControllerLog(string message)
    {
        if (_closed || Dispatcher.HasShutdownStarted) return;
        if (Dispatcher.CheckAccess()) { AppendLog(message, alreadyTimestamped: true); UpdateAcceptSteps(message); }
        else _ = Dispatcher.InvokeAsync(() => { if (!_closed) { AppendLog(message, alreadyTimestamped: true); UpdateAcceptSteps(message); } });
    }

    private void AppendLog(string message, bool alreadyTimestamped = false)
    {
        foreach (var line in message.Replace("\r", "").Split('\n'))
        {
            if (line.Length == 0) continue;
            _logLines.Enqueue(alreadyTimestamped ? line : $"{DateTime.Now:HH:mm:ss}  {line}");
        }
        while (_logLines.Count > 300) _logLines.Dequeue();
        _state.LogText = string.Join(Environment.NewLine, _logLines);
    }

    private void LogOutput_TextChanged(object sender, TextChangedEventArgs e) { if (sender is TextBox box) box.ScrollToEnd(); }

    internal bool ShowNotice(string title, string message, bool confirm, string confirmLabel = "Stop sharing")
    {
        if (_closing || !IsLoaded) return false;
        return ThemedNotice.Show(this, title, message, confirm, confirmLabel);
    }
    // A bare cancellation is always one of our own time limits; ".NET: A task was canceled" helps nobody.
    private static string Explain(Exception ex) => ex is OperationCanceledException { InnerException: null }
        ? "The other PC or the USB engine did not answer in time. Check the connection and try again." : ex.Message;
    private void ReportError(Exception ex)
    {
        SetActivity(Explain(ex), "#E7A48C");
        AppendLog($"Error: {Explain(ex)}");
    }
    // The 3-second refresh repeats while a fault lasts: log it once per half minute, not on every tick.
    private void ReportBackground(Exception ex)
    {
        var text = Explain(ex);
        if (!_state.IsBusy) SetActivity(text, "#E7A48C");
        if (text == _lastBackgroundError && DateTime.UtcNow - _lastBackgroundErrorUtc < TimeSpan.FromSeconds(30)) return;
        _lastBackgroundError = text; _lastBackgroundErrorUtc = DateTime.UtcNow;
        AppendLog($"Error: {text}");
    }
    internal void ReportUnexpected(Exception ex)
    {
        _controller.ReportFault("Unexpected error", ex);
        ShowNotice("Unexpected application error", ex.Message, false);
    }
    // An idle PC going to sleep would cut a running flash or file transfer. The display may still turn off.
    private void KeepAwake(bool active)
    {
        if (_keepingAwake == active) return;
        _keepingAwake = active;
        _ = SetThreadExecutionState(active ? 0x80000001u /* CONTINUOUS | SYSTEM_REQUIRED */ : 0x80000000u);
    }
    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    private void SetActivity(string text, string color)
    {
        _state.ActivityStatus = text;
        _state.ActivityIndicator = color;
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_closed) return;
        e.Cancel = true;
        if (_closing) return;
        if (!_exitConfirmed && _controller.HasActiveSession)
        {
            // A dialog cannot be shown while the window is inside its own Closing event.
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (_closing || !ShowNotice("Disconnect and close?", "A USB device is in use. Closing now disconnects it, which can interrupt a file transfer or firmware flash. To keep it running, hide the window to the system tray instead.", true, "Disconnect")) return;
                _exitConfirmed = true;
                Close();
            });
            return;
        }
        _closing = true;
        KeepAwake(false);
        _refreshTimer.Stop();
        _countdownTimer.Stop();
        DisposeRelayExperience();
        SetActivity("Closing USB sessions…", "#B4C6DC");
        // Leave the Closing event first. With nothing to clean up (for example without a VPN) everything below
        // completes synchronously, and WPF rejects Close() inside Closing: the window would stay open forever.
        await Dispatcher.Yield();
        // Do not hang the window forever behind a stuck operation.
        var gated = await _operationGate.WaitAsync(TimeSpan.FromSeconds(15));
        try
        {
            var dispose = _controller.DisposeAsync().AsTask();
            if (await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(45))) != dispose)
                AppendLog("Shutdown: USB session cleanup did not finish in 45 s; closing anyway.");
            else await dispose;
        }
        catch (Exception ex) { AppendLog($"Shutdown: {ex.Message}"); }
        finally
        {
            _controller.LogMessage -= OnControllerLog;
            if (gated) _operationGate.Release();
            _closed = true;
            Close();
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}

internal sealed record PeerRow(string Name, string Address, bool AppReady = false, string Network = "")
{
    public string Availability => AppReady ? "App ready" : "VPN member";
    public string AvailabilityHelp => AppReady ? "Redirector responded to recent discovery. Connection still requires approval." : "Listed in Radmin VPN; live app availability is not confirmed.";
    public string AvailabilityColor => AppReady ? "#75CF9F" : "#A3ADBC";
    public string Label => $"{Name} · {Address} · {Availability}{(string.IsNullOrWhiteSpace(Network) ? "" : " · " + Network)}";
}

internal sealed class DesktopState : INotifyPropertyChanged
{
    private string _vpnLabel = "Checking Radmin VPN…";
    private string _vpnAddress = "";
    private string _vpnIndicator = "#A1ADBC";
    private string _driverLabel = "Checking USB/IP engines…";
    private string _driverIndicator = "#A7B5C6";
    private string _hostingLabel = "Sharing is stopped";
    private string _hostingAction = "Start sharing";
    private string _localEmptyTitle = "Checking local USB devices…";
    private string _localEmptyDetail = "Devices are read directly from the USB/IP host engine.";
    private string _activityStatus = "Starting…";
    private string _activityIndicator = "#A7B5C6";
    private string _logText = "";
    private string _historyText = "";
    public string HistoryText { get => _historyText; set => Set(ref _historyText, value); }
    private bool _autoReconnect = true;
    private bool _isBusy;
    public bool IsBusy { get => _isBusy; set => Set(ref _isBusy, value); }
    public ObservableCollection<InvitationView> Invitations { get; } = new();
    public ObservableCollection<DeviceRow> LocalRows { get; } = new();
    public ObservableCollection<DeviceRow> RemoteRows { get; } = new();
    public ObservableCollection<PeerRow> Peers { get; } = new();
    public string VpnLabel { get => _vpnLabel; set => Set(ref _vpnLabel, value); }
    public string VpnAddress { get => _vpnAddress; set => Set(ref _vpnAddress, value); }
    public string VpnIndicator { get => _vpnIndicator; set => Set(ref _vpnIndicator, value); }
    public string DriverLabel { get => _driverLabel; set => Set(ref _driverLabel, value); }
    public string DriverIndicator { get => _driverIndicator; set => Set(ref _driverIndicator, value); }
    public string HostingLabel { get => _hostingLabel; set => Set(ref _hostingLabel, value); }
    public string HostingAction { get => _hostingAction; set => Set(ref _hostingAction, value); }
    public string LocalEmptyTitle { get => _localEmptyTitle; set => Set(ref _localEmptyTitle, value); }
    public string LocalEmptyDetail { get => _localEmptyDetail; set => Set(ref _localEmptyDetail, value); }
    public string ActivityStatus { get => _activityStatus; set => Set(ref _activityStatus, value); }
    public string ActivityIndicator { get => _activityIndicator; set => Set(ref _activityIndicator, value); }
    public string LogText { get => _logText; set => Set(ref _logText, value); }
    public bool AutoReconnect { get => _autoReconnect; set => Set(ref _autoReconnect, value); }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    }
}

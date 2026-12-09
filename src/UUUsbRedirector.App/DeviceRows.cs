using System.ComponentModel;
using System.Runtime.CompilerServices;
using UUUsbRedirector.Core;

namespace UUUsbRedirector.App;

/// <summary>Immutable snapshot of what one device row should show.</summary>
internal sealed record DeviceRowData(string BusId, string Description, string Detail, string Badge, string Tone,
    string Extra, int SignalBars, string Action, bool Active, bool Busy);

internal abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value; Raise(name); return true;
    }
}

/// <summary>
/// A device row that is updated in place. Rows used to be rebuilt on every refresh, which reset hover
/// state and animations and could swallow a click; now only the changed properties notify.
/// </summary>
internal sealed class DeviceRow : Observable
{
    private string _description = "", _detail = "", _badge = "", _tone = "idle", _extra = "", _action = "";
    private int _signalBars; private bool _active, _busy;
    public DeviceRow(string busId) => BusId = busId;
    public string BusId { get; }
    public string Description { get => _description; private set { if (Set(ref _description, value)) { Raise(nameof(IconGeometry)); Raise(nameof(IconTint)); Raise(nameof(IconSurface)); Raise(nameof(AccessibleAction)); } } }
    public string Detail { get => _detail; private set => Set(ref _detail, value); }
    public string Badge { get => _badge; private set => Set(ref _badge, value); }
    public string Tone { get => _tone; private set { if (Set(ref _tone, value)) { Raise(nameof(BadgeForeground)); Raise(nameof(BadgeBackground)); Raise(nameof(SignalForeground)); } } }
    public string Extra { get => _extra; private set { if (Set(ref _extra, value)) Raise(nameof(HasExtra)); } }
    public int SignalBars { get => _signalBars; private set { if (Set(ref _signalBars, value)) { Raise(nameof(SignalOn)); Raise(nameof(SignalOff)); Raise(nameof(HasSignal)); } } }
    public string Action { get => _action; private set { if (Set(ref _action, value)) Raise(nameof(AccessibleAction)); } }
    public bool Active { get => _active; private set => Set(ref _active, value); }
    public bool Busy { get => _busy; private set => Set(ref _busy, value); }
    public bool HasExtra => Extra.Length > 0;
    public bool HasSignal => SignalBars > 0;
    public string SignalOn => new('\u25AE', Math.Clamp(SignalBars, 0, 4));
    public string SignalOff => new('\u25AE', 4 - Math.Clamp(SignalBars, 0, 4));
    public string BadgeForeground => Tone switch { "good" => "#7BE0B0", "warn" => "#F6C27E", "bad" => "#F49AA3", "info" => "#9CC8FF", _ => "#B4BCC8" };
    public string BadgeBackground => Tone switch { "good" => "#2244C08A", "warn" => "#22F0A848", "bad" => "#22F06A78", "info" => "#224D9CF4", _ => "#14FFFFFF" };
    public string SignalForeground => BadgeForeground;
    public void Update(DeviceRowData d)
    {
        Description = d.Description; Detail = d.Detail; Badge = d.Badge; Tone = d.Tone; Extra = d.Extra;
        SignalBars = d.SignalBars; Action = d.Action; Active = d.Active; Busy = d.Busy;
    }
    private string IconType => Description.ToLowerInvariant() switch
    {
        var d when d.Contains("earpods") || d.Contains("earbud") || d.Contains("airpods") => "earbuds",
        var d when d.Contains("headphone") || d.Contains("headset") || d.Contains("audio") => "audio",
        var d when d.Contains("android") || d.Contains("adb") || d.Contains("fastboot") || d.Contains("bootloader") || d.Contains("phone") => "phone",
        var d when d.Contains("camera") || d.Contains("webcam") => "camera",
        var d when d.Contains("bluetooth") => "bluetooth",
        var d when d.Contains("keyboard") => "keyboard",
        var d when d.Contains("mouse") => "mouse",
        var d when d.Contains("input device") || d.Contains("hid") => "input",
        var d when d.Contains("storage") || d.Contains("disk") || d.Contains("flash drive") => "disk",
        _ => "usb"
    };
    // Original outline icons, sharing a 24 x 24 optical grid and round stroke.
    public string IconGeometry => IconType switch
    {
        "phone" => "M 7,2.5 H 17 Q 19,2.5 19,4.5 V 19.5 Q 19,21.5 17,21.5 H 7 Q 5,21.5 5,19.5 V 4.5 Q 5,2.5 7,2.5 Z M 10,5 H 14 M 10,19 H 14",
        "camera" => "M 4,6.5 H 7.5 L 9,4 H 15 L 16.5,6.5 H 20 Q 22,6.5 22,8.5 V 18 Q 22,20 20,20 H 4 Q 2,20 2,18 V 8.5 Q 2,6.5 4,6.5 Z M 16,13 A 4,4 0 1 1 8,13 A 4,4 0 1 1 16,13 M 18.5,9.5 H 19",
        "bluetooth" => "M 12,2.5 V 21.5 L 18,15.5 L 5.5,6 M 12,2.5 L 18,8.5 L 5.5,18",
        "audio" => "M 3.5,13 V 11 A 8.5,8.5 0 0 1 20.5,11 V 13 M 6,12.5 H 7 Q 8.5,12.5 8.5,14 V 19 Q 8.5,20.5 7,20.5 H 6 Q 3.5,20.5 3.5,18 V 15 Q 3.5,12.5 6,12.5 Z M 18,12.5 H 17 Q 15.5,12.5 15.5,14 V 19 Q 15.5,20.5 17,20.5 H 18 Q 20.5,20.5 20.5,18 V 15 Q 20.5,12.5 18,12.5 Z",
        "earbuds" => "M 7,4 A 4,4 0 0 0 3,8 Q 3,11.5 6.5,12 V 19 Q 6.5,20.5 8,20.5 Q 9.5,20.5 9.5,19 V 9.5 Q 11,8 10.5,6 Q 10,4 7,4 Z M 17,4 A 4,4 0 0 1 21,8 Q 21,11.5 17.5,12 V 19 Q 17.5,20.5 16,20.5 Q 14.5,20.5 14.5,19 V 9.5 Q 13,8 13.5,6 Q 14,4 17,4 Z",
        "keyboard" => "M 4,5 H 20 Q 22,5 22,7 V 17 Q 22,19 20,19 H 4 Q 2,19 2,17 V 7 Q 2,5 4,5 Z M 5.5,9 H 6 M 9,9 H 9.5 M 12.5,9 H 13 M 16,9 H 16.5 M 5.5,12 H 6 M 9,12 H 9.5 M 12.5,12 H 13 M 16,12 H 16.5 M 7,15.5 H 17",
        "mouse" => "M 12,2.5 Q 19,2.5 19,10 V 14.5 Q 19,21.5 12,21.5 Q 5,21.5 5,14.5 V 10 Q 5,2.5 12,2.5 Z M 12,3 V 9",
        "input" => "M 4,5 H 20 Q 22,5 22,7 V 17 Q 22,19 20,19 H 4 Q 2,19 2,17 V 7 Q 2,5 4,5 Z M 7,9 V 15 M 4.5,12 H 9.5 M 15,10 H 15.5 M 18,14 H 18.5",
        "disk" => "M 5,3 H 19 Q 21,3 21,5 V 19 Q 21,21 19,21 H 5 Q 3,21 3,19 V 5 Q 3,3 5,3 Z M 3,15 H 21 M 7,18 H 7.5 M 11,18 H 17",
        _ => "M 12,21 V 3 M 9,6 L 12,3 L 15,6 M 12,15 L 6,11 V 8 M 12,17 L 18,13 V 10 M 4.5,5 H 7.5 V 8 H 4.5 Z M 18,7 A 1.5,1.5 0 1 0 18,10 A 1.5,1.5 0 1 0 18,7"
    };
    public string IconTint => IconType switch { "camera" => "#C8C3F5", "audio" or "earbuds" => "#BBDCCB", "input" or "keyboard" or "mouse" => "#D6DCE6", "phone" => "#AFD9B7", _ => "#A8CBFA" };
    public string IconSurface => IconType switch { "camera" => "#217B67C3", "audio" or "earbuds" => "#2167A28D", "input" or "keyboard" or "mouse" => "#19FFFFFF", "phone" => "#2161AA69", _ => "#214E8FEA" };
    public string AccessibleAction => $"{Action}: {Description}, port {BusId}";
}

/// <summary>Incoming request card with a live expiry countdown and accept progress.</summary>
internal sealed class InvitationView : Observable
{
    private double _remaining = 1; private string _remainingText = ""; private bool _accepting; private string _step = "";
    public InvitationView(UsbInvitation invitation) { Invitation = invitation; Tick(); }
    public UsbInvitation Invitation { get; }
    public string Nonce => Invitation.Nonce;
    public string Device => Invitation.Device;
    public string Name => Invitation.Name;
    public string Host => Invitation.Host;
    public double Remaining { get => _remaining; private set { if (Set(ref _remaining, value)) Raise(nameof(Expiring)); } }
    public bool Expiring => Remaining < 0.25;
    public string RemainingText { get => _remainingText; private set => Set(ref _remainingText, value); }
    public bool Accepting { get => _accepting; set => Set(ref _accepting, value); }
    public string Step { get => _step; set => Set(ref _step, value); }
    public void Tick()
    {
        var left = Invitation.ExpiresUtc - DateTime.UtcNow;
        if (left < TimeSpan.Zero) left = TimeSpan.Zero;
        Remaining = Math.Clamp(left.TotalSeconds / 120.0 /* Discovery.InvitationTtlSeconds */, 0, 1);
        RemainingText = $"Expires in {(int)left.TotalMinutes}:{left.Seconds:00}";
    }
}

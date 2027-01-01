using System.Collections.Concurrent;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;

namespace UUUsbRedirector.Core;

public sealed class ApplicationController : IAsyncDisposable
{
    private readonly X509Certificate2 _certificate;
    private string _secret;
    private readonly ConcurrentDictionary<string, UsbInvitation> _outgoingInvites = new();
    public IReadOnlyList<UsbInvitation> IncomingInvitations => _discovery?.Invitations ?? [];
    public void DismissInvitation(UsbInvitation invitation) => _discovery?.Dismiss(invitation);
    private bool ClaimInvitation(string nonce, string? busId)
    {
        if (!_outgoingInvites.TryGetValue(nonce, out var invite) || invite.ExpiresUtc <= DateTime.UtcNow || invite.BusId != busId || !_shares.ContainsKey(invite.BusId)) return false;
        return _outgoingInvites.TryRemove(nonce, out _);
    }
    public async Task<bool> InviteReceiverAsync(string busId)
    {
        if (_discovery is null || Vpn is null || SharingTarget is null || !_shares.ContainsKey(busId)) return false;
        var device = LocalDevices.FirstOrDefault(d => d.BusId == busId);
        if (device is null) return false;
        foreach (var item in _outgoingInvites) if (item.Value.BusId == busId || item.Value.ExpiresUtc <= DateTime.UtcNow) _outgoingInvites.TryRemove(item.Key, out _);
        var name = new string(device.Description.Where(c => !char.IsControl(c)).Take(120).ToArray());
        if (string.IsNullOrWhiteSpace(name)) name = "USB device";
        var invite = new UsbInvitation(Vpn.Address, Environment.MachineName, busId, name, Convert.ToHexString(SHA256.HashData(_certificate.RawData)), Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), DateTime.UtcNow.AddMinutes(2));
        _outgoingInvites[invite.Nonce] = invite;
        try { await _discovery.SendInvitationAsync(SharingTarget, invite); Log($"Invitation sent to {SharingTarget} for port {busId}; delivery unconfirmed."); return true; }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or ObjectDisposedException or OperationCanceledException) { _outgoingInvites.TryRemove(invite.Nonce, out _); Log("Invitation delivery failed: " + ex.Message); return false; }
    }
    public async Task AcceptInvitationAsync(UsbInvitation invitation)
    {
        if (!IncomingInvitations.Any(i => i == invitation)) throw new IOException("Invitation is no longer available.");
        var vpn = _findVpn() ?? throw new IOException("Connect Radmin VPN first.");
        if (!ClientInstalled) throw new IOException("Install the USB/IP receiver driver first.");
        if (_received.Count > 0 && _remoteHost != invitation.Host) throw new IOException("Disconnect the current host before accepting another host.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string code;
        try { code = await SecureProtocol.ClaimInvitationAsync(invitation, vpn.Address, timeout.Token); }
        catch (Exception ex) when (ex is OperationCanceledException or System.Net.Sockets.SocketException) { throw Unreachable(invitation.Host, ex); }
        // The nonce is now consumed on the host. Keep the issued session code so a failed
        // browse/attach can be retried with Connect instead of asking the host to resend.
        DismissInvitation(invitation);
        if (_received.IsEmpty) { SetRemote(invitation.Host, code); Vpn = vpn; _nextRemoteBrowse = DateTime.UtcNow; }
        try
        {
            await BrowseRemoteAsync(invitation.Host, code);
            await ConnectAsync(invitation.BusId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log($"Invitation from {invitation.Host} accepted, but USB port {invitation.BusId} did not attach: {ex.Message}");
            throw new IOException($"Request accepted, but the USB port did not attach yet: {ex.Message} Use Connect to retry.", ex);
        }
    }
    public string? SharingTarget { get; private set; }
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _refresh = new(1);
    private readonly SemaphoreSlim _actions = new(1);
    private readonly ConcurrentDictionary<string, ShareAuthorization> _shares = new();
    private readonly ConcurrentDictionary<string, byte> _ownedBindings = new();
    private readonly ConcurrentDictionary<string, ReceivedDevice> _received = new();
    private readonly object _logLock = new();
    private string LogFile => Path.Combine(Storage.Logs, $"uu-usb-{DateTime.Now:yyyy-MM-dd}.log");
    private SecureHost? _host;
    private Discovery? _discovery;
    private readonly Func<VpnInfo?> _findVpn;
    private readonly Action _verifyFirewall;
    private string? _remoteHost, _remoteCode, _discoveryAddress, _hostAddress;
    private int _remoteGeneration;
    private DateTime _nextDiscoveryAttempt, _remoteFailingSince;
    private bool _bindingsRecovered;
    private DateTime _lastRemoteError;
    private DateTime _nextRemoteBrowse;
    private bool _disposed;
    public event Action<string>? LogMessage;
    public VpnInfo? Vpn { get; private set; }
    /// <summary>Set once in the application project file, shown everywhere.</summary>
    public static string Version { get; } = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "0.0.0";
    public bool HostInstalled => Engine.FindHost() is not null;
    public bool ClientInstalled => Engine.FindClient() is not null;
    public bool IsHosting => _host is not null;
    public string PairingCode => $"UU1.{Convert.ToHexString(SHA256.HashData(_certificate.RawData))}.{_secret}";
    public bool AutoReconnect { get; set; } = true;
    public string LogDirectory => Storage.Logs;
    public IReadOnlyList<LocalUsbDevice> LocalDevices { get; private set; } = [];
    public IReadOnlyList<RemoteUsbDevice> RemoteDevices { get; private set; } = [];
    public IReadOnlyList<PeerInfo> DiscoveredPeers => _discovery?.Peers ?? [];
    public IReadOnlyList<ConnectionInfo> Connections => _received.Values.Select(r => new ConnectionInfo(r.BusId, r.Description, r.State, r.Host, r.LatencyMs)).ToArray();

    /// <summary>True while a USB device is in use through this PC in either direction.</summary>
    public bool HasActiveSession => _received.Values.Any(r => r.State == "Attached")
        || LocalDevices.Any(d => d.IsShared && !string.IsNullOrEmpty(d.ClientAddress));

    public ApplicationController() : this(Storage.LoadIdentity(), Discovery.FindVpn, FirewallSafety.Verify)
    {
        if (FirewallSafety.AppRuleMismatch(Environment.ProcessPath) is { } firewallWarning) Log(firewallWarning);
    }
    internal ApplicationController((X509Certificate2 Certificate, string Token) identity, Func<VpnInfo?> findVpn, Action verifyFirewall)
    {
        (_certificate, _secret) = identity; _findVpn = findVpn; _verifyFirewall = verifyFirewall;
        Log($"UU USB Redirector {Version} started (wire v{RadminWireStream.WireVersion}, window {RadminWireStream.SendWindow}). Hardware qualification is pending.");
    }
    public void ReportFault(string source, Exception ex) => Log($"{source}: {ex.GetType().Name}: {ex.Message} {ex.StackTrace}");
    private void SetRemote(string? host, string? code)
    {
        // Results of a browse that started before this change belong to the previous peer or session.
        Interlocked.Increment(ref _remoteGeneration);
        _remoteHost = host; _remoteCode = code; _remoteFailingSince = default;
    }
    private static IOException Unreachable(string host, Exception ex) => new(
        $"{host} did not respond. Check that USB Relay is open and sharing with this PC there, and that both PCs are online in Radmin VPN.", ex);
    private void Log(string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss}  {message.Replace('\r', ' ').Replace('\n', ' ')}";
        lock (_logLock)
        {
            try
            {
                var logFile = LogFile;
                if (File.Exists(logFile) && new FileInfo(logFile).Length > 5 * 1024 * 1024)
                    File.Move(logFile, logFile + ".previous", true);
                File.AppendAllText(logFile, line + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        LogMessage?.Invoke(line);
    }
    public async Task RefreshAsync()
    {
        if (_disposed || !await _refresh.WaitAsync(0)) return;
        try
        {
            if (!_bindingsRecovered && HostInstalled) { _bindingsRecovered = true; await RecoverBindingsAsync(); }
            var vpn = _findVpn();
            // Compared with the address actually in use: Vpn is also set by user operations.
            if (IsHosting && vpn?.Address != _hostAddress)
            {
                Log("The Radmin VPN address used for sharing is gone. USB sharing has stopped.");
                await StopSharingAsync();
            }
            if (vpn?.Address != Vpn?.Address)
                Log(vpn is null ? "Radmin VPN is unavailable." : $"Radmin VPN detected: {vpn.Name} · {vpn.Address}.");
            Vpn = vpn;
            await EnsureDiscoveryAsync(vpn);
            // A failing host engine must not stop a receive-only PC from maintaining its connections.
            Exception? localFailure = null;
            try
            {
                var local = await RefreshLocalAsync();
                if (IsHosting)
                {
                    try
                    {
                        await Task.Run(_verifyFirewall);
                        if (_host is { IsAlive: false }) throw new IOException("The secure listener stopped unexpectedly.");
                    }
                    catch (Exception ex) { Log("Sharing stopped: " + ex.Message); await StopSharingAsync(); }
                    if (IsHosting) await FollowSharedPortsAsync(local);
                }
            }
            catch (Exception ex) when (!_stop.IsCancellationRequested) { localFailure = ex; }
            if (_received.Count > 0) await RefreshReceivedAsync();
            if (_remoteHost is not null && _remoteCode is not null && Vpn is not null && DateTime.UtcNow >= _nextRemoteBrowse)
            {
                var generation = Volatile.Read(ref _remoteGeneration);
                try
                {
                    _nextRemoteBrowse = DateTime.UtcNow.AddSeconds(_received.IsEmpty || _received.Values.Any(r => r.State != "Attached") ? 3 : 20);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token); timeout.CancelAfter(TimeSpan.FromSeconds(8));
                    var devices = await SecureProtocol.BrowseAsync(_remoteHost, _remoteCode, Vpn.Address, timeout.Token);
                    // Skipped when the user accepted, paired or disconnected meanwhile: this list is out of date.
                    if (generation == Volatile.Read(ref _remoteGeneration))
                    {
                        _remoteFailingSince = default;
                        await ApplyRemoteListAsync(devices);
                    }
                }
                catch (Exception ex) when (ex is not ObjectDisposedException)
                {
                    if (generation == Volatile.Read(ref _remoteGeneration)) RemoteBrowseFailed(ex);
                }
            }
            if (localFailure is not null) throw new IOException("Local USB devices could not be read: " + localFailure.Message, localFailure);
        }
        finally { _refresh.Release(); }
    }
    private async Task EnsureDiscoveryAsync(VpnInfo? vpn)
    {
        if (_discovery is not null && (_discoveryAddress != vpn?.Address || !_discovery.IsAlive))
        {
            var old = _discovery; _discovery = null; _nextDiscoveryAttempt = default;
            await old.DisposeAsync();
        }
        if (_discovery is null && vpn is not null && DateTime.UtcNow >= _nextDiscoveryAttempt)
        {
            // Keep retrying: the adapter may still be starting, or another program may hold the port briefly.
            _nextDiscoveryAttempt = DateTime.UtcNow.AddSeconds(30);
            try { _discovery = new Discovery(vpn.Address, () => IsHosting); _discoveryAddress = vpn.Address; }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or IOException or NetworkInformationException)
            { Log("Discovery unavailable; retrying in 30 s. A peer IP can be entered manually. " + ex.Message); }
        }
        if (_discovery is not null)
        { try { await _discovery.ProbeAsync(); } catch (System.Net.Sockets.SocketException) { } }
    }
    private void RemoteBrowseFailed(Exception ex)
    {
        RemoteDevices = RemoteDevices.Select(d => d with { IsConnected = _received.TryGetValue(d.BusId, out var r) && r.State == "Attached" }).ToArray();
        var now = DateTime.UtcNow;
        if (now - _lastRemoteError > TimeSpan.FromSeconds(30))
        { _lastRemoteError = now; Log("Remote device refresh: " + ex.Message); }
        if (_remoteFailingSince == default) _remoteFailingSince = now;
        // Nothing is connected and the host is gone: do not keep offering devices that cannot be reached.
        else if (_received.IsEmpty && now - _remoteFailingSince > TimeSpan.FromSeconds(45))
        {
            Log($"Host {_remoteHost} is no longer sharing; its device list was cleared.");
            SetRemote(null, null); RemoteDevices = [];
        }
    }
    private void NoteMissing(ReceivedDevice received, DateTime now)
    {
        if (received.MissingSince != default) return;
        received.MissingSince = now;
        Log($"The device on USB port {received.BusId} left the host PC (restart, mode change or unplugged). Waiting up to {RevokeGrace.TotalMinutes:F0} minutes for it to return.");
    }
    private async Task ApplyRemoteListAsync(RemoteUsbDevice[] devices)
    {
        foreach (var present in _received.Values.Where(r => devices.Any(d => d.BusId == r.BusId)))
            present.MissingSince = default;
        foreach (var missing in _received.Values.Where(r => !devices.Any(d => d.BusId == r.BusId)).ToArray())
        {
            // A reboot or ADB/fastboot mode switch briefly removes the port from the host list.
            // Only treat it as revoked once it stays missing longer than the host keeps the share.
            if (missing.MissingSince == default) { NoteMissing(missing, DateTime.UtcNow); continue; }
            if (DateTime.UtcNow - missing.MissingSince < RevokeGrace) continue;
            if (!await _actions.WaitAsync(0)) continue;
            try
            {
                if (_received.TryGetValue(missing.BusId, out var active))
                {
                    await ReleaseAsync(active);
                    _received.TryRemove(missing.BusId, out _);
                    Log($"Host no longer offers USB port {missing.BusId} after {RevokeGrace.TotalSeconds:F0} s; receiver detached.");
                }
            }
            finally { _actions.Release(); }
        }
        RemoteDevices = devices.Select(d => d with { IsConnected = _received.TryGetValue(d.BusId, out var r) && r.State == "Attached" }).ToArray();
        if (_received.IsEmpty && devices.Length == 0) SetRemote(null, null);
    }
    private async Task<IReadOnlyList<LocalUsbDevice>> RefreshLocalAsync()
    {
        var devices = await Engine.GetLocalDevicesAsync(_stop.Token);
        LocalDevices = devices.Select(d => d with { IsShared = _shares.ContainsKey(d.BusId) }).ToArray();
        return devices;
    }
    private void RememberBinding(string guid) { _ownedBindings[guid] = 0; Storage.SaveBindings(_ownedBindings.Keys); }
    private async Task RemoveBindingAsync(string guid)
    {
        await Engine.MutateHostAsync("unbind", "--guid", guid);
        _ownedBindings.TryRemove(guid, out _); Storage.SaveBindings(_ownedBindings.Keys);
    }
    private async Task RecoverBindingsAsync()
    {
        var left = Storage.LoadBindings(); if (left.Length == 0) return;
        foreach (var guid in left)
        {
            try { await Engine.MutateHostAsync("unbind", "--guid", guid); Log("Removed a USB driver binding left by an interrupted session."); }
            catch (Exception ex) { Log("A binding from an interrupted session could not be removed: " + ex.Message); }
        }
        Storage.SaveBindings(_ownedBindings.Keys);
    }
    /// <summary>Waits until the USB/IP engine reports the ports free, so unbinding cannot hit a device in use.</summary>
    private static async Task WaitForReleaseAsync(string[] busIds)
    {
        for (var i = 0; i < 24 && busIds.Length != 0; i++)
        {
            if (!(await Engine.GetLocalDevicesAsync()).Any(d => busIds.Contains(d.BusId) && !string.IsNullOrEmpty(d.ClientAddress))) return;
            await Task.Delay(250);
        }
    }
    public async Task StartSharingAsync(string receiver)
    {
        await _actions.WaitAsync();
        try
        {
            if (IsHosting)
            {
                if (SharingTarget != receiver) throw new IOException("Stop the current sharing session before changing receiver.");
                return;
            }
            Vpn = _findVpn() ?? throw new IOException("Connect Radmin VPN before starting sharing.");
            if (!ProtocolValidation.IsRadminAddress(receiver) || receiver == Vpn.Address) throw new IOException("Select another PC on Radmin VPN first.");
            if (!HostInstalled) throw new IOException("Install the bundled signed USB/IP host driver first.");
            await Task.Run(_verifyFirewall);
            // A listening backend is required. This does not bind or authorize a USB device.
            using var backend = new System.Net.Sockets.TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await backend.ConnectAsync(System.Net.IPAddress.Loopback, 3240, timeout.Token); }
            catch (Exception ex) when (ex is OperationCanceledException or System.Net.Sockets.SocketException)
            { throw new IOException("The USB/IP host service is not running. Restart the 'usbipd' Windows service or run Driver setup, then try again.", ex); }
            _secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            try { _host = new SecureHost(Vpn.Address, _certificate, _secret, ListAuthorizedAsync, AuthorizeAsync, Log, receiver, ClaimInvitation, ReturnToHostAsync); }
            catch (System.Net.Sockets.SocketException ex)
            { throw new IOException($"Sharing could not listen on {Vpn.Address}:{SecureProtocol.ServicePort}. Another program may be using this port. {ex.Message}", ex); }
            _hostAddress = Vpn.Address;
            SharingTarget = receiver;
            Log($"Secure sharing started for receiver {receiver}. No USB ports are authorized yet.");
        }
        finally { _actions.Release(); }
    }
    public async Task StopSharingAsync()
    {
        await _actions.WaitAsync();
        try { await StopSharingCoreAsync(); }
        finally { _actions.Release(); }
    }
    private async Task StopSharingCoreAsync()
    {
        var host = _host; _host = null;
        SharingTarget = null;
        _outgoingInvites.Clear();
        var returning = _shares.Keys.ToArray();
        _shares.Clear();
        if (host is not null)
        {
            // Close the network sessions first: an engine failure below must never leave them running.
            await host.DisposeAsync();
            try { await WaitForReleaseAsync(returning); }
            catch (Exception ex) { Log("Could not confirm that the USB devices were released: " + ex.Message); }
        }
        foreach (var guid in _ownedBindings.Keys.ToArray())
        {
            try { await RemoveBindingAsync(guid); }
            catch (Exception ex) { Log($"Could not remove a session driver binding: {ex.Message}. The raw USB/IP firewall block remains active."); }
        }
        if (host is not null) Log("Sharing stopped. All session authorizations were revoked.");
    }
    public async Task ShareDeviceAsync(string busId)
    {
        if (!ProtocolValidation.IsBusId(busId)) throw new ArgumentException("Invalid USB port.");
        await _actions.WaitAsync();
        try
        {
            if (!IsHosting) throw new IOException("Start secure sharing before authorizing a USB port.");
            var devices = await Engine.GetLocalDevicesAsync(_stop.Token);
            var device = devices.SingleOrDefault(d => d.BusId == busId) ?? throw new IOException("This USB device is no longer present.");
            if (_shares.ContainsKey(busId)) return;
            var authorization = new ShareAuthorization(device.InstanceId, IsAndroid(device), DateTime.UtcNow);
            if (!device.IsShared)
            {
                try { await Engine.MutateHostAsync("bind", "--busid", busId); }
                catch (Exception ex) { Log($"Could not authorize USB port {busId}: {ex.Message}"); throw; }
                try { await RecordBindingAsync(busId, authorization); }
                catch
                {
                    try { await Engine.MutateHostAsync("unbind", "--busid", busId); } catch (Exception ex) { Log($"Could not undo the binding of {busId}: {ex.Message}"); }
                    throw;
                }
            }
            // Bound earlier in this session (for example after a two-minute unplug): still ours to remove.
            else if (Guid.TryParse(device.PersistedGuid, out var known) && _ownedBindings.ContainsKey(known.ToString()))
                authorization.OwnedGuids[known.ToString()] = 0;
            _shares[busId] = authorization;
            Log($"Authorized USB port {busId}: {device.Description}. Android mode changes on this physical port may reconnect for this session.");
            await RefreshLocalAsync();
        }
        finally { _actions.Release(); }
    }
    public async Task UnshareDeviceAsync(string busId)
    {
        await _actions.WaitAsync();
        try
        {
            if (_shares.TryRemove(busId, out var share))
            {
                foreach (var item in _outgoingInvites) if (item.Value.BusId == busId) _outgoingInvites.TryRemove(item.Key, out _);
                // End only this port's sessions. Another device may be in the middle of a flash.
                if (_host is not null) await _host.RevokeAsync(busId);
                try { await WaitForReleaseAsync([busId]); }
                catch (Exception ex) { Log($"Could not confirm that USB port {busId} was released: {ex.Message}"); }
                foreach (var guid in share.OwnedGuids.Keys)
                {
                    try { await RemoveBindingAsync(guid); }
                    catch (Exception ex) { Log($"Could not remove the session driver binding for {busId}: {ex.Message}"); }
                }
                Log($"Revoked sharing authorization for USB port {busId}.");
            }
            await RefreshLocalAsync();
        }
        finally { _actions.Release(); }
    }
    private async Task FollowSharedPortsAsync(IReadOnlyList<LocalUsbDevice> snapshot)
    {
        var changed = false;
        foreach (var pair in _shares)
            if (snapshot.Any(d => d.BusId == pair.Key && d.InstanceId == pair.Value.InstanceId)) pair.Value.LastSeen = DateTime.UtcNow;
            else changed = true;
        // Rebinding must not race a revoke: it could bind a port the user just took back.
        if (!changed || !await _actions.WaitAsync(0)) return;
        try { await FollowChangedPortsAsync(); }
        finally { _actions.Release(); }
    }
    private async Task FollowChangedPortsAsync()
    {
        var devices = await Engine.GetLocalDevicesAsync(_stop.Token);
        foreach (var pair in _shares.ToArray())
        {
            var current = devices.FirstOrDefault(d => d.BusId == pair.Key);
            if (current?.InstanceId == pair.Value.InstanceId)
            { pair.Value.LastSeen = DateTime.UtcNow; pair.Value.AwayLogged = false; continue; }
            var absent = DateTime.UtcNow - pair.Value.LastSeen;
            var limit = ShareLimit(AutoReconnect && pair.Value.Android, DeviceSerial(pair.Value.InstanceId));
            if (!pair.Value.AwayLogged)
            {
                pair.Value.AwayLogged = true;
                Log($"The device on USB port {pair.Key} left USB (restart, mode change or unplugged). Its authorization waits up to {limit.TotalMinutes:F0} minutes.");
            }
            // Unplugged, or replaced by a device this authorization does not cover.
            if (current is null || !AutoReconnect || !pair.Value.Android || !IsAndroid(current) || !MayReturn(absent, pair.Value.InstanceId, current.InstanceId))
            {
                if (absent > limit)
                { _shares.TryRemove(pair.Key, out _); Log($"USB port {pair.Key} authorization expired: the shared device has been absent for {limit.TotalMinutes:F0} minutes."); }
                continue;
            }
            if (!current.IsShared)
            {
                try { await Engine.MutateHostAsync("bind", "--busid", pair.Key); await RecordBindingAsync(pair.Key, pair.Value); }
                catch (Exception ex) { Log($"Android mode rebind on {pair.Key} requires attention: {ex.Message}"); continue; }
            }
            pair.Value.InstanceId = current.InstanceId; pair.Value.LastSeen = DateTime.UtcNow; pair.Value.AwayLogged = false;
            Log($"USB port {pair.Key} changed Android mode; sharing continued with {current.HardwareId}.");
        }
    }
    // After an unlock or factory reset a phone erases its data and needs several minutes to start again.
    // Only a phone with the same serial number may use the longer time: another one must be shared by the user.
    private static readonly TimeSpan UnpluggedLimit = TimeSpan.FromMinutes(2), RestartLimit = TimeSpan.FromMinutes(10);
    internal static TimeSpan ShareLimit(bool followsAndroid, string? serial) => followsAndroid && serial is not null ? RestartLimit : UnpluggedLimit;
    internal static bool MayReturn(TimeSpan absent, string before, string now) => absent <= UnpluggedLimit
        || absent <= RestartLimit && DeviceSerial(before) is { } serial && string.Equals(serial, DeviceSerial(now), StringComparison.OrdinalIgnoreCase);
    private async Task RecordBindingAsync(string busId, ShareAuthorization authorization)
    {
        var bound = (await Engine.GetLocalDevicesAsync(_stop.Token)).FirstOrDefault(d => d.BusId == busId);
        if (bound is not null && Guid.TryParse(bound.PersistedGuid, out var guid))
        { var key = guid.ToString(); RememberBinding(key); authorization.OwnedGuids[key] = 0; }
    }
    private static bool IsAndroid(LocalUsbDevice device) => Regex.IsMatch(device.HardwareId,
        // Google, Samsung, Xiaomi, Oppo/Realme, OnePlus, HTC, LG, Huawei, Vivo, Meizu, Sony, Qualcomm, ZTE, Unisoc, MediaTek,
        // Motorola, Nokia/HMD, Amazon, Fairphone, Honor, TCL.
        @"^(18d1|04e8|2717|22d9|2a70|0bb4|1004|12d1|2d95|2a45|0fce|05c6|19d2|1782|0e8d|22b8|2e04|1949|2ae5|339b|1bbb):", RegexOptions.IgnoreCase)
        || Regex.IsMatch(device.Description, "Android|ADB Interface|Bootloader|Fastboot", RegexOptions.IgnoreCase);
    private async Task<bool> AuthorizeAsync(string busId)
    {
        if (!_shares.TryGetValue(busId, out var allowed)) return false;
        var current = (await Engine.GetLocalDevicesAsync(_stop.Token)).FirstOrDefault(d => d.BusId == busId);
        return current is not null && current.IsShared && current.InstanceId == allowed.InstanceId;
    }
    private async Task<RemoteUsbDevice[]> ListAuthorizedAsync()
    {
        var devices = await Engine.GetLocalDevicesAsync(_stop.Token);
        return devices.Where(d => d.IsShared && _shares.TryGetValue(d.BusId, out var allowed) && allowed.InstanceId == d.InstanceId)
            .Take(128).Select(d => new RemoteUsbDevice(d.BusId, d.Description, d.HardwareId, !string.IsNullOrEmpty(d.ClientAddress)) { Serial = DeviceSerial(d.InstanceId) }).ToArray();
    }
    internal static string? DeviceSerial(string instanceId)
    {
        var tail = instanceId.Split('\\').LastOrDefault();
        return string.IsNullOrWhiteSpace(tail) || tail.Contains('&') || tail.Length > 128 ? null : tail;
    }
    public async Task BrowseRemoteAsync(string host, string pairingCode)
    {
        if (_received.Count > 0 && !string.Equals(host, _remoteHost, StringComparison.Ordinal))
            throw new IOException("Disconnect the current peer's devices before changing peers.");
        var vpn = _findVpn() ?? throw new IOException("Connect Radmin VPN before browsing devices.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        RemoteUsbDevice[] devices;
        try { devices = await SecureProtocol.BrowseAsync(host.Trim(), pairingCode.Trim(), vpn.Address, timeout.Token); }
        catch (Exception ex) when (ex is OperationCanceledException or System.Net.Sockets.SocketException) { throw Unreachable(host.Trim(), ex); }
        SetRemote(host.Trim(), pairingCode.Trim()); Vpn = vpn;
        RemoteDevices = devices.Select(d => d with { IsConnected = _received.TryGetValue(d.BusId, out var r) && r.State == "Attached" }).ToArray();
        Log($"Authenticated peer {_remoteHost}; {devices.Length} authorized USB port(s) available.");
    }
    public async Task ConnectAsync(string busId)
    {
        await _actions.WaitAsync();
        try
        {
            if (_remoteHost is null || _remoteCode is null || Vpn is null) throw new IOException("Browse an authenticated peer first.");
            if (!ClientInstalled) throw new IOException("Install the bundled signed receiver driver first, then restart Windows if requested.");
            // An accepted invitation must not succeed on a stale or paused import.
            if (_received.TryGetValue(busId, out var existing))
            {
                var client = Engine.FindClient() ?? throw new IOException("The USB/IP receiver is missing.");
                if (existing.State == "Attached" && existing.Host == _remoteHost && existing.Code == _remoteCode
                    && existing.DriverPort is int port && existing.Tunnel is not null)
                {
                    var status = await Engine.RunAsync(client, ["port", port.ToString()], cancellationToken: _stop.Token);
                    if (status.ExitCode == 0 && HasImport(status.Output, port, existing.Tunnel.Port, busId))
                        return;
                    if (status.ExitCode != 0) throw new IOException("Unable to verify the existing USB import. " + status.Output);
                }
                Log($"Replacing stale USB session for {busId}: {existing.State}.");
                await ReleaseAsync(existing, true);
                _received.TryRemove(busId, out _);
            }
            var device = RemoteDevices.SingleOrDefault(d => d.BusId == busId) ?? throw new IOException("The remote USB port is not available.");
            var received = new ReceivedDevice(busId, device.Description, _remoteHost, _remoteCode);
            _received[busId] = received;
            try { await AttachAsync(received); }
            catch (Exception ex) { Log($"Initial USB import failed for {busId}: {ex.Message}"); await ReleaseAsync(received); _received.TryRemove(busId, out _); throw; }
        }
        finally { _actions.Release(); }
    }
    private async Task AttachAsync(ReceivedDevice received)
    {
        var client = Engine.FindClient() ?? throw new IOException("The USB/IP receiver is missing.");
        var vpn = _findVpn() ?? throw new IOException("Radmin VPN is unavailable.");
        received.State = "Connecting"; received.LastAttempt = DateTime.UtcNow;
        received.Tunnel = new DeviceTunnel(received.Host, received.Code, vpn.Address, received.BusId, Log);
        var bridge = received.Tunnel;
        var result = await Engine.RunAsync(client, ["--tcp-port", bridge.Port.ToString(), "attach", "-r", "127.0.0.1", "-b", received.BusId, "--once", "--terse", "--receive-mode=low-latency"], 20, _stop.Token);
        if (result.ExitCode != 0) throw new IOException(result.Output);
        var match = Regex.Match(result.Output, @"(?m)^\s*(\d{1,3})\s*$");
        if (!match.Success) throw new IOException("The USB/IP driver did not return an attachment port. " + result.Output);
        received.DriverPort = int.Parse(match.Groups[1].Value);
        var status = await Engine.RunAsync(client, ["port", received.DriverPort.Value.ToString()], cancellationToken: _stop.Token);
        if (status.ExitCode != 0 || !HasImport(status.Output, received.DriverPort.Value, received.Tunnel!.Port, received.BusId))
            throw new IOException("The receiver driver did not confirm the requested USB import. " + status.Output);
        received.State = "Attached";
        received.StableSince = DateTime.UtcNow;
        Log($"USB/IP driver confirmed {received.Host}/{received.BusId} on virtual port {received.DriverPort}. Check Device Manager and Android tools for device readiness.");
    }
    public static bool HasImport(string output, int driverPort, int bridgePort, string busId)
    {
        foreach (Match section in Regex.Matches(output, @"(?ms)^\s*Port\s+(\d+):[^\r\n]*(.*?)(?=^\s*Port\s+\d+:|\z)"))
            if (int.Parse(section.Groups[1].Value) == driverPort && Regex.IsMatch(section.Groups[2].Value,
                @"(?m)^\s*->\s*usbip://127\.0\.0\.1:" + bridgePort + "/" + Regex.Escape(busId) + @"\s*$")) return true;
        return false;
    }
    internal static TimeSpan RetryDelay(int attempts) => TimeSpan.FromSeconds(Math.Min(30, 5 * (1 << Math.Clamp(attempts, 0, 3))));
    // A restarting phone can appear and disappear several times before it stays.
    private const int MaxRetries = 6;
    internal static bool RetryAllowed(int attempts) => attempts < MaxRetries;
    private async Task RefreshReceivedAsync()
    {
        var client = Engine.FindClient(); if (client is null) return;
        // Do not reconcile a stale snapshot during attach or detach.
        if (!await _actions.WaitAsync(0)) return;
        try
        {
            var ports = await Engine.RunAsync(client, ["port"], cancellationToken: _stop.Token);
            if (ports.ExitCode != 0)
            {
                Log("Receiver port query failed; existing session retained: " + ports.Output);
                return;
            }
            foreach (var received in _received.Values.ToArray())
            {
                var now = DateTime.UtcNow;
                if (received.DriverPort is not null && received.Tunnel is not null
                    && received.Tunnel.IsRelayActive && HasImport(ports.Output, received.DriverPort.Value, received.Tunnel.Port, received.BusId))
                {
                    if (received.State != "Attached") received.StableSince = now;
                    received.State = "Attached"; received.UnreachableSince = default;
                    if (received.StableSince != default && now - received.StableSince >= TimeSpan.FromSeconds(30))
                        received.RetryAttempts = 0;
                    try
                    {
                        using var ping = new Ping(); var reply = await ping.SendPingAsync(received.Host, 1000);
                        received.LatencyMs = reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
                    }
                    catch (PingException) { received.LatencyMs = null; }
                    continue;
                }
                if (received.State == "Attached")
                {
                    Log($"USB import lost for {received.BusId}; driver port {received.DriverPort}, bridge {received.Tunnel?.Port}.");
                    received.StableSince = default;
                }
                received.LatencyMs = null;
                if (!AutoReconnect)
                {
                    received.State = "Disconnected";
                    continue;
                }
                if (!RetryAllowed(received.RetryAttempts))
                {
                    if (received.State != "Reconnect paused")
                    {
                        await ReleaseAsync(received);
                        Log($"Reconnect paused for {received.BusId} after repeated failures. Disconnect, check the device/driver and connect again.");
                    }
                    received.State = "Reconnect paused";
                    continue;
                }
                if (received.State is not ("Waiting for device" or "Waiting for host")) received.State = "Waiting for USB mode";
                if (now - received.LastAttempt < RetryDelay(received.RetryAttempts)) continue;
                // During reboot/mode switch the host temporarily stops offering the port.
                // Attaching then always fails, so wait without consuming a retry attempt.
                var offer = await HostOffersAsync(received);
                if (offer is null)
                {
                    // The host PC cannot be reached at all. An attach would fail too, so wait instead of using up the retries.
                    if (received.UnreachableSince == default)
                    { received.UnreachableSince = now; Log($"Host {received.Host} is unreachable; waiting for it to return for {received.BusId}."); }
                    received.State = "Waiting for host";
                    received.LastAttempt = now.AddSeconds(-RetryDelay(received.RetryAttempts).TotalSeconds + 3);
                    if (now - received.UnreachableSince < HostGrace) continue;
                    received.UnreachableSince = default; received.RetryAttempts = MaxRetries; // Paused on the next pass.
                    continue;
                }
                received.UnreachableSince = default;
                if (offer == false)
                {
                    NoteMissing(received, now);
                    received.State = "Waiting for device";
                    received.LastAttempt = now.AddSeconds(-RetryDelay(received.RetryAttempts).TotalSeconds + 3);
                    if (now - received.MissingSince < RevokeGrace) continue;
                    await ReleaseAsync(received);
                    _received.TryRemove(received.BusId, out _);
                    Log($"Host did not offer USB port {received.BusId} again within {RevokeGrace.TotalSeconds:F0} s; receiver detached.");
                    continue;
                }
                received.MissingSince = default; received.State = "Waiting for USB mode";
                received.RetryAttempts++;
                Log($"Reconnection attempt {received.RetryAttempts}/{MaxRetries} for {received.BusId}.");
                await ReleaseAsync(received);
                try { await AttachAsync(received); }
                catch (Exception ex)
                {
                    await ReleaseAsync(received); received.State = "Waiting for USB mode";
                    received.LastAttempt = DateTime.UtcNow;
                    Log($"Reconnection for {received.BusId}: {ex.Message}");
                }
            }
        }
        finally { _actions.Release(); }
    }
    // Longer than the host keeps a restarting phone authorized.
    internal static readonly TimeSpan RevokeGrace = TimeSpan.FromMinutes(11);
    private static readonly TimeSpan HostGrace = TimeSpan.FromSeconds(150);
    /// <summary>True: offered. False: the host answered without this port. Null: the host cannot be reached.</summary>
    private async Task<bool?> HostOffersAsync(ReceivedDevice received)
    {
        try
        {
            var vpn = Vpn ?? throw new IOException("Radmin VPN unavailable.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token); timeout.CancelAfter(TimeSpan.FromSeconds(6));
            var devices = await SecureProtocol.BrowseAsync(received.Host, received.Code, vpn.Address, timeout.Token);
            return devices.Any(d => d.BusId == received.BusId);
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or OperationCanceledException) { return null; }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            // It answered but refused (for example a new sharing session): the bounded attach attempts decide.
            return true;
        }
    }
    public async Task DisconnectAsync(string busId)
    {
        await _actions.WaitAsync();
        try
        {
            if (_received.TryGetValue(busId, out var received))
            {
                await ReleaseAsync(received, true);
                _received.TryRemove(busId, out _);
                Log($"Disconnected USB port {busId}.");
                try
                {
                    var vpn = _findVpn() ?? throw new IOException("Radmin VPN unavailable.");
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    await using var reply = await SecureProtocol.OpenAsync(received.Host, received.Code, vpn.Address, new WireRequest("return", "", busId), timeout.Token);
                    Log($"Host confirmed return of USB port {busId}.");
                }
                catch (Exception ex) { Log($"Host return not confirmed for {busId}: {ex.Message}"); }
            }
            RemoteDevices = RemoteDevices.Where(d => d.BusId != busId).ToArray();
            if (_received.IsEmpty) { SetRemote(null, null); RemoteDevices = []; }
            else Interlocked.Increment(ref _remoteGeneration);
        }
        finally { _actions.Release(); }
    }
    private async Task<bool> ReturnToHostAsync(string busId)
    {
        // Never wait indefinitely: a host disposal holds this lock while it waits for this very request.
        if (!await _actions.WaitAsync(TimeSpan.FromSeconds(2))) return false;
        try
        {
            if (!_shares.TryGetValue(busId, out var share)) return true;
            var current = (await Engine.GetLocalDevicesAsync()).FirstOrDefault(d => d.BusId == busId && d.InstanceId == share.InstanceId);
            for (var i = 0; current is not null && !string.IsNullOrEmpty(current.ClientAddress) && i < 12; i++)
            {
                await Task.Delay(250);
                current = (await Engine.GetLocalDevicesAsync()).FirstOrDefault(d => d.BusId == busId && d.InstanceId == share.InstanceId);
            }
            if (current is not null && !string.IsNullOrEmpty(current.ClientAddress)) return false;
            _shares.TryRemove(busId, out _);
            foreach (var item in _outgoingInvites) if (item.Value.BusId == busId) _outgoingInvites.TryRemove(item.Key, out _);
            foreach (var guid in share.OwnedGuids.Keys)
                await RemoveBindingAsync(guid);
            await RefreshLocalAsync();
            Log($"USB port {busId} returned to the physical host; owned bindings removed.");
            return true;
        }
        finally { _actions.Release(); }
    }
    private async Task ReleaseAsync(ReceivedDevice received, bool explicitDisconnect = false)
    {
        var client = Engine.FindClient();
        var bridgePort = received.Tunnel?.Port;
        // Detach while the USB transport is still alive. Closing TLS first is surprise removal.
        if (received.DriverPort is not null && client is not null && bridgePort is not null)
        {
            try
            {
                var status = await Engine.RunAsync(client, ["port", received.DriverPort.Value.ToString()], cancellationToken: _stop.Token);
                if (status.ExitCode == 0 && HasImport(status.Output, received.DriverPort.Value, bridgePort.Value, received.BusId))
                {
                    var result = await Engine.RunAsync(client, ["detach", "-p", received.DriverPort.Value.ToString()], cancellationToken: _stop.Token);
                    if (result.ExitCode != 0) throw new IOException(result.Output);
                    Log($"Receiver driver detached virtual port {received.DriverPort} before tunnel shutdown.");
                }
            }
            catch (Exception ex)
            {
                // Never leave the session stuck: continue and close the tunnel (surprise removal).
                Log((explicitDisconnect ? "Driver detach failed; forcing tunnel shutdown: " : "Driver detach: ") + ex.Message);
            }
        }
        if (received.Tunnel is not null)
        {
            if (client is not null)
            {
                try { await Engine.RunAsync(client, ["--tcp-port", received.Tunnel.Port.ToString(), "attach", "-r", "127.0.0.1", "-b", received.BusId, "--stop"], cancellationToken: _stop.Token); }
                catch (Exception ex) { Log("Stopping driver retries: " + ex.Message); }
            }
            try { await received.Tunnel.DisposeAsync(); }
            catch (Exception ex) { Log($"USB tunnel shutdown for {received.BusId}: {ex.Message}"); }
            received.Tunnel = null;
        }
        received.DriverPort = null;
    }
    public async Task<string> RunDiagnosticsAsync()
    {
        var report = new StringBuilder();
        report.AppendLine($"UU USB Redirector {Version} · {DateTimeOffset.Now:O}");
        report.AppendLine("Release status: hardware validation pending. No flashing/unlocking commands are run.");
        report.AppendLine($"Windows: {Environment.OSVersion}; 64-bit: {Environment.Is64BitOperatingSystem}");
        report.AppendLine($"Radmin: {_findVpn()?.Address ?? "unavailable"}");
        report.AppendLine($"Host engine: {Engine.FindHost() ?? "not installed"}");
        report.AppendLine($"Receiver engine: {Engine.FindClient() ?? "not installed"}");
        try { _verifyFirewall(); report.AppendLine("Raw USB/IP firewall protection: verified"); }
        catch (Exception ex) { report.AppendLine("Raw USB/IP firewall protection: " + ex.Message); }
        // Full paths only: this process is elevated and must not run whatever PATH happens to contain.
        foreach (var item in new[] { (Engine.FindAndroidTool("adb"), "adb", new[] { "devices", "-l" }), (Engine.FindAndroidTool("fastboot"), "fastboot", new[] { "devices" }),
            (Path.Combine(Environment.SystemDirectory, "pnputil.exe"), "pnputil", new[] { "/enum-devices", "/connected", "/class", "AndroidUsbDeviceClass" }) })
        {
            report.AppendLine($"\n> {item.Item2} {string.Join(' ', item.Item3)}");
            if (item.Item1 is null) { report.AppendLine("Not installed with USB Relay (optional on a sharing PC)."); continue; }
            try { var result = await Engine.RunAsync(item.Item1, item.Item3, 10); report.AppendLine($"Exit {result.ExitCode}\n{result.Output}"); }
            catch (Exception ex) { report.AppendLine(ex.Message); }
        }
        var path = Path.Combine(Storage.Logs, $"diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
        await File.WriteAllTextAsync(path, report.ToString()); Log("Non-destructive diagnostics saved: " + path);
        return report.ToString();
    }
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return; _disposed = true;
        await _refresh.WaitAsync();
        try
        {
            foreach (var key in _received.Keys.ToArray())
            {
                try { await DisconnectAsync(key); }
                catch (Exception ex) { Log($"Shutdown disconnect for {key}: {ex.Message}"); }
            }
            try { await StopSharingAsync(); }
            catch (Exception ex) { Log("Shutdown sharing cleanup: " + ex.Message); }
            if (_discovery is not null) await _discovery.DisposeAsync();
            _stop.Cancel(); _certificate.Dispose(); _stop.Dispose();
        }
        finally { _refresh.Release(); }
        Log("Application stopped.");
    }
    private sealed class ShareAuthorization(string instanceId, bool android, DateTime seen)
    {
        public string InstanceId = instanceId;
        public bool Android = android;
        public DateTime LastSeen = seen;
        public bool AwayLogged;
        public ConcurrentDictionary<string, byte> OwnedGuids { get; } = new();
    }
    private sealed class ReceivedDevice(string busId, string description, string host, string code)
    {
        public readonly string BusId = busId, Description = description, Host = host, Code = code;
        public string State = "Connecting";
        public DeviceTunnel? Tunnel;
        public int? DriverPort;
        public long? LatencyMs;
        public DateTime LastAttempt, StableSince, MissingSince, UnreachableSince;
        public int RetryAttempts;
    }
}

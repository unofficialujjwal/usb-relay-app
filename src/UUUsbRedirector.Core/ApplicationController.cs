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
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or ObjectDisposedException) { _outgoingInvites.TryRemove(invite.Nonce, out _); Log("Invitation delivery failed: " + ex.Message); return false; }
    }
    public async Task AcceptInvitationAsync(UsbInvitation invitation)
    {
        if (!IncomingInvitations.Any(i => i == invitation)) throw new IOException("Invitation is no longer available.");
        var vpn = Discovery.FindVpn() ?? throw new IOException("Connect Radmin VPN first.");
        if (!ClientInstalled) throw new IOException("Install the USB/IP receiver driver first.");
        if (_received.Count > 0 && _remoteHost != invitation.Host) throw new IOException("Disconnect the current host before accepting another host.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var code = await SecureProtocol.ClaimInvitationAsync(invitation, vpn.Address, timeout.Token);
        // The nonce is now consumed on the host. Keep the issued session code so a failed
        // browse/attach can be retried with Connect instead of asking the host to resend.
        DismissInvitation(invitation);
        if (_received.IsEmpty) { _remoteHost = invitation.Host; _remoteCode = code; Vpn = vpn; _nextRemoteBrowse = DateTime.UtcNow; }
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
    private string? _remoteHost, _remoteCode;
    private DateTime _lastRemoteError;
    private DateTime _nextRemoteBrowse;
    private bool _disposed;
    public event Action<string>? LogMessage;
    public VpnInfo? Vpn { get; private set; }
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

    public ApplicationController()
    {
        (_certificate, _secret) = Storage.LoadIdentity();
        Log($"UU USB Redirector 0.1.0 started (wire v{RadminWireStream.WireVersion}, window {RadminWireStream.SendWindow}). Hardware qualification is pending.");
        if (FirewallSafety.AppRuleMismatch(Environment.ProcessPath) is { } firewallWarning) Log(firewallWarning);
    }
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
            catch (IOException) { }
        }
        LogMessage?.Invoke(line);
    }
    public async Task RefreshAsync()
    {
        if (_disposed || !await _refresh.WaitAsync(0)) return;
        try
        {
            var vpn = Discovery.FindVpn();
            if (vpn?.Address != Vpn?.Address)
            {
                if (IsHosting) await StopSharingAsync();
                if (_discovery is not null) { await _discovery.DisposeAsync(); _discovery = null; }
                Vpn = vpn;
                if (vpn is not null)
                {
                    try { _discovery = new Discovery(vpn.Address, () => IsHosting); }
                    catch (System.Net.Sockets.SocketException ex) { Log("Discovery unavailable; enter a peer IP manually. " + ex.Message); }
                    Log($"Radmin VPN detected: {vpn.Name} · {vpn.Address}.");
                }
                else Log("Radmin VPN is unavailable. USB sharing has stopped.");
            }
            if (_discovery is { IsAlive: false } && Vpn is not null)
            {
                await _discovery.DisposeAsync(); _discovery = null;
                try { _discovery = new Discovery(Vpn.Address, () => IsHosting); Log("Discovery listener restarted after an unexpected stop."); }
                catch (System.Net.Sockets.SocketException ex) { Log("Discovery restart failed; enter a peer IP manually. " + ex.Message); }
            }
            if (_discovery is not null)
            { try { await _discovery.ProbeAsync(); } catch (System.Net.Sockets.SocketException) { } }
            await RefreshLocalAsync();
            if (IsHosting)
            {
                try
                {
                    FirewallSafety.Verify();
                    if (_host is { IsAlive: false }) throw new IOException("The secure listener stopped unexpectedly.");
                }
                catch (Exception ex) { Log("Sharing stopped: " + ex.Message); await StopSharingAsync(); }
                if (IsHosting) await FollowSharedPortsAsync();
            }
            if (_received.Count > 0) await RefreshReceivedAsync();
            if (_remoteHost is not null && _remoteCode is not null && Vpn is not null && DateTime.UtcNow >= _nextRemoteBrowse)
            {
                try
                {
                    _nextRemoteBrowse = DateTime.UtcNow.AddSeconds(_received.IsEmpty || _received.Values.Any(r => r.State != "Attached") ? 3 : 20);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token); timeout.CancelAfter(TimeSpan.FromSeconds(8));
                    var devices = await SecureProtocol.BrowseAsync(_remoteHost, _remoteCode, Vpn.Address, timeout.Token);
                    foreach (var present in _received.Values.Where(r => devices.Any(d => d.BusId == r.BusId)))
                        present.MissingSince = default;
                    foreach (var missing in _received.Values.Where(r => !devices.Any(d => d.BusId == r.BusId)).ToArray())
                    {
                        // A reboot or ADB/fastboot mode switch briefly removes the port from the host list.
                        // Only treat it as revoked once it stays missing longer than the host keeps the share.
                        if (missing.MissingSince == default) { missing.MissingSince = DateTime.UtcNow; continue; }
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
                    if (_received.IsEmpty && devices.Length == 0) { _remoteHost = null; _remoteCode = null; }
                }
                catch (Exception ex) when (ex is not ObjectDisposedException)
                {
                    RemoteDevices = RemoteDevices.Select(d => d with { IsConnected = _received.TryGetValue(d.BusId, out var r) && r.State == "Attached" }).ToArray();
                    if (DateTime.UtcNow - _lastRemoteError > TimeSpan.FromSeconds(30))
                    { _lastRemoteError = DateTime.UtcNow; Log("Remote device refresh: " + ex.Message); }
                }
            }
        }
        finally { _refresh.Release(); }
    }
    private async Task RefreshLocalAsync()
    {
        var devices = await Engine.GetLocalDevicesAsync(_stop.Token);
        LocalDevices = devices.Select(d => d with { IsShared = _shares.ContainsKey(d.BusId) }).ToArray();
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
            Vpn = Discovery.FindVpn() ?? throw new IOException("Connect Radmin VPN before starting sharing.");
            if (!ProtocolValidation.IsRadminAddress(receiver) || receiver == Vpn.Address) throw new IOException("Select another PC on Radmin VPN first.");
            if (!HostInstalled) throw new IOException("Install the bundled signed USB/IP host driver first.");
            FirewallSafety.Verify();
            // A listening backend is required. This does not bind or authorize a USB device.
            using var backend = new System.Net.Sockets.TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await backend.ConnectAsync(System.Net.IPAddress.Loopback, 3240, timeout.Token);
            _secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            _host = new SecureHost(Vpn.Address, _certificate, _secret, ListAuthorizedAsync, AuthorizeAsync, Log, receiver, ClaimInvitation, ReturnToHostAsync);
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
            for (var i = 0; i < 24; i++)
            {
                var devices = await Engine.GetLocalDevicesAsync();
                if (!devices.Any(d => returning.Contains(d.BusId) && !string.IsNullOrEmpty(d.ClientAddress))) break;
                await Task.Delay(250);
            }
            await host.DisposeAsync();
        }
        foreach (var guid in _ownedBindings.Keys.ToArray())
        {
            try { await Engine.MutateHostAsync("unbind", "--guid", guid); _ownedBindings.TryRemove(guid, out _); }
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
                await RecordBindingAsync(busId, authorization);
            }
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
                // Close all active tunnels before changing a driver's binding; clients may reconnect explicitly to remaining shares.
                var host = _host; _host = null; if (host is not null) await host.DisposeAsync();
                foreach (var guid in share.OwnedGuids.Keys)
                {
                    try { await Engine.MutateHostAsync("unbind", "--guid", guid); _ownedBindings.TryRemove(guid, out _); }
                    catch (Exception ex) { Log($"Could not remove the session driver binding for {busId}: {ex.Message}"); }
                }
                if (host is not null)
                {
                    try
                    {
                        if (Vpn is null || SharingTarget is null) throw new IOException("Radmin VPN or receiver is no longer available.");
                        _host = new SecureHost(Vpn.Address, _certificate, _secret, ListAuthorizedAsync, AuthorizeAsync, Log, SharingTarget, ClaimInvitation, ReturnToHostAsync);
                    }
                    catch (Exception ex)
                    {
                        Log($"Sharing listener could not restart after revoking {busId}: {ex.Message}. Sharing stopped.");
                        await StopSharingCoreAsync();
                    }
                }
                Log($"Revoked sharing authorization for USB port {busId}.");
            }
            await RefreshLocalAsync();
        }
        finally { _actions.Release(); }
    }
    private async Task FollowSharedPortsAsync()
    {
        var devices = await Engine.GetLocalDevicesAsync(_stop.Token);
        foreach (var pair in _shares.ToArray())
        {
            var current = devices.FirstOrDefault(d => d.BusId == pair.Key);
            if (current is null)
            {
                if (DateTime.UtcNow - pair.Value.LastSeen > TimeSpan.FromMinutes(2))
                { _shares.TryRemove(pair.Key, out var ignored); Log($"USB port {pair.Key} authorization expired after two minutes unplugged."); }
                continue;
            }
            if (current.InstanceId == pair.Value.InstanceId)
            { pair.Value.LastSeen = DateTime.UtcNow; continue; }
            if (!AutoReconnect || !pair.Value.Android || !IsAndroid(current)) continue;
            if (!current.IsShared)
            {
                try { await Engine.MutateHostAsync("bind", "--busid", pair.Key); await RecordBindingAsync(pair.Key, pair.Value); }
                catch (Exception ex) { Log($"Android mode rebind on {pair.Key} requires attention: {ex.Message}"); continue; }
            }
            pair.Value.InstanceId = current.InstanceId; pair.Value.LastSeen = DateTime.UtcNow;
            Log($"USB port {pair.Key} changed Android mode; sharing continued with {current.HardwareId}.");
        }
    }
    private async Task RecordBindingAsync(string busId, ShareAuthorization authorization)
    {
        var bound = (await Engine.GetLocalDevicesAsync(_stop.Token)).FirstOrDefault(d => d.BusId == busId);
        if (bound is not null && Guid.TryParse(bound.PersistedGuid, out var guid))
        { var key = guid.ToString(); _ownedBindings[key] = 0; authorization.OwnedGuids[key] = 0; }
    }
    private static bool IsAndroid(LocalUsbDevice device) => Regex.IsMatch(device.HardwareId,
        @"^(18d1|04e8|2717|22d9|2a70|0bb4|1004|12d1|2d95|2a45|0fce|05c6|19d2|1782|0e8d):", RegexOptions.IgnoreCase)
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
        var vpn = Discovery.FindVpn() ?? throw new IOException("Connect Radmin VPN before browsing devices.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var devices = await SecureProtocol.BrowseAsync(host.Trim(), pairingCode.Trim(), vpn.Address, timeout.Token);
        _remoteHost = host.Trim(); _remoteCode = pairingCode.Trim(); Vpn = vpn;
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
        var vpn = Discovery.FindVpn() ?? throw new IOException("Radmin VPN is unavailable.");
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
    internal static bool RetryAllowed(int attempts) => attempts < 3;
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
                    received.State = "Attached";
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
                        Log($"Reconnect paused for {received.BusId} after three consecutive unstable imports. Disconnect, check the device/driver and connect again.");
                    }
                    received.State = "Reconnect paused";
                    continue;
                }
                received.State = "Waiting for USB mode";
                if (now - received.LastAttempt < RetryDelay(received.RetryAttempts)) continue;
                // During reboot/mode switch the host temporarily stops offering the port.
                // Attaching then always fails, so wait without consuming a retry attempt.
                if (!await HostOffersAsync(received))
                {
                    if (received.MissingSince == default) received.MissingSince = now;
                    received.LastAttempt = now.AddSeconds(-RetryDelay(received.RetryAttempts).TotalSeconds + 3);
                    if (now - received.MissingSince < RevokeGrace) continue;
                    await ReleaseAsync(received);
                    _received.TryRemove(received.BusId, out _);
                    Log($"Host did not offer USB port {received.BusId} again within {RevokeGrace.TotalSeconds:F0} s; receiver detached.");
                    continue;
                }
                received.MissingSince = default;
                received.RetryAttempts++;
                Log($"Reconnection attempt {received.RetryAttempts}/3 for {received.BusId}.");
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
    internal static readonly TimeSpan RevokeGrace = TimeSpan.FromSeconds(150);
    private async Task<bool> HostOffersAsync(ReceivedDevice received)
    {
        try
        {
            var vpn = Vpn ?? throw new IOException("Radmin VPN unavailable.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token); timeout.CancelAfter(TimeSpan.FromSeconds(6));
            var devices = await SecureProtocol.BrowseAsync(received.Host, received.Code, vpn.Address, timeout.Token);
            return devices.Any(d => d.BusId == received.BusId);
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            // Unknown (network hiccup): let the normal bounded attach attempt decide.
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
                    var vpn = Discovery.FindVpn() ?? throw new IOException("Radmin VPN unavailable.");
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    await using var reply = await SecureProtocol.OpenAsync(received.Host, received.Code, vpn.Address, new WireRequest("return", "", busId), timeout.Token);
                    Log($"Host confirmed return of USB port {busId}.");
                }
                catch (Exception ex) { Log($"Host return not confirmed for {busId}: {ex.Message}"); }
            }
            RemoteDevices = RemoteDevices.Where(d => d.BusId != busId).ToArray();
            if (_received.IsEmpty) { _remoteHost = null; _remoteCode = null; RemoteDevices = []; }
        }
        finally { _actions.Release(); }
    }
    private async Task<bool> ReturnToHostAsync(string busId)
    {
        // Do not await a host disposal from its own TLS request.
        if (!await _actions.WaitAsync(0)) return false;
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
            {
                await Engine.MutateHostAsync("unbind", "--guid", guid);
                _ownedBindings.TryRemove(guid, out _);
            }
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
        report.AppendLine($"UU USB Redirector 0.1.0 · {DateTimeOffset.Now:O}");
        report.AppendLine("Release status: hardware validation pending. No flashing/unlocking commands are run.");
        report.AppendLine($"Windows: {Environment.OSVersion}; 64-bit: {Environment.Is64BitOperatingSystem}");
        report.AppendLine($"Radmin: {Discovery.FindVpn()?.Address ?? "unavailable"}");
        report.AppendLine($"Host engine: {Engine.FindHost() ?? "not installed"}");
        report.AppendLine($"Receiver engine: {Engine.FindClient() ?? "not installed"}");
        try { FirewallSafety.Verify(); report.AppendLine("Raw USB/IP firewall protection: verified"); }
        catch (Exception ex) { report.AppendLine("Raw USB/IP firewall protection: " + ex.Message); }
        foreach (var item in new[] { ("adb.exe", new[] { "devices", "-l" }), ("fastboot.exe", new[] { "devices" }),
            ("pnputil.exe", new[] { "/enum-devices", "/connected", "/class", "AndroidUsbDeviceClass" }) })
        {
            report.AppendLine($"\n> {item.Item1} {string.Join(' ', item.Item2)}");
            try { var result = await Engine.RunAsync(item.Item1, item.Item2, 10); report.AppendLine($"Exit {result.ExitCode}\n{result.Output}"); }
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
        public ConcurrentDictionary<string, byte> OwnedGuids { get; } = new();
    }
    private sealed class ReceivedDevice(string busId, string description, string host, string code)
    {
        public readonly string BusId = busId, Description = description, Host = host, Code = code;
        public string State = "Connecting";
        public DeviceTunnel? Tunnel;
        public int? DriverPort;
        public long? LatencyMs;
        public DateTime LastAttempt, StableSince, MissingSince;
        public int RetryAttempts;
    }
}

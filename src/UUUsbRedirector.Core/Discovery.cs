using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace UUUsbRedirector.Core;

internal sealed class Discovery : IAsyncDisposable
{
    private readonly UdpClient _udp;
    private readonly string _localIp;
    private readonly Func<bool> _isHosting;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string, (PeerInfo Peer, DateTime Seen)> _peers = new();
    private readonly Task _receive;
    public bool IsAlive => !_receive.IsCompleted;
    internal const int InvitationTtlSeconds = 120;
    private DateTime _lastProbe;
    private readonly ConcurrentDictionary<string, UsbInvitation> _invitations = new();
    private readonly ConcurrentDictionary<string, DateTime> _dismissed = new();
    public IReadOnlyList<UsbInvitation> Invitations
    {
        get { PruneInvitations(); return _invitations.Values.OrderBy(i => i.ExpiresUtc).ToArray(); }
    }
    private void PruneInvitations()
    {
        var now = DateTime.UtcNow;
        foreach (var p in _invitations) if (p.Value.ExpiresUtc <= now) _invitations.TryRemove(p.Key, out _);
        foreach (var p in _dismissed) if (p.Value <= now) _dismissed.TryRemove(p.Key, out _);
    }
    public void Dismiss(UsbInvitation invitation)
    {
        _dismissed[invitation.Nonce] = invitation.ExpiresUtc;
        _invitations.TryRemove(invitation.Nonce, out _);
    }
    internal static UsbInvitation? ParseInvitation(string text, string address)
    {
        if (text.Length > 1024 || !ProtocolValidation.IsRadminAddress(address)) return null;
        try
        {
            var v = JsonSerializer.Deserialize<InviteBeacon>(text);
            var now = DateTime.UtcNow;
            if (v is not { Protocol: "UU-INVITE/1", Name.Length: > 0 and <= 80, Device.Length: > 0 and <= 160, BusId: not null, Pin.Length: 64, Nonce.Length: 64 }
                || v.Host != address || !ProtocolValidation.IsBusId(v.BusId) || !v.Pin.All(Uri.IsHexDigit) || !v.Nonce.All(Uri.IsHexDigit)
                || v.Name.Any(char.IsControl) || v.Device.Any(char.IsControl)) return null;
            DateTime expires;
            if (v.TtlSeconds is > 0 and <= 180)
                // Relative lifetime: independent of clock differences between the two PCs.
                // The host still enforces its own expiry when the invitation is claimed.
                expires = now.AddSeconds(v.TtlSeconds);
            else if (v.TtlSeconds == 0 && v.ExpiresUtc > now && v.ExpiresUtc <= now.AddMinutes(3))
                expires = v.ExpiresUtc; // Older sender without a relative lifetime.
            else return null;
            return new(address, v.Name, v.BusId, v.Device, v.Pin.ToUpperInvariant(), v.Nonce.ToUpperInvariant(), expires);
        }
        catch (JsonException) { return null; }
    }
    public async Task SendInvitationAsync(string receiver, UsbInvitation invitation)
    {
        if (!ProtocolValidation.IsRadminAddress(receiver) || invitation.Host != _localIp) throw new ArgumentException("Invalid invitation endpoint.");
        var ttl = (int)Math.Clamp((invitation.ExpiresUtc - DateTime.UtcNow).TotalSeconds, 1, 180);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new InviteBeacon("UU-INVITE/1", invitation.Host, invitation.Name, invitation.BusId, invitation.Device, invitation.Pin, invitation.Nonce, invitation.ExpiresUtc, ttl));
        if (bytes.Length > 1024) throw new IOException("Invitation too large.");
        await _udp.SendAsync(bytes, new IPEndPoint(IPAddress.Parse(receiver), SecureProtocol.DiscoveryPort), _stop.Token);
    }
    private sealed record InviteBeacon(string Protocol, string Host, string Name, string BusId, string Device, string Pin, string Nonce, DateTime ExpiresUtc, int TtlSeconds = 0);
    public IReadOnlyList<PeerInfo> Peers
    {
        get { PrunePeers(); return _peers.Values.Select(p => p.Peer).ToArray(); }
    }
    public static VpnInfo? FindVpn() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && (n.Description.Contains("Radmin", StringComparison.OrdinalIgnoreCase)
            || n.Name.Contains("Radmin", StringComparison.OrdinalIgnoreCase)))
        .SelectMany(n => n.GetIPProperties().UnicastAddresses.Select(a => new { n.Name, a.Address }))
        .Where(a => ProtocolValidation.IsRadminAddress(a.Address.ToString()))
        .Select(a => new VpnInfo(a.Name, a.Address.ToString())).FirstOrDefault();
    public Discovery(string localIp, Func<bool> isHosting)
    {
        _localIp = localIp; _isHosting = isHosting;
        var adapter = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.GetIPProperties().UnicastAddresses
            .Any(a => a.Address.ToString() == localIp)) ?? throw new IOException("The Radmin VPN interface is unavailable.");
        var index = adapter.GetIPProperties().GetIPv4Properties().Index;
        _udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        // Windows IP_UNICAST_IF (31) selects outgoing IPv4 traffic; the value is a network-order IF_INDEX.
        // Binding Any preserves reception of the directed broadcast on the Radmin adapter.
        try
        {
            _udp.Client.Bind(new IPEndPoint(IPAddress.Any, SecureProtocol.DiscoveryPort));
            _udp.Client.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31, IPAddress.HostToNetworkOrder(index));
        }
        catch { _udp.Dispose(); throw; }
        _receive = ReceiveAsync();
    }
    private void PrunePeers()
    {
        var expired = DateTime.UtcNow - TimeSpan.FromSeconds(35);
        foreach (var item in _peers)
            if (item.Value.Seen < expired) _peers.TryRemove(item.Key, out _);
    }
    internal static PeerInfo? ParseBeacon(string text, string address)
    {
        if (text.Length > 1024 || !ProtocolValidation.IsRadminAddress(address)) return null;
        try
        {
            var beacon = JsonSerializer.Deserialize<Beacon>(text);
            return beacon is { Protocol: "UU-USB/1", Name.Length: > 0 and <= 80 } && beacon.Address == address
                && !beacon.Name.Any(char.IsControl) ? new(beacon.Name, address) : null;
        }
        catch (JsonException) { return null; }
    }
    public async Task ProbeAsync()
    {
        if (DateTime.UtcNow - _lastProbe < TimeSpan.FromSeconds(10)) return;
        _lastProbe = DateTime.UtcNow;
        var bytes = Encoding.UTF8.GetBytes("UU-USB-DISCOVER/1");
        await _udp.SendAsync(bytes, new IPEndPoint(IPAddress.Parse("26.255.255.255"), SecureProtocol.DiscoveryPort), _stop.Token);
    }
    private async Task ReceiveAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                // One bad packet or a failed reply must never stop discovery and invitations.
                try { await HandleOneAsync(); }
                catch (Exception ex) when (!_stop.IsCancellationRequested && ex is SocketException or JsonException or ArgumentException or InvalidOperationException)
                { await Task.Delay(250, _stop.Token); }
            }
        }
        catch (Exception ex) when (_stop.IsCancellationRequested && ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }
    private async Task HandleOneAsync()
    {
        UdpReceiveResult packet;
        try { packet = await _udp.ReceiveAsync(_stop.Token); }
        catch (SocketException ex) when (!_stop.IsCancellationRequested && ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted) { return; }
        var address = packet.RemoteEndPoint.Address.ToString();
        if (address == _localIp || !ProtocolValidation.IsRadminAddress(address) || packet.Buffer.Length > 1024) return;
        var text = Encoding.UTF8.GetString(packet.Buffer);
        if (text == "UU-USB-DISCOVER/1")
        {
            var reply = JsonSerializer.SerializeToUtf8Bytes(new Beacon("UU-USB/1", Environment.MachineName, _localIp));
            await _udp.SendAsync(reply, packet.RemoteEndPoint, _stop.Token);
        }
        else if (text.StartsWith('{'))
        {
            var invitation = ParseInvitation(text, address);
            if (invitation is not null)
            {
                PruneInvitations();
                if (!_dismissed.ContainsKey(invitation.Nonce) && _invitations.Count < 32 && _dismissed.Count < 128)
                {
                    // A host invalidates its earlier offer for the same port when it resends; show only the newest.
                    foreach (var older in _invitations.Values.Where(i => i.Host == invitation.Host && i.BusId == invitation.BusId && i.Nonce != invitation.Nonce).ToArray())
                        _invitations.TryRemove(older.Nonce, out _);
                    _invitations.TryAdd(invitation.Nonce, invitation);
                }
                return;
            }
            var peer = ParseBeacon(text, address);
            if (peer is not null)
            {
                PrunePeers();
                if (_peers.ContainsKey(address) || _peers.Count < 128)
                    _peers[address] = (peer, DateTime.UtcNow);
            }
        }
    }
    public async ValueTask DisposeAsync() { _stop.Cancel(); _udp.Dispose(); await _receive; _stop.Dispose(); }
    private sealed record Beacon(string Protocol, string Name, string Address);
}

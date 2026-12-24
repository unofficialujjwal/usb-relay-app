using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace UUUsbRedirector.Core;

internal static class SecureProtocol
{
    public const int ServicePort = 39421;
    public const int DiscoveryPort = 39422;
    public static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    public static (string Pin, string Token) ParseCode(string code)
    {
        var parts = code.Trim().Split('.');
        if (parts.Length != 3 || parts[0] != "UU1" || parts[1].Length != 64 || parts[2].Length != 64
            || !parts.Skip(1).All(p => p.All(Uri.IsHexDigit)))
            throw new ArgumentException("Paste the complete pairing code copied from the sharing PC.");
        return (parts[1].ToUpperInvariant(), parts[2].ToUpperInvariant());
    }
    public static bool SecretEquals(string? supplied, string expected)
    {
        if (supplied is null || supplied.Length != expected.Length) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(supplied), Encoding.ASCII.GetBytes(expected));
    }
    public static async Task WriteAsync<T>(Stream stream, T value, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        if (bytes.Length > 65535) throw new IOException("Protocol response too large.");
        var frame = new byte[bytes.Length + 1]; bytes.CopyTo(frame, 0); frame[^1] = 10;
        await stream.WriteAsync(frame, token); await stream.FlushAsync(token);
    }
    public static async Task<T> ReadAsync<T>(Stream stream, CancellationToken token, int limit = 8192)
    {
        using var buffer = new MemoryStream();
        var one = new byte[1];
        while (buffer.Length < limit)
        {
            if (await stream.ReadAsync(one, token) == 0) throw new EndOfStreamException("The peer closed the connection.");
            if (one[0] == 10)
                return JsonSerializer.Deserialize<T>(buffer.ToArray(), JsonOptions) ?? throw new IOException("Invalid protocol message.");
            buffer.WriteByte(one[0]);
        }
        throw new IOException("Protocol message exceeds its size limit.");
    }
    /// <summary>An idle USB session sends nothing, so a sleeping or disconnected PC would otherwise look attached forever.
    /// Detects a dead peer in about 35 seconds without any wire-protocol change.</summary>
    public static void ConfigurePeerSocket(Socket socket)
    {
        socket.NoDelay = true;
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 15);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 4);
        }
        catch (SocketException) { } // Optional: the session still works without keep-alive tuning.
    }
    public static async Task<SslStream> OpenAsync(string host, string pairingCode, string localAddress, WireRequest request, CancellationToken token)
    {
        if (!ProtocolValidation.IsRadminAddress(host)) throw new ArgumentException("Enter the remote PC's Radmin VPN IPv4 address (26.x.x.x).");
        var (pin, secret) = ParseCode(pairingCode);
        var client = new TcpClient(new IPEndPoint(IPAddress.Parse(localAddress), 0));
        ConfigurePeerSocket(client.Client);
        SslStream? tls = null;
        try
        {
            await client.ConnectAsync(IPAddress.Parse(host), ServicePort, token);
            var wire = new RadminWireStream(client.GetStream());
            tls = new SslStream(wire, false, (_, certificate, _, _) => certificate is not null
                && SecretEquals(Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())), pin.ToUpperInvariant()));
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
                TargetHost = "UU USB Redirector", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck }, token);
            var import = request.Action == "import";
            await WriteAsync(tls, request with { Token = secret, Window = import ? RadminWireStream.ReceiveWindow : 0 }, token);
            var response = await ReadAsync<WireResponse>(tls, token, 65536);
            if (!response.Success) throw new SecurityException(response.Error ?? "The peer refused this connection.");
            if (import) wire.EnableStreaming(response.Window);
            return tls;
        }
        catch { if (tls is not null) await tls.DisposeAsync(); client.Dispose(); throw; }
    }
    public static async Task<string> ClaimInvitationAsync(UsbInvitation invitation, string localAddress, CancellationToken token)
    {
        if (invitation.ExpiresUtc <= DateTime.UtcNow) throw new SecurityException("Invitation expired. Ask the host to resend.");
        await using var tls = await OpenAsync(invitation.Host, $"UU1.{invitation.Pin}.{invitation.Nonce}", localAddress, new WireRequest("claim", "", invitation.BusId), token);
        var response = await ReadAsync<WireResponse>(tls, token);
        if (!response.Success || response.SessionToken is not { Length: 64 } secret || !secret.All(Uri.IsHexDigit)) throw new SecurityException("Invalid invitation response.");
        return $"UU1.{invitation.Pin}.{secret}";
    }
    public static async Task<RemoteUsbDevice[]> BrowseAsync(string host, string code, string localAddress, CancellationToken token)
    {
        if (!ProtocolValidation.IsRadminAddress(host)) throw new ArgumentException("Enter a Radmin VPN IPv4 address (26.x.x.x).");
        var (pin, secret) = ParseCode(code);
        using var client = new TcpClient(new IPEndPoint(IPAddress.Parse(localAddress), 0)) { NoDelay = true };
        await client.ConnectAsync(IPAddress.Parse(host), ServicePort, token);
        using var tls = new SslStream(new RadminWireStream(client.GetStream()), false, (_, certificate, _, _) => certificate is not null
            && SecretEquals(Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())), pin.ToUpperInvariant()));
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "UU USB Redirector",
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13, CertificateRevocationCheckMode = X509RevocationMode.NoCheck }, token);
        await WriteAsync(tls, new WireRequest("list", secret), token);
        var response = await ReadAsync<WireResponse>(tls, token, 65536);
        if (!response.Success) throw new SecurityException(response.Error ?? "Pairing was refused.");
        return ProtocolValidation.SanitizeDevices(response.Devices);
    }
    public static async Task PumpAsync(Stream first, Stream second, CancellationToken token, Action<string>? trace = null, bool measure = false)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        var usbTrace = measure && trace is not null ? new UsbTransferTrace(trace) : null;
        async Task Transfer(Stream source, Stream destination, string direction)
        {
            if (!measure) { await source.CopyToAsync(destination, 65536, linked.Token); await destination.FlushAsync(linked.Token); return; }
            var observer = usbTrace?.Create(direction == "receiver-to-host");
            var buffer = new byte[65536];
            long count = 0, total = 0;
            try
            {
                while (true)
                {
                    var n = await source.ReadAsync(buffer, linked.Token);
                    if (n == 0) break;
                    observer?.Feed(buffer.AsSpan(0, n));
                    count++; total += n;
                    var started = System.Diagnostics.Stopwatch.GetTimestamp();
                    await destination.WriteAsync(buffer.AsMemory(0, n), linked.Token);
                    var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    if (count <= 24 || elapsed > 1000)
                        trace?.Invoke($"USB traffic {direction}: chunk {count}, {n} bytes, write {elapsed:F0} ms.");
                }
                await destination.FlushAsync(linked.Token);
            }
            finally { trace?.Invoke($"USB traffic {direction} ended: {count} chunks, {total} bytes."); }
        }
        var upstream = Transfer(first, second, "receiver-to-host");
        var downstream = Transfer(second, first, "host-to-receiver");
        var finished = await Task.WhenAny(upstream, downstream);
        if (!token.IsCancellationRequested) trace?.Invoke($"Relay ended: {(finished == upstream ? "first to second" : "second to first")}; {finished.Status}.");
        linked.Cancel();
        try { await Task.WhenAll(upstream, downstream); } catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
    }
}

internal sealed class SecureHost : IAsyncDisposable
{
    private readonly X509Certificate2 _certificate;
    private readonly string _token;
    private readonly string? _allowedReceiver;
    private readonly Func<string, string?, bool>? _claim;
    private readonly Func<Task<RemoteUsbDevice[]>> _list;
    private readonly Func<string, Task<bool>> _authorize;
    private readonly Func<string, Task<bool>>? _return;
    private readonly Action<string> _log;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _slots = new(16);
    private readonly ConcurrentDictionary<long, Task> _clients = new();
    private readonly ConcurrentDictionary<long, ImportSession> _sessions = new();
    private long _next;
    private readonly Task _accept;
    public bool IsAlive => !_accept.IsCompleted;
    public SecureHost(string localIp, X509Certificate2 certificate, string token, Func<Task<RemoteUsbDevice[]>> list,
        Func<string, Task<bool>> authorize, Action<string> log, string? allowedReceiver = null, Func<string, string?, bool>? claim = null, Func<string, Task<bool>>? returnDevice = null)
    {
        if (allowedReceiver is not null && !ProtocolValidation.IsRadminAddress(allowedReceiver)) throw new ArgumentException("Invalid receiver address.");
        _allowedReceiver = allowedReceiver; _claim = claim; _return = returnDevice;
        _certificate = certificate; _token = token; _list = list; _authorize = authorize; _log = log;
        _listener = new TcpListener(IPAddress.Parse(localIp), SecureProtocol.ServicePort);
        // Task.Run: a listener started from the WPF thread must not run the USB data path on it.
        _listener.Start(16); _accept = Task.Run(AcceptAsync);
    }
    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                catch (SocketException) when (!_stop.IsCancellationRequested)
                { await Task.Delay(100, _stop.Token); continue; } // A peer that resets while queued must not stop sharing.
                if (!_slots.Wait(0)) { client.Dispose(); continue; }
                var id = Interlocked.Increment(ref _next);
                var task = ServeBoundedAsync(client);
                _clients[id] = task;
                _ = task.ContinueWith(_ => _clients.TryRemove(id, out var ignored), TaskScheduler.Default);
            }
        }
        catch (Exception) when (_stop.IsCancellationRequested) { }
    }
    /// <summary>Ends active imports of one port. Other devices keep their connections.</summary>
    public async Task RevokeAsync(string busId)
    {
        var active = _sessions.Values.Where(s => s.BusId == busId).ToArray();
        foreach (var session in active) session.Stop();
        await Task.WhenAll(active.Select(s => s.Ended));
    }
    private sealed class ImportSession(string busId, CancellationTokenSource stop)
    {
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string BusId { get; } = busId;
        public Task Ended => _ended.Task;
        public void Stop() { try { stop.Cancel(); } catch (ObjectDisposedException) { } }
        public void Complete() => _ended.TrySetResult();
    }
    private async Task ServeImportAsync(SslStream tls, string busId, byte[] header, string remote, CancellationTokenSource handshake)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var id = Interlocked.Increment(ref _next);
        var session = new ImportSession(busId, stop);
        _sessions[id] = session;
        try
        {
            // Registered before this check, so a concurrent revoke either fails it or cancels the session.
            if (!await _authorize(busId)) throw new SecurityException("USB port authorization expired.");
            // The receiver releases its old import before asking again. A session that is still here is a
            // leftover of a broken link, and the USB/IP engine reports the device busy until it closes.
            var stale = _sessions.Where(s => s.Key < id && s.Value.BusId == busId).Select(s => s.Value).ToArray();
            if (stale.Length != 0)
            {
                handshake.CancelAfter(TimeSpan.FromSeconds(15));
                _log($"Replacing a stale connection for USB port {busId}.");
                foreach (var old in stale) old.Stop();
                await Task.WhenAll(stale.Select(s => s.Ended)).WaitAsync(handshake.Token);
                for (var i = 0; i < 20 && (await _list()).Any(d => d.BusId == busId && d.IsConnected); i++)
                    await Task.Delay(250, handshake.Token);
            }
            using var backend = new TcpClient { NoDelay = true };
            await backend.ConnectAsync(IPAddress.Loopback, 3240, handshake.Token);
            using var closeBackend = stop.Token.Register(backend.Dispose);
            await backend.GetStream().WriteAsync(header, handshake.Token);
            handshake.CancelAfter(Timeout.InfiniteTimeSpan);
            _log($"Authorized USB/IP import from {remote}, port {busId}.");
            await SecureProtocol.PumpAsync(tls, backend.GetStream(), stop.Token, message => _log($"Host {busId}: {message}"));
        }
        finally { _sessions.TryRemove(id, out _); session.Complete(); }
    }
    private async Task ServeBoundedAsync(TcpClient client)
    {
        try { await ServeAsync(client); }
        finally { _slots.Release(); }
    }
    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
        {
            handshake.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "";
                if (!ProtocolValidation.IsRadminAddress(remote) || (_allowedReceiver is not null && !string.Equals(remote, _allowedReceiver, StringComparison.Ordinal))) return;
                SecureProtocol.ConfigurePeerSocket(client.Client);
                using var close = _stop.Token.Register(client.Dispose);
                var wire = new RadminWireStream(client.GetStream());
                await using var tls = new SslStream(wire);
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate,
                    ClientCertificateRequired = false, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck }, handshake.Token);
                var request = await SecureProtocol.ReadAsync<WireRequest>(tls, handshake.Token);
                if (request.Action == "claim")
                {
                    if (_allowedReceiver is null || request.Token is not { Length: 64 } || _claim is null || !_claim(request.Token, request.BusId))
                    { await SecureProtocol.WriteAsync(tls, new WireResponse(false, "Invitation expired or already used."), handshake.Token); return; }
                    await SecureProtocol.WriteAsync(tls, new WireResponse(true), handshake.Token);
                    await SecureProtocol.WriteAsync(tls, new WireResponse(true, SessionToken: _token), handshake.Token);
                    _log($"Invitation accepted by {remote}."); return;
                }
                if (!SecureProtocol.SecretEquals(request.Token, _token))
                { await SecureProtocol.WriteAsync(tls, new WireResponse(false, "Invalid pairing code."), handshake.Token); return; }
                if (request.Action == "return")
                {
                    if (_return is null || request.BusId is null || !ProtocolValidation.IsBusId(request.BusId))
                    { await SecureProtocol.WriteAsync(tls, new WireResponse(false, "Invalid return request."), handshake.Token); return; }
                    handshake.CancelAfter(TimeSpan.FromSeconds(18));
                    var returned = await _return(request.BusId);
                    await SecureProtocol.WriteAsync(tls, new WireResponse(returned, returned ? null : "Host busy or device still attached."), handshake.Token);
                    return;
                }
                if (request.Action == "list")
                {
                    await SecureProtocol.WriteAsync(tls, new WireResponse(true, Devices: await _list()), handshake.Token); return;
                }
                if (request.Action != "import" || request.BusId is null || !ProtocolValidation.IsBusId(request.BusId)
                    || !await _authorize(request.BusId))
                { await SecureProtocol.WriteAsync(tls, new WireResponse(false, "This USB port is not shared."), handshake.Token); return; }
                await SecureProtocol.WriteAsync(tls, new WireResponse(true, Window: RadminWireStream.ReceiveWindow), handshake.Token);
                wire.EnableStreaming(request.Window);
                var header = new byte[40]; await tls.ReadExactlyAsync(header, handshake.Token);
                var busId = ProtocolValidation.ValidateImport(header, request.BusId);
                await ServeImportAsync(tls, busId, header, remote, handshake);
            }
            // Includes engine failures (timeout, missing executable): one client must never fault host shutdown.
            catch (Exception ex) { if (!_stop.IsCancellationRequested) _log($"Secure peer connection ended: {ex.Message}"); }
        }
    }
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel(); _listener.Stop();
        await _accept.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await Task.WhenAll(_clients.Values.ToArray()).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _slots.Dispose(); _stop.Dispose();
    }
}

internal sealed class DeviceTunnel : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly string _host, _code, _localAddress, _busId;
    private readonly Action<string> _log;
    private readonly ConcurrentDictionary<long, Task> _clients = new();
    private readonly Task _accept;
    private long _next;
    private int _activeRelays;
    public bool IsRelayActive => Volatile.Read(ref _activeRelays) > 0;
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public DeviceTunnel(string host, string code, string localAddress, string busId, Action<string> log)
    {
        _host = host; _code = code; _localAddress = localAddress; _busId = busId; _log = log;
        _listener.Start(4); _accept = Task.Run(AcceptAsync); // See SecureHost: never on the WPF thread.
    }
    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient socket;
                try { socket = await _listener.AcceptTcpClientAsync(_stop.Token); }
                catch (SocketException) when (!_stop.IsCancellationRequested) { await Task.Delay(100, _stop.Token); continue; }
                if (_clients.Count >= 4) { socket.Dispose(); continue; }
                var id = Interlocked.Increment(ref _next);
                var task = RelayAsync(socket); _clients[id] = task;
                _ = task.ContinueWith(_ => _clients.TryRemove(id, out var ignored), TaskScheduler.Default);
            }
        }
        catch (Exception) when (_stop.IsCancellationRequested) { }
    }
    private async Task RelayAsync(TcpClient local)
    {
        using (local)
        using (var setup = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
        {
            setup.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                local.NoDelay = true;
                using var close = _stop.Token.Register(local.Dispose);
                await using var tls = await SecureProtocol.OpenAsync(_host, _code, _localAddress, new WireRequest("import", "", _busId), setup.Token);
                setup.CancelAfter(Timeout.InfiniteTimeSpan);
                Interlocked.Increment(ref _activeRelays);
                try
                {
                    await SecureProtocol.PumpAsync(local.GetStream(), tls, _stop.Token, message => _log($"Receiver {_busId}: {message}"), true);
                }
                finally { Interlocked.Decrement(ref _activeRelays); }
            }
            catch (Exception ex) { if (!_stop.IsCancellationRequested) _log($"USB tunnel for {_busId}: {ex.Message}"); }
        }
    }
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel(); _listener.Stop();
        await _accept.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await Task.WhenAll(_clients.Values.ToArray()).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _stop.Dispose();
    }
}

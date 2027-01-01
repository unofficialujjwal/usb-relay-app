using System.Buffers.Binary;
using System.Net;
using System.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using UUUsbRedirector.Core;

if (args.Length > 0 && args[0] is "--wire-server" or "--wire-client")
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
    var localAddress = IPAddress.Parse(args[1]);
    var peer = IPAddress.Parse(args[2]);
    var port = int.Parse(args[3]);
    if (args[0] == "--wire-server")
    {
        var listener = new System.Net.Sockets.TcpListener(localAddress, port);
        using var key = RSA.Create(3072);
        var req = new CertificateRequest("CN=Wire test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generatedProbe = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var cert = X509CertificateLoader.LoadPkcs12(generatedProbe.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
        Console.WriteLine("WIRE PIN " + Convert.ToHexString(SHA256.HashData(cert.RawData)));
        listener.Start(); Console.WriteLine("WIRE READY");
        try
        {
            using var socket = await listener.AcceptTcpClientAsync(deadline.Token);
            CheckProbe(socket.Client.RemoteEndPoint is IPEndPoint endpoint && endpoint.Address.Equals(peer), "Unexpected peer");
            socket.NoDelay = true;
            await using var wire = new RadminWireStream(socket.GetStream());
            await using var tlsProbe = new System.Net.Security.SslStream(wire);
            await tlsProbe.AuthenticateAsServerAsync(new System.Net.Security.SslServerAuthenticationOptions { ServerCertificate = cert,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, deadline.Token);
            var buffer = new byte[65536]; long total = 0;
            int count;
            while ((count = await tlsProbe.ReadAsync(buffer, deadline.Token)) != 0)
            { await tlsProbe.WriteAsync(buffer.AsMemory(0, count), deadline.Token); total += count; }
            Console.WriteLine($"WIRE ECHO {total}");
        }
        finally { listener.Stop(); }
    }
    else
    {
        using var socket = new System.Net.Sockets.TcpClient(new IPEndPoint(localAddress, 0)) { NoDelay = true };
        await socket.ConnectAsync(peer, port, deadline.Token);
        await using var wire = new RadminWireStream(socket.GetStream());
        await using var tlsProbe = new System.Net.Security.SslStream(wire, false, (_, cert, _, _) => cert is not null
            && SecureProtocol.SecretEquals(Convert.ToHexString(SHA256.HashData(cert.GetRawCertData())), args[4]));
        await tlsProbe.AuthenticateAsClientAsync(new System.Net.Security.SslClientAuthenticationOptions { TargetHost = "Wire test",
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, deadline.Token);
        var payload = RandomNumberGenerator.GetBytes(262144);
        var received = new byte[payload.Length];
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var read = tlsProbe.ReadExactlyAsync(received, deadline.Token).AsTask();
        await tlsProbe.WriteAsync(payload, deadline.Token); await read;
        CheckProbe(payload.AsSpan().SequenceEqual(received), "Payload mismatch");
        Console.WriteLine($"PINNED TLS WIRE PASS bytes={payload.Length} SHA256={Convert.ToHexString(SHA256.HashData(received))} seconds={watch.Elapsed.TotalSeconds:F2}");
    }
    return;
}
static void CheckProbe(bool condition, string message) { if (!condition) throw new IOException(message); }

// These tests exercise parsers and real TLS transport on this PC only.
// They do not emulate a USB device or assert hardware passthrough.
var failures = new List<string>();
var passed = 0;
var skipped = 0;

void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
void Reject<T>(Action action) where T : Exception
{
    try { action(); } catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}.");
}
async Task RejectAsync<T>(Func<Task> action) where T : Exception
{
    try { await action(); } catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}.");
}
async Task Test(string name, Func<Task> action)
{
    try { await action(); passed++; Console.WriteLine($"PASS {name}"); }
    catch (Exception ex) { failures.Add($"{name}: {ex.GetType().Name}: {ex.Message}"); Console.WriteLine($"FAIL {failures[^1]}"); }
}
Task Sync(Action action) { action(); return Task.CompletedTask; }
byte[] Import(string bus = "2-3")
{
    var packet = new byte[40];
    BinaryPrimitives.WriteUInt16BigEndian(packet, 0x0111);
    BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), 0x8003);
    Encoding.ASCII.GetBytes(bus).CopyTo(packet, 8);
    return packet;
}

await Test("usbipd state: absent persisted devices and null fields", () => Sync(() =>
{
    var state = Engine.ParseState("""
        {"Devices":[
          {"BusId":null,"ClientIPAddress":null,"Description":"Absent","InstanceId":"USB\\VID_18D1&PID_4EE0\\ABC","IsForced":false,"PersistedGuid":"00000000-0000-0000-0000-000000000001","StubInstanceId":null},
          {"BusId":"2-3","ClientIPAddress":null,"Description":"Present","InstanceId":"USB\\VID_18D1&PID_4EE7\\ABC","IsForced":false,"PersistedGuid":null,"StubInstanceId":null},
          {"BusId":"3-1","ClientIPAddress":"127.0.0.1","Description":"Bound","InstanceId":"USB\\VID_18D1&PID_4EE0\\DEF","IsForced":false,"PersistedGuid":"00000000-0000-0000-0000-000000000002","StubInstanceId":null}
        ]}
        """);
    Check(state.Count == 2, "An absent device must not become a present device.");
    Check(state[0].BusId == "2-3" && state[0].HardwareId == "18D1:4EE7", "Hardware ID was not parsed.");
    Check(!state[0].IsShared && state[0].ClientAddress == "", "Null binding/client state must remain unshared.");
    Check(state[1].IsShared && state[1].ClientAddress == "127.0.0.1", "Bound attached state was lost.");
}));
await Test("usbipd state: empty list and invalid JSON", () => Sync(() =>
{
    Check(Engine.ParseState("{\"Devices\":[]}").Count == 0, "Empty state is not empty.");
    Reject<JsonException>(() => Engine.ParseState("{broken"));
}));
await Test("import status matches driver port, bridge port and complete bus ID", () => Sync(() =>
{
    const string output = """
        Imported USB devices
        ====================
        Port 01: device in use at high-speed
                   -> usbip://127.0.0.1:43241/2-3
                   -> remote bus/dev: 002/003
        Port 02: device in use at high-speed
                   -> usbip://127.0.0.1:43242/2-3
        """;
    Check(ApplicationController.HasImport(output, 1, 43241, "2-3"), "Correct import was not recognized.");
    Check(!ApplicationController.HasImport(output, 2, 43241, "2-3"), "Another driver's port was mistaken for this import.");
    Check(!ApplicationController.HasImport(output, 1, 43242, "2-3"), "Another peer's bridge was mistaken for this import.");
    Check(!ApplicationController.HasImport(output, 1, 43241, "2-30"), "Partial bus IDs matched.");
    Check(!ApplicationController.HasImport("", 1, 43241, "2-3"), "An empty status reported an import.");
}));
await Test("reconnect backoff is bounded and stops unstable imports", () => Sync(() =>
{
    Check(ApplicationController.RetryDelay(0).TotalSeconds == 5, "First retry must allow mode switch.");
    Check(ApplicationController.RetryDelay(1).TotalSeconds == 10, "Second retry must back off.");
    Check(ApplicationController.RetryDelay(2).TotalSeconds == 20, "Third retry must back off.");
    Check(ApplicationController.RetryDelay(100).TotalSeconds == 30, "Backoff must be bounded.");
    Check(ApplicationController.RetryAllowed(0) && ApplicationController.RetryAllowed(5), "Expected retry was suppressed.");
    Check(!ApplicationController.RetryAllowed(6), "Unstable imports must not loop indefinitely.");
}));
await Test("bus identifiers accept only supported physical ports", () => Sync(() =>
{
    foreach (var value in new[] { "1-1", "2-3", "99-99" })
        Check(ProtocolValidation.IsBusId(value), $"Valid bus ID rejected: {value}");
    foreach (var value in new[] { "", "0-0", "100-1", "01-2", "1-01", "1-2\n", "١-١", "1-2;bad", "../1-2" })
        Check(!ProtocolValidation.IsBusId(value), $"Malformed bus ID accepted: {value}");
}));
await Test("VPN addresses reject LAN, IPv6 and hostnames", () => Sync(() =>
{
    Check(ProtocolValidation.IsRadminAddress("26.10.20.30"), "Radmin IPv4 rejected.");
    foreach (var value in new[] { "127.0.0.1", "192.168.0.1", "::1", "remote.example", "26.0.0.999" })
        Check(!ProtocolValidation.IsRadminAddress(value), $"Non-Radmin endpoint accepted: {value}");
}));
await Test("untrusted discovery rejects null names and forged addresses", () => Sync(() =>
{
    const string address = "26.1.2.3";
    Check(Discovery.ParseBeacon("""{"Protocol":"UU-USB/1","Name":"Service PC","Address":"26.1.2.3"}""", address)?.Name == "Service PC",
        "Valid discovery metadata rejected.");
    foreach (var text in new[] {
        """{"Protocol":"UU-USB/1","Name":null,"Address":"26.1.2.3"}""",
        """{"Protocol":"UU-USB/1","Address":"26.1.2.3"}""",
        """{"Protocol":"UU-USB/1","Name":"PC","Address":"26.1.2.4"}""",
        """{"Protocol":"UU-USB/1","Name":"bad\nname","Address":"26.1.2.3"}""",
        "{bad}", "null", new string('x', 1025) })
        Check(Discovery.ParseBeacon(text, address) is null, "Malformed discovery data was accepted.");
}));
await Test("USB/IP import accepts only the authorized port", () => Sync(() =>
{
    Check(ProtocolValidation.ValidateImport(Import(), "2-3") == "2-3", "Valid import rejected.");
    Reject<SecurityException>(() => ProtocolValidation.ValidateImport(Import("2-4"), "2-3"));
    Reject<SecurityException>(() => ProtocolValidation.ValidateImport(new byte[39], "2-3"));
    Reject<SecurityException>(() => ProtocolValidation.ValidateImport(new byte[41], "2-3"));
}));
await Test("USB/IP rejects DEVLIST, status, version and missing terminator", () => Sync(() =>
{
    var packet = Import();
    packet[3] = 5; Reject<SecurityException>(() => ProtocolValidation.ValidateImport(packet, "2-3"));
    packet = Import(); packet[7] = 1; Reject<SecurityException>(() => ProtocolValidation.ValidateImport(packet, "2-3"));
    packet = Import(); packet[1] = 0x10; Reject<SecurityException>(() => ProtocolValidation.ValidateImport(packet, "2-3"));
    packet = Import(); packet.AsSpan(8).Fill((byte)'1'); Reject<SecurityException>(() => ProtocolValidation.ValidateImport(packet, "2-3"));
    Reject<SecurityException>(() => ProtocolValidation.ValidateImport(Import(""), "2-3"));
}));
await Test("pairing code format and constant-time secret comparison", () => Sync(() =>
{
    var pin = new string('A', 64); var token = new string('B', 64);
    var parsed = SecureProtocol.ParseCode($" UU1.{pin}.{token} ");
    Check(parsed.Pin == pin && parsed.Token == token, "Pairing fields were changed.");
    foreach (var value in new[] { "", $"UU2.{pin}.{token}", $"UU1.{pin}", $"UU1.{pin}.{new string('Z', 64)}", $"UU1.{pin}.{token}.extra" })
        Reject<ArgumentException>(() => SecureProtocol.ParseCode(value));
    Check(SecureProtocol.SecretEquals(token, token), "Correct secret rejected.");
    Check(!SecureProtocol.SecretEquals(null, token) && !SecureProtocol.SecretEquals(token[..63], token)
          && !SecureProtocol.SecretEquals(new string('C', 64), token), "Incorrect secret accepted.");
}));
await Test("framing round-trip, bounded input and truncated input", async () =>
{
    await using var stream = new MemoryStream();
    await SecureProtocol.WriteAsync(stream, new WireRequest("list", "test-secret"), CancellationToken.None);
    stream.Position = 0;
    var request = await SecureProtocol.ReadAsync<WireRequest>(stream, CancellationToken.None);
    Check(request.Action == "list" && request.Token == "test-secret", "Protocol fields changed.");
    await using var over = new MemoryStream(Encoding.UTF8.GetBytes(new string('x', 32)));
    await RejectAsync<IOException>(async () => await SecureProtocol.ReadAsync<WireRequest>(over, CancellationToken.None, 16));
    await using var truncated = new MemoryStream(Encoding.UTF8.GetBytes("{"));
    await RejectAsync<EndOfStreamException>(async () => await SecureProtocol.ReadAsync<WireRequest>(truncated, CancellationToken.None));
    await using var invalid = new MemoryStream(Encoding.UTF8.GetBytes("{bad}\n"));
    await RejectAsync<JsonException>(async () => await SecureProtocol.ReadAsync<WireRequest>(invalid, CancellationToken.None));
});

await Test("invitation parser rejects spoofed source, expired and malformed offers", () => Sync(() =>
{
    var expires = DateTime.UtcNow.AddMinutes(1);
    var pin = new string('A', 64);
    var nonce = new string('B', 64);
    string Make(string host, DateTime expiry, string bus = "2-3") => System.Text.Json.JsonSerializer.Serialize(new {
        Protocol = "UU-INVITE/1", Host = host, Name = "Test PC", BusId = bus, Device = "Android test",
        Pin = pin, Nonce = nonce, ExpiresUtc = expiry
    });
    Check(Discovery.ParseInvitation(Make("26.1.2.3", expires), "26.1.2.3")?.BusId == "2-3", "Valid invitation rejected.");
    Check(Discovery.ParseInvitation(Make("26.1.2.3", expires), "26.1.2.4") is null, "Spoofed sender accepted.");
    Check(Discovery.ParseInvitation(Make("26.1.2.3", DateTime.UtcNow.AddSeconds(-1)), "26.1.2.3") is null, "Expired offer accepted.");
    Check(Discovery.ParseInvitation(Make("26.1.2.3", expires, "bad"), "26.1.2.3") is null, "Invalid bus ID accepted.");
}));
await Test("wire transport: simultaneous bulk integrity and partial reads", async () =>
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); listener.Start();
    using var client = new System.Net.Sockets.TcpClient { NoDelay = true };
    await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, timeout.Token);
    using var accepted = await listener.AcceptTcpClientAsync(timeout.Token); listener.Stop(); accepted.NoDelay = true;
    await using var a = new RadminWireStream(client.GetStream());
    await using var b = new RadminWireStream(accepted.GetStream());
    var first = RandomNumberGenerator.GetBytes(131071); var second = RandomNumberGenerator.GetBytes(65537);
    var gotFirst = new byte[first.Length]; var gotSecond = new byte[second.Length];
    async Task ReadSmall(Stream stream, byte[] target)
    {
        for (int offset = 0; offset < target.Length;)
        { var n = await stream.ReadAsync(target.AsMemory(offset, Math.Min(37, target.Length - offset)), timeout.Token);
          Check(n > 0, "Premature EOF"); offset += n; }
    }
    await Task.WhenAll(ReadSmall(a, gotSecond), ReadSmall(b, gotFirst), a.WriteAsync(first, timeout.Token).AsTask(), b.WriteAsync(second, timeout.Token).AsTask());
    Check(first.AsSpan().SequenceEqual(gotFirst) && second.AsSpan().SequenceEqual(gotSecond), "Duplex bytes changed.");
});
await Test("wire transport: full receive queue still processes reverse ACKs", async () =>
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); listener.Start();
    using var client = new System.Net.Sockets.TcpClient { NoDelay = true };
    await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, timeout.Token);
    using var accepted = await listener.AcceptTcpClientAsync(timeout.Token); listener.Stop(); accepted.NoDelay = true;
    await using var a = new RadminWireStream(client.GetStream());
    await using var b = new RadminWireStream(accepted.GetStream());
    var sent = RandomNumberGenerator.GetBytes(262144); var received = new byte[sent.Length];
    async Task EchoRecords()
    {
        var record = new byte[16384];
        for (int offset = 0; offset < sent.Length; offset += record.Length)
        { await b.ReadExactlyAsync(record, timeout.Token); await b.WriteAsync(record, timeout.Token); }
    }
    await Task.WhenAll(EchoRecords(), a.ReadExactlyAsync(received, timeout.Token).AsTask(), a.WriteAsync(sent, timeout.Token).AsTask());
    Check(sent.AsSpan().SequenceEqual(received), "Record echo changed data.");
});
await Test("wire transport: cancel missing ACK closes the connection", async () =>
{
    var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); listener.Start();
    using var client = new System.Net.Sockets.TcpClient { NoDelay = true };
    await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
    using var accepted = await listener.AcceptTcpClientAsync(); listener.Stop();
    await using var wire = new RadminWireStream(client.GetStream());
    using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
    await RejectAsync<OperationCanceledException>(() => wire.WriteAsync(new byte[1024], timeout.Token).AsTask());
    await RejectAsync<OperationCanceledException>(() => wire.WriteAsync(new byte[1]).AsTask());
});
await Test("wire transport: stalled ACK fails within bounded deadline", async () =>
{
    var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); listener.Start();
    using var client = new System.Net.Sockets.TcpClient { NoDelay = true };
    await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
    using var accepted = await listener.AcceptTcpClientAsync(); listener.Stop();
    await using var wire = new RadminWireStream(client.GetStream(), TimeSpan.FromMilliseconds(150));
    await RejectAsync<IOException>(() => wire.WriteAsync(new byte[64]).AsTask());
    await RejectAsync<OperationCanceledException>(() => wire.WriteAsync(new byte[1]).AsTask());
});
await Test("wire transport: malformed ACK fails rather than advancing data", async () =>
{
    var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); listener.Start();
    using var client = new System.Net.Sockets.TcpClient { NoDelay = true };
    await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
    using var accepted = await listener.AcceptTcpClientAsync(); listener.Stop();
    await using var wire = new RadminWireStream(client.GetStream());
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var writing = wire.WriteAsync(new byte[1], timeout.Token).AsTask();
    var frame = new byte[11]; await accepted.GetStream().ReadExactlyAsync(frame, timeout.Token);
    frame[2] = 2; frame[4] = 0; frame[5] = 0; frame[9] = 1;
    await accepted.GetStream().WriteAsync(frame.AsMemory(0,10), timeout.Token);
    await RejectAsync<IOException>(() => writing);
});
await Test("wire transport: frames are pipelined over a high-latency link", async () =>
{
    // 50 ms each way (100 ms RTT), like a slow Radmin relay. Stop-and-wait needs ~1 RTT per
    // 480-byte frame (128 KiB ≈ 273 frames ≈ 27 s). The window must finish far faster.
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    var delay = TimeSpan.FromMilliseconds(50);
    var server = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); server.Start();
    var proxy = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); proxy.Start();
    using var client = new System.Net.Sockets.TcpClient { NoDelay = true };
    await client.ConnectAsync((IPEndPoint)proxy.LocalEndpoint, timeout.Token);
    using var proxyIn = await proxy.AcceptTcpClientAsync(timeout.Token); proxy.Stop(); proxyIn.NoDelay = true;
    using var proxyOut = new System.Net.Sockets.TcpClient { NoDelay = true };
    await proxyOut.ConnectAsync((IPEndPoint)server.LocalEndpoint, timeout.Token);
    using var accepted = await server.AcceptTcpClientAsync(timeout.Token); server.Stop(); accepted.NoDelay = true;
    async Task Forward(Stream from, Stream to)
    {
        var queue = System.Threading.Channels.Channel.CreateUnbounded<(long Due, byte[] Data)>();
        var writer = Task.Run(async () =>
        {
            await foreach (var item in queue.Reader.ReadAllAsync(timeout.Token))
            {
                var wait = item.Due - Environment.TickCount64; if (wait > 0) await Task.Delay((int)wait, timeout.Token);
                await to.WriteAsync(item.Data, timeout.Token);
            }
        });
        var buffer = new byte[65536];
        try { int n; while ((n = await from.ReadAsync(buffer, timeout.Token)) > 0) queue.Writer.TryWrite((Environment.TickCount64 + (long)delay.TotalMilliseconds, buffer[..n])); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        queue.Writer.TryComplete();
        try { await writer; } catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
    }
    _ = Forward(proxyIn.GetStream(), proxyOut.GetStream());
    _ = Forward(proxyOut.GetStream(), proxyIn.GetStream());
    await using var a = new RadminWireStream(client.GetStream());
    await using var b = new RadminWireStream(accepted.GetStream());
    var payload = RandomNumberGenerator.GetBytes(131072); var received = new byte[payload.Length];
    var watch = System.Diagnostics.Stopwatch.StartNew();
    var reading = b.ReadExactlyAsync(received, timeout.Token).AsTask();
    for (int offset = 0; offset < payload.Length; offset += 16384) // TLS-record sized writes
        await a.WriteAsync(payload.AsMemory(offset, 16384), timeout.Token);
    await reading; watch.Stop();
    Check(payload.AsSpan().SequenceEqual(received), "Pipelined bytes changed.");
    Console.WriteLine($"INFO pipelined 128 KiB over 100 ms RTT in {watch.Elapsed.TotalSeconds:F2} s (window {RadminWireStream.SendWindow}).");
    Check(watch.Elapsed < TimeSpan.FromSeconds(6), $"Transfer still behaves like stop-and-wait: {watch.Elapsed.TotalSeconds:F1} s.");
});
await Test("invitation lifetime is independent of a skewed sender clock", () => Sync(() =>
{
    string Make(DateTime expiry, int ttl) => System.Text.Json.JsonSerializer.Serialize(new {
        Protocol = "UU-INVITE/1", Host = "26.1.2.3", Name = "Test PC", BusId = "2-3", Device = "Android test",
        Pin = new string('A', 64), Nonce = new string('B', 64), ExpiresUtc = expiry, TtlSeconds = ttl });
    // Sender clock 10 minutes behind/ahead: absolute expiry is useless, relative lifetime still works.
    var behind = Discovery.ParseInvitation(Make(DateTime.UtcNow.AddMinutes(-8), 120), "26.1.2.3");
    var ahead = Discovery.ParseInvitation(Make(DateTime.UtcNow.AddMinutes(12), 120), "26.1.2.3");
    Check(behind is not null && ahead is not null, "Clock-skewed invitation was dropped.");
    Check(Math.Abs((behind!.ExpiresUtc - DateTime.UtcNow.AddSeconds(120)).TotalSeconds) < 5, "Local expiry was not derived from the lifetime.");
    Check(Discovery.ParseInvitation(Make(DateTime.UtcNow.AddMinutes(1), 900), "26.1.2.3") is null, "Excessive lifetime accepted.");
    Check(Discovery.ParseInvitation(Make(DateTime.UtcNow.AddMinutes(1), -1), "26.1.2.3") is null, "Negative lifetime accepted.");
}));
await Test("receiver keeps a session through a device reboot window", () => Sync(() =>
{
    Check(ApplicationController.RevokeGrace > ApplicationController.ShareLimit(true, "A1"), "Receiver must outlast the time the host keeps a restarting phone.");
}));
await Test("a restarting phone keeps its authorization, another device does not", () => Sync(() =>
{
    const string fastboot = @"USB\VID_18D1&PID_D00D\A1B2C3", android = @"USB\VID_2717&PID_FF48\a1b2c3", other = @"USB\VID_2717&PID_FF48\FFFFFF", unnamed = @"USB\VID_2717&PID_FF48\6&1A2B&0&3";
    static bool May(double minutes, string before, string now) => ApplicationController.MayReturn(TimeSpan.FromMinutes(minutes), before, now);
    Check(May(1, fastboot, android) && May(9, fastboot, android), "The same phone was refused after a long restart.");
    Check(!May(11, fastboot, android), "An authorization must not last longer than ten minutes.");
    Check(May(1, fastboot, unnamed), "A quick mode change without a serial number must still work.");
    Check(!May(3, fastboot, other) && !May(3, fastboot, unnamed) && !May(3, unnamed, unnamed), "Only the same serial number may return after two minutes.");
    Check(ApplicationController.ShareLimit(false, "A1").TotalMinutes == 2 && ApplicationController.ShareLimit(true, null).TotalMinutes == 2, "Other devices must keep the short limit.");
}));
await Test("setup check: missing, damaged, stopped and complete installations are told apart", () => Sync(() =>
{
    var none = SetupCheck.Inspect(new FakeSetup());
    Check(none is { Sharing: SetupState.Missing, Receiving: SetupState.Missing, RadminInstalled: false, DriversReady: false }, "An empty PC was not reported as missing.");
    var full = new FakeSetup { HostEngine = "h", ClientEngine = "c", HostListening = true, AndroidDriverStaged = true, Radmin = (true, "r"),
        Services = ["VBoxUSBMon", "usbipd", "usbip2_ude", "usbip2_filter"], Tools = ["adb", "fastboot"] };
    Check(SetupCheck.Inspect(full) is { DriversReady: true, RadminInstalled: true, RadminApp: "r" }, "A complete PC was not reported as ready.");
    Check(SetupCheck.Inspect(full with { HostListening = false }) is { Sharing: SetupState.Stopped, UsbReady: false }, "A stopped service was not noticed.");
    foreach (var gone in full.Services)
        Check(!SetupCheck.Inspect(full with { Services = full.Services.Where(s => s != gone).ToArray() }).UsbReady, "A missing driver service was not noticed: " + gone);
    Check(SetupCheck.Inspect(full with { Tools = ["adb"] }) is { UsbReady: true, AndroidReady: false }, "Missing Fastboot was not noticed.");
    Check(!SetupCheck.Inspect(full with { AndroidDriverStaged = false }).DriversReady, "A missing Android driver was not noticed.");
    Check(new Uri(SetupCheck.RadminDownloadPage) is { Scheme: "https", Host: "www.radmin-vpn.com" }, "The download link does not point to the official site.");
}));
await Test("remote device lists are sanitized before reaching the UI", () => Sync(() =>
{
    var list = ProtocolValidation.SanitizeDevices([new("1-1", null!, null!, false), new("1-1", "duplicate", "", false), null, new(null!, "x", "", false),
        new("bad", "x", "", false), new("2-2", "Pixel\n8", "18D1:4EE7", false) { Serial = "AB\0C" }]);
    Check(list.Length == 2 && list[0].Description == "USB device" && list[0].HardwareId == "", "Null metadata or duplicate ports passed through.");
    Check(list[1].Description == "Pixel8" && list[1].Serial == "ABC", "Control characters passed through.");
    Check(ProtocolValidation.SanitizeDevices(null).Length == 0, "Missing list was not empty.");
}));
await Test("wire transport: negotiated streaming is faster, intact and flushes completely", async () =>
{
    async Task<double> Measure(int window)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var link = await DelayedLink.CreateAsync(TimeSpan.FromMilliseconds(50), timeout.Token);
        await using var a = new RadminWireStream(link.Left); await using var b = new RadminWireStream(link.Right);
        a.EnableStreaming(window); b.EnableStreaming(window);
        var payload = RandomNumberGenerator.GetBytes(524288); var received = new byte[payload.Length];
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var reading = b.ReadExactlyAsync(received, timeout.Token).AsTask();
        for (int offset = 0; offset < payload.Length; offset += 16384) await a.WriteAsync(payload.AsMemory(offset, 16384), timeout.Token);
        await a.FlushAsync(timeout.Token);
        Check(reading.IsCompleted || await Task.WhenAny(reading, Task.Delay(500)) == reading, "Flush returned before delivery.");
        await reading; Check(payload.AsSpan().SequenceEqual(received), "Streamed bytes changed.");
        return watch.Elapsed.TotalSeconds;
    }
    var results = await Task.WhenAll(Measure(0), Measure(RadminWireStream.ReceiveWindow));
    Console.WriteLine($"INFO 512 KiB over 100 ms RTT: older peer {results[0]:F2} s, negotiated window {results[1]:F2} s.");
    Check(results[1] * 3 < results[0], "Streaming did not improve throughput.");
});
var vpn = Discovery.FindVpn();
if (vpn is null)
{
    skipped += 6;
    Console.WriteLine("SKIP six real TLS tests: no active Radmin VPN IPv4 interface.");
}
else
{
    using var rsa = RSA.Create(2048);
    var certificateRequest = new CertificateRequest("CN=UU USB Redirector transport test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    certificateRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
    certificateRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
    certificateRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
    using var generated = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
    // Schannel needs a temporary Windows user key container; ephemeral-key imports cannot serve TLS on Windows.
    using var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
    var pin = Convert.ToHexString(SHA256.HashData(certificate.RawData));
    var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    var code = $"UU1.{pin}.{secret}";
    var audit = new List<string>();
    var allowProtocolCheck = false;
    var invitationNonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    var claimed = false;
    await using var server = new SecureHost(vpn.Address, certificate, secret,
        () => Task.FromResult(Array.Empty<RemoteUsbDevice>()), _ => Task.FromResult(allowProtocolCheck),
        message => { lock (audit) audit.Add(message); }, vpn.Address, (nonce, bus) =>
        {
            if (claimed || nonce != invitationNonce || bus != "2-3") return false;
            claimed = true;
            return true;
        });
    await Test("real TLS: invitation requires correct one-use nonce and bus", async () =>
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var inv = new UsbInvitation(vpn.Address, "Test PC", "2-3", "Android", pin, invitationNonce, DateTime.UtcNow.AddMinutes(1));
        await RejectAsync<SecurityException>(async () => await SecureProtocol.ClaimInvitationAsync(inv with { BusId = "2-4" }, vpn.Address, timeout.Token));
        await RejectAsync<SecurityException>(async () => await SecureProtocol.ClaimInvitationAsync(inv with { Nonce = new string('0', 64) }, vpn.Address, timeout.Token));
        var code = await SecureProtocol.ClaimInvitationAsync(inv, vpn.Address, timeout.Token);
        Check(SecureProtocol.ParseCode(code).Token == secret, "Secure session token mismatch.");
        await RejectAsync<SecurityException>(async () => await SecureProtocol.ClaimInvitationAsync(inv, vpn.Address, timeout.Token));
        lock (audit) Check(audit.All(message => !message.Contains(invitationNonce, StringComparison.Ordinal)), "Invitation secret logged.");
    });
    await Test("real TLS over local Radmin interface: pinned certificate and token", async () =>
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var devices = await SecureProtocol.BrowseAsync(vpn.Address, code, vpn.Address, timeout.Token);
        Check(devices.Length == 0, "An empty host reported a device.");
    });
    await Test("real TLS: wrong certificate pin rejected", async () =>
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await RejectAsync<AuthenticationException>(async () =>
            await SecureProtocol.BrowseAsync(vpn.Address, $"UU1.{new string('0', 64)}.{secret}", vpn.Address, timeout.Token));
    });
    await Test("real TLS: wrong authorization token rejected", async () =>
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await RejectAsync<SecurityException>(async () =>
            await SecureProtocol.BrowseAsync(vpn.Address, $"UU1.{pin}.{new string('0', 64)}", vpn.Address, timeout.Token));
    });
    await Test("real TLS: unshared import rejected before USB backend access", async () =>
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await RejectAsync<SecurityException>(async () =>
        {
            await using var stream = await SecureProtocol.OpenAsync(vpn.Address, code, vpn.Address,
                new WireRequest("import", "", "2-3"), timeout.Token);
        });
        lock (audit) Check(audit.All(message => !message.Contains(secret, StringComparison.Ordinal)), "An audit log leaked the pairing secret.");
    });
    await Test("real TLS: USB/IP DEVLIST cannot bypass per-import authorization", async () =>
    {
        // Permit reaching the protocol parser only. No device is listed, imported, or emulated.
        allowProtocolCheck = true;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var tls = await SecureProtocol.OpenAsync(vpn.Address, code, vpn.Address,
            new WireRequest("import", "", "2-3"), timeout.Token);
        var devlist = Import(); devlist[3] = 5;
        await tls.WriteAsync(devlist, timeout.Token);
        var one = new byte[1];
        Check(await tls.ReadAsync(one, timeout.Token) == 0, "A forbidden DEVLIST request received backend data.");
        // Closing the stream can reach the client before the server's catch logs the refusal.
        bool logged = false;
        for (var attempt = 0; attempt < 100 && !logged; attempt++)
        {
            lock (audit) logged = audit.Any(message => message.Contains("Only USB/IP import requests are permitted", StringComparison.Ordinal));
            if (!logged) await Task.Delay(20, timeout.Token);
        }
        Check(logged,
            "The server did not reject the DEVLIST operation at the USB/IP boundary.");
        allowProtocolCheck = false;
    });
    lock (audit) foreach (var message in audit) Console.WriteLine("TLS AUDIT " + message);
}

var simulationAddresses = SimulationTests.VpnAddresses();
bool backendFree; try { using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 3240); probe.Start(); backendFree = true; } catch (System.Net.Sockets.SocketException) { backendFree = false; }
if (simulationAddresses.Length < 2 || !backendFree)
{
    skipped += 8;
    Console.WriteLine("SKIP eight two-PC simulations: need two 26.x addresses on a Radmin-named interface and a free TCP 3240 (see HANDOFF.md).");
}
else
{
    var home = Directory.CreateTempSubdirectory("usb-relay-tests").FullName;
    Environment.SetEnvironmentVariable("UU_USB_HOME", home);
    try { await SimulationTests.RunAsync(Test, simulationAddresses); }
    finally { Directory.Delete(home, true); }
}

Console.WriteLine($"RESULT: {passed} passed; {failures.Count} failed; {skipped} skipped. Hardware passthrough was not tested.");
Environment.ExitCode = failures.Count == 0 ? 0 : 1;

internal sealed record FakeSetup : ISetupSource
{
    public string? HostEngine { get; init; }
    public string? ClientEngine { get; init; }
    public string[] Services { get; init; } = [];
    public string[] Tools { get; init; } = [];
    public bool HostListening { get; init; }
    public bool AndroidDriverStaged { get; init; }
    public (bool Installed, string? App) Radmin { get; init; }
    public bool ServiceUsable(string name) => Services.Contains(name);
    public bool ToolPresent(string name) => Tools.Contains(name);
}

/// <summary>Two connected loopback streams with a fixed one-way delay.</summary>
internal sealed class DelayedLink : IAsyncDisposable
{
    private readonly System.Net.Sockets.TcpClient[] _sockets;
    public Stream Left => _sockets[0].GetStream();
    public Stream Right => _sockets[3].GetStream();
    private DelayedLink(System.Net.Sockets.TcpClient[] sockets) => _sockets = sockets;
    public static async Task<DelayedLink> CreateAsync(TimeSpan delay, CancellationToken token)
    {
        async Task<(System.Net.Sockets.TcpClient, System.Net.Sockets.TcpClient)> Connected()
        {
            using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); listener.Start();
            var client = new System.Net.Sockets.TcpClient { NoDelay = true };
            await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
            var server = await listener.AcceptTcpClientAsync(token); server.NoDelay = true;
            return (client, server);
        }
        var (left, inner1) = await Connected(); var (inner2, right) = await Connected();
        async Task Forward(Stream from, Stream to)
        {
            var queue = System.Threading.Channels.Channel.CreateUnbounded<(long Due, byte[] Data)>();
            var writer = Task.Run(async () =>
            {
                await foreach (var item in queue.Reader.ReadAllAsync(token))
                { var wait = item.Due - Environment.TickCount64; if (wait > 0) await Task.Delay((int)wait, token); await to.WriteAsync(item.Data, token); }
            });
            var buffer = new byte[65536];
            try { int n; while ((n = await from.ReadAsync(buffer, token)) > 0) queue.Writer.TryWrite((Environment.TickCount64 + (long)delay.TotalMilliseconds, buffer[..n])); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
            queue.Writer.TryComplete();
            try { await writer; } catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
        _ = Forward(inner1.GetStream(), inner2.GetStream()); _ = Forward(inner2.GetStream(), inner1.GetStream());
        return new([left, inner1, inner2, right]);
    }
    public ValueTask DisposeAsync() { foreach (var s in _sockets) s.Dispose(); return ValueTask.CompletedTask; }
}

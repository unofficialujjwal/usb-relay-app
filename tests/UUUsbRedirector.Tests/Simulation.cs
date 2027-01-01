using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using UUUsbRedirector.Core;

/// <summary>
/// Stands in for usbipd.exe, its TCP 3240 service, usbip.exe and the kernel driver. Everything between them
/// (controllers, TLS, authorization, framing, tunnels) is the real product code. This is NOT a hardware test.
/// </summary>
internal sealed class FakeUsb : IAsyncDisposable
{
    internal sealed class Device(string busId, string instance) { public string BusId = busId, Instance = instance; public string? Guid; public string? Client; public bool Present = true; }
    internal sealed record Import(int Port, int Bridge, string BusId, TcpClient Socket);
    public readonly ConcurrentDictionary<string, Device> Devices = new();
    public readonly ConcurrentDictionary<int, Import> Imports = new();
    public readonly ConcurrentQueue<string> Commands = new();
    public volatile bool FailState;
    private readonly TcpListener _backend = new(IPAddress.Loopback, 3240);
    private readonly CancellationTokenSource _stop = new();
    private int _port;
    public FakeUsb()
    {
        _backend.Start(); _ = Task.Run(ServeAsync);
        Engine.RunOverride = RunAsync;
    }
    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested) { var socket = await _backend.AcceptTcpClientAsync(_stop.Token); _ = Task.Run(() => DeviceAsync(socket)); }
    }
    // Answers one import, then echoes every byte as the "USB device".
    private async Task DeviceAsync(TcpClient socket)
    {
        using (socket)
        {
            Device? device = null;
            try
            {
                var stream = socket.GetStream(); var header = new byte[40]; await stream.ReadExactlyAsync(header, _stop.Token);
                var found = Devices[Encoding.ASCII.GetString(header, 8, 32).TrimEnd('\0')];
                if (found.Client is not null || found.Guid is null) return; // Busy, like the real engine.
                device = found; device.Client = "127.0.0.1";
                await stream.WriteAsync(new byte[320], _stop.Token);
                await stream.CopyToAsync(stream, _stop.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException) { }
            finally { if (device is not null) device.Client = null; }
        }
    }
    private async Task<CommandResult> RunAsync(string tool, string[] args)
    {
        Commands.Enqueue(tool + " " + string.Join(' ', args));
        await Task.Yield();
        if (tool == "usbipd")
        {
            switch (args[0])
            {
                case "state":
                    if (FailState) throw new TimeoutException("simulated engine hang");
                    return new(0, JsonSerializer.Serialize(new { Devices = Devices.Values.Where(d => d.Present).Select(d => new {
                        d.BusId, ClientIPAddress = d.Client, Description = "Android " + d.BusId, InstanceId = d.Instance, PersistedGuid = d.Guid }) }));
                case "bind": Devices[args[2]].Guid = Guid.NewGuid().ToString(); return new(0, "");
                case "unbind":
                    foreach (var d in Devices.Values) if (d.Guid == args[2] || d.BusId == args[2]) d.Guid = null;
                    return new(0, "");
                default: return new(0, "");
            }
        }
        if (args[0] == "port")
        {
            foreach (var dead in Imports.Values.Where(i => Closed(i.Socket)).ToArray()) Imports.TryRemove(dead.Port, out _);
            return new(0, string.Join('\n', Imports.Values.Where(i => args.Length == 1 || i.Port == int.Parse(args[1]))
                .Select(i => $"Port {i.Port:00}: device in use\n   -> usbip://127.0.0.1:{i.Bridge}/{i.BusId}")));
        }
        if (args[0] == "detach") { if (Imports.TryRemove(int.Parse(args[2]), out var gone)) gone.Socket.Dispose(); return new(0, ""); }
        if (args.Contains("--stop")) return new(0, "");
        var bridge = int.Parse(args[1]); var bus = args[6];
        var client = new TcpClient(); await client.ConnectAsync(IPAddress.Loopback, bridge);
        var request = new byte[40]; request[0] = 1; request[1] = 0x11; request[2] = 0x80; request[3] = 3; Encoding.ASCII.GetBytes(bus).CopyTo(request, 8);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try { await client.GetStream().WriteAsync(request); await client.GetStream().ReadExactlyAsync(new byte[320], limit.Token); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { client.Dispose(); return new(1, "attach refused"); }
        var port = Interlocked.Increment(ref _port); Imports[port] = new(port, bridge, bus, client);
        return new(0, port.ToString());
    }
    private static bool Closed(TcpClient c) { try { return c.Client.Poll(0, SelectMode.SelectRead) && c.Client.Available == 0; } catch (Exception ex) when (ex is ObjectDisposedException or SocketException or NullReferenceException) { return true; } }
    /// <summary>Round-trips data through receiver bridge, TLS, host relay and the fake device.</summary>
    public async Task<bool> EchoAsync(string busId, int bytes = 200_000)
    {
        var stream = Imports.Values.Single(i => i.BusId == busId).Socket.GetStream();
        var sent = RandomNumberGenerator.GetBytes(bytes); var got = new byte[bytes];
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await Task.WhenAll(stream.WriteAsync(sent, limit.Token).AsTask(), stream.ReadExactlyAsync(got, limit.Token).AsTask());
        return sent.AsSpan().SequenceEqual(got);
    }
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel(); _backend.Stop(); Engine.RunOverride = null;
        foreach (var i in Imports.Values) i.Socket.Dispose();
        await Task.CompletedTask;
    }
}

/// <summary>A one-thread context like the WPF dispatcher.</summary>
internal sealed class SingleThreadContext : SynchronizationContext, IDisposable
{
    private readonly BlockingCollection<(SendOrPostCallback Work, object? State)> _queue = new();
    public SingleThreadContext()
    {
        new Thread(() => { SetSynchronizationContext(this); foreach (var (work, state) in _queue.GetConsumingEnumerable()) work(state); }) { IsBackground = true }.Start();
    }
    public override void Post(SendOrPostCallback d, object? state) { try { _queue.Add((d, state)); } catch (InvalidOperationException) { } }
    public Task<T> RunAsync<T>(Func<Task<T>> action)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(async _ => { try { done.SetResult(await action()); } catch (Exception ex) { done.SetException(ex); } }, null);
        return done.Task;
    }
    public Task RunAsync(Func<Task> action) => RunAsync(async () => { await action(); return true; });
    public void Dispose() => _queue.CompleteAdding();
}

internal static class SimulationTests
{
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    private static async Task Eventually(Func<Task<bool>> condition, string message, int seconds = 25)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < end) { if (await condition()) return; await Task.Delay(100); }
        throw new Exception(message);
    }
    public static string[] VpnAddresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus != OperationalStatus.Down && n.Name.Contains("Radmin", StringComparison.OrdinalIgnoreCase))
        .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address.ToString()).Where(ProtocolValidation.IsRadminAddress).ToArray();

    private sealed class Pair : IAsyncDisposable
    {
        public required FakeUsb Usb; public required ApplicationController Host, Receiver;
        public readonly ConcurrentQueue<string> Log = new();
        public static async Task<Pair> StartAsync(string[] ips, params string[] buses)
        {
            var usb = new FakeUsb();
            foreach (var bus in buses) usb.Devices[bus] = new(bus, $@"USB\VID_18D1&PID_4EE7\SER{bus}");
            var pair = new Pair { Usb = usb, Host = Create(ips[0]), Receiver = Create(ips[1]) };
            pair.Host.LogMessage += m => pair.Log.Enqueue("H " + m); pair.Receiver.LogMessage += m => pair.Log.Enqueue("R " + m);
            await pair.Host.StartSharingAsync(ips[1]);
            foreach (var bus in buses) await pair.Host.ShareDeviceAsync(bus);
            await pair.Receiver.BrowseRemoteAsync(ips[0], pair.Host.PairingCode);
            foreach (var bus in buses) await pair.Receiver.ConnectAsync(bus);
            return pair;
        }
        public async ValueTask DisposeAsync() { Usb.FailState = false; await Receiver.DisposeAsync(); await Host.DisposeAsync(); await Usb.DisposeAsync(); }
    }
    public static ApplicationController Create(string ip) => new(Identity(), () => new VpnInfo("Radmin VPN", ip), () => { });
    private static (X509Certificate2, string) Identity()
    {
        using var key = RSA.Create(2048);
        using var made = new CertificateRequest("CN=simulation", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        return (X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet), new string('A', 64));
    }

    public static async Task RunAsync(Func<string, Func<Task>, Task> test, string[] ips)
    {
        await test("simulation: revoking one device leaves the other connected and removes only its binding", async () =>
        {
            await using var pair = await Pair.StartAsync(ips, "1-1", "2-2");
            Check(await pair.Usb.EchoAsync("1-1") && await pair.Usb.EchoAsync("2-2"), "Data changed in transit.");
            var bridge = pair.Usb.Imports.Values.Single(i => i.BusId == "2-2");
            await pair.Host.UnshareDeviceAsync("1-1");
            Check(await pair.Usb.EchoAsync("2-2"), "The other device was interrupted.");
            Check(ReferenceEquals(bridge.Socket, pair.Usb.Imports.Values.Single(i => i.BusId == "2-2").Socket), "The other device was reconnected.");
            Check(pair.Usb.Devices["1-1"].Guid is null && pair.Usb.Devices["2-2"].Guid is not null, "Wrong driver binding was removed.");
            await Eventually(() => Task.FromResult(pair.Usb.Devices["1-1"].Client is null), "Revoked device is still in use.", 3);
        });
        await test("simulation: USB traffic does not depend on the UI thread", async () =>
        {
            using var ui = new SingleThreadContext();
            var pair = await ui.RunAsync(() => Pair.StartAsync(ips, "1-1"));
            using var release = new ManualResetEventSlim();
            ui.Post(_ => release.Wait(TimeSpan.FromSeconds(20)), null); // UI frozen, as during a modal redraw or slow handler.
            try { Check(await pair.Usb.EchoAsync("1-1"), "Data changed in transit."); }
            finally { release.Set(); await pair.DisposeAsync(); }
        });
        await test("simulation: engine failure while stopping still closes every remote session", async () =>
        {
            await using var pair = await Pair.StartAsync(ips, "1-1");
            pair.Usb.FailState = true;
            await pair.Host.StopSharingAsync();
            await Eventually(() => Task.FromResult(pair.Usb.Devices["1-1"].Client is null), "A session survived Stop sharing.", 3);
            using var probe = new TcpClient();
            var refused = false; try { await probe.ConnectAsync(ips[0], 39421); } catch (SocketException) { refused = true; }
            Check(refused, "The listener survived Stop sharing.");
        });
        await test("simulation: a new import replaces a stale connection of the same port", async () =>
        {
            await using var pair = await Pair.StartAsync(ips, "1-1");
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            // Same authenticated receiver asks again while the host still holds the old link.
            await using var tls = await SecureProtocol.OpenAsync(ips[0], pair.Host.PairingCode, ips[1], new WireRequest("import", "", "1-1"), limit.Token);
            var header = new byte[40]; header[0] = 1; header[1] = 0x11; header[2] = 0x80; header[3] = 3; Encoding.ASCII.GetBytes("1-1").CopyTo(header, 8);
            await tls.WriteAsync(header, limit.Token);
            await tls.ReadExactlyAsync(new byte[320], limit.Token);
            Check(pair.Log.Any(l => l.Contains("Replacing a stale connection")), "The stale session was not replaced.");
        });
        await test("simulation: receiver follows an Android mode change by itself", async () =>
        {
            await using var pair = await Pair.StartAsync(ips, "1-1");
            var device = pair.Usb.Devices["1-1"];
            device.Present = false; device.Client = null; // Phone reboots: the engine drops the client.
            foreach (var i in pair.Usb.Imports.Values) i.Socket.Dispose();
            await pair.Host.RefreshAsync(); await pair.Receiver.RefreshAsync();
            Check(pair.Receiver.Connections.Single().State != "Attached", "A lost import is still shown as attached.");
            await Eventually(async () => { await pair.Receiver.RefreshAsync(); return pair.Receiver.Connections.Single().State == "Waiting for device"; }, "A restarting phone was not recognized.", 15);
            Check(!pair.Log.Any(l => l.Contains("Reconnection attempt")), "A retry was used while the phone was away.");
            for (var i = 0; i < 4; i++)
            {
                await pair.Receiver.RefreshAsync();
                Check(pair.Receiver.Connections.Single().State == "Waiting for device", "The waiting state flickers.");
                await Task.Delay(1000);
            }
            Check(pair.Log.Count(l => l.Contains("left the host PC")) == 1 && pair.Log.Count(l => l.Contains("left USB")) == 1, "The reason must be logged once on each PC.");
            device.Instance = @"USB\VID_18D1&PID_D00D\SER1-1"; device.Guid = null; device.Present = true;
            await Eventually(async () => { await pair.Host.RefreshAsync(); await pair.Receiver.RefreshAsync(); return pair.Receiver.Connections.SingleOrDefault()?.State == "Attached"; },
                "The receiver did not reattach.");
            Check(await pair.Usb.EchoAsync("1-1"), "Data changed after reconnect.");
        });
        await test("simulation: an unreachable host is waited for without using up retries", async () =>
        {
            await using var pair = await Pair.StartAsync(ips, "1-1");
            await pair.Host.StopSharingAsync();
            await Eventually(async () => { await pair.Receiver.RefreshAsync(); return pair.Receiver.Connections.Single().State == "Waiting for host"; }, "Host loss was not recognized.", 12);
            Check(!pair.Log.Any(l => l.Contains("Reconnection attempt")), "A retry was used on an unreachable host.");
        });
        await test("simulation: receiver keeps working when its own host engine fails", async () =>
        {
            await using var pair = await Pair.StartAsync(ips, "1-1");
            pair.Usb.FailState = true;
            var reported = false; try { await pair.Receiver.RefreshAsync(); } catch (IOException) { reported = true; }
            Check(reported, "Engine failure was hidden.");
            Check(pair.Receiver.Connections.Single() is { State: "Attached", LatencyMs: not null } || pair.Usb.Commands.Any(c => c == "usbip port"), "Received devices were not maintained.");
        });
        await test("simulation: bindings of an interrupted session are removed at next start", async () =>
        {
            await using var usb = new FakeUsb();
            var guid = Guid.NewGuid().ToString(); usb.Devices["1-1"] = new("1-1", @"USB\VID_18D1&PID_4EE7\X") { Guid = guid };
            usb.Devices["2-2"] = new("2-2", @"USB\VID_18D1&PID_4EE7\Y") { Guid = Guid.NewGuid().ToString() };
            Storage.SaveBindings([guid]);
            await using var next = Create(ips[0]); await next.RefreshAsync();
            Check(usb.Devices["1-1"].Guid is null, "Leftover binding was kept.");
            Check(usb.Devices["2-2"].Guid is not null, "A binding made by another program was removed.");
            Check(Storage.LoadBindings().Length == 0, "Recovery list was not cleared.");
        });
    }
}

namespace UUUsbRedirector.Core;

public sealed record VpnInfo(string Name, string Address);
public sealed record LocalUsbDevice(string BusId, string Description, string HardwareId,
    string InstanceId, bool IsShared, string ClientAddress)
{
    public string PersistedGuid { get; init; } = "";
}
public sealed record RemoteUsbDevice(string BusId, string Description, string HardwareId, bool IsConnected) { public string? Serial { get; init; } }
public sealed record PeerInfo(string Name, string Address);
public sealed record ConnectionInfo(string BusId, string Description, string State, string Host, long? LatencyMs);
internal sealed record WireRequest(string Action, string Token, string? BusId = null, int Window = 0);
internal sealed record WireResponse(bool Success, string? Error = null, RemoteUsbDevice[]? Devices = null, string? SessionToken = null, int Window = 0);
public sealed record UsbInvitation(string Host, string Name, string BusId, string Device, string Pin, string Nonce, DateTime ExpiresUtc);

public static class ProtocolValidation
{
    public static bool IsBusId(string value) => System.Text.RegularExpressions.Regex.IsMatch(value, @"\A[1-9][0-9]?-[1-9][0-9]?\z");
    public static bool IsRadminAddress(string value) => System.Net.IPAddress.TryParse(value, out var ip)
        && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && ip.GetAddressBytes()[0] == 26;

    /// <summary>Device metadata comes from another PC: drop malformed or duplicate ports and never pass null or control text to the UI.</summary>
    internal static RemoteUsbDevice[] SanitizeDevices(RemoteUsbDevice?[]? devices)
    {
        static string Clean(string? value, int limit) => new((value ?? "").Where(c => !char.IsControl(c)).Take(limit).ToArray());
        return (devices ?? []).Where(d => d?.BusId is not null && IsBusId(d.BusId)).Select(d => d!).DistinctBy(d => d.BusId).Take(128)
            .Select(d => d with
            {
                Description = Clean(d.Description, 160) is { Length: > 0 } text ? text : "USB device",
                HardwareId = Clean(d.HardwareId, 32),
                Serial = d.Serial is null ? null : Clean(d.Serial, 128)
            }).ToArray();
    }
    public static string ValidateImport(ReadOnlySpan<byte> packet, string expectedBusId)
    {
        if (packet.Length != 40 || System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(packet) != 0x0111
            || System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(packet[2..]) != 0x8003
            || System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(packet[4..]) != 0)
            throw new System.Security.SecurityException("Only USB/IP import requests are permitted.");
        var body = packet[8..];
        var end = body.IndexOf((byte)0);
        if (end < 1) throw new System.Security.SecurityException("Invalid USB/IP bus identifier.");
        var bus = System.Text.Encoding.ASCII.GetString(body[..end]);
        if (!IsBusId(bus) || !string.Equals(bus, expectedBusId, StringComparison.Ordinal))
            throw new System.Security.SecurityException("The USB port was not authorized for this connection.");
        return bus;
    }
}

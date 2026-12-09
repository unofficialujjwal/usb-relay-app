using System.Runtime.InteropServices;
using System.Text;
using UUUsbRedirector.Core;

namespace UUUsbRedirector.App;

// PnP metadata only. Never opens a WinUSB handle or starts adb/fastboot.
internal static class PassiveAndroidStatus
{
    private const uint DnStarted = 0x00000008, DnHasProblem = 0x00000400;
    private const uint CmDrpService = 5;
    internal static string? Inspect(RemoteUsbDevice device)
    {
        var ids = device.HardwareId.Split(':');
        if (ids.Length != 2 || ids.Any(x => x.Length != 4 || !x.All(Uri.IsHexDigit))) return null;
        if (string.IsNullOrWhiteSpace(device.Serial) || device.Serial.Length > 128 || device.Serial.Any(c => !char.IsLetterOrDigit(c) && c != '-' && c != '_')) return null;
        var instance = $"USB\\VID_{ids[0]}&PID_{ids[1]}\\{device.Serial}";
        if (CM_Locate_DevNodeW(out uint node, instance, 0) != 0) return null;
        uint parent = node;
        bool virtualDevice = false;
        for (int i = 0; i < 8 && CM_Get_Parent(out parent, parent, 0) == 0; i++)
        {
            if (string.Equals(Service(parent), "usbip2_ude", StringComparison.OrdinalIgnoreCase))
            { virtualDevice = true; break; }
        }
        if (!virtualDevice) return null;
        if (CM_Get_DevNode_Status(out uint status, out uint problem, node, 0) != 0) return null;
        if (problem != 0 || (status & DnHasProblem) != 0 || (status & DnStarted) == 0)
            return $"USB driver not ready (code {problem})";
        if (ids[1].Equals("D00D", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Service(node), "WinUSB", StringComparison.OrdinalIgnoreCase))
            return "Fastboot driver detected · command untested";
        return "USB driver detected · command untested";
    }
    private static string? Service(uint node)
    {
        byte[] buffer = new byte[1024];
        uint length = (uint)buffer.Length;
        if (CM_Get_DevNode_Registry_PropertyW(node, CmDrpService, out _, buffer, ref length, 0) != 0 || length > buffer.Length)
            return null;
        return Encoding.Unicode.GetString(buffer, 0, (int)length).TrimEnd('\0');
    }
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Locate_DevNodeW(out uint node, string instance, uint flags);
    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_Parent(out uint parent, uint node, uint flags);
    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint node, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_Registry_PropertyW(uint node, uint property, out uint type, [Out] byte[] buffer, ref uint length, uint flags);
}

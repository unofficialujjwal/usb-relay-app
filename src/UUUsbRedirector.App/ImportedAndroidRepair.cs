using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using UUUsbRedirector.Core;

namespace UUUsbRedirector.App;

internal static class ImportedAndroidRepair
{
    internal sealed record Target(string InstanceId, uint Problem, string Kind);
    private const uint CrSuccess = 0;
    private const uint CmDrpCompatibleIds = 3, CmDrpService = 5;
    private static readonly Regex InstancePattern = new(
        @"\AUSB\\VID_[0-9A-F]{4}&PID_[0-9A-F]{4}(?:&MI_[0-9A-F]{2})?\\[A-Za-z0-9&_.-]{1,180}\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static bool Virtual(uint node)
    {
        for (int i = 0; i < 8 && CM_Get_Parent(out node, node, 0) == CrSuccess; i++)
            if (Property(node, CmDrpService).Equals("usbip2_ude", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
    private static string Kind(uint node)
    {
        var ids = Property(node, CmDrpCompatibleIds).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (ids.Any(x => x.Equals(@"USB\Class_FF&SubClass_42&Prot_03", StringComparison.OrdinalIgnoreCase))) return "Fastboot";
        if (ids.Any(x => x.Equals(@"USB\Class_FF&SubClass_42&Prot_01", StringComparison.OrdinalIgnoreCase))) return "ADB";
        return "";
    }
    private static string Property(uint node, uint property)
    {
        byte[] buffer = new byte[8192]; uint size = (uint)buffer.Length;
        return CM_Get_DevNode_Registry_PropertyW(node, property, out _, buffer, ref size, 0) == CrSuccess && size <= buffer.Length
            ? Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0') : "";
    }
    private static string Instance(uint node)
    {
        var b = new StringBuilder(512);
        return CM_Get_Device_IDW(node, b, b.Capacity, 0) == CrSuccess ? b.ToString() : "";
    }
    internal static Target? Inspect(RemoteUsbDevice device)
    {
        var ids = device.HardwareId.Split(':');
        if (ids.Length != 2 || ids.Any(x => x.Length != 4 || !x.All(Uri.IsHexDigit))) return null;
        if (string.IsNullOrWhiteSpace(device.Serial) || device.Serial.Length > 128 ||
            device.Serial.Any(c => !char.IsLetterOrDigit(c) && c != '-' && c != '_')) return null;
        var id = $@"USB\VID_{ids[0]}&PID_{ids[1]}\{device.Serial}";
        if (CM_Locate_DevNodeW(out uint root, id, 0) != CrSuccess || !Virtual(root)) return null;
        // Never choose a device by VID/PID alone. Composite interfaces must be descendants
        // of this exact imported device, and advertise the Android USB protocol class.
        var targets = new List<Target>();
        void Visit(uint node, int depth)
        {
            if (depth > 4 || targets.Count > 8) return;
            string kind = Kind(node), instance = Instance(node);
            if (kind.Length != 0 && InstancePattern.IsMatch(instance) &&
                CM_Get_DevNode_Status(out _, out uint problem, node, 0) == CrSuccess)
                targets.Add(new(instance, problem, kind));
            if (CM_Get_Child(out uint child, node, 0) == CrSuccess)
            {
                for (int i = 0; i < 32; i++)
                {
                    Visit(child, depth + 1);
                    if (CM_Get_Sibling(out child, child, 0) != CrSuccess) break;
                }
            }
        }
        Visit(root, 0);
        var missing = targets.Where(t => t.Problem == 28).ToArray();
        if (missing.Length == 1) return missing[0];
        return missing.Length == 0 && targets.Count == 1 ? targets[0] : null;
    }

    private static string InstalledDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "UU USB Redirector", "app");
    private static bool IsProtectedInstallation =>
        string.Equals(Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\'), InstalledDirectory, StringComparison.OrdinalIgnoreCase)
        && !new DirectoryInfo(InstalledDirectory).Attributes.HasFlag(FileAttributes.ReparsePoint)
        && !new DirectoryInfo(Path.GetDirectoryName(InstalledDirectory)!).Attributes.HasFlag(FileAttributes.ReparsePoint);
    internal static async Task<string> RepairAsync(Target target)
    {
        if (!IsProtectedInstallation) return "Install USB Relay normally to enable automatic driver repair";
        try
        {
            if (new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
            {
                int code = await Task.Run(() => RunElevated(target.InstanceId));
                return RepairResult(code);
            }
            var info = new ProcessStartInfo(Path.Combine(InstalledDirectory, "UUUsbRedirector.exe"))
                { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            info.ArgumentList.Add("--repair-imported-android");
            info.ArgumentList.Add(target.InstanceId);
            using var p = Process.Start(info);
            if (p is null) return "Driver repair did not start";
            // Do not kill Windows while it is applying a driver.
            await p.WaitForExitAsync();
            return RepairResult(p.ExitCode);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return "Driver repair requires administrator approval"; }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException)
        { return "Driver repair could not start: " + ex.Message; }
    }

    private static string RepairResult(int code) => code switch
            {
                0 => "Driver installed - checking device",
                10 => "Device no longer needs repair",
                20 => "No compatible driver found - install signed OEM driver",
                30 => "Driver installed - Windows restart required",
                _ => $"Driver repair failed ({code}) - check Device Manager"
            };

    internal static int RunElevated(string instance)
    {
        if (!IsProtectedInstallation || !InstancePattern.IsMatch(instance) ||
            !new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)) return 40;
        if (CM_Locate_DevNodeW(out uint node, instance, 0) != CrSuccess || !Virtual(node) || Kind(node).Length == 0) return 40;
        if (CM_Get_DevNode_Status(out _, out uint problem, node, 0) != CrSuccess || problem != 28) return 10;
        // Stage only the pinned official package if it is already installed locally.
        // Never force an INF or modify it. Windows picks the highest-ranked compatible driver.
        var dir = Path.Combine(InstalledDirectory, "android", "usb_driver");
        var inf = Path.Combine(dir, "android_winusb.inf");
        var cat = Path.Combine(dir, "androidwinusba64.cat");
        try
        {
            bool verified = File.Exists(inf) && File.Exists(cat) &&
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(inf))) == "CD1EBE134E3ACE2B0C20B16CE62CA8369B1C80F497D6FA584F38DFBFC0A65ADE" &&
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(cat))) == "F099CDF89446B006ECDEC9B81B79A6BC1F5EF6FB014578DAA88D01FE5AADD90A";
            if (verified)
            {
                var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "pnputil.exe"))
                    { UseShellExecute = false, CreateNoWindow = true };
                start.ArgumentList.Add("/add-driver"); start.ArgumentList.Add(inf);
                // No /install: do not change all matching physical devices.
                using var stage = Process.Start(start);
                stage?.WaitForExit();
            }
            // Revalidate after staging in case the remote device disappeared.
            if (CM_Locate_DevNodeW(out node, instance, 0) != CrSuccess || !Virtual(node) || Kind(node).Length == 0) return 40;
            if (CM_Get_DevNode_Status(out _, out problem, node, 0) != CrSuccess || problem != 28) return 10;
            var set = SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
            if (set == new IntPtr(-1)) return 41;
            try
            {
                var data = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                if (!SetupDiOpenDeviceInfoW(set, instance, IntPtr.Zero, 0, ref data)) return 41;
                if (!DiInstallDevice(IntPtr.Zero, set, ref data, IntPtr.Zero, 0, out bool reboot)) return 20;
                if (reboot) return 30;
                if (CM_Locate_DevNodeW(out node, instance, 0) != CrSuccess ||
                    CM_Get_DevNode_Status(out _, out problem, node, 0) != CrSuccess) return 41;
                return problem == 0 ? 0 : 20;
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
        }
        catch (Exception) { return 41; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA { public uint cbSize; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Locate_DevNodeW(out uint node, string instance, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern uint CM_Get_Parent(out uint parent, uint node, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern uint CM_Get_Child(out uint child, uint node, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern uint CM_Get_Sibling(out uint sibling, uint node, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint node, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_IDW(uint node, StringBuilder buffer, int size, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_Registry_PropertyW(uint node, uint property, out uint type, [Out] byte[] buffer, ref uint size, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr classGuid, IntPtr parent);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiOpenDeviceInfoW(IntPtr set, string instance, IntPtr parent, uint flags, ref SP_DEVINFO_DATA data);
    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("newdev.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DiInstallDevice(IntPtr parent, IntPtr set, ref SP_DEVINFO_DATA data, IntPtr driver, uint flags, [MarshalAs(UnmanagedType.Bool)] out bool reboot);
}

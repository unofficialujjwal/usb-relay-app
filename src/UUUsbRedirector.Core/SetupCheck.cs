using System.Net.NetworkInformation;
using Microsoft.Win32;

namespace UUUsbRedirector.Core;

public enum SetupState { Ready, Missing, Damaged, Stopped }

/// <summary>What is installed on this PC. Read-only: a check never starts a tool, driver or service.</summary>
public sealed record SetupStatus(bool RadminInstalled, string? RadminApp, SetupState Sharing, SetupState Receiving,
    bool Adb, bool Fastboot, bool AndroidDriver)
{
    public bool UsbReady => Sharing == SetupState.Ready && Receiving == SetupState.Ready;
    public bool AndroidReady => Adb && Fastboot && AndroidDriver;
    public bool DriversReady => UsbReady && AndroidReady;
}

/// <summary>The few facts about Windows that the check needs, replaceable in tests.</summary>
public interface ISetupSource
{
    string? HostEngine { get; }
    string? ClientEngine { get; }
    /// <summary>True when the kernel driver or service is registered and not disabled.</summary>
    bool ServiceUsable(string name);
    bool HostListening { get; }
    bool ToolPresent(string name);
    bool AndroidDriverStaged { get; }
    (bool Installed, string? App) Radmin { get; }
}

public static class SetupCheck
{
    public const string RadminDownloadPage = "https://www.radmin-vpn.com/";
    public static SetupStatus Inspect() => Inspect(new WindowsSetupSource());
    public static SetupStatus Inspect(ISetupSource source)
    {
        // An executable without its kernel driver looks installed but fails on the first device.
        var sharing = source.HostEngine is null ? SetupState.Missing
            : !source.ServiceUsable("VBoxUSBMon") || !source.ServiceUsable("usbipd") ? SetupState.Damaged
            : source.HostListening ? SetupState.Ready : SetupState.Stopped;
        var receiving = source.ClientEngine is null ? SetupState.Missing
            : source.ServiceUsable("usbip2_ude") && source.ServiceUsable("usbip2_filter") ? SetupState.Ready : SetupState.Damaged;
        var (radmin, app) = source.Radmin;
        return new(radmin, app, sharing, receiving, source.ToolPresent("adb"), source.ToolPresent("fastboot"), source.AndroidDriverStaged);
    }
}

internal sealed class WindowsSetupSource : ISetupSource
{
    public string? HostEngine => Engine.FindHost();
    public string? ClientEngine => Engine.FindClient();
    public bool ServiceUsable(string name)
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name);
        return key is not null && key.GetValue("Start") is not 4; // 4 = disabled
    }
    // The usbipd service owns this port; no elevated query or helper process is needed.
    public bool HostListening => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == 3240);
    // Looking at PATH is safe here: files are only checked for existence, never started from it.
    public bool ToolPresent(string name) => Engine.FindAndroidTool(name) is not null
        || (Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine) + ";" + Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User))
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(folder => File.Exists(Path.Combine(folder.Trim('"'), name + ".exe")));
    public bool AndroidDriverStaged
    {
        get
        {
            var store = Path.Combine(Environment.SystemDirectory, "DriverStore", "FileRepository");
            return Directory.Exists(store) && Directory.EnumerateDirectories(store, "android_winusb.inf_amd64_*").Any();
        }
    }
    public (bool Installed, string? App) Radmin
    {
        get
        {
            var folders = new List<string> { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Radmin VPN"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Radmin VPN") };
            var registered = false;
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var list = machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                foreach (var name in list?.GetSubKeyNames() ?? [])
                {
                    using var product = list!.OpenSubKey(name);
                    if (product?.GetValue("DisplayName") is not string title || !title.StartsWith("Radmin VPN", StringComparison.OrdinalIgnoreCase)) continue;
                    registered = true;
                    if (product.GetValue("InstallLocation") is string folder && folder.Length > 0) folders.Insert(0, folder.Trim('"'));
                }
            }
            var app = folders.Select(f => Path.Combine(f, "RvRvpnGui.exe")).FirstOrDefault(File.Exists);
            return (registered || app is not null, app);
        }
    }
}

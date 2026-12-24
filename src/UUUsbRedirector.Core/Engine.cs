using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace UUUsbRedirector.Core;

public sealed record CommandResult(int ExitCode, string Output);
public static class Engine
{
    /// <summary>Test seam: replaces the external usbipd/usbip executables. Never set by the application.</summary>
    internal static Func<string, string[], Task<CommandResult>>? RunOverride { get; set; }
    private static string? Registered(string name)
    {
        var path = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\UU USB Redirector", name, null) as string;
        return path is not null && File.Exists(path) ? path : null;
    }
    private static bool Elevated => new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    public static string? FindHost() => RunOverride is not null ? "usbipd" : Elevated ? Registered("EngineHostPath") : Find("usbipd.exe", new[] {
        Registered("EngineHostPath") ?? "",
        Path.Combine(Storage.Root, "drivers", "usbipd-win", "usbipd.exe"),
        Path.Combine(AppContext.BaseDirectory, "engines", "usbipd", "usbipd.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "usbipd-win", "usbipd.exe") });
    public static string? FindClient() => RunOverride is not null ? "usbip" : Elevated ? Registered("EngineClientPath") : Find("usbip.exe", new[] {
        Registered("EngineClientPath") ?? "",
        Path.Combine(Storage.Root, "drivers", "USBip", "usbip.exe"),
        Path.Combine(AppContext.BaseDirectory, "engines", "USBip", "usbip.exe"),
        Path.Combine(AppContext.BaseDirectory, "engines", "USBip", "bin", "usbip.exe"),
        Path.Combine(Storage.Root, "app", "engines", "USBip", "usbip.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "USBip", "usbip.exe") });
    private static string? Find(string filename, IEnumerable<string> candidates)
    {
        foreach (var path in candidates) if (File.Exists(path)) return path;
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        { try { var path = Path.Combine(directory, filename); if (File.Exists(path)) return path; } catch (ArgumentException) { } }
        return null;
    }
    /// <summary>Finds adb/fastboot in installed locations only. This process is elevated, so it must not search PATH.</summary>
    public static string? FindAndroidTool(string name)
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return new[] { Path.Combine(AppContext.BaseDirectory, "platform-tools"),
                Path.Combine(programFiles, "Android-Platform-Tools"), Path.Combine(programFiles, "Android", "platform-tools") }
            .Select(folder => Path.Combine(folder, name + ".exe")).FirstOrDefault(File.Exists);
    }
    public static async Task MutateHostAsync(params string[] arguments)
    {
        var executable = FindHost() ?? throw new FileNotFoundException("Install the bundled USB/IP host driver first.");
        // Detect the engine's own incompatibility warning before elevation or binding.
        // Never silently force a driver replacement.
        if (arguments.Length > 0 && arguments[0] == "bind")
        {
            var check = await RunAsync(executable, ["list"]);
            if (check.ExitCode != 0) throw new IOException("USB/IP host check failed: " + check.Output);
            if (check.Output.Contains("USBPcap", StringComparison.OrdinalIgnoreCase)
                && check.Output.Contains("incompatible", StringComparison.OrdinalIgnoreCase))
                throw new IOException("USBPcap is installed on this host and usbipd reports it as incompatible. Normal USB binding is blocked. Remove the USBPcap component through its original installer if you no longer need USB capture, restart Windows, then retry. No USB driver has been force-replaced.");
        }
        var administrator = RunOverride is not null || new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        if (administrator)
        {
            var result = await RunAsync(executable, arguments);
            if (result.ExitCode != 0) throw new IOException(result.Output);
            return;
        }
        var start = new ProcessStartInfo(executable) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("The elevated driver utility did not start.");
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new IOException($"USB/IP driver operation failed (exit {process.ExitCode}). Check elevation and the driver logs.");
    }
    public static async Task<CommandResult> RunAsync(string executable, IEnumerable<string> arguments, int timeoutSeconds = 15,
        CancellationToken cancellationToken = default)
    {
        if (RunOverride is { } run) return await run(executable, arguments.ToArray());
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(executable))! };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new IOException("The driver utility could not be started.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            return new(process.ExitCode, ((await stdout) + "\n" + (await stderr)).Trim());
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
            cancellationToken.ThrowIfCancellationRequested(); // Shutdown is not a slow driver utility.
            throw new TimeoutException($"{Path.GetFileName(executable)} did not finish in time.");
        }
    }
    public static IReadOnlyList<LocalUsbDevice> ParseState(string json)
    {
        using var document = JsonDocument.Parse(json);
        var list = new List<LocalUsbDevice>();
        foreach (var device in document.RootElement.GetProperty("Devices").EnumerateArray())
        {
            string Get(string key) => device.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
            var bus = Get("BusId"); if (!ProtocolValidation.IsBusId(bus)) continue;
            var instance = Get("InstanceId");
            var hardware = Regex.Match(instance, @"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase);
            list.Add(new(bus, Get("Description"), hardware.Success ? $"{hardware.Groups[1].Value}:{hardware.Groups[2].Value}" : "",
                instance, !string.IsNullOrEmpty(Get("PersistedGuid")), Get("ClientIPAddress")) { PersistedGuid = Get("PersistedGuid") });
        }
        return list;
    }
    public static async Task<IReadOnlyList<LocalUsbDevice>> GetLocalDevicesAsync(CancellationToken token = default)
    {
        var path = FindHost(); if (path is null) return [];
        var result = await RunAsync(path, ["state"], cancellationToken: token);
        if (result.ExitCode != 0) throw new IOException(result.Output);
        return ParseState(result.Output);
    }
}

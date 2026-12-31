using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using Path = System.IO.Path;

namespace UUUsbRedirector.Setup;

/// <summary>The same window as uninstaller. Inno Setup's own uninstaller does the work without showing anything.</summary>
public partial class SetupWindow
{
    // Numbers shared with installer/UUUsbRedirector.iss.
    private const int PhaseClosing = 11, PhaseRemoving = 12, PhaseRemoved = 13;
    private readonly bool _uninstall;

    private void PrepareUninstall()
    {
        Title = TitleText.Text = "Uninstall USB Relay";
        RemoveText.Text = $"Version {_installed} is installed in {_location}.";
        PrimaryAction.Background = Paint("#C2414D");
        PrimaryAction.BorderBrush = Paint("#E58088");
        if (_installed is null) ShowFailure("USB Relay is not installed on this PC.");
        else Show(Page.Remove);
    }

    private void InstalledApps_Click(object sender, RoutedEventArgs e) => Open("ms-settings:appsfeatures");

    private static string? ReadUninstallKey(string name)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(UninstallKey);
        return key?.GetValue(name) as string;
    }

    private async Task UninstallAsync()
    {
        // The quiet command still names Inno Setup's uninstaller; the normal one names this window.
        var package = ReadUninstallKey("QuietUninstallString")?.Split('"').ElementAtOrDefault(1);
        if (package is null || !File.Exists(package))
        {
            ShowFailure("The uninstaller is missing. Install USB Relay again, then uninstall it.");
            return;
        }
        _phase = _failedPhase = _failedCode = 0;
        ResetProgress("Uninstalling USB Relay", "Close USB Relay", "Remove the app and its firewall rules");
        Show(Page.Working);
        var start = new ProcessStartInfo(package, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG /NOTIFY=" + new WindowInteropHelper(this).Handle.ToInt64())
            { UseShellExecute = true, WorkingDirectory = Path.GetTempPath() };
        var code = 0;
        try
        {
            code = await Task.Run(() => { using var process = Process.Start(start); process?.WaitForExit(); return process?.ExitCode ?? 0; });
            // The uninstaller continues from a copy of itself, so its first process is not proof that it finished.
            for (var i = 0; i < 240 && _phase is PhaseClosing or PhaseRemoving && _failedPhase == 0 && ReadUninstallKey("DisplayVersion") is not null; i++) await Task.Delay(500);
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223) { }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException) { ShowFailure(error.Message); return; }

        if (_failedPhase == PhaseClosing) ShowFailure("USB Relay could not be closed, so nothing was removed. Quit it from its tray icon and try again.");
        else if (ReadUninstallKey("DisplayVersion") is null) ShowRemoved();
        else if (_phase == 0)
        {
            Show(Page.Remove);
            RemoveError.Text = "Permission was not given, so nothing was removed.";
            RemoveError.Visibility = Visibility.Visible;
        }
        else ShowFailure($"Uninstalling stopped before it finished (code {code}). Restart Windows and try again.");
    }

    private void EnterUninstallPhase(int phase)
    {
        _phase = phase;
        switch (phase)
        {
            case PhaseClosing: WorkText.Text = "Closing USB Relay…"; Mark(0); MoveBar(.25, 4000); break;
            case PhaseRemoving: WorkText.Text = "Removing files…"; Mark(1); MoveBar(.9, 15000); break;
            case PhaseRemoved: WorkText.Text = "Finishing…"; MoveBar(.97, 600); break;
        }
    }

    private void ShowRemoved()
    {
        ExitCode = 0;
        PrimaryAction.ClearValue(BackgroundProperty); // Nothing left to warn about.
        PrimaryAction.ClearValue(BorderBrushProperty);
        ShowResult("#34C77B", "M 23,37 L 32,46 L 50,27");
        WorkTitle.Text = "USB Relay is uninstalled";
        WorkText.Text = File.Exists(Path.Combine(_location, AppExe))
            ? "Some files were in use and are still in " + _location + "."
            : "Your settings and the USB drivers are still on this PC.";
        Show(Page.Done);
        Activate();
    }

    // ---- Running from a copy: a program cannot be deleted while it runs ------------------------------------

    /// <summary>Starts a copy from the temporary folder, so that the uninstaller can delete the installed file.</summary>
    internal static void StartUninstallCopy()
    {
        var folder = Path.Combine(Path.GetTempPath(), "USB-Relay-Uninstall-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var copy = Path.Combine(folder, "Uninstall.exe");
        File.Copy(Assembly.GetExecutingAssembly().Location, copy);
        Process.Start(new ProcessStartInfo(copy, "/COPY") { UseShellExecute = false, WorkingDirectory = Path.GetTempPath() })?.Dispose();
    }

    /// <summary>Removes that copy a moment after this process has ended.</summary>
    internal static void DeleteUninstallCopy()
    {
        var folder = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
        if (!Path.GetFileName(folder).StartsWith("USB-Relay-Uninstall-", StringComparison.Ordinal)) return;
        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/d /c ping -n 3 127.0.0.1 >nul & rd /s /q \"{folder}\"")
                { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetTempPath() })?.Dispose();
        }
        catch (Win32Exception) { }
    }
}

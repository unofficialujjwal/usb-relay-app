using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;

namespace UUUsbRedirector.Setup;

/// <summary>The embedded Inno Setup package. It elevates itself, installs, and registers the uninstaller.</summary>
internal sealed class Engine : IDisposable
{
    private readonly string _folder;
    private readonly string _path;
    private readonly FileStream _lock;

    private Engine(string folder, string path)
    {
        _folder = folder;
        _path = path;
        // Held open so that nothing can replace the file between extraction and the administrator prompt.
        _lock = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    public static Engine Extract()
    {
        using var source = Assembly.GetExecutingAssembly().GetManifestResourceStream("engine")
            ?? throw new InvalidOperationException("This setup file is incomplete. Download it again.");
        var folder = Path.Combine(Path.GetTempPath(), "USB-Relay-Setup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "USB-Relay-Package.exe");
            using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) source.CopyTo(target, 1 << 20);
            return new Engine(folder, path);
        }
        catch { TryDelete(folder); throw; }
    }

    public int Run(IEnumerable<string> arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(_path, string.Join(" ", arguments.Select(Quote))) { UseShellExecute = false })
            ?? throw new InvalidOperationException("The installation package could not be started.");
        process.WaitForExit();
        return process.ExitCode;
    }

    // Inno Setup reads quotes like Delphi does: a backslash before a quote is not an escape.
    private static string Quote(string value) => value.IndexOfAny(new[] { ' ', '\t' }) < 0 ? value : "\"" + value + "\"";

    private static void TryDelete(string folder)
    {
        try { Directory.Delete(folder, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        _lock.Dispose();
        TryDelete(_folder);
    }
}

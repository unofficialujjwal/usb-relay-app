using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

namespace UUUsbRedirector.Setup;

/// <summary>Finds out why setup cannot run, instead of guessing from an exit code.</summary>
internal static class Diagnosis
{
    /// <summary>The package writes its log only after Windows gave it administrator rights.</summary>
    public static bool WasElevated(string log) => File.Exists(log);

    /// <summary>The message that Inno Setup would have shown, if it had not been told to stay silent.</summary>
    public static string? SuppressedMessage(string log)
    {
        try
        {
            using var reader = new StreamReader(new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            var lines = reader.ReadToEnd().Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
            var start = Array.FindLastIndex(lines, line => line.Contains("for suppressed message box"));
            if (start < 0) return null;
            // Continuation lines have no time stamp and are indented.
            var text = string.Join(" ", lines.Skip(start + 1).TakeWhile(line => line.StartsWith("   ")).Select(line => line.Trim()));
            return text.Length > 0 ? text : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The driver step refuses to run without Windows Firewall, because USB/IP itself has no password.</summary>
    public static bool IsFirewallOff()
    {
        object? policy = null;
        try
        {
            var type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            if (type is null) return false;
            policy = Activator.CreateInstance(type);
            // Domain, private and public.
            return new[] { 1, 2, 4 }.Any(profile => type.InvokeMember("FirewallEnabled", BindingFlags.GetProperty, null, policy, new object[] { profile }) is false);
        }
        // Unknown is not off; the driver step checks again.
        catch (Exception error) when (error is COMException or TargetInvocationException or InvalidCastException or MissingMethodException or UnauthorizedAccessException or NotImplementedException) { return false; }
        finally { if (policy is not null && Marshal.IsComObject(policy)) Marshal.FinalReleaseComObject(policy); }
    }
}

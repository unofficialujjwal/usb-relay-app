using System.Runtime.InteropServices;

namespace UUUsbRedirector.Core;

internal static class FirewallSafety
{
    /// <summary>Returns a warning when the inbound allow rules are bound to a different executable.
    /// Inbound TCP 39421/UDP 39422 is then silently blocked and invitations/accept time out.</summary>
    public static string? AppRuleMismatch(string? currentExecutable)
    {
        if (string.IsNullOrEmpty(currentExecutable)) return null;
        var type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2"); if (type is null) return null;
        object? instance = null, rulesObject = null;
        try
        {
            instance = Activator.CreateInstance(type)!; dynamic policy = instance;
            rulesObject = policy.Rules; dynamic rules = rulesObject;
            foreach (var name in new[] { "UU USB Redirector - authorized Radmin TLS", "UU USB Redirector - Radmin discovery" })
            {
                object? ruleObject = null;
                try
                {
                    try { ruleObject = rules.Item(name); }
                    catch (COMException) { return $"Firewall rule '{name}' is missing. Run Driver setup, otherwise the other PC cannot reach this one."; }
                    dynamic rule = ruleObject;
                    string? program = rule.ApplicationName;
                    if (!(bool)rule.Enabled) return $"Firewall rule '{name}' is disabled. Run Driver setup.";
                    if (!string.IsNullOrEmpty(program) && !string.Equals(Path.GetFullPath(program), Path.GetFullPath(currentExecutable), StringComparison.OrdinalIgnoreCase))
                        return $"Firewall rule '{name}' only allows {program}, but this copy runs from {currentExecutable}. Incoming requests will be blocked; run Driver setup from this copy or use the installed app.";
                }
                finally { if (ruleObject is not null) Marshal.FinalReleaseComObject(ruleObject); }
            }
            return null;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return null; }
        finally
        {
            if (rulesObject is not null) Marshal.FinalReleaseComObject(rulesObject);
            if (instance is not null) Marshal.FinalReleaseComObject(instance);
        }
    }
    public static void Verify()
    {
        var type = Type.GetTypeFromProgID("HNetCfg.FwPolicy2") ?? throw new IOException("Windows Firewall is unavailable.");
        object? instance = null;
        object? rulesObject = null;
        object? ruleObject = null;
        try
        {
            instance = Activator.CreateInstance(type)!;
            dynamic policy = instance;
            foreach (var profile in new[] { 1, 2, 4 })
                if (!(bool)policy.FirewallEnabled[profile]) throw new IOException("Enable Windows Firewall on every profile before sharing USB devices.");
            rulesObject = policy.Rules; dynamic rules = rulesObject;
            // INetFwRules.Item uses the Windows Firewall display name, not the PowerShell rule ID.
            try { ruleObject = rules.Item("UU USB Redirector - block unauthenticated USB/IP"); }
            catch (COMException) { throw new IOException("Network protection is missing. Select Driver setup to configure it."); }
            dynamic rule = ruleObject;
            if (!(bool)rule.Enabled || (int)rule.Direction != 1 || (int)rule.Action != 0 || (int)rule.Protocol != 6
                || (string)rule.LocalPorts != "3240" || (int)rule.Profiles != int.MaxValue
                || (string)rule.LocalAddresses != "*" || (string)rule.RemoteAddresses != "*"
                || !string.Equals((string)rule.InterfaceTypes, "All", StringComparison.OrdinalIgnoreCase)
                || rule.Interfaces is not null
                || !string.IsNullOrEmpty((string?)rule.ApplicationName) || !string.IsNullOrEmpty((string?)rule.ServiceName))
                throw new IOException("The raw USB/IP firewall block was modified. Repair the installation before sharing.");
        }
        finally
        {
            if (ruleObject is not null) Marshal.FinalReleaseComObject(ruleObject);
            if (rulesObject is not null) Marshal.FinalReleaseComObject(rulesObject);
            if (instance is not null) Marshal.FinalReleaseComObject(instance);
        }
    }
}

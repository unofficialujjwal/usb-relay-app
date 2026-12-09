using System.Diagnostics;
using System.Windows.Automation;
using UUUsbRedirector.Core;

namespace UUUsbRedirector.App;

// Read only the member names and VPN addresses exposed by Radmin's own UI.
internal static class RadminMembers
{
    public static IReadOnlyList<PeerRow> Read()
    {
        var result = new Dictionary<string, PeerRow>(StringComparer.Ordinal);
        try
        {
            foreach (var process in Process.GetProcessesByName("RvRvpnGui"))
            {
                using (process)
                {
                    var handle = process.MainWindowHandle;
                    if (handle == IntPtr.Zero) continue;
                    var root = AutomationElement.FromHandle(handle);
                    if (root is null || root.Current.ClassName != "CMainWnd") continue;
                    var groups = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ClassNameProperty, "CNetworkWidget"));
                    foreach (AutomationElement group in groups)
                    {
                        var header = group.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ClassNameProperty, "CNetworkWidgetHeader"));
                        var network = header?.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ClassNameProperty, "QElideLabel"))?.Current.Name ?? "";
                        var nodes = group.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ClassNameProperty, "CNodeWidget"));
                        foreach (AutomationElement node in nodes)
                        {
                            var name = node.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ClassNameProperty, "QElideLabel"))?.Current.Name;
                            var labels = node.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ClassNameProperty, "QLabel"));
                            foreach (AutomationElement label in labels)
                            {
                                var ip = label.Current.Name?.Trim();
                                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(ip) || !ProtocolValidation.IsRadminAddress(ip)) continue;
                                if (result.Count >= 512) break;
                                result.TryAdd(ip, new PeerRow(name, ip, false, network));
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or System.Runtime.InteropServices.COMException or InvalidOperationException or UnauthorizedAccessException) { }
        return result.Values.ToArray();
    }
}

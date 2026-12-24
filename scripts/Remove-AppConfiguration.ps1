#Requires -RunAsAdministrator
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
foreach ($name in @('UUUsbRedirector-Tls','UUUsbRedirector-Discovery')) {
    Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue | Remove-NetFirewallRule
}
if (Test-Path -LiteralPath 'HKLM:\SOFTWARE\UU USB Redirector') {
    Remove-Item -LiteralPath 'HKLM:\SOFTWARE\UU USB Redirector' -Force
}
# Independently registered USB/IP drivers are shared dependencies. Their own uninstallers
# remove the kernel drivers safely, and are available under Settings > Apps > Installed apps.
# The unauthenticated usbipd inbound allowance deliberately remains disabled, and
# UUUsbRedirector-BlockRawUsbIp stays in place while the shared host service remains installed.

# Remove only our protected platform-tools PATH entry, not other Android installations.
$tools=Join-Path (Split-Path -Parent $PSScriptRoot) 'platform-tools'
# Edit the raw value: reading it expanded would permanently replace entries such as %SystemRoot% with literals.
$key=[Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SYSTEM\CurrentControlSet\Control\Session Manager\Environment',$true)
try {
    $path=[string]$key.GetValue('Path','',[Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
    $entries=@($path -split ';' | Where-Object {$_.TrimEnd('\') -ine $tools.TrimEnd('\')})
    $updated=$entries -join ';'
    if ($updated -cne $path) { $key.SetValue('Path',$updated,[Microsoft.Win32.RegistryValueKind]::ExpandString) }
} finally { $key.Dispose() }

# An adb server started from this installation would lock its files and leave them behind.
Get-Process -Name adb,fastboot -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and $_.Path.StartsWith($tools + '\', [StringComparison]::OrdinalIgnoreCase) } |
    ForEach-Object { Stop-Process -InputObject $_ -Force; $null = $_.WaitForExit(5000) }
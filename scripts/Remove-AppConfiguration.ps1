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
$path=[Environment]::GetEnvironmentVariable('Path','Machine')
$entries=@($path -split ';' | Where-Object {$_.TrimEnd('\') -ine $tools.TrimEnd('\')})
[Environment]::SetEnvironmentVariable('Path',($entries -join ';'),'Machine')
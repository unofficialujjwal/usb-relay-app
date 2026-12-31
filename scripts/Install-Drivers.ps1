#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$AppDirectory,
    [string]$ProjectDirectory = (Split-Path -Parent $AppDirectory),
    [string]$DependencyDirectory = (Join-Path $AppDirectory 'dependencies')
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$restartRequired = $false
$failureCode = 1
$logDirectory = Join-Path $ProjectDirectory 'logs'
New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
$transcript = Join-Path $logDirectory ('prerequisites-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.log')
Start-Transcript -LiteralPath $transcript -Force | Out-Null
try {
    $principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Driver installation requires an elevated administrator.' }
    if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') { throw 'This installer supports x64 Windows only.' }
    if (@(Get-NetFirewallProfile | Where-Object { -not $_.Enabled }).Count -ne 0) {
        # Its own exit code, so that setup and the app can name the reason. USB/IP itself has no password.
        $failureCode = 10
        throw 'Windows Defender Firewall must be enabled on every profile before USB sharing can be installed securely.'
    }
    $dependencies = $DependencyDirectory
    $hostMsi = Join-Path $dependencies 'usbipd-win_5.3.0_x64.msi'
    $clientSetup = Join-Path $dependencies 'USBip-0.9.8.1-x64.exe'
    $expected = @{
        $hostMsi = '1C984914AEC944DE19B64EFF232421439629699F8138E3DDC29301175BC6D938'
        $clientSetup = '38CAD6D4432B52D5BB9409D9AD03B72FDFFC4ADA4CD3A48FBECA1A2752A8518A'
    }
    foreach ($path in $expected.Keys) {
        if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $expected[$path]) { throw "Bundled dependency checksum mismatch: $path" }
        $signature = Get-AuthenticodeSignature -LiteralPath $path
        if ($signature.Status -ne 'Valid') { throw "Windows could not validate the publisher signature for $path ($($signature.Status))." }
        Write-Output ("Verified signed package: {0}; publisher: {1}" -f $path, $signature.SignerCertificate.Subject)
    }

    # USB/IP itself has no authentication. Keep the raw daemon unreachable from remote hosts.
    # Windows Defender Firewall excludes local loopback traffic, used by the authenticated relay.
    $rawRule = 'UUUsbRedirector-BlockRawUsbIp'
    $rawGuard = $rawRule + '-InstallGuard'
    if (-not (Get-NetFirewallRule -Name $rawGuard -ErrorAction SilentlyContinue)) {
        New-NetFirewallRule -Name $rawGuard -DisplayName 'UU USB Redirector - USB/IP installation guard' -Direction Inbound -Action Block -Protocol TCP -LocalPort 3240 -Profile Any -Enabled True | Out-Null
    }
    Get-NetFirewallRule -Name $rawRule -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    New-NetFirewallRule -Name $rawRule -DisplayName 'UU USB Redirector - block unauthenticated USB/IP' -Direction Inbound -Action Block -Protocol TCP -LocalPort 3240 -Profile Any -Enabled True | Out-Null
    Get-NetFirewallRule -Name $rawGuard -ErrorAction SilentlyContinue | Remove-NetFirewallRule

    $driverRoot = Join-Path $ProjectDirectory 'drivers'
    New-Item -ItemType Directory -Path $driverRoot -Force | Out-Null
    $hostDirectory = Join-Path $driverRoot 'usbipd-win'
    $clientDirectory = Join-Path $driverRoot 'USBip'
    # The app runs elevated and executes these engines. Never reuse an engine from a folder that a
    # standard user can modify (Documents, a development drive): reinstall it into the protected folder.
    function Test-ProtectedFolder([string]$Folder) {
        if ([string]::IsNullOrWhiteSpace($Folder)) { return $false }
        $full = [IO.Path]::GetFullPath($Folder).TrimEnd('\') + '\'
        foreach ($root in @($env:ProgramFiles, ${env:ProgramFiles(x86)}, $env:SystemRoot)) {
            if ($root -and $full.StartsWith(([IO.Path]::GetFullPath($root).TrimEnd('\') + '\'), [StringComparison]::OrdinalIgnoreCase)) { return $true }
        }
        return $false
    }
    $hostRegistry = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\usbipd-win' -ErrorAction SilentlyContinue
    if ($hostRegistry -and -not (Test-ProtectedFolder $hostRegistry.APPLICATIONFOLDER)) {
        Write-Output "usbipd-win is installed in an unprotected folder ($($hostRegistry.APPLICATIONFOLDER)); reinstalling it into $hostDirectory"
        $hostProduct = Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall' | ForEach-Object { Get-ItemProperty $_.PSPath } |
            Where-Object { $_.DisplayName -eq 'usbipd-win' -and $_.PSChildName -match '^\{[0-9A-Fa-f-]+\}$' } | Select-Object -First 1
        if (-not $hostProduct) { throw 'The existing usbipd-win installation could not be located for relocation.' }
        $removeLog = Join-Path $logDirectory 'usbipd-win-relocate-uninstall.log'
        $process = Start-Process -FilePath "$env:SystemRoot\System32\msiexec.exe" -ArgumentList ('/x ' + $hostProduct.PSChildName + ' /qn /norestart /L*v "' + $removeLog + '"') -WindowStyle Hidden -Wait -PassThru
        if ($process.ExitCode -notin @(0, 3010, 1641)) { throw "Could not remove the unprotected usbipd-win (exit $($process.ExitCode)). See $removeLog" }
        if ($process.ExitCode -in @(3010, 1641)) { $restartRequired = $true }
        $hostRegistry = $null
    }
    # A registry entry alone does not prove a working driver: reinstall when a file or service is gone or disabled.
    function Test-Services([string[]]$Names) {
        foreach ($name in $Names) {
            $service = Get-ItemProperty -LiteralPath ('HKLM:\SYSTEM\CurrentControlSet\Services\' + $name) -ErrorAction SilentlyContinue
            if (-not $service -or $service.Start -eq 4) { return $false }
        }
        return $true
    }
    $hostHealthy = $hostRegistry -and (Test-Path -LiteralPath (Join-Path $hostRegistry.APPLICATIONFOLDER 'usbipd.exe')) -and (Test-Services @('VBoxUSBMon','usbipd'))
    if ($hostHealthy -and ([version]$hostRegistry.Version -gt [version]'5.3.0')) {
        # Never downgrade.
        $hostDirectory = $hostRegistry.APPLICATIONFOLDER
        Write-Output "Using installed usbipd-win $($hostRegistry.Version) in $hostDirectory"
    } else {
        $hostLog = Join-Path $logDirectory 'usbipd-win-install.log'
        $arguments = '/i "' + $hostMsi + '" /qn /norestart APPLICATIONFOLDER="' + $hostDirectory + '" /L*v "' + $hostLog + '"'
        if ($hostRegistry -and ([version]$hostRegistry.Version -eq [version]'5.3.0')) {
            # Every setup run renews files, driver and service through the package's own repair. Saved bindings stay.
            Write-Output 'Reinstalling usbipd-win 5.3.0 in place.'
            $hostDirectory = $hostRegistry.APPLICATIONFOLDER
            $arguments = '/i "' + $hostMsi + '" /qn /norestart REINSTALL=ALL REINSTALLMODE=vamus /L*v "' + $hostLog + '"'
        }
        $process = Start-Process -FilePath "$env:SystemRoot\System32\msiexec.exe" -ArgumentList $arguments -WindowStyle Hidden -Wait -PassThru
        if ($process.ExitCode -notin @(0, 3010, 1641)) {
            # Windows Installer rolls a failed repair back. Do not fail setup over a driver that worked before and still does.
            $stillHealthy = $hostHealthy -and (Test-Path -LiteralPath (Join-Path $hostDirectory 'usbipd.exe')) -and (Test-Services @('VBoxUSBMon','usbipd'))
            if (-not $stillHealthy) { throw "usbipd-win installation failed (exit $($process.ExitCode)). See $hostLog" }
            Write-Warning "usbipd-win could not be reinstalled (exit $($process.ExitCode)); keeping the working installation. See $hostLog"
        }
        if ($process.ExitCode -in @(3010, 1641)) { $restartRequired = $true }
    }
    Get-NetFirewallRule -DisplayName 'usbipd' -ErrorAction SilentlyContinue | Disable-NetFirewallRule

    $clientUninstallKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{199505b0-b93d-4521-a8c7-897818e0205a}_is1'
    $clientRegistry = Get-ItemProperty -LiteralPath $clientUninstallKey -ErrorAction SilentlyContinue
    # The USBip installer adds a new virtual USB controller each time it runs. Running it over an existing
    # installation leaves two, so remove the old installation first, and do that only when it is needed.
    function Get-UsbipController {
        @(Get-PnpDevice -InstanceId 'ROOT\*' -ErrorAction SilentlyContinue | Where-Object { $_.HardwareID -contains 'ROOT\USBIP_WIN2\UDE' })
    }
    function Get-ClientProblem($Registry) {
        if (-not (Test-ProtectedFolder $Registry.InstallLocation)) { return "it is in an unprotected folder ($($Registry.InstallLocation))" }
        if ([version]$Registry.DisplayVersion -lt [version]'0.9.8.1') { return "version $($Registry.DisplayVersion) is outdated" }
        foreach ($file in @('usbip.exe','devnode.exe','libusbip.dll')) {
            $path = Join-Path $Registry.InstallLocation $file
            if (-not (Test-Path -LiteralPath $path)) { return "$file is missing" }
            if ((Get-AuthenticodeSignature -LiteralPath $path).Status -in @('HashMismatch','NotTrusted')) { return "$file is damaged" }
        }
        if (-not (Test-Services @('usbip2_ude','usbip2_filter'))) { return 'a driver service is missing or disabled' }
        $controllers = @(Get-UsbipController | Where-Object { $_.Present })
        if ($controllers.Count -ne 1) { return "$($controllers.Count) virtual USB controllers exist instead of one" }
        if ($controllers[0].Status -ne 'OK') { return "the virtual USB controller reports $($controllers[0].Status)" }
        return $null
    }
    $clientProblem = if ($clientRegistry) { Get-ClientProblem $clientRegistry } else { $null }
    if ($clientProblem) {
        Write-Output "Reinstalling USBip because $clientProblem."
        $uninstaller = Join-Path $clientRegistry.InstallLocation 'unins000.exe'
        if (Test-Path -LiteralPath $uninstaller) {
            $removeLog = Join-Path $logDirectory 'usbip-client-uninstall.log'
            $process = Start-Process -FilePath $uninstaller -ArgumentList ('/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG="' + $removeLog + '"') -WindowStyle Hidden -Wait -PassThru
            if ($process.ExitCode -notin @(0, 3010)) { throw "Could not remove the existing USBip (exit $($process.ExitCode)). See $removeLog" }
            for ($i = 0; $i -lt 30 -and (Test-Path -LiteralPath $clientUninstallKey); $i++) { Start-Sleep -Seconds 1 }
        }
        elseif (-not (Test-ProtectedFolder $clientRegistry.InstallLocation)) { throw "The existing USBip uninstaller was not found at $uninstaller" }
        $restartRequired = $true
        $clientRegistry = $null
    }
    if ($clientRegistry) {
        $clientDirectory = $clientRegistry.InstallLocation
        Write-Output "Verified installed USBip $($clientRegistry.DisplayVersion) in $clientDirectory"
    } else {
        # Left behind by a removed or broken installation.
        foreach ($controller in Get-UsbipController) {
            & "$env:SystemRoot\System32\pnputil.exe" /remove-device $controller.InstanceId | Out-Null
            if ($LASTEXITCODE -eq 3010) { $restartRequired = $true }
            elseif ($LASTEXITCODE -ne 0) { Write-Warning "Could not remove $($controller.InstanceId) (exit $LASTEXITCODE)." }
        }
        $clientLog = Join-Path $logDirectory 'usbip-client-install.log'
        $arguments = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /RESTARTEXITCODE=3010 /SP- /COMPONENTS="main,client" /TASKS="vcredist" /DIR="' + $clientDirectory + '" /LOG="' + $clientLog + '"'
        $process = Start-Process -FilePath $clientSetup -ArgumentList $arguments -WindowStyle Hidden -Wait -PassThru
        if ($process.ExitCode -notin @(0, 3010)) { throw "USBip receiver installation failed (exit $($process.ExitCode)). See $clientLog" }
        if ($process.ExitCode -eq 3010) { $restartRequired = $true }
    }
    $hostExe = Join-Path $hostDirectory 'usbipd.exe'
    $clientExe = Join-Path $clientDirectory 'usbip.exe'
    if (-not (Test-Path -LiteralPath $hostExe)) { throw "The USB/IP host executable was not installed at $hostExe" }
    if (-not (Test-Path -LiteralPath $clientExe)) { throw "The USB/IP client executable was not installed at $clientExe" }
    foreach ($serviceName in @('usbip2_ude','usbip2_filter','VBoxUSBMon')) {
        if (-not (Test-Path -LiteralPath ("HKLM:\SYSTEM\CurrentControlSet\Services\" + $serviceName))) { throw "The signed driver service $serviceName was not registered successfully. Review the prerequisite installation logs." }
    }
    # The host engine works only while its service runs.
    if ((Get-Service -Name 'usbipd' -ErrorAction Stop).Status -ne 'Running') {
        try { Start-Service -Name 'usbipd' }
        catch { if (-not $restartRequired) { throw "The usbipd service could not be started: $($_.Exception.Message)" } }
    }
    $settingsKey = 'HKLM:\SOFTWARE\UU USB Redirector'
    # New-Item -Force deletes and recreates an existing key. On an upgrade Windows can refuse that
    # ("Requested registry access is not allowed"), so keep the key and write only what differs.
    if (-not (Test-Path -LiteralPath $settingsKey)) { New-Item -Path $settingsKey | Out-Null }
    $settings = Get-ItemProperty -LiteralPath $settingsKey
    foreach ($entry in @(@('EngineHostPath', $hostExe), @('EngineClientPath', $clientExe))) {
        if ($settings.($entry[0]) -cne $entry[1]) { New-ItemProperty -LiteralPath $settingsKey -Name $entry[0] -Value $entry[1] -PropertyType String -Force | Out-Null }
    }
    $application = Join-Path $AppDirectory 'UUUsbRedirector.exe'
    foreach ($name in @('UUUsbRedirector-Tls','UUUsbRedirector-Discovery')) {
        Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    }
    # Scoped by port and Radmin addresses, not by executable path: a program-bound rule silently
    # blocked invitations whenever the app ran from another folder (preview/dev builds, reinstall path).
    # Every request on 39421 is still pinned-TLS + token authenticated by the application.
    New-NetFirewallRule -Name 'UUUsbRedirector-Tls' -DisplayName 'UU USB Redirector - authorized Radmin TLS' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 39421 -LocalAddress '26.0.0.0/8' -RemoteAddress '26.0.0.0/8' -Profile Any -Enabled True | Out-Null
    New-NetFirewallRule -Name 'UUUsbRedirector-Discovery' -DisplayName 'UU USB Redirector - Radmin discovery' -Direction Inbound -Action Allow -Protocol UDP -LocalPort 39422 -LocalAddress '26.0.0.0/8' -RemoteAddress '26.0.0.0/8' -Profile Any -Enabled True | Out-Null
    Write-Output 'Signed USB/IP dependencies and scoped firewall rules are installed. Restart Windows if the USBip driver installer requested it.'
} catch {
    Write-Error $_ -ErrorAction Continue
    Stop-Transcript | Out-Null
    exit $failureCode
}
Stop-Transcript | Out-Null
if ($restartRequired) { exit 3010 }
exit 0

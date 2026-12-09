$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dir = Join-Path $root 'logs\radmin-controlled'
New-Item -ItemType Directory -Path $dir -Force | Out-Null
Start-Transcript -Path (Join-Path $dir 'admin-session.txt') -Force
$capturing = $false
$original = $null
try {
    if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Administrator access required' }
    $adapter = Get-NetIPInterface -InterfaceAlias 'Radmin VPN' -AddressFamily IPv4
    $original = $adapter.NlMtuBytes
    if (-not $original) { $original = $adapter.NlMtu }
    if (-not $original) { throw 'Cannot read original MTU' }
    $adapter | Select-Object InterfaceIndex,InterfaceAlias,NlMtuBytes,NlMtu | ConvertTo-Json | Set-Content (Join-Path $dir 'original.json')
    & pktmon start --capture --comp nics --pkt-size 160 --file-name (Join-Path $dir 'path.etl') --file-size 64 --log-mode circular
    if ($LASTEXITCODE -ne 0) { throw 'Packet capture could not start; existing capture was left untouched' }
    $capturing = $true
    'ready' | Set-Content (Join-Path $dir 'ready.txt')
    $deadline = [DateTime]::UtcNow.AddMinutes(10)
    $changed = $false
    while ([DateTime]::UtcNow -lt $deadline) {
        if (Test-Path (Join-Path $dir 'stop.txt')) { break }
        if ((Test-Path (Join-Path $dir 'mtu576.txt')) -and -not $changed) {
            Set-NetIPInterface -InterfaceIndex $adapter.InterfaceIndex -AddressFamily IPv4 -NlMtuBytes 576 -PolicyStore ActiveStore
            $changed = $true
            Get-NetIPInterface -InterfaceIndex $adapter.InterfaceIndex -AddressFamily IPv4 | Select-Object InterfaceIndex,NlMtuBytes,NlMtu | ConvertTo-Json | Set-Content (Join-Path $dir 'mtu576-applied.json')
        }
        Start-Sleep -Milliseconds 250
    }
} catch { $_ | Out-String | Set-Content (Join-Path $dir 'error.txt'); Write-Error $_ -ErrorAction Continue }
finally {
    if ($original) { Set-NetIPInterface -InterfaceAlias 'Radmin VPN' -AddressFamily IPv4 -NlMtuBytes $original -PolicyStore ActiveStore -ErrorAction Continue }
    if ($capturing) {
        & pktmon stop
        & pktmon etl2pcap (Join-Path $dir 'path.etl') --out (Join-Path $dir 'path.pcapng')
        & pktmon etl2txt (Join-Path $dir 'path.etl') --out (Join-Path $dir 'path.txt')
    }
    'finished' | Set-Content (Join-Path $dir 'finished.txt')
    Stop-Transcript
}


$ErrorActionPreference='Stop'
$dir=Join-Path (Split-Path -Parent $PSScriptRoot) 'logs\radmin-offload'
New-Item -ItemType Directory -Path $dir -Force | Out-Null
$original=Get-NetOffloadGlobalSetting
$original | Select-Object TaskOffload,ReceiveSegmentCoalescing,PacketCoalescingFilter | ConvertTo-Json | Set-Content (Join-Path $dir 'original.json')
try {
 Set-NetOffloadGlobalSetting -TaskOffload Disabled -ReceiveSegmentCoalescing Disabled -PacketCoalescingFilter Disabled
 'ready' | Set-Content (Join-Path $dir 'ready.txt')
 $deadline=[DateTime]::UtcNow.AddMinutes(4)
 while([DateTime]::UtcNow -lt $deadline -and -not (Test-Path (Join-Path $dir 'stop.txt'))) { Start-Sleep -Milliseconds 250 }
} catch { $_ | Out-String | Set-Content (Join-Path $dir 'error.txt') }
finally {
 Set-NetOffloadGlobalSetting -TaskOffload $original.TaskOffload -ReceiveSegmentCoalescing $original.ReceiveSegmentCoalescing -PacketCoalescingFilter $original.PacketCoalescingFilter
 'restored' | Set-Content (Join-Path $dir 'finished.txt')
}


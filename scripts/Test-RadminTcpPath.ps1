[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Server','Client')][string]$Mode,
    [Parameter(Mandatory)][string]$LocalAddress,
    [string]$PeerAddress,
    [int]$Port = 39423,
    [int[]]$Sizes = @(512,800,1000,1060,1200,16384,65536),
    [int]$Seconds = 120
)
# Independent of TLS and USB. Run only between the authorized Radmin peers.
# Start the server first. No firewall, adapter, driver or security settings change.
$ErrorActionPreference = 'Stop'
foreach ($address in @($LocalAddress, $PeerAddress) | Where-Object { $_ }) {
    $ip = [Net.IPAddress]::Parse($address)
    if ($ip.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetwork -or $ip.GetAddressBytes()[0] -ne 26) {
        throw 'Use Radmin IPv4 addresses (26.x.x.x).'
    }
}
function Show-TcpInfo($client) {
    try {
        $info = New-Object byte[] 256
        $null = $client.Client.IOControl([int64]0xD8000027, [byte[]]@(0,0,0,0), $info)
        [pscustomobject]@{
            Event = 'TCP_INFO_v0'; Utc = [DateTime]::UtcNow.ToString('o')
            Mss = [BitConverter]::ToUInt32($info,4)
            BytesInFlight = [BitConverter]::ToUInt32($info,28)
            BytesOut = [BitConverter]::ToUInt64($info,48)
            BytesIn = [BitConverter]::ToUInt64($info,56)
            BytesRetrans = [BitConverter]::ToUInt32($info,68)
            TimeoutEpisodes = [BitConverter]::ToUInt32($info,80)
        } | ConvertTo-Json -Compress
    } catch { "TCP_INFO unavailable: $($_.Exception.Message)" }
}
if ($Mode -eq 'Server') {
    if (-not $PeerAddress) { throw 'PeerAddress is required to restrict the echo server.' }
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Parse($LocalAddress), $Port)
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    $listener.Start()
    try {
        "LISTENING $LocalAddress`:$Port until $($deadline.ToString('o'))"
        while ([DateTime]::UtcNow -lt $deadline) {
            if (-not $listener.Pending()) { Start-Sleep -Milliseconds 50; continue }
            $client = $listener.AcceptTcpClient()
            try {
                if ($client.Client.RemoteEndPoint.Address.ToString() -ne $PeerAddress) { continue }
                $client.NoDelay = $true
                $stream = $client.GetStream()
                $stream.ReadTimeout = 3500; $stream.WriteTimeout = 3500
                $buffer = New-Object byte[] 65536
                while (($count = $stream.Read($buffer,0,$buffer.Length)) -gt 0) {
                    "READ $count"
                    $stream.Write($buffer,0,$count)
                    "WRITE $count"
                }
            } catch { "SERVER ERROR $($_.Exception.Message)" }
            finally { Show-TcpInfo $client; $client.Dispose() }
        }
    } finally { $listener.Stop() }
} else {
    if (-not $PeerAddress) { throw 'PeerAddress is required.' }
    foreach ($size in $Sizes) {
        if ($size -lt 1 -or $size -gt 16777216) { throw 'Size must be between 1 and 16777216 bytes.' }
        $client = [Net.Sockets.TcpClient]::new([Net.IPEndPoint]::new([Net.IPAddress]::Parse($LocalAddress),0))
        $timer = [Diagnostics.Stopwatch]::StartNew()
        try {
            $connect = $client.ConnectAsync($PeerAddress,$Port)
            if (-not $connect.Wait(5000)) { throw 'Connect timeout' }
            $client.NoDelay = $true
            $stream = $client.GetStream()
            $stream.ReadTimeout = 5000; $stream.WriteTimeout = 5000
            $sent = New-Object byte[] $size
            $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
            try { $rng.GetBytes($sent) } finally { $rng.Dispose() }
            $stream.Write($sent,0,$size)
            $received = New-Object byte[] $size
            $offset = 0
            while ($offset -lt $size) {
                $count = $stream.Read($received,$offset,$size-$offset)
                if ($count -eq 0) { throw 'Unexpected EOF' }
                $offset += $count
            }
            $sha = [Security.Cryptography.SHA256]::Create()
            try {
                $expected = [BitConverter]::ToString($sha.ComputeHash($sent))
                $actual = [BitConverter]::ToString($sha.ComputeHash($received))
            } finally { $sha.Dispose() }
            if ($expected -ne $actual) { throw 'SHA-256 mismatch' }
            "PASS size=$size SHA256=$actual elapsedMs=$($timer.ElapsedMilliseconds)"
        } catch { "FAIL size=$size elapsedMs=$($timer.ElapsedMilliseconds) $($_.Exception.Message)" }
        finally { Show-TcpInfo $client; $client.Dispose() }
    }
}

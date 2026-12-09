$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (Get-Process UUUsbRedirector -ErrorAction SilentlyContinue) {
    throw 'Close UU USB Redirector using its window before applying the update.'
}
$preview = Join-Path $root 'build\roster-preview'
$publish = Join-Path $root 'build\publish'
foreach ($file in @('UUUsbRedirector.dll','UUUsbRedirector.exe','UUUsbRedirector.Core.dll')) {
    Copy-Item -LiteralPath (Join-Path $preview $file) -Destination $publish -Force
}
Start-Process -FilePath (Join-Path $publish 'UUUsbRedirector.exe') -WorkingDirectory $publish

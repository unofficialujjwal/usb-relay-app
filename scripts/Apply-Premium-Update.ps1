$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (Get-Process UUUsbRedirector -ErrorAction SilentlyContinue) {
    throw 'Close UU USB Redirector with the X button first, then run this launcher again.'
}
$preview = Join-Path $root 'build\polish-preview'
$publish = Join-Path $root 'build\publish'
foreach ($file in @('UUUsbRedirector.dll','UUUsbRedirector.exe','UUUsbRedirector.Core.dll')) {
    Copy-Item -LiteralPath (Join-Path $preview $file) -Destination $publish -Force
}
Start-Process -FilePath (Join-Path $publish 'UUUsbRedirector.exe') -WorkingDirectory $publish

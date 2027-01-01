[CmdletBinding()]
param([switch]$SkipPublish, [switch]$SkipTests)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$buildRoot = Join-Path $root 'build'
$logRoot = Join-Path $root 'logs'
New-Item -ItemType Directory -Path $buildRoot, $logRoot, (Join-Path $root 'dependencies\nuget'), (Join-Path $root 'tools\dotnet-home'), (Join-Path $root 'temp') -Force | Out-Null
$env:DOTNET_CLI_HOME = Join-Path $root 'tools\dotnet-home'
$env:NUGET_PACKAGES = Join-Path $root 'dependencies\nuget'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
# Without these, the first SDK run adds a localhost certificate and a user PATH entry to the build PC.
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
$env:TEMP = Join-Path $root 'temp'
$env:TMP = $env:TEMP
$project = Join-Path $root 'src\UUUsbRedirector.App\UUUsbRedirector.App.csproj'
$setupProject = Join-Path $root 'src\UUUsbRedirector.Setup\UUUsbRedirector.Setup.csproj'
$compiler = Join-Path $root 'tools\InnoSetup\tools\ISCC.exe'
Start-Transcript -LiteralPath (Join-Path $logRoot ('build-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.log')) -Force | Out-Null
try {
    if (-not $SkipTests) {
        # Close USB Relay first: the TLS tests need TCP 39421 when Radmin VPN is connected.
        & dotnet run --project (Join-Path $root 'tests\UUUsbRedirector.Tests\UUUsbRedirector.Tests.csproj') --configuration Release
        if ($LASTEXITCODE -ne 0) { throw "Automated tests failed with exit code $LASTEXITCODE" }
    }
    if (-not $SkipPublish) {
        & dotnet restore $project --runtime win-x64
        if ($LASTEXITCODE -ne 0) { throw "Restore failed with exit code $LASTEXITCODE" }
        & dotnet publish $project --configuration Release --runtime win-x64 --self-contained true --no-restore --output (Join-Path $buildRoot 'publish') -p:DebugType=None -p:DebugSymbols=false
        if ($LASTEXITCODE -ne 0) { throw "Publish failed with exit code $LASTEXITCODE" }
    }
    # The package installs this window as its uninstaller.
    & dotnet build $setupProject --configuration Release --output (Join-Path $buildRoot 'uninstall') -p:Uninstaller=true
    if ($LASTEXITCODE -ne 0) { throw "Uninstall window build failed with exit code $LASTEXITCODE" }
    if (-not (Test-Path -LiteralPath $compiler)) { throw 'Inno Setup 6.4.3 portable compiler is missing from tools\InnoSetup\tools.' }
    $compilerLog = Join-Path $logRoot 'installer-compiler.log'
    & $compiler ('/DProjectRoot=' + $root) (Join-Path $root 'installer\UUUsbRedirector.iss') *> $compilerLog
    if ($LASTEXITCODE -ne 0) {
        Get-Content -LiteralPath $compilerLog -Tail 40 | Write-Output
        throw "Installer compilation failed with exit code $LASTEXITCODE"
    }
    Get-Content -LiteralPath $compilerLog -Tail 6 | Write-Output
    # The setup window carries the package compiled above.
    & dotnet build $setupProject --configuration Release --output (Join-Path $buildRoot 'setup') ('-p:EnginePath=' + (Join-Path $buildRoot 'engine\USB-Relay-Package.exe'))
    if ($LASTEXITCODE -ne 0) { throw "Setup window build failed with exit code $LASTEXITCODE" }
    $installer = Join-Path $root 'installer\USB-Relay-0.2.5-x64-Setup.exe'
    Copy-Item -LiteralPath (Join-Path $buildRoot 'setup\USB-Relay-0.2.5-x64-Setup.exe') -Destination $installer -Force
    $digest = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash
    Set-Content -LiteralPath ($installer + '.sha256') -Value ($digest + '  ' + (Split-Path -Leaf $installer)) -Encoding ASCII
    Write-Output "Installer ready: $installer"
    Write-Output "SHA256: $digest"
} finally {
    Stop-Transcript | Out-Null
}

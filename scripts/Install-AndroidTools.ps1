#Requires -Version 5.1
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$AppDirectory,[ValidateSet('Install','CopyDocuments','ValidateLocal')][string]$Mode='Install',[string]$LocalDriver,[string]$LocalTools)
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
function Assert-Driver([string]$dir) {
    $inf=Join-Path $dir 'android_winusb.inf'
    $cat=Join-Path $dir 'androidwinusba64.cat'
    if ((Get-FileHash -LiteralPath $inf).Hash -ne 'CD1EBE134E3ACE2B0C20B16CE62CA8369B1C80F497D6FA584F38DFBFC0A65ADE') {throw 'Google USB Driver INF differs from the verified revision 13 package.'}
    if ((Get-FileHash -LiteralPath $cat).Hash -ne 'F099CDF89446B006ECDEC9B81B79A6BC1F5EF6FB014578DAA88D01FE5AADD90A') {throw 'Google USB Driver catalog differs from the verified revision 13 package.'}
    foreach($c in Get-ChildItem -LiteralPath $dir -Filter *.cat) {
        $sig=Get-AuthenticodeSignature -LiteralPath $c.FullName
        if($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'CN=Google LLC(?:,|$)'){throw "Invalid Google driver catalog: $($c.Name)"}
    }
}
function Assert-Tools([string]$dir){
    foreach($f in 'adb.exe','fastboot.exe','AdbWinApi.dll','AdbWinUsbApi.dll','NOTICE.txt','source.properties'){
        if(!(Test-Path -LiteralPath (Join-Path $dir $f) -PathType Leaf)){throw "Platform-tools missing $f"}
    }
}
# OneDrive marks its ordinary files and folders as reparse points too. Only real links are a risk here.
function Test-Link($item){[bool]($item.LinkType -in @('SymbolicLink','Junction'))}
if($Mode -eq 'ValidateLocal'){Assert-Driver $LocalDriver;Assert-Tools $LocalTools;Write-Output 'Verified local revision 13 driver and platform-tools structure; no installation performed.';exit 0}
$driver=Join-Path $AppDirectory 'android\usb_driver'
$tools=Join-Path $AppDirectory 'platform-tools'
if($Mode -eq 'CopyDocuments'){
  try{
    Assert-Driver $driver
    $docs=[Environment]::GetFolderPath('MyDocuments')
    if(!$docs){throw 'Could not resolve the installing user Documents folder.'}
    $dest=Join-Path $docs 'usb_driver'
    if(Test-Path -LiteralPath $dest){
        if(Test-Link (Get-Item -LiteralPath $dest -Force)){throw 'Documents usb_driver is a link; refusing to overwrite.'}
        $existing=Get-ChildItem -LiteralPath $dest -Recurse -Force
        if(@($existing|Where-Object {Test-Link $_}).Count){throw 'Existing usb_driver contains links; refusing to overwrite.'}
        $same=$true
        foreach($f in Get-ChildItem -LiteralPath $driver -Recurse -File){
            $target=Join-Path $dest $f.FullName.Substring($driver.Length+1)
            if(!(Test-Path -LiteralPath $target -PathType Leaf) -or (Get-FileHash -LiteralPath $target -ErrorAction SilentlyContinue).Hash -ne (Get-FileHash -LiteralPath $f.FullName).Hash){$same=$false;break}
        }
        if($same){exit 0}
        $backup=Join-Path $docs ('usb_driver-backup-'+(Get-Date -Format yyyyMMdd-HHmmss))
        Move-Item -LiteralPath $dest -Destination $backup
    }
    Copy-Item -LiteralPath $driver -Destination $dest -Recurse
    Assert-Driver $dest
    exit 0
  }catch{
    # Runs hidden, as the signed-in user. Users may write to the logs folder.
    $log=Join-Path (Split-Path -Parent $AppDirectory) ('logs\android-documents-'+(Get-Date -Format yyyyMMdd-HHmmss)+'.log')
    Set-Content -LiteralPath $log -Value ($_|Out-String) -ErrorAction SilentlyContinue
    Write-Error $_ -ErrorAction Continue
    exit 1
  }
}
$principal=[Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if(!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){throw 'Administrator required.'}
$logs=Join-Path (Split-Path -Parent $AppDirectory) 'logs'
New-Item -ItemType Directory -Path $logs -Force|Out-Null
Start-Transcript -LiteralPath (Join-Path $logs ('android-setup-'+(Get-Date -Format yyyyMMdd-HHmmss)+'.log')) -Force|Out-Null
$stage=Join-Path $AppDirectory ('android-download-'+[Guid]::NewGuid().ToString('N'))
$reboot=$false
try{
    New-Item -ItemType Directory -Path $stage -Force|Out-Null
    [Net.ServicePointManager]::SecurityProtocol=[Net.SecurityProtocolType]::Tls12
    $downloads=@(
        @{Name='platform.zip';Url='https://dl.google.com/android/repository/platform-tools-latest-windows.zip';Folder='platform'},
        @{Name='driver.zip';Url='https://dl.google.com/android/repository/usb_driver_r13-windows.zip';Folder='driver'}
    )
    foreach($item in $downloads){
        $zip=Join-Path $stage $item.Name
        for($try=1;;$try++){
            try{Invoke-WebRequest -UseBasicParsing -Uri $item.Url -OutFile $zip -TimeoutSec 180;break}
            catch{
                if($try -lt 3){Start-Sleep -Seconds 3;continue}
                # Offline update: what is installed already still works, so keep it.
                $installed=$false
                try{Assert-Driver $driver;Assert-Tools $tools;$installed=$true}catch{}
                if(!$installed){throw}
                Write-Warning "Google could not be reached ($($_.Exception.Message)). Keeping the installed Android tools."
                exit 0
            }
        }
        if((Get-Item -LiteralPath $zip).Length -gt 150MB){throw 'Unexpected package size.'}
        Expand-Archive -LiteralPath $zip -DestinationPath (Join-Path $stage $item.Folder)
    }
    $newDriver=Join-Path $stage 'driver\usb_driver'
    $newTools=Join-Path $stage 'platform\platform-tools'
    Assert-Driver $newDriver;Assert-Tools $newTools
    # The OS validates every referenced file against the signed catalog when staging the INF.
    & "$env:SystemRoot\System32\pnputil.exe" /add-driver (Join-Path $newDriver 'android_winusb.inf') /install
    $rc=$LASTEXITCODE
    if($rc -eq 3010){$reboot=$true}elseif($rc -ne 0){throw "Google USB driver installation failed (exit $rc)."}
    New-Item -ItemType Directory -Path $driver,$tools -Force|Out-Null
    Copy-Item -Path (Join-Path $newDriver '*') -Destination $driver -Recurse -Force
    # A server started from this folder locks adb.exe and its DLLs. Other Android installations are left alone.
    Get-Process -Name adb,fastboot -ErrorAction SilentlyContinue|Where-Object{$_.Path -and $_.Path.StartsWith($tools+'\',[StringComparison]::OrdinalIgnoreCase)}|ForEach-Object{Stop-Process -InputObject $_ -Force;$null=$_.WaitForExit(5000)}
    Copy-Item -Path (Join-Path $newTools '*') -Destination $tools -Recurse -Force
    Assert-Driver $driver;Assert-Tools $tools
    & (Join-Path $tools 'adb.exe') version
    if($LASTEXITCODE -ne 0){throw 'ADB executable validation failed.'}
    & (Join-Path $tools 'fastboot.exe') --version
    if($LASTEXITCODE -ne 0){throw 'Fastboot executable validation failed.'}
    # Edit the raw value: reading it expanded would permanently replace entries such as %SystemRoot% with literals.
    $key=[Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SYSTEM\CurrentControlSet\Control\Session Manager\Environment',$true)
    try{
        $path=[string]$key.GetValue('Path','',[Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        $entries=@($path -split ';'|Where-Object{$_ -and $_.TrimEnd('\') -ine $tools.TrimEnd('\')})
        $key.SetValue('Path',($tools+';'+($entries -join ';')),[Microsoft.Win32.RegistryValueKind]::ExpandString)
    }finally{$key.Dispose()}
    Write-Output 'ADB and Fastboot installed; machine PATH configured. Open a new terminal after setup.'
}catch{Write-Error $_ -ErrorAction Continue;exit 1}
finally{if(Test-Path -LiteralPath $stage){Remove-Item -LiteralPath $stage -Recurse -Force};Stop-Transcript|Out-Null}
if($reboot){exit 3010}
exit 0

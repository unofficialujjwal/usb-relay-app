#Requires -RunAsAdministrator
[CmdletBinding()]
param([Parameter(Mandatory = $true)][string]$AppDirectory)
$ErrorActionPreference = 'Stop'

function Assert-NoReparsePoint([string]$Path) {
    $cursor = [IO.Path]::GetFullPath($Path)
    while ($cursor) {
        if (Test-Path -LiteralPath $cursor) {
            if ((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Installation paths cannot contain junctions or symbolic links: $cursor" }
        }
        $parent = Split-Path -Parent $cursor
        if ($parent -eq $cursor) { break }
        $cursor = $parent
    }
}

function New-ProtectedDirectoryAcl([bool]$WritableData = $false) {
    $acl = New-Object Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    $administrators = New-Object Security.Principal.SecurityIdentifier('S-1-5-32-544')
    $system = New-Object Security.Principal.SecurityIdentifier('S-1-5-18')
    $users = New-Object Security.Principal.SecurityIdentifier('S-1-5-32-545')
    $acl.SetOwner($administrators)
    foreach ($sid in @($administrators, $system)) {
        $rule = New-Object Security.AccessControl.FileSystemAccessRule($sid, 'FullControl', 'ContainerInherit, ObjectInherit', 'None', 'Allow')
        $acl.AddAccessRule($rule)
    }
    $rights = if ($WritableData) { 'Modify' } else { 'ReadAndExecute' }
    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($users, $rights, 'ContainerInherit, ObjectInherit', 'None', 'Allow')))
    return $acl
}

function Protect-Tree([string]$Path, [bool]$WritableData = $false) {
    Assert-NoReparsePoint $Path
    New-Item -ItemType Directory -Path $Path -Force | Out-Null
    $children = @(Get-ChildItem -LiteralPath $Path -Force -Recurse)
    if (@($children | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count) { throw "Installation trees cannot contain junctions or symbolic links: $Path" }
    Set-Acl -LiteralPath $Path -AclObject (New-ProtectedDirectoryAcl $WritableData)
    $administrators = New-Object Security.Principal.SecurityIdentifier('S-1-5-32-544')
    foreach ($child in ($children | Sort-Object { $_.FullName.Length })) {
        if ($child.PSIsContainer) { $acl = New-Object Security.AccessControl.DirectorySecurity }
        else { $acl = New-Object Security.AccessControl.FileSecurity }
        $acl.SetOwner($administrators)
        $acl.SetAccessRuleProtection($false, $false)
        Set-Acl -LiteralPath $child.FullName -AclObject $acl
    }
}

try {
    $applicationPath = [IO.Path]::GetFullPath($AppDirectory).TrimEnd('\')
    $projectPath = Split-Path -Parent $applicationPath
    $forbidden = @([IO.Path]::GetPathRoot($applicationPath).TrimEnd('\'), $env:WINDIR, $env:ProgramFiles, ${env:ProgramFiles(x86)}, $env:ProgramData, $env:USERPROFILE)
    if (-not $projectPath -or $projectPath.TrimEnd('\') -in $forbidden -or $applicationPath -in $forbidden) { throw 'Select a dedicated product folder, such as D:\UU USB Redirector\app. System folders and drive roots cannot be used.' }
    Assert-NoReparsePoint $applicationPath
    New-Item -ItemType Directory -Path $projectPath -Force | Out-Null

    # Preserve existing source/build directory permissions before protecting their parent.
    # This operates on immediate children only; it never recursively resets source ACLs.
    foreach ($child in (Get-ChildItem -LiteralPath $projectPath -Force)) {
        if ($child.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "The product directory contains a reparse point: $($child.FullName)" }
        if ($child.FullName -eq $applicationPath -or $child.Name -in @('drivers','data','logs')) { continue }
        $acl = Get-Acl -LiteralPath $child.FullName
        $acl.SetAccessRuleProtection($true, $true)
        Set-Acl -LiteralPath $child.FullName -AclObject $acl
    }
    Set-Acl -LiteralPath $projectPath -AclObject (New-ProtectedDirectoryAcl)
    Protect-Tree $applicationPath
    Protect-Tree (Join-Path $projectPath 'drivers')
    Protect-Tree (Join-Path $projectPath 'data') $true
    Protect-Tree (Join-Path $projectPath 'logs') $true
    Write-Output 'Protected application binaries and driver directories; source/build permissions preserved, data/logs writable.'
} catch {
    Write-Error $_ -ErrorAction Continue
    exit 1
}
exit 0

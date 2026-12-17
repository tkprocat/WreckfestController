#Requires -Version 7
<#
.SYNOPSIS
    Builds the controller service and/or the portal here and installs them on a server over SSH.

.DESCRIPTION
    The server needs only the .NET Runtime 10 + ASP.NET Core Runtime 10 (two installers) and the Windows OpenSSH server with this
    PC's key for an administrator; it never needs the build tools (.NET SDK, Visual C++, Node)
    or access to the repository. This PC builds, as `dotnet build` does (see CLAUDE.md).

      1. dotnet publish -c Release of each component into artifacts\deploy\<Component>\
         (skipped with -SkipBuild, which reuses the last publish).
      2. Zips each one and copies the zips and eng\deploy-apply.ps1 to the server with scp.
      3. Runs deploy-apply.ps1 there over ssh: it stops the services that run from the
         component's folder (a controller stops its game server cleanly), keeps the current
         version as <folder>.previous, mirrors the new files in, and starts the services again.
         The portal's appsettings.json and data\ (accounts, cookie keys) are never touched.

    Install layout on the server (-InstallRoot):
        C:\Program Files\WreckfestController\service\   WreckfestController.Service.exe
        C:\Program Files\WreckfestController\portal\    WreckfestPortal.exe
    Instance data stays in C:\ProgramData\WreckfestController\ (docs/plans/service-split.md).

.EXAMPLE
    ./eng/deploy.ps1 -HostName gameserver.example -IdentityFile ~/.ssh/server_key
    Builds and deploys the service; restarts the instances that were running.

.EXAMPLE
    ./eng/deploy.ps1 -HostName gameserver.example -Register midgaard
    Also registers WreckfestController$midgaard (interim, until WreckfestController.UI does it).

.EXAMPLE
    ./eng/deploy.ps1 -HostName gameserver.example -Component Portal -Rollback
    Puts the portal's previous version back.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $HostName,
    [string] $User = 'Administrator',
    [string] $IdentityFile,
    [ValidateSet('Service', 'Portal')] [string[]] $Component = @('Service'),
    [string] $InstallRoot = 'C:\Program Files\WreckfestController',
    [string[]] $Register = @(),
    [switch] $SkipBuild,
    [switch] $Rollback,
    [switch] $SkipRuntimeCheck
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

$repo = Split-Path $PSScriptRoot -Parent
$out = Join-Path $repo 'artifacts\deploy'
$projects = @{
    Service = 'WreckfestController.Service\WreckfestController.Service.csproj'
    Portal  = 'Portal\WreckfestPortal\WreckfestPortal.csproj'
}
$exes = @{ Service = 'WreckfestController.Service.exe'; Portal = 'WreckfestPortal.exe' }

function Say([string] $Text) { Write-Host "[$((Get-Date).ToString('HH:mm:ss'))] $Text" }

$sshOptions = @('-o', 'BatchMode=yes', '-o', 'ConnectTimeout=10')
if ($IdentityFile) { $sshOptions += @('-i', (Resolve-Path $IdentityFile).Path) }
$target = "$User@$HostName"

function Invoke-Ssh([string] $Command) {
    & ssh @sshOptions $target $Command
    if ($LASTEXITCODE -ne 0) { throw "ssh $target failed (exit code $LASTEXITCODE)" }
}

# --- Build ---------------------------------------------------------------------------------
if (-not $Rollback) {
    foreach ($c in $Component) {
        $dir = Join-Path $out $c
        if (-not $SkipBuild) {
            Say "Publishing $c"
            if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
            & dotnet publish (Join-Path $repo $projects[$c]) -c Release -o $dir --nologo -v quiet
            if ($LASTEXITCODE -ne 0) { throw "dotnet publish $c failed" }
        }
        $exe = Join-Path $dir $exes[$c]
        if (-not (Test-Path $exe)) { throw "$exe not found; publish first (without -SkipBuild)." }
        $zip = Join-Path $out "$c.zip"
        if (Test-Path $zip) { Remove-Item $zip }
        Compress-Archive -Path (Join-Path $dir '*') -DestinationPath $zip
        Say "$c $((Get-Item $exe).VersionInfo.ProductVersion): $([Math]::Round((Get-Item $zip).Length / 1MB, 1)) MB"
    }
}

# --- Copy ----------------------------------------------------------------------------------
# A folder of our own under the remote user's temp; scp on Windows takes C:/ paths.
$remoteDir = "C:/Windows/Temp/wfc-deploy-$([guid]::NewGuid().ToString('N').Substring(0, 8))"
Say "Copying to ${target}:$remoteDir"
Invoke-Ssh "New-Item -ItemType Directory -Path '$remoteDir' | Out-Null"
$files = @(Join-Path $PSScriptRoot 'deploy-apply.ps1')
if (-not $Rollback) { $files += $Component | ForEach-Object { Join-Path $out "$_.zip" } }
& scp @sshOptions -q @files "${target}:$remoteDir/"
if ($LASTEXITCODE -ne 0) { throw "scp to $target failed (exit code $LASTEXITCODE)" }

# --- Apply ---------------------------------------------------------------------------------
# OpenSSH's default shell on these servers is Windows PowerShell; quote for it.
function Quote([string] $s) { "'" + ($s -replace "'", "''") + "'" }
$applyArgs = @(
    '-Component', ($Component -join ','),
    '-PackageDirectory', (Quote ($remoteDir -replace '/', '\')),
    '-InstallRoot', (Quote $InstallRoot)
)
if ($Register) { $applyArgs += @('-Register', (($Register | ForEach-Object { Quote $_ }) -join ',')) }
if ($Rollback) { $applyArgs += '-Rollback' }
if ($SkipRuntimeCheck) { $applyArgs += '-SkipRuntimeCheck' }

# sshd hands the command to that shell as one string: single quotes only, no double quotes,
# which Windows' command-line parsing would strip. A failure inside deploy-apply.ps1 is
# printed and turned into exit code 1; the copied files are removed either way.
$script = Quote "$($remoteDir -replace '/', '\')\deploy-apply.ps1"
$command = "`$code = 0; try { & $script $($applyArgs -join ' ') } " +
    "catch { Write-Output ('FAILED: ' + `$_.Exception.Message); `$code = 1 } " +
    "finally { Remove-Item -Recurse -Force $(Quote $remoteDir) -ErrorAction SilentlyContinue }; exit `$code"
try {
    Invoke-Ssh $command
}
catch {
    Say 'The server side failed; see its output above. Nothing after the failing step was done.'
    throw
}
Say "Deployed $($Component -join ', ') to $HostName"

<#
.SYNOPSIS
    The server side of eng/deploy.ps1: installs or updates a published component from a zip.

.DESCRIPTION
    Runs on the game server, under Windows PowerShell 5.1 (that is what OpenSSH starts), so no
    PowerShell 7 syntax here. eng/deploy.ps1 copies this script and the zips to the server and
    runs it; it can also be run by hand on the server with the same parameters.

    For each component:
      1. Stops the Windows services that run from its folder. Stopping a controller service
         stops its game server cleanly.
      2. Keeps the current folder as <folder>.previous (one generation), for a rollback.
      3. Mirrors the new files into the folder with robocopy. Files and folders listed in
         $Preserve are neither replaced nor deleted (the portal's settings and accounts).
      4. Starts the services that were running before, and any just registered.

    -Register <id> (interim, until WreckfestController.UI does it, see
    docs/plans/service-split.md) registers WreckfestController$<id> under its virtual account
    NT SERVICE\WreckfestController$<id>, delayed automatic start, restart on failure, and
    gives that account its instance folder.

    -Rollback swaps <folder>.previous back in instead of installing a zip.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateSet('Service', 'Portal')] [string[]] $Component,
    # Folder holding <component>.zip (Service.zip, Portal.zip).
    [string] $PackageDirectory = $PSScriptRoot,
    [string] $InstallRoot = 'C:\Program Files\WreckfestController',
    [string] $DataRoot = (Join-Path $env:ProgramData 'WreckfestController'),
    [string[]] $Register = @(),
    [switch] $Rollback,
    [switch] $SkipRuntimeCheck
)

$ErrorActionPreference = 'Stop'

function Say([string] $Text) { Write-Output "[$((Get-Date).ToString('HH:mm:ss'))] $Text" }

# What each component is. Service: one Windows service per game server, all from the same
# folder. Portal: one service, and its settings and accounts live next to its exe.
$components = @{
    Service = @{
        Folder   = 'service'
        Exe      = 'WreckfestController.Service.exe'
        Preserve = @()
    }
    Portal  = @{
        Folder   = 'portal'
        Exe      = 'WreckfestPortal.exe'
        # appsettings.json holds the server list and their secrets; data\ the accounts and
        # the cookie keys. Both are written once by hand (INSTALL.md step 4), never shipped.
        Preserve = @('appsettings.json', 'data')
    }
}

function Get-ServicesRunningFrom([string] $ExePath) {
    # Win32_Service gives the command line; Get-Service does not on 5.1.
    Get-CimInstance Win32_Service | Where-Object {
        $_.PathName -and $_.PathName.IndexOf($ExePath, [StringComparison]::OrdinalIgnoreCase) -ge 0
    }
}

function Stop-ServicesAndWait([object[]] $Services) {
    foreach ($s in $Services) {
        if ($s.State -ne 'Stopped') {
            Say "Stopping $($s.Name) (pid $($s.ProcessId))"
            Stop-Service -Name $s.Name -Force -NoWait
        }
    }
    # A controller stops its game server on the way down; give it the SCM's patience.
    $deadline = (Get-Date).AddSeconds(120)
    foreach ($s in $Services) {
        $svc = Get-Service -Name $s.Name
        while ($svc.Status -ne 'Stopped') {
            if ((Get-Date) -gt $deadline) { throw "$($s.Name) did not stop within 120 s; nothing was changed." }
            Start-Sleep -Milliseconds 500
            $svc.Refresh()
        }
        # The process can outlive the SCM's Stopped by a moment and still hold the exe.
        if ($s.ProcessId) {
            Wait-Process -Id $s.ProcessId -Timeout 30 -ErrorAction SilentlyContinue
        }
    }
}

# Mirrors $From into $To. $Keep: names at the top of $To that are neither replaced nor
# deleted. Given as full paths, so robocopy matches only those, not a file of the same name
# deeper down. Each is excluded by its path on both sides: robocopy matches /XF and /XD
# against the source's paths when it copies, and against the target's when it purges extras,
# so the target path alone keeps an item from being deleted but not from being overwritten
# by the release's own copy (a shipped appsettings.json replaced the live one that way).
function Invoke-Robocopy([string] $From, [string] $To, [string[]] $Keep = @()) {
    $rcArgs = @($From, $To, '/MIR', '/R:2', '/W:2', '/NP', '/NFL', '/NDL', '/NJH', '/NJS')
    $keepDirs = @($Keep | Where-Object { Test-Path (Join-Path $To $_) -PathType Container } | ForEach-Object { (Join-Path $To $_), (Join-Path $From $_) })
    $keepFiles = @($Keep | Where-Object { Test-Path (Join-Path $To $_) -PathType Leaf } | ForEach-Object { (Join-Path $To $_), (Join-Path $From $_) })
    if ($keepFiles) { $rcArgs += '/XF'; $rcArgs += $keepFiles }
    if ($keepDirs) { $rcArgs += '/XD'; $rcArgs += $keepDirs }
    & robocopy.exe @rcArgs | Out-Null
    # 0-7 are success (8 and up: something was not copied).
    if ($LASTEXITCODE -ge 8) { throw "robocopy $From -> $To failed with exit code $LASTEXITCODE" }
}

# --- .NET ---------------------------------------------------------------------------------
if (-not $SkipRuntimeCheck -and -not $Rollback) {
    # Both components are framework-dependent: they need the .NET Runtime (Microsoft.NETCore.App,
    # with dotnet.exe) and the ASP.NET Core Runtime on top of it. Microsoft ships them as two
    # installers (winget: Microsoft.DotNet.Runtime.10 and Microsoft.DotNet.AspNetCore.10); the
    # ASP.NET Core one alone leaves the apps unable to start.
    $dotnetRoot = Join-Path $env:ProgramFiles 'dotnet'
    $missing = @()
    $found = @()
    foreach ($fx in @(
            @{ Name = 'Microsoft.NETCore.App'; Label = '.NET Runtime 10'; Winget = 'Microsoft.DotNet.Runtime.10' },
            @{ Name = 'Microsoft.AspNetCore.App'; Label = 'ASP.NET Core Runtime 10'; Winget = 'Microsoft.DotNet.AspNetCore.10' })) {
        $versions = @(Get-ChildItem (Join-Path $dotnetRoot "shared\$($fx.Name)") -Directory -ErrorAction SilentlyContinue |
                Where-Object Name -like '10.*' | ForEach-Object Name)
        if ($versions) { $found += "$($fx.Name) $($versions[-1])" }
        else { $missing += "$($fx.Label) (winget install $($fx.Winget))" }
    }
    if (-not (Test-Path (Join-Path $dotnetRoot 'dotnet.exe')) -and -not ($missing -match '^\.NET Runtime')) {
        $missing += '.NET Runtime 10, dotnet.exe is missing (winget install Microsoft.DotNet.Runtime.10)'
    }
    if ($missing) {
        throw ("Missing on this server: $($missing -join '; '). Or download them from " +
            "https://dotnet.microsoft.com/download/dotnet/10.0, or run with -SkipRuntimeCheck. Nothing was changed.")
    }
    Say "Runtime: $($found -join ', ')"
}

$toStart = New-Object System.Collections.Generic.List[string]

foreach ($name in $Component) {
    $c = $components[$name]
    $target = Join-Path $InstallRoot $c.Folder
    $previous = "$target.previous"
    $exe = Join-Path $target $c.Exe

    $services = @(Get-ServicesRunningFrom $exe)
    $wasRunning = @($services | Where-Object { $_.State -eq 'Running' } | ForEach-Object { $_.Name })
    Say "$name -> $target; services from there: $(if ($services) { ($services | ForEach-Object { "$($_.Name) ($($_.State))" }) -join ', ' } else { 'none' })"

    if ($Rollback) {
        if (-not (Test-Path $previous)) { throw "No $previous to roll back to." }
        Stop-ServicesAndWait $services
        $swap = "$target.rollback-$(Get-Date -Format yyyyMMddHHmmss)"
        Rename-Item $target (Split-Path $swap -Leaf)
        Rename-Item $previous (Split-Path $target -Leaf)
        # The preserved files belong to the live install, not to a version: carry the
        # current ones over, so a rollback never brings back old accounts or settings.
        foreach ($p in $c.Preserve) {
            $src = Join-Path $swap $p
            if (Test-Path $src -PathType Container) { Invoke-Robocopy $src (Join-Path $target $p) @() }
            elseif (Test-Path $src) { Copy-Item $src (Join-Path $target $p) -Force }
        }
        Rename-Item $swap (Split-Path $previous -Leaf)
        Say "$name rolled back; the version it replaced is now $previous"
    }
    else {
        $zip = Join-Path $PackageDirectory "$name.zip"
        if (-not (Test-Path $zip)) { throw "Package $zip not found." }
        $staging = Join-Path $env:TEMP "wfc-deploy-$name-$PID"
        if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
        Expand-Archive -Path $zip -DestinationPath $staging
        if (-not (Test-Path (Join-Path $staging $c.Exe))) { throw "$zip does not contain $($c.Exe)." }
        $newVersion = (Get-Item (Join-Path $staging $c.Exe)).VersionInfo.ProductVersion

        Stop-ServicesAndWait $services

        # The package does carry the shipped appsettings.json: a first install gets it, and
        # after that the preserved names already exist in the folder and are left alone.
        $kept = @()
        if (Test-Path $target) {
            $oldVersion = if (Test-Path $exe) { (Get-Item $exe).VersionInfo.ProductVersion } else { '?' }
            Invoke-Robocopy $target $previous
            Say "Kept $oldVersion as $previous"
            $kept = @($c.Preserve | Where-Object { Test-Path (Join-Path $target $_) })
        }
        else {
            New-Item -ItemType Directory -Path $target | Out-Null
        }
        Invoke-Robocopy $staging $target $kept
        Remove-Item $staging -Recurse -Force
        Say "$name $newVersion installed$(if ($kept) { "; left as they were: $($kept -join ', ')" })"
    }

    foreach ($s in $wasRunning) { if (-not $toStart.Contains($s)) { $toStart.Add($s) } }
}

# --- Interim: register controller instances ----------------------------------------------
foreach ($id in $Register) {
    if ($id -notmatch '^[A-Za-z0-9_-]+$') { throw "Instance id '$id': letters, digits, - and _ only." }
    $svcName = "WreckfestController`$$id"
    $exe = Join-Path (Join-Path $InstallRoot $components.Service.Folder) $components.Service.Exe
    if (-not (Test-Path $exe)) { throw "Install the Service component before registering an instance ($exe not found)." }
    $account = "NT SERVICE\$svcName"

    if (Get-Service -Name $svcName -ErrorAction SilentlyContinue) {
        Say "$svcName is already registered; left as it is"
    }
    else {
        # New-Service, not "sc.exe create binPath=": Windows PowerShell 5.1 passes the quotes
        # inside an argument on to a native program wrongly, and sc.exe answers 1639 (invalid
        # command line). The account and the delayed start then need no quotes inside.
        New-Service -Name $svcName -BinaryPathName "`"$exe`" --service $svcName" `
            -DisplayName "Wreckfest Controller ($id)" -StartupType Automatic `
            -Description "Runs and watches the Wreckfest dedicated server of instance $id." | Out-Null
        & sc.exe config $svcName obj= $account start= delayed-auto | Out-Null
        if ($LASTEXITCODE -ne 0) {
            & sc.exe delete $svcName | Out-Null
            throw "sc.exe config $svcName (account $account) failed ($LASTEXITCODE); the service was removed again."
        }
        # The controller itself crashing: start it again after 1 min, twice, then leave it
        # (the count resets after a day). The game server's own crashes are the watchdog's.
        & sc.exe failure $svcName reset= 86400 actions= restart/60000/restart/60000// | Out-Null
        Say "Registered $svcName as $account (delayed automatic start, restart on failure)"
    }

    # The account exists once the service does. Every instance writes the shared start log
    # in the root, and its own instance folder; nothing else.
    $instanceDir = Join-Path $DataRoot "instances\$id"
    New-Item -ItemType Directory -Path $instanceDir -Force | Out-Null
    $startLog = Join-Path $DataRoot 'service-start.log'
    if (-not (Test-Path $startLog)) { New-Item -ItemType File -Path $startLog | Out-Null }
    & icacls.exe $instanceDir /grant "${account}:(OI)(CI)M" /Q | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "icacls on $instanceDir failed ($LASTEXITCODE)" }
    & icacls.exe $DataRoot /grant "${account}:RX" /Q | Out-Null
    & icacls.exe $startLog /grant "${account}:M" /Q | Out-Null
    Say "$account may change $instanceDir and $startLog"

    # AddWindowsService logs to the Application event log under the app's name. Creating that
    # source needs admin rights the virtual account lacks: without this, every event is lost
    # and Windows logs "The source ... was not found" instead.
    $eventSource = [IO.Path]::GetFileNameWithoutExtension($components.Service.Exe)
    if (-not [Diagnostics.EventLog]::SourceExists($eventSource)) {
        New-EventLog -LogName Application -Source $eventSource
        Say "Created event log source $eventSource"
    }

    if (-not $toStart.Contains($svcName)) { $toStart.Add($svcName) }
}

# --- Start ---------------------------------------------------------------------------------
foreach ($s in $toStart) {
    Say "Starting $s"
    Start-Service -Name $s
}
if ($toStart.Count) {
    Start-Sleep -Seconds 10
    foreach ($s in $toStart) {
        $svc = Get-Service -Name $s
        Say "$s is $($svc.Status)"
    }
    $log = Join-Path $DataRoot 'service-start.log'
    if ((Test-Path $log) -and ($Component -contains 'Service' -or $Register)) {
        Say 'Last lines of service-start.log:'
        Get-Content $log -Tail 8 | ForEach-Object { "    $_" }
    }
}
Say 'Done'

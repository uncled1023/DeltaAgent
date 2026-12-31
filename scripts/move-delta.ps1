<#
  Moves Delta (its apps, its data and the workspaces' on this server, the message bridge) to another place, and installs
  this version there. Run as Administrator.

    ./move-delta.ps1 -AppsDir X:\Delta -DataDir X:\DeltaData

  Why, for one: on a drive Windows Defender scans, it scans every write to Delta's databases, and on a busy machine one scan
  of delta.db-wal held a commit for 24 seconds, so every other writer gave up ("database is locked") and the workspaces'
  links dropped. A drive Defender doesn't scan avoids that.

  It finds where Delta is now from its service (the app folder it runs, and the DataDirectory in that app's appsettings.json),
  stops every Delta service (everyone's Delta, the front door, Delta Host, the bridge, each workspace), copies both folders with their access as it is
  (each workspace's folder stays its own account's only), renames the old ones to <name>.moved (kept, so nothing's lost;
  nothing can quietly keep using them either), then installs this version in the new place with install-service.ps1 and
  install-bridge.ps1, gives the workspaces the same app, points each service there, and starts what was running.
  Delete the .moved folders once everything works.
#>
param(
    [Parameter(Mandatory)] [string]$AppsDir,
    [Parameter(Mandatory)] [string]$DataDir
)

$ErrorActionPreference = "Stop"
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw "Run as Administrator." }

$delta = Get-CimInstance Win32_Service -Filter "Name='Delta'"
if (-not $delta) { throw "Delta isn't installed here: install-service.ps1 installs it (in $AppsDir and $DataDir)." }
$oldApp = Split-Path ($delta.PathName.Trim('"') -replace '"\s.*$', '')
$oldApps = Split-Path $oldApp -Parent
$oldData = (Get-Content (Join-Path $oldApp "appsettings.json") -Raw | ConvertFrom-Json).Delta.DataDirectory
if (-not $oldData) { throw "$oldApp\appsettings.json doesn't say where Delta's data is (Delta:DataDirectory)." }
$AppsDir = [IO.Path]::GetFullPath($AppsDir).TrimEnd('\')
$DataDir = [IO.Path]::GetFullPath($DataDir).TrimEnd('\')
if ($oldApps -eq $AppsDir -and $oldData -eq $DataDir) { Write-Host "Delta is in $AppsDir and $DataDir already."; return }
foreach ($to in $AppsDir, $DataDir) {
    if ((Test-Path $to) -and (Get-ChildItem $to -Force | Select-Object -First 1)) { throw "$to has files in it already: move them away first." }
}
Write-Host "Moving Delta: $oldApps -> $AppsDir, $oldData -> $DataDir"

# Everything that uses either folder, stopped (Host first: it starts and stops the workspaces).
$services = @(@("DeltaHost", "DeltaDoor", "Delta", "DeltaBridge") + @(Get-Service "DeltaPerson-*", "DeltaWorkspace-*" -ErrorAction SilentlyContinue | ForEach-Object Name) |
    ForEach-Object { Get-Service $_ -ErrorAction SilentlyContinue } | Where-Object { $_ })
$wasRunning = @($services | Where-Object Status -ne "Stopped" | ForEach-Object Name)
foreach ($s in $services | Where-Object Status -ne "Stopped") { Stop-Service $s.Name -Force; $s.WaitForStatus("Stopped", "00:01:00") }
# A workspace restarting itself, or one run by hand: nothing from the old folder may still have files open.
# A service says it stopped before its process has ended (closing its databases): waited for, a while.
function Get-Left { @(Get-Process Delta.Agent, delta-bridge -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith("$oldApps\", [StringComparison]::OrdinalIgnoreCase) }) }
for ($i = 0; $i -lt 120 -and (Get-Left); $i++) { Start-Sleep 1 }
$left = Get-Left
if ($left) { throw "Still running from $oldApps (process $($left.Id -join ', ')): stop it, then run this again. Nothing was moved." }

function Start-AsBefore { foreach ($name in $wasRunning) { Start-Service $name -ErrorAction Continue } }

# The old folders, out of the way first (kept: a path still naming them fails rather than using what's there), then copied
# from. A file in one may still be open a while (an antivirus scan): tried again for a minute. If one can't be renamed,
# nothing has changed: what was renamed is put back and the services start as they were.
function Rename-Old([string]$Path) {
    for ($i = 0; ; $i++) {
        try { Rename-Item -LiteralPath $Path -NewName ((Split-Path $Path -Leaf) + ".moved"); return "$Path.moved" }
        catch { if ($i -ge 30) { throw }; Start-Sleep 2 }
    }
}
$renamed = @()
try {
    foreach ($old in $oldData, $oldApps) { $renamed += , @($old, (Rename-Old $old)) }
} catch {
    foreach ($r in $renamed) { Rename-Item -LiteralPath $r[1] -NewName (Split-Path $r[0] -Leaf) }
    Start-AsBefore
    throw "Couldn't rename $old to move it ($($_.Exception.Message)): something has a file in it open. Nothing was moved; Delta runs as before."
}
$fromData = $renamed[0][1]
$fromApps = $renamed[1][1]

function Copy-Folder([string]$From, [string]$To) {
    # Everything, with its owner, access and times; links aren't followed.
    robocopy $From $To /E /COPYALL /DCOPY:DAT /XJ /R:3 /W:5 /NP /NFL /NDL | Out-Host
    if ($LASTEXITCODE -ge 8) {
        throw "Copying $From to $To failed (robocopy $LASTEXITCODE). To go back: Rename-Item '$fromData' '$(Split-Path $oldData -Leaf)'; " +
            "Rename-Item '$fromApps' '$(Split-Path $oldApps -Leaf)'; then start Delta's services."
    }
}
Copy-Folder $fromData $DataDir
Copy-Folder $fromApps $AppsDir
Write-Host "Kept the old folders as $fromData and $fromApps : delete them once everything works."

$undo = "To go back: Rename-Item '$oldData.moved' '$(Split-Path $oldData -Leaf)'; Rename-Item '$oldApps.moved' '$(Split-Path $oldApps -Leaf)'; " +
    "then run install-service.ps1 -InstallDir '$oldApp' -DataDir '$oldData' (and install-bridge.ps1 -InstallDir '$oldApps\bridge' -DataDir '$oldData')."
try {

# This version, in the new place: Delta and Host (publish, access, services, appsettings' DataDirectory), then started.
& (Join-Path $PSScriptRoot "install-service.ps1") -InstallDir (Join-Path $AppsDir "app") -DataDir $DataDir

# The workspaces run the same app, from beside it (as Delta Host's "Update them" does), each service pointed there.
$workspaceApp = Join-Path $AppsDir "workspace-app"
robocopy (Join-Path $AppsDir "app") $workspaceApp /E /NP /NFL /NDL | Out-Host
if ($LASTEXITCODE -ge 8) { throw "Copying the app to $workspaceApp failed (robocopy $LASTEXITCODE)." }
icacls "$workspaceApp\*" /reset /T /C /Q | Out-Null
foreach ($w in Get-CimInstance Win32_Service -Filter "Name LIKE 'DeltaWorkspace-%'") {
    # Another person's is DeltaWorkspace-<their id>.<its name>.
    $of, $its = $w.Name.Substring('DeltaWorkspace-'.Length).Split('.', 2)
    $which = if ($its) { "--name $its --of $of" } else { "--name $of" }
    $path = "`"$workspaceApp\Delta.Agent.exe`" workspace $which"
    $r = Invoke-CimMethod -InputObject $w -MethodName Change -Arguments @{ PathName = $path }
    if ($r.ReturnValue -ne 0) { throw "Couldn't point $($w.Name) at $path (error $($r.ReturnValue))." }
}

# The bridge: built again (it finds Delta's folder in the app beside it) and pointed there.
if (Get-Service DeltaBridge -ErrorAction SilentlyContinue) {
    & (Join-Path $PSScriptRoot "install-bridge.ps1") -InstallDir (Join-Path $AppsDir "bridge") -DataDir $DataDir
}

foreach ($name in $wasRunning | Where-Object { $_ -like "DeltaWorkspace-*" }) { Start-Service $name }

} catch {
    Write-Warning "Installing in the new place failed: $($_.Exception.Message)"
    Write-Warning $undo
    throw
}
Get-Service "Delta*" | Format-Table Name, Status -AutoSize
Write-Host "Delta runs from $AppsDir with its data in $DataDir."

<#
  Publishes Delta and installs/updates it as the "Delta" Windows Service, with Delta Host beside it ("DeltaHost": creates,
  starts, stops, updates and removes the workspaces on this server, on requests signed by your approved devices). Run as
  Administrator.

    ./install-service.ps1            # publish + install (or update) + start both
    ./install-service.ps1 -Uninstall # stop and remove them, and everyone else's Delta and the front door (workspace services
                                     # stay: install-workspace.ps1 -Uninstall; all data stays)

  Everyone's Delta on this server runs from the same app (docs/architecture/household.md): the new version goes in for all of
  them. When one that answered before doesn't after, the version before is put back for everyone, with their databases.

  Delta runs as its own account, NT SERVICE\Delta (a virtual account: no password, nothing to manage), with only the access
  it needs, so that Delta, even if something took it over, can't read the workspaces on this server or change what runs as
  LocalSystem (docs/workspaces.md, "On the same server"). Delta Host runs as LocalSystem: it makes the workspaces' services
  and folders. Every run sets the access below again, so an install from before is moved over and a change by hand is undone:

    the apps' folder (Delta's, the workspaces', the bridge's)    Administrators and SYSTEM change it; everyone else reads
    Delta's folder (its data)                                    Delta reads and writes it, except
      setup.json                                                    this install's setup (who you are, mail, calendars):
                                                                    Delta reads it only
      workspaces\                                                   each workspace's folder: its own account only
      host-private\  backups\                                       Host's own state; Delta's database before a move: no Delta
      database-backups\                                             Delta's databases before the conversion or a migration: Delta's
      bridge\                                                       the message bridge's: Delta reads bridge_key.txt only
      host\                                                         Delta's requests to Host: Delta writes in it, can't replace it
      updates\                                                      the builds Delta hands its devices: Delta reads them only
      updates-private\                                              Delta's update key (made here, once): no Delta
      machine\                                                      the GPU's turn: everyone's Delta and the workspaces
      people\  door\                                                other people's Deltas, and who has one: Delta Host sets
                                                                    these when it adds someone
    the wake-word training's folder (Delta.WakeWordWork)          Delta writes it, except the Python it runs (.venv and the
                                                                    folders its packages are in): read only, to everyone but
                                                                    Administrators, since the workspaces run that Python too

  Where: an install stays where it is (delta-paths.ps1); a new one goes in Program Files\Delta\app and ProgramData\Delta,
  or -InstallDir and -DataDir. Best on a drive Windows Defender doesn't scan: on one it does, Defender scanned every database
  write while the machine was busy, and a scan of delta.db-wal held a commit for 24 seconds, so every other writer gave up
  ("database is locked"). -DataDir is written into the app's appsettings.json (Delta:DataDirectory), which is where Delta,
  the workspaces' app (a copy of it) and the bridge (the app folder beside its own) all find it. To move an install:
  move-delta.ps1.

  This install's setup is setup.json in Delta's folder (setup.example.json shows what goes in it): never in the app, so a
  build or a publish has none of it, and an update leaves it as it is.

  Delta's model key (anthropic_key.txt) is saved in its folder from the website's setup guide.

  The first time: run it, open the address it prints, make the account, and follow the guide (pair the phone, Delta's
  model key, Personal on this server, its connectors).
#>
param(
    [switch]$Uninstall,
    [string]$InstallDir = "",
    [string]$DataDir = ""
)
. (Join-Path $PSScriptRoot "delta-paths.ps1")
$repoRoot = Split-Path $PSScriptRoot -Parent
$paths = Get-DeltaPaths
if (-not $InstallDir) { $InstallDir = Join-Path $paths.Apps "app" }
if (-not $DataDir) { $DataDir = $paths.Data }

$ErrorActionPreference = "Stop"
$name = "Delta"
$hostName = "DeltaHost"
$account = "NT SERVICE\$name"
$existing = Get-Service $name -ErrorAction SilentlyContinue
$existingHost = Get-Service $hostName -ErrorAction SilentlyContinue

# Everything that runs from the app folder, in the order it stops: Host first (it starts others), then the way in.
function Get-AppServices {
    @(@(Get-Service $hostName, "DeltaDoor" -ErrorAction SilentlyContinue) + @(Get-Service "DeltaPerson-*") + @(Get-Service $name -ErrorAction SilentlyContinue) |
        Where-Object { $_ })
}
function Stop-AppServices {
    foreach ($s in Get-AppServices) {
        if ($s.Status -ne "Stopped") { Stop-Service $s.Name -Force; $s.WaitForStatus("Stopped", "00:00:45") }
    }
}
if ($Uninstall) {
    Stop-AppServices
    foreach ($s in Get-AppServices) { sc.exe delete $s.Name | Out-Null; Write-Host "Removed the $($s.Name) service." }
    return
}

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw "Run as Administrator." }

# Built beside the app there is, which runs until the new one is ready and is kept until the new one answers.
$InstallDir = [IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
$newApp = "$InstallDir.new"
$oldApp = "$InstallDir.old"
if (Test-Path $newApp) { Remove-Item -LiteralPath $newApp -Recurse -Force }
dotnet publish (Join-Path $repoRoot "src\Core\Delta.Agent\Delta.Agent.csproj") -c Release -r win-x64 --self-contained false -o $newApp
if ($LASTEXITCODE -ne 0) { throw "publish failed (nothing was changed)" }
# Delta's folder, where the app (and the workspaces' copy of it, and the bridge) will look for it.
$settingsFile = Join-Path $newApp "appsettings.json"
$settings = [System.Text.Json.Nodes.JsonNode]::Parse((Get-Content $settingsFile -Raw))
$settings["Delta"]["DataDirectory"] = [System.Text.Json.Nodes.JsonValue]::Create([string]$DataDir)
$indented = New-Object System.Text.Json.JsonSerializerOptions
$indented.WriteIndented = $true
Set-Content -LiteralPath $settingsFile -Value $settings.ToJsonString($indented) -Encoding utf8NoBOM

# A folder may be in use a moment after its service stopped (the process ending, an antivirus scan): tried for 30 seconds.
function Move-App([string]$From, [string]$To) {
    for ($i = 0; ; $i++) {
        try { [IO.Directory]::Move($From, $To); return }
        catch { if ($i -ge 60) { throw }; Start-Sleep -Milliseconds 500 }
    }
}

# Who answers now has to answer after, or everything below is undone. Host stops first: it could be adding or removing someone.
if ($existingHost -and $existingHost.Status -ne "Stopped") { Stop-Service $hostName -Force; $existingHost.WaitForStatus("Stopped", "00:00:45") }
$must = @()
if ($existing) {
    $must = @(& (Join-Path $newApp "Delta.Agent.exe") server answering)
    if ($LASTEXITCODE -ne 0) { if ($existingHost) { Start-Service $hostName }; throw "Couldn't tell which services answer (nothing was changed)." }
}
$hadApp = Test-Path $InstallDir
try {
    Stop-AppServices
    if (Test-Path $oldApp) { Remove-Item -LiteralPath $oldApp -Recurse -Force }
    if ($hadApp) { Move-App $InstallDir $oldApp }
    Move-App $newApp $InstallDir
} catch {
    if ($hadApp -and -not (Test-Path $InstallDir)) { Move-App $oldApp $InstallDir }
    foreach ($s in Get-AppServices) { Start-Service $s.Name -ErrorAction Continue }
    throw
}
$since = [DateTime]::UtcNow.ToString("o")

$exe = Join-Path $InstallDir "Delta.Agent.exe"
$problem = $null
try {
if (-not $existing) {
    New-Service -Name $name -BinaryPathName "`"$exe`"" -DisplayName "Delta personal assistant" `
        -Description "Delta: personal assistant agent (Claude + Home Assistant). Listens on port 5180." -StartupType Automatic | Out-Null
    sc.exe failure $name reset= 86400 actions= restart/5000/restart/30000/restart/60000 | Out-Null
    Write-Host "Installed the $name service."
}
# Its own account, every run (an install from before ran as LocalSystem).
sc.exe config $name obj= $account | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Couldn't set $name to run as $account." }
if (-not $existingHost) {
    # LocalSystem: it makes services and data folders. It does only what an approved device signed.
    New-Service -Name $hostName -BinaryPathName "`"$exe`" host" -DisplayName "Delta Host" `
        -Description "Delta Host: runs Delta's workspaces on this server, on requests signed by your approved devices." -StartupType Automatic | Out-Null
    sc.exe failure $hostName reset= 86400 actions= restart/5000/restart/30000/restart/60000 | Out-Null
    Write-Host "Installed the $hostName service."
}
# What each runs, every run: an install somewhere else before (C:\Delta) runs from this folder now.
$runs = @(@($name, "`"$exe`""), @($hostName, "`"$exe`" host"))
if (Get-Service "DeltaDoor" -ErrorAction SilentlyContinue) { $runs += , @("DeltaDoor", "`"$exe`" door") }
foreach ($s in Get-Service "DeltaPerson-*") { $runs += , @($s.Name, "`"$exe`" --Delta:Person=$($s.Name.Substring('DeltaPerson-'.Length))") }
foreach ($s in $runs) {
    $svc = Get-CimInstance Win32_Service -Filter "Name='$($s[0])'"
    if ($svc.PathName -ne $s[1]) {
        $r = Invoke-CimMethod -InputObject $svc -MethodName Change -Arguments @{ PathName = $s[1] }
        if ($r.ReturnValue -ne 0) { throw "Couldn't point $($s[0]) at $($s[1]) (error $($r.ReturnValue))." }
        Write-Host "$($s[0]) runs $($s[1]) now (was $($svc.PathName))."
    }
}

# ---- who may do what (see above) ----

$system = New-Object Security.Principal.SecurityIdentifier("S-1-5-18")
$admins = New-Object Security.Principal.SecurityIdentifier("S-1-5-32-544")
$users = New-Object Security.Principal.SecurityIdentifier("S-1-5-32-545")
$allServices = New-Object Security.Principal.SecurityIdentifier("S-1-5-80-0")  # NT SERVICE\ALL SERVICES
$delta = New-Object Security.Principal.NTAccount($account)
$peopleAccounts = @(Get-Service "DeltaPerson-*" | ForEach-Object { New-Object Security.Principal.NTAccount("NT SERVICE\$($_.Name)") })
$workspaceAccounts = @(Get-Service "DeltaWorkspace-*" -ErrorAction SilentlyContinue | ForEach-Object { New-Object Security.Principal.NTAccount("NT SERVICE\$($_.Name)") })

function Allow($Who, [string]$Rights, [string]$Applies = "All") {
    # All: the folder and everything in it. Here: the folder itself only. Inside: what's in it, not the folder.
    $inherit = if ($Applies -eq "Here") { "None" } else { "ContainerInherit,ObjectInherit" }
    $propagate = if ($Applies -eq "Inside") { "InheritOnly" } else { "None" }
    New-Object Security.AccessControl.FileSystemAccessRule($Who, $Rights, $inherit, $propagate, "Allow")
}

# The folder, made if it isn't there, with exactly this access (nothing inherited), SYSTEM and Administrators in full and
# Administrators the owner of it and everything in it (an owner can always change who may use a thing, so nothing Delta's
# account made stays its own).
# -Deep: of everything in it too (a folder Delta's account could write in before); else of the folder itself.
function Set-Folder([string]$Path, [object[]]$Rules = @(), [switch]$Deep) {
    New-Item -ItemType Directory -Force $Path | Out-Null
    if ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "$Path is a link to somewhere else: remove it, then run this again."
    }
    if ($Deep) { icacls $Path /setowner "*S-1-5-32-544" /T /C /Q | Out-Null }
    $acl = New-Object Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    $acl.SetOwner($admins)
    foreach ($rule in @((Allow $system FullControl), (Allow $admins FullControl)) + $Rules) { $acl.AddAccessRule($rule) }
    Set-Acl -LiteralPath $Path -AclObject $acl
}

# Adds one rule to what a file or folder has (someone else's folder: nothing else is changed).
function Add-Access([string]$Path, $Rule) {
    $acl = Get-Acl -LiteralPath $Path
    $acl.AddAccessRule($Rule)
    Set-Acl -LiteralPath $Path -AclObject $acl
}

# The apps: what runs as LocalSystem (Host, the bridge) and as the workspaces' accounts is read here, so only Administrators
# may change it. A drive's default lets any user add files (a DLL beside an exe is loaded by it).
$appsRoot = Split-Path $InstallDir -Parent
$apps = if ((Split-Path $appsRoot -Parent)) { $appsRoot } else { $InstallDir }  # never a drive's root
Set-Folder $apps @((Allow $users ReadAndExecute), (Allow $allServices ReadAndExecute))
icacls "$apps\*" /reset /T /C /Q | Out-Null  # everything in it as the folder says, with nothing added by whoever made it
$workspaceApp = Join-Path $appsRoot "workspace-app"  # beside Delta's own (WindowsHostActions.ForServer)
if ((Test-Path $workspaceApp) -and -not $workspaceApp.StartsWith("$apps\", [StringComparison]::OrdinalIgnoreCase)) {
    Set-Folder $workspaceApp @((Allow $users ReadAndExecute), (Allow $allServices ReadAndExecute))
}

# Delta's folder: Delta's, apart from the folders below.
Set-Folder $DataDir @((Allow $delta Modify))
# This install's setup: Delta reads it, and only Administrators change it (as they do the app's appsettings.json).
$setupFile = Join-Path $DataDir "setup.json"
if (Test-Path $setupFile) {
    $setupAcl = New-Object Security.AccessControl.FileSecurity
    $setupAcl.SetAccessRuleProtection($true, $false)
    $setupAcl.SetOwner($admins)
    foreach ($who in $system, $admins) { $setupAcl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($who, "FullControl", "Allow"))) }
    $setupAcl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($delta, "Read", "Allow")))
    Set-Acl -LiteralPath $setupFile -AclObject $setupAcl
}
Set-Folder (Join-Path $DataDir "workspaces")       # each workspace's own folder keeps its own access (its account only)
Set-Folder (Join-Path $DataDir "host-private") -Deep  # what Host trusts: the owner key it pinned, the requests it did
Set-Folder (Join-Path $DataDir "backups") -Deep       # Delta's database before a move into a workspace: that workspace's data
# Host's queue: Delta adds requests and reads results, but can't replace the folders with links (for LocalSystem to write
# or delete through).
$hostQueue = Join-Path $DataDir "host"
$queueRules = @((Allow $delta "ReadAndExecute, CreateFiles, CreateDirectories" Here), (Allow $delta Modify Inside))
Set-Folder $hostQueue $queueRules -Deep
foreach ($sub in "requests", "results") { Set-Folder (Join-Path $hostQueue $sub) $queueRules -Deep }
# What Host kept in the queue's folder before: moved to its own while Delta isn't running.
foreach ($file in "owner.pin", "seen.json") {
    $old = Join-Path $hostQueue $file
    $new = Join-Path $DataDir "host-private\$file"
    if (Test-Path $old) {
        if (-not (Test-Path $new)) { Move-Item $old $new } else { Remove-Item $old -Force }
    }
}
# Updates for Delta's devices (docs/updates.md): Delta hands out what's signed and published here, and can't change it; the key
# that signs is made once by this install, and only Administrators (who publish) and SYSTEM can read it.
Set-Folder (Join-Path $DataDir "updates-private") -Deep
Set-Folder (Join-Path $DataDir "updates") @(@($delta) + $peopleAccounts | ForEach-Object { Allow $_ ReadAndExecute }) -Deep
& $exe updates init
if ($LASTEXITCODE -ne 0) { throw "Couldn't make Delta's update key." }

# The machine's GPU turn: everyone's Delta and every workspace here.
Set-Folder (Join-Path $DataDir "machine") (@((Allow $delta Modify)) + @($workspaceAccounts + $peopleAccounts | ForEach-Object { Allow $_ Modify })) -Deep
# The message bridge's folder (its sessions and key store): its own (LocalSystem). Delta and the workspaces read its key.
$bridge = Join-Path $DataDir "bridge"
Set-Folder $bridge -Deep
$bridgeKey = Join-Path $bridge "bridge_key.txt"
if (Test-Path $bridgeKey) {
    # Not another person's workspace (DeltaWorkspace-robin.personal): the bridge has the texts of whoever runs the install.
    foreach ($who in @($delta) + @($workspaceAccounts | Where-Object { $_.Value -notlike "*.*" })) {
        Add-Access $bridgeKey (New-Object Security.AccessControl.FileSystemAccessRule($who, "Read", "Allow"))
    }
}

# The wake-word training's folder (it's also where transcribing finds its Python): Delta trains in it. The Python it runs,
# which the workspaces' accounts run too, is read only: the venv, and the folders its packages are loaded from (a .pth or
# an editable install's paths), since a file Delta's account put there would run in theirs.
$config = (Get-Content (Join-Path $InstallDir "appsettings.json") -Raw | ConvertFrom-Json).Delta
$setup = if (Test-Path $setupFile) { (Get-Content $setupFile -Raw | ConvertFrom-Json).Delta } else { $null }
$wakeWork = if ($setup.WakeWordWork) { $setup.WakeWordWork } elseif ($config.WakeWordWork) { $config.WakeWordWork } else { Join-Path $DataDir "wakeword-training" }
$wakeScripts = if ($setup.WakeWordScripts) { $setup.WakeWordScripts } elseif ($config.WakeWordScripts) { $config.WakeWordScripts } else { Join-Path $InstallDir "wakeword" }
$venv = Join-Path $wakeWork ".venv"
$venvPython = Join-Path $venv "Scripts\python.exe"
$venvPip = Join-Path $venv "Scripts\pip.exe"
$scriptReqs = Join-Path $InstallDir "Scripts\requirements.txt"

# If no Python venv exists yet and system Python is installed, create a lightweight venv for helper scripts (e.g. Garmin sync).
if (-not (Test-Path $venvPython)) {
    $sysPython = Get-Command python -ErrorAction SilentlyContinue
    if ($sysPython) {
        New-Item -ItemType Directory -Force $wakeWork | Out-Null
        Write-Host "Creating Delta's Python virtual environment at $venv..."
        & $sysPython.Source -m venv $venv
    }
}
# Ensure helper script dependencies (garth, garminconnect) are installed before locking .venv read-only.
if ((Test-Path $venvPython) -and (Test-Path $venvPip) -and (Test-Path $scriptReqs)) {
    & $venvPython -c "import garth, garminconnect" 2>$null
    if ($LASTEXITCODE -ne 0) {
        Write-Host "Installing Delta helper Python packages from $scriptReqs..."
        & $venvPip install --quiet -r $scriptReqs
        if ($LASTEXITCODE -ne 0) {
            Write-Warning "Couldn't install optional Python packages from $scriptReqs (Garmin Connect sync won't run until installed)."
        }
    }
}
if (Test-Path $wakeWork) {
    Add-Access $wakeWork (Allow $delta Modify)
    $code = @()
    if (Test-Path $venv) {
        $code += $venv
        $sitePackages = Join-Path $venv "Lib\site-packages"
        $paths = @(Get-ChildItem $sitePackages -Filter "*.pth" -ErrorAction SilentlyContinue | Get-Content |
            Where-Object { $_ -and -not $_.StartsWith("import") -and -not $_.StartsWith("#") })
        $paths += @(Get-ChildItem $sitePackages -Filter "__editable__*finder.py" -ErrorAction SilentlyContinue | Get-Content -Raw |
            ForEach-Object { [regex]::Matches($_, "'([A-Za-z]:\\\\[^']+)'") } | ForEach-Object { $_.Groups[1].Value -replace '\\\\', '\' })
        foreach ($p in $paths) {
            $full = [IO.Path]::GetFullPath($p.Trim())
            if ($full.StartsWith("$wakeWork\", [StringComparison]::OrdinalIgnoreCase)) {
                # The folder right under the work folder it's in.
                $code += Join-Path $wakeWork ($full.Substring($wakeWork.Length + 1).Split('\')[0])
            }
        }
        # The Python the venv was made from (home in pyvenv.cfg): Delta's and the workspaces' accounts must read it.
        $pythonHome = (Get-Content (Join-Path $venv "pyvenv.cfg") | Where-Object { $_ -match '^\s*home\s*=' }) -replace '^\s*home\s*=\s*', ''
        if ($pythonHome -and (Test-Path $pythonHome)) {
            Add-Access $pythonHome (Allow $delta ReadAndExecute)
            Add-Access $pythonHome (Allow $allServices ReadAndExecute)
        }
    }
    foreach ($dir in $code | Where-Object { Test-Path $_ } | Sort-Object -Unique) {
        Set-Folder $dir @((Allow $users ReadAndExecute), (Allow $allServices ReadAndExecute))
        Write-Host "Made $dir read only (Python run by Delta and the workspaces)."
    }
}
if (Test-Path $wakeScripts) { Add-Access $wakeScripts (Allow $delta ReadAndExecute) }

# Where Delta's account could change what a later run of this script publishes (as Administrator): said, not changed.
foreach ($folder in @($repoRoot, $wakeScripts) | Where-Object { Test-Path $_ }) {
    # Everyone, Authenticated Users, Users, every service: any that may write (or a generic write or all).
    $open = (Get-Acl -LiteralPath $folder).GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]) | Where-Object {
        $_.AccessControlType -eq "Allow" -and ([int64]$_.FileSystemRights -band 0x50000006) -and
        $_.IdentityReference.Value -in "S-1-1-0", "S-1-5-11", "S-1-5-32-545", "S-1-5-80-0"
    }
    if ($open) {
        $names = @($open | ForEach-Object { $_.IdentityReference.Translate([Security.Principal.NTAccount]).Value } | Sort-Object -Unique) -join ", "
        Write-Warning ("$folder can be changed by $names, which includes Delta's account, and this script publishes from it " +
            "as Administrator: take that access away (on the drive, or this folder).")
    }
}

# Logging to the event log: the source is made once by an administrator (Delta's account may not).
if (-not [Diagnostics.EventLog]::SourceExists("Delta.Agent")) {
    [Diagnostics.EventLog]::CreateEventSource("Delta.Agent", "Application")
}

# Everyone's Delta, then the front door. When one that answered before doesn't, this stops them and puts back the databases
# the new version upgraded; the app is put back below.
& $exe server start --since $since --must ($must -join ",")
if ($LASTEXITCODE -ne 0) { throw "The new version didn't answer for everyone (see above)." }

} catch { $problem = $_ }
if ($problem) {
    if (-not $hadApp) { throw $problem }  # a first install: nothing to go back to
    Write-Warning "$($problem.Exception.Message) Putting the version before back."
    Stop-AppServices
    # Before the start above got to it (a step before failed), nothing was upgraded and there's nothing to put back.
    $failedApp = "$InstallDir.failed"
    if (Test-Path $failedApp) { Remove-Item -LiteralPath $failedApp -Recurse -Force }
    Move-App $InstallDir $failedApp
    Move-App $oldApp $InstallDir
    foreach ($s in @(Get-AppServices)[-1..-99] | Where-Object { $_ }) { Start-Service $s.Name -ErrorAction Continue }
    throw "Not updated: $($problem.Exception.Message) The version before runs again. The new one is in $failedApp."
}
if (Test-Path $oldApp) { Remove-Item -LiteralPath $oldApp -Recurse -Force -ErrorAction Continue }
Start-Service $hostName
(Get-Service $hostName).WaitForStatus("Running", "00:00:30")
Write-Host "$name (as $account) and $hostName are running."
$urls = $config.Urls
$port = if ($urls -match ':(\d+)') { $Matches[1] } else { "5180" }
Write-Host "Open http://$($env:COMPUTERNAME):$port (or this machine's https address) to make the account and follow the setup guide."
if (Get-Service "DeltaWorkspace-*" -ErrorAction SilentlyContinue) {
    Write-Host "The workspaces here still run the app they had: Settings → Overview → Delta Host → Update them."
}

<#
  Installs (or updates) a workspace instance: a separate agent with its own data, secrets and model key that connects
  to Delta (docs/workspaces.md, "Running workspaces"). Any number can run on one machine, each under its own name.

  On Delta's own server you don't need this: Delta Host (install-service.ps1) creates, updates and removes workspaces
  there from the website or the phone (Settings → Add a workspace → Create on this server).

  On the server (run as Administrator):
    ./install-workspace.ps1 -Name hgc
      Publishes to <apps>\workspace-app (shared by every workspace service, apart from Delta's own <apps>\app),
      makes <Delta's folder>\workspaces\hgc readable only by its service account (NT SERVICE\DeltaWorkspace-hgc)
      and Administrators, and runs the Windows service DeltaWorkspace-hgc as that account. -AppsDir and -DataDir as
      install-service.ps1 has them (not on C:, where Defender's scans stalled the databases).

  On a laptop, use DeltaWorkspace.exe instead (src/Interfaces/Desktop/build.ps1 -Workspace): one file, no repository or administrator
  needed, and none of Delta's own settings copied onto that computer.

  Then, once, on the same machine:
    <app>\Delta.Agent.exe workspace --name hgc pair --hub https://delta.example.com   # code: Settings → Add a workspace
  approve it on the website (Settings → HGC) or the phone (Settings → Workspaces → HGC) after comparing fingerprints,
  and set it up on that page: its model key under Model and desks, then Connectors.

    ./install-workspace.ps1 -Name hgc -Uninstall   # stops and removes the service or task; its data folder stays
#>
param(
    [Parameter(Mandatory)] [ValidatePattern('^[a-z0-9][a-z0-9-]{0,31}$')] [string]$Name,
    [switch]$User,
    [switch]$Uninstall,
    [string]$AppsDir = "",
    [string]$DataDir = ""
)
. (Join-Path $PSScriptRoot "delta-paths.ps1")
$repoRoot = Split-Path $PSScriptRoot -Parent
$paths = Get-DeltaPaths
if (-not $AppsDir) { $AppsDir = $paths.Apps }
if (-not $DataDir) { $DataDir = $paths.Data }

$ErrorActionPreference = "Stop"
$service = "DeltaWorkspace-$Name"
$project = Join-Path $repoRoot "src\Core\Delta.Agent\Delta.Agent.csproj"

if ($User) {
    throw "On a laptop, use DeltaWorkspace.exe (src/Interfaces/Desktop/build.ps1 -Workspace): it needs no administrator, and copies none of Delta's own settings there."
}

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw "Run as Administrator (on a laptop, use DeltaWorkspace.exe instead)." }

$appDir = Join-Path $AppsDir "workspace-app"
$dataDir = Join-Path $DataDir "workspaces\$Name"
$all = @(Get-Service "DeltaWorkspace-*" -ErrorAction SilentlyContinue)
$running = @($all | Where-Object Status -ne "Stopped")
foreach ($s in $running) { Stop-Service $s.Name -Force; $s.WaitForStatus("Stopped", "00:00:30") }

if ($Uninstall) {
    if (Get-Service $service -ErrorAction SilentlyContinue) { sc.exe delete $service | Out-Null }
    foreach ($s in @($running | Where-Object Name -ne $service)) { Start-Service $s.Name }
    Write-Host "Removed the $service service. Its data stays in $dataDir."
    return
}

dotnet publish $project -c Release -r win-x64 --self-contained false -o $appDir
if ($LASTEXITCODE -ne 0) { throw "publish failed" }
# Delta's folder (its workspaces\<name> is where the app finds this one's: DeltaOptions.ServerDataDirectory).
$settingsFile = Join-Path $appDir "appsettings.json"
$dataJson = $DataDir.Replace('\', '\\')
$settingsText = [regex]::Replace((Get-Content $settingsFile -Raw), '("DataDirectory"\s*:\s*)"[^"]*"', { param($m) $m.Groups[1].Value + '"' + $dataJson + '"' })
Set-Content -LiteralPath $settingsFile -Value $settingsText -NoNewline -Encoding utf8NoBOM
$exe = Join-Path $appDir "Delta.Agent.exe"
$admins = New-Object Security.Principal.SecurityIdentifier("S-1-5-32-544")
# The app every workspace service runs: only Administrators and SYSTEM may change it (install-service.ps1 sets the same on
# the apps' folder), so neither Delta's account nor a workspace's can put code in it for the others to run.
$appAcl = New-Object Security.AccessControl.DirectorySecurity
$appAcl.SetAccessRuleProtection($true, $false)
$appAcl.SetOwner($admins)
foreach ($rule in @(
        @("S-1-5-18", "FullControl"), @("S-1-5-32-544", "FullControl"), @("S-1-5-32-545", "ReadAndExecute"), @("S-1-5-80-0", "ReadAndExecute"))) {
    $appAcl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule((New-Object Security.Principal.SecurityIdentifier($rule[0])),
        $rule[1], "ContainerInherit,ObjectInherit", "None", "Allow")))
}
Set-Acl -LiteralPath $appDir -AclObject $appAcl
icacls "$appDir\*" /reset /T /C /Q | Out-Null

if (-not (Get-Service $service -ErrorAction SilentlyContinue)) {
    New-Service -Name $service -BinaryPathName "`"$exe`" workspace --name $Name" -DisplayName "Delta workspace: $Name" `
        -Description "A Delta workspace: its own agent, data and model key, connected to Delta." -StartupType Automatic | Out-Null
    # Its own virtual account: the folder below is readable by it, SYSTEM and Administrators only, so other workspaces and
    # Delta (its own account, NT SERVICE\Delta: install-service.ps1) can't read this one's files.
    sc.exe config $service obj= "NT SERVICE\$service" | Out-Null
    Write-Host "Installed the $service service."
}
# What it runs, every run: one installed somewhere else before (C:\Delta) runs from this folder now.
$svc = Get-CimInstance Win32_Service -Filter "Name='$service'"
$path = "`"$exe`" workspace --name $Name"
if ($svc.PathName -ne $path) {
    $r = Invoke-CimMethod -InputObject $svc -MethodName Change -Arguments @{ PathName = $path }
    if ($r.ReturnValue -ne 0) { throw "Couldn't point $service at $path (error $($r.ReturnValue))." }
}
# Restarted when it ends unexpectedly or with an error code: that's also how it restarts after a setup change from a device
# (Settings → its page), so the waits stay short and the count resets within the hour. Set on every run, so an
# older service gets it too.
sc.exe failure $service reset= 3600 actions= restart/5000/restart/5000/restart/30000 | Out-Null
sc.exe failureflag $service 1 | Out-Null

New-Item -ItemType Directory -Force $dataDir | Out-Null
if ((Get-Item -LiteralPath $dataDir -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "$dataDir is a link to somewhere else: remove it." }
$acl = New-Object Security.AccessControl.DirectorySecurity
$acl.SetAccessRuleProtection($true, $false)  # no inherited access
$acl.SetOwner($admins)  # whoever made the folder: its owner could always change who may read it
foreach ($who in "NT AUTHORITY\SYSTEM", "BUILTIN\Administrators", "NT SERVICE\$service") {
    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($who, "FullControl", "ContainerInherit,ObjectInherit", "None", "Allow")))
}
Set-Acl -Path $dataDir -AclObject $acl
# The machine's message bridge (docs/orchestrator.md, "Machine services"): it may read its key to talk to it. The bridge
# decides which one workspace gets the texts (its claim). Delta Host does the same for the workspaces it sees.
$bridgeKey = Join-Path (Split-Path $dataDir -Parent | Split-Path -Parent) "bridge\bridge_key.txt"
if (Test-Path $bridgeKey) {
    $keyAcl = Get-Acl $bridgeKey
    $keyAcl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule("NT SERVICE\$service", "Read", "Allow")))
    Set-Acl -Path $bridgeKey -AclObject $keyAcl
}
# And take its turn at the GPU with Delta and the other workspaces here (the machine's folder).
$machine = Join-Path (Split-Path $dataDir -Parent | Split-Path -Parent) "machine"
New-Item -ItemType Directory -Force $machine | Out-Null
$machineAcl = Get-Acl $machine
$machineAcl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule("NT SERVICE\$service", "Modify",
    "ContainerInherit,ObjectInherit", "None", "Allow")))
Set-Acl -Path $machine -AclObject $machineAcl

foreach ($s in @($running | Where-Object Name -ne $service)) { Start-Service $s.Name }
Start-Service $service
(Get-Service $service).WaitForStatus("Running", "00:00:30")
Write-Host "$service is running. Data and log: $dataDir\workspace.log"
Write-Host "Not paired yet? & '$exe' workspace --name $Name pair --hub https://delta.example.com   (then Settings → $Name)"

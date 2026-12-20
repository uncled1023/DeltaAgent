<#
  Builds delta-bridge (Google Messages + Messenger → Delta) and installs/updates it as the
  "DeltaBridge" Windows Service. Run as Administrator. Needs Go (winget install GoLang.Go).

    ./install-bridge.ps1             # build + install (or update) + start
    ./install-bridge.ps1 -Uninstall  # stop and remove the service

  One-time setup before the service has anything to do (see docs/delta.md, "Message bridges"):
    <apps>\bridge\delta-bridge.exe pair-gmessages    # tap the emoji it prints on the phone
    <apps>\bridge\delta-bridge.exe login-messenger
  Cookie files, sessions, the encrypted-chat key store and bridge.log live in the bridge folder of Delta's,
  <Delta's folder>\bridge (SYSTEM and Administrators only). Delta's account (NT SERVICE\Delta) and the workspaces'
  may read bridge_key.txt there, and nothing else in it. The bridge finds Delta's folder in Delta's appsettings.json, in
  the app folder beside its own (<apps>\app): install it beside Delta's, with -DataDir as install-service.ps1 has it.
#>
param(
    [switch]$Uninstall,
    [string]$InstallDir = "",
    [string]$DataDir = ""
)
. (Join-Path $PSScriptRoot "delta-paths.ps1")
$repoRoot = Split-Path $PSScriptRoot -Parent
$paths = Get-DeltaPaths
if (-not $InstallDir) { $InstallDir = Join-Path $paths.Apps "bridge" }
if (-not $DataDir) { $DataDir = $paths.Data }

$ErrorActionPreference = "Stop"
$name = "DeltaBridge"
$existing = Get-Service $name -ErrorAction SilentlyContinue

if ($existing -and $existing.Status -ne "Stopped") { Stop-Service $name -Force; $existing.WaitForStatus("Stopped", "00:00:30") }
if ($Uninstall) {
    if ($existing) { sc.exe delete $name | Out-Null; Write-Host "Removed the $name service." }
    return
}

$go = (Get-Command go -ErrorAction SilentlyContinue).Source
if (-not $go) { $go = "C:\Program Files\Go\bin\go.exe" }
New-Item -ItemType Directory -Force $InstallDir | Out-Null
Push-Location (Join-Path $repoRoot "src\Connectors\MessageBridge")
try {
    & $go build -trimpath -o (Join-Path $InstallDir "delta-bridge.exe") .
    if ($LASTEXITCODE -ne 0) { throw "go build failed" }
} finally { Pop-Location }

$exe = Join-Path $InstallDir "delta-bridge.exe"
if (-not $existing) {
    New-Service -Name $name -BinaryPathName "`"$exe`"" -DisplayName "Delta message bridge" `
        -Description "Forwards Google Messages and Messenger messages to Delta." -StartupType Automatic | Out-Null
    # No service dependency on Delta: that would stop the bridge whenever Delta is redeployed.
    # The bridge queues and retries while Delta is restarting.
    sc.exe failure $name reset= 86400 actions= restart/10000/restart/60000/restart/300000 | Out-Null
}
# What it runs, every run: one installed somewhere else before (C:\Delta) runs from this folder now.
$svc = Get-CimInstance Win32_Service -Filter "Name='$name'"
if ($svc.PathName -ne "`"$exe`"") {
    $r = Invoke-CimMethod -InputObject $svc -MethodName Change -Arguments @{ PathName = "`"$exe`"" }
    if ($r.ReturnValue -ne 0) { throw "Couldn't point $name at $exe (error $($r.ReturnValue))." }
}
# Its folder, if install-service.ps1 hasn't made it: SYSTEM's and Administrators' only (not Delta's, which it's inside).
$bridgeDir = Join-Path $DataDir "bridge"
if (-not (Test-Path $bridgeDir)) {
    New-Item -ItemType Directory -Force $bridgeDir | Out-Null
    $dirAcl = New-Object Security.AccessControl.DirectorySecurity
    $dirAcl.SetAccessRuleProtection($true, $false)
    foreach ($who in "S-1-5-18", "S-1-5-32-544") {
        $dirAcl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule((New-Object Security.Principal.SecurityIdentifier($who)),
            "FullControl", "ContainerInherit,ObjectInherit", "None", "Allow")))
    }
    Set-Acl -LiteralPath $bridgeDir -AclObject $dirAcl
}
Start-Service $name
# The key it makes when it first starts: Delta reads it to talk to the bridge (install-service.ps1 does this too, once the
# key is there; Delta Host gives each workspace the same).
$bridgeKey = Join-Path $bridgeDir "bridge_key.txt"
for ($i = 0; $i -lt 20 -and -not (Test-Path $bridgeKey); $i++) { Start-Sleep -Milliseconds 500 }
if ((Test-Path $bridgeKey) -and (Get-Service "Delta" -ErrorAction SilentlyContinue)) {
    $acl = Get-Acl $bridgeKey
    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule("NT SERVICE\Delta", "Read", "Allow")))
    Set-Acl -Path $bridgeKey -AclObject $acl
}
Write-Host "$name is running. Log: $bridgeDir\bridge.log"

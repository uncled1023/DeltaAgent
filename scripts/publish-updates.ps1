<#
  Builds the parts of Delta that update themselves and hands them to Delta's devices (docs/updates.md): each gets the next
  version, is built, and is signed with Delta's update key, which only an administrator can use. Run as Administrator, on
  Delta's server, after install-service.ps1 (which makes the key).

    ./publish-updates.ps1                       # all four
    ./publish-updates.ps1 -Desktop -Workspace   # only those

  -Desktop: Delta.exe (the desktop app). -Workspace: DeltaWorkspace.exe (the workspace for another computer). -Phone: the
  phone app (Delta.apk, signed as the installed one is, so Android takes it as an update). -Setup: DeltaSetup.exe, what
  Delta's website offers a new computer to install the desktop app or the workspace (docs/operations/install.md).
  The versions it sets are in the projects: commit them with the change they ship.
#>
param(
    [switch]$Desktop,
    [switch]$Workspace,
    [switch]$Phone,
    [switch]$Setup,
    [string]$InstallDir = ""
)
. (Join-Path $PSScriptRoot "delta-paths.ps1")
$repoRoot = Split-Path $PSScriptRoot -Parent
if (-not $InstallDir) { $InstallDir = Join-Path (Get-DeltaPaths).Apps "app" }

$ErrorActionPreference = "Stop"
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw "Run as Administrator: only they can use Delta's update key." }
if (-not ($Desktop -or $Workspace -or $Phone -or $Setup)) { $Desktop = $Workspace = $Phone = $Setup = $true }
$delta = Join-Path $InstallDir "Delta.Agent.exe"
if (-not (Test-Path $delta)) { throw "Delta isn't installed at $InstallDir (install-service.ps1)." }

# The next patch version in a project's <Version> (1.0.4 → 1.0.5).
function Step-Version([string]$Project) {
    $text = Get-Content $Project -Raw
    if ($text -notmatch '<Version>(\d+)\.(\d+)\.(\d+)</Version>') { throw "$Project has no <Version>x.y.z</Version>." }
    $next = "$($Matches[1]).$($Matches[2]).$([int]$Matches[3] + 1)"
    Set-Content -LiteralPath $Project -Value ($text -replace '<Version>\d+\.\d+\.\d+</Version>', "<Version>$next</Version>") -NoNewline -Encoding utf8NoBOM
    $next
}

function Publish([string]$Component, [string]$File, [string]$Version) {
    & $delta updates publish $Component $File $Version
    if ($LASTEXITCODE -ne 0) { throw "Couldn't publish $Component." }
}

if ($Desktop) {
    $version = Step-Version (Join-Path $repoRoot "src\Interfaces\Desktop\Delta.Desktop\Delta.Desktop.csproj")
    & (Join-Path $repoRoot "src\Interfaces\Desktop\build.ps1") | Out-Host
    Publish "desktop" (Join-Path $repoRoot "src\Interfaces\Desktop\dist\Delta.exe") $version
}
if ($Workspace) {
    $version = Step-Version (Join-Path $repoRoot "src\Core\Delta.Workspace\Delta.Workspace.csproj")
    & (Join-Path $repoRoot "src\Interfaces\Desktop\build.ps1") -Workspace | Out-Host
    Publish "workspace" (Join-Path $repoRoot "src\Interfaces\Desktop\dist\DeltaWorkspace.exe") $version
}
if ($Phone) {
    # Android compares the version code; the version shown is what Delta compares, and goes on from the last release's (release.ps1).
    $project = Join-Path $repoRoot "src\Interfaces\Phone\Delta.Phone\Delta.Phone.csproj"
    $text = Get-Content $project -Raw
    if ($text -notmatch '<ApplicationVersion>(\d+)</ApplicationVersion>') { throw "$project has no <ApplicationVersion>." }
    $code = [int]$Matches[1] + 1
    if ($text -notmatch '<ApplicationDisplayVersion>(\d+)\.(\d+)\.(\d+)</ApplicationDisplayVersion>') { throw "$project has no <ApplicationDisplayVersion>x.y.z</ApplicationDisplayVersion>." }
    $version = "$($Matches[1]).$($Matches[2]).$([int]$Matches[3] + 1)"
    $text = $text -replace '<ApplicationVersion>\d+</ApplicationVersion>', "<ApplicationVersion>$code</ApplicationVersion>"
    $text = $text -replace '<ApplicationDisplayVersion>[^<]*</ApplicationDisplayVersion>', "<ApplicationDisplayVersion>$version</ApplicationDisplayVersion>"
    Set-Content -LiteralPath $project -Value $text -NoNewline -Encoding utf8NoBOM
    & (Join-Path $repoRoot "src\Interfaces\Phone\build.ps1") -Sideload | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "The phone app didn't build." }
    Publish "phone" (Join-Path $repoRoot "src\Interfaces\Phone\dist\Delta.apk") $version
}
if ($Setup) {
    $project = Join-Path $repoRoot "src\Core\Delta.Setup\Delta.Setup.csproj"
    $version = Step-Version $project
    $out = Join-Path $repoRoot "src\Interfaces\Desktop\dist\setup"
    dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o $out -nologo -v quiet | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Delta Setup didn't build." }
    Publish "setup" (Join-Path $out "DeltaSetup.exe") $version
}
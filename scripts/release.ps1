<#
  Builds, packages, checksums, and publishes a Delta GitHub Release directly from this repo (zero GitHub Actions usage).
  Requires the GitHub CLI (`gh`) signed into an account with push/release access to the repo.

    ./scripts/release.ps1                        # bumps patch version, builds Setup + Server (self-contained) + Desktop + Workspace + Phone, uploads Release
    ./scripts/release.ps1 -Repo owner/fork       # publish to a specific GitHub repository
    ./scripts/release.ps1 -Version 1.2.0         # explicit version
    ./scripts/release.ps1 -NoPhone               # leaves out Delta.apk (it needs the Android SDK, JDK 17 and the maui-android workload)
    ./scripts/release.ps1 -Notes "Phase 4..."    # custom release notes
    ./scripts/release.ps1 -Draft                 # publish as draft GitHub Release
    ./scripts/release.ps1 -NoPush                # build & package locally into dist/release-<ver> without uploading to GitHub
#>
param(
    [string]$Version = "",
    [string]$Repo = "",
    [string]$Notes = "",
    [switch]$NoPhone,
    [switch]$Draft,
    [switch]$NoPush
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path $PSScriptRoot -Parent
$agentProj = Join-Path $repoRoot "src\Core\Delta.Agent\Delta.Agent.csproj"
$setupProj = Join-Path $repoRoot "src\Core\Delta.Setup\Delta.Setup.csproj"
$desktopProj = Join-Path $repoRoot "src\Interfaces\Desktop\Delta.Desktop\Delta.Desktop.csproj"
$workspaceProj = Join-Path $repoRoot "src\Core\Delta.Workspace\Delta.Workspace.csproj"
$phoneProj = Join-Path $repoRoot "src\Interfaces\Phone\Delta.Phone\Delta.Phone.csproj"

function Get-ProjectVersion([string]$Project) {
    $text = Get-Content $Project -Raw
    # The phone app's is its <ApplicationDisplayVersion>.
    if ($text -match '<(Version|ApplicationDisplayVersion)>(\d+\.\d+\.\d+)</\1>') { return $Matches[2] }
    return "1.0.0"
}

function Set-ProjectVersion([string]$Project, [string]$Ver) {
    $text = Get-Content $Project -Raw
    if ($text -match '<Version>\d+\.\d+\.\d+</Version>') {
        $text = $text -replace '<Version>\d+\.\d+\.\d+</Version>', "<Version>$Ver</Version>"
    } else {
        $text = $text -replace '(<TargetFramework>[^<]+</TargetFramework>)', "`$1`r`n    <Version>$Ver</Version>"
    }
    Set-Content -LiteralPath $Project -Value $text -NoNewline -Encoding utf8NoBOM
}

if (-not $NoPush) {
    if (-not (Get-Command gh -ErrorAction SilentlyContinue)) {
        throw "GitHub CLI (gh) is required to publish releases (winget install GitHub.cli, then run 'gh auth login'). Or pass -NoPush to build locally."
    }
    gh auth status | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "Sign in to GitHub CLI first: run 'gh auth login'."
    }
}

# The phone app is part of every release unless it's left out on purpose: without its tools, stop before anything is changed.
if (-not $NoPhone) {
    $androidSdk = $env:ANDROID_HOME ? $env:ANDROID_HOME : "$env:LOCALAPPDATA\Android\Sdk"
    $jdk = ($env:JAVA_HOME -and (Test-Path "$env:JAVA_HOME\bin\javac.exe")) -or
        (Test-Path "C:\Program Files\Microsoft\jdk-17*\bin\javac.exe")
    $missing = @(
        if (-not (Test-Path (Join-Path $androidSdk "platforms"))) { "the Android SDK ($androidSdk)" }
        if (-not $jdk) { "JDK 17 (winget install Microsoft.OpenJDK.17)" }
        if (-not ((dotnet workload list) -match '^\s*maui(-android)?\s')) { "the maui-android workload (dotnet workload install maui-android)" }
    )
    if ($missing) {
        throw "The phone app can't be built here. Missing: $($missing -join '; '). Install that, or pass -NoPhone to release without the phone app."
    }
}

# Every part gets the same version, so it must be above what ANY part has been: each project's version and every release
# tag (v1.0.3, and the older per-part ones like desktop-v1.0.7). Below one, devices that have that part's newer number would
# be offered the older build as an update and never take the new one.
$highest = [version]"0.0.0"
foreach ($proj in @($agentProj, $setupProj, $desktopProj, $workspaceProj, $phoneProj)) {
    if (Test-Path $proj) {
        $v = [version](Get-ProjectVersion $proj)
        if ($v -gt $highest) { $highest = $v }
    }
}
$tags = @(git -C $repoRoot ls-remote --tags origin 2>$null | ForEach-Object { ($_ -split 'refs/tags/')[-1] })
if ($LASTEXITCODE -ne 0 -or $tags.Count -eq 0) { $tags = @(git -C $repoRoot tag) }
foreach ($t in $tags) {
    if ($t -match '(\d+\.\d+\.\d+)$') {
        $v = [version]$Matches[1]
        if ($v -gt $highest) { $highest = $v }
    }
}
if (-not $Version) {
    $Version = "$($highest.Major).$($highest.Minor).$($highest.Build + 1)"
}
if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Version must be semantic x.y.z (e.g. 1.0.1), got '$Version'."
}
if ([version]$Version -le $highest) {
    throw "Version $Version isn't above $highest, the highest any part or release has had: devices would keep the older numbers."
}

Write-Host "Preparing Delta release v$Version..." -ForegroundColor Cyan

# Keep Server, Setup, Desktop, and Workspace versions aligned.
Set-ProjectVersion $agentProj $Version
Set-ProjectVersion $setupProj $Version
Set-ProjectVersion $desktopProj $Version
Set-ProjectVersion $workspaceProj $Version

$outDir = Join-Path $repoRoot "dist\release-$Version"
if (Test-Path $outDir) { Remove-Item $outDir -Recurse -Force }
New-Item -ItemType Directory -Force $outDir | Out-Null

# 1. Unified One-Click Installer (DeltaSetup.exe)
Write-Host "Building One-Click Installer (DeltaSetup.exe)..." -ForegroundColor Cyan
$setupStage = Join-Path $outDir "setup-stage"
dotnet publish $setupProj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o $setupStage -nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw "DeltaSetup publish failed." }
Copy-Item (Join-Path $setupStage "DeltaSetup.exe") (Join-Path $outDir "DeltaSetup.exe") -Force
Remove-Item $setupStage -Recurse -Force

# 2. Server (Delta + DeltaHost + Workspace engine, self-contained so target servers need no .NET runtime pre-installed)
$serverStage = Join-Path $outDir "server-stage"
Write-Host "Building Delta Server (win-x64, self-contained)..." -ForegroundColor Cyan
dotnet publish $agentProj -c Release -r win-x64 --self-contained true -o $serverStage
if ($LASTEXITCODE -ne 0) { throw "Server publish failed." }
Remove-Item (Join-Path $serverStage "appsettings.Development.json") -ErrorAction SilentlyContinue
$serverZip = Join-Path $outDir "Delta-server-win-x64.zip"
Compress-Archive -Path (Join-Path $serverStage "*") -DestinationPath $serverZip -Force
Remove-Item $serverStage -Recurse -Force

# 2. Desktop App (Delta.exe)
Write-Host "Building Desktop App (Delta.exe)..." -ForegroundColor Cyan
& (Join-Path $repoRoot "src\Interfaces\Desktop\build.ps1") | Out-Host
if ($LASTEXITCODE -ne 0) { throw "Desktop build failed." }
Copy-Item (Join-Path $repoRoot "src\Interfaces\Desktop\dist\Delta.exe") (Join-Path $outDir "Delta.exe") -Force

# 3. Standalone Workspace App (DeltaWorkspace.exe)
Write-Host "Building Standalone Workspace (DeltaWorkspace.exe)..." -ForegroundColor Cyan
& (Join-Path $repoRoot "src\Interfaces\Desktop\build.ps1") -Workspace | Out-Host
if ($LASTEXITCODE -ne 0) { throw "Workspace build failed." }
Copy-Item (Join-Path $repoRoot "src\Interfaces\Desktop\dist\DeltaWorkspace.exe") (Join-Path $outDir "DeltaWorkspace.exe") -Force

# 4. Android App (Delta.apk)
if (-not $NoPhone) {
    Write-Host "Building Android Phone App (Delta.apk)..." -ForegroundColor Cyan
    $phoneText = Get-Content $phoneProj -Raw
    if ($phoneText -match '<ApplicationVersion>(\d+)</ApplicationVersion>') {
        $nextCode = [int]$Matches[1] + 1
        $phoneText = $phoneText -replace '<ApplicationVersion>\d+</ApplicationVersion>', "<ApplicationVersion>$nextCode</ApplicationVersion>"
        $phoneText = $phoneText -replace '<ApplicationDisplayVersion>[^<]*</ApplicationDisplayVersion>', "<ApplicationDisplayVersion>$Version</ApplicationDisplayVersion>"
        Set-Content -LiteralPath $phoneProj -Value $phoneText -NoNewline -Encoding utf8NoBOM
    }
    & (Join-Path $repoRoot "src\Interfaces\Phone\build.ps1") -Sideload | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Phone build failed." }
    Copy-Item (Join-Path $repoRoot "src\Interfaces\Phone\dist\Delta.apk") (Join-Path $outDir "Delta.apk") -Force
}

# 5. Generate checksums.json for SHA-256 verification by DeltaHost.
$assets = [ordered]@{}
$assetFiles = Get-ChildItem $outDir -File | Where-Object { $_.Name -ne "checksums.json" }
foreach ($f in $assetFiles) {
    $hash = (Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $assets[$f.Name] = [ordered]@{
        sha256 = $hash
        size   = $f.Length
    }
}
$checksums = [ordered]@{
    version     = $Version
    publishedAt = (Get-Date).ToUniversalTime().ToString("o")
    assets      = $assets
}
$checksumsPath = Join-Path $outDir "checksums.json"
$checksums | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $checksumsPath -Encoding utf8NoBOM

Write-Host "Packaged release v$Version in $outDir" -ForegroundColor Green
Get-ChildItem $outDir -File | Format-Table Name, @{L="MB";E={[math]::Round($_.Length/1MB,2)}} -AutoSize

if ($NoPush) {
    Write-Host "-NoPush set: skipping GitHub Release upload." -ForegroundColor Yellow
    return
}

$tag = "v$Version"
$filesToUpload = @(Get-ChildItem $outDir -File | Select-Object -ExpandProperty FullName)
$ghArgs = @("release", "create", $tag) + $filesToUpload + @("--title", "Delta $tag")
if ($Repo) {
    $ghArgs += @("--repo", $Repo)
}
if ($Notes) {
    $ghArgs += @("--notes", $Notes)
} else {
    $ghArgs += "--generate-notes"
}
if ($Draft) {
    $ghArgs += "--draft"
}

Write-Host "Publishing GitHub Release $tag..." -ForegroundColor Cyan
Push-Location $repoRoot
try {
    & gh @ghArgs
    if ($LASTEXITCODE -ne 0) { throw "gh release create failed." }
} finally {
    Pop-Location
}
Write-Host "Published Delta $tag! Click 'Check for updates' -> 'Update Delta' in Settings -> Workspaces to deploy." -ForegroundColor Green

<#
  Builds (and optionally installs) the Android phone app.

    ./build.ps1            # build Debug APK
    ./build.ps1 -Install   # build and install/run on the connected device (adb)
    ./build.ps1 -Sideload  # self-contained APK you can copy to the phone -> phone/dist/Delta.apk

  Override tool locations with -AndroidSdk / -Jdk, or env vars ANDROID_HOME / JAVA_HOME.
#>
param(
    [switch]$Install,
    [switch]$Sideload,
    [string]$Configuration = "Debug",
    [string]$AndroidSdk = $(if ($env:ANDROID_HOME) { $env:ANDROID_HOME } else { "$env:LOCALAPPDATA\Android\Sdk" }),
    [string]$Jdk = $(if ($env:JAVA_HOME -and (Test-Path "$env:JAVA_HOME\bin\javac.exe")) { $env:JAVA_HOME } else {
        (Get-ChildItem "C:\Program Files\Microsoft" -Directory -Filter "jdk-17*" -ErrorAction SilentlyContinue |
            Sort-Object Name -Descending | Select-Object -First 1).FullName })
)

$ErrorActionPreference = "Stop"
$project = Join-Path $PSScriptRoot "Delta.Phone\Delta.Phone.csproj"
$props = @("-f", "net10.0-android", "-c", $Configuration, "-p:AndroidSdkDirectory=$AndroidSdk", "-p:JavaSdkDirectory=$Jdk")

Write-Host "Android SDK: $AndroidSdk"
Write-Host "JDK:         $Jdk"

if ($Sideload) {
    # Debug builds normally use "fast deployment" (assemblies pushed separately by
    # adb), which makes a copied APK crash on launch. The csproj embeds everything
    # when DELTA_SIDELOAD=1.
    # Always a full Rebuild: an incremental Release build once produced an APK
    # whose native assembly-size table was stale, and it aborted at launch with
    # "Compressed assembly '<assembly_store>' is larger than when the application was built".
    # From an empty obj too: a build that was stopped partway leaves marks saying the fonts and the splash were made when
    # they weren't, Rebuild believes them, and the APK came out without its icons.
    foreach ($made in "obj", "bin") {
        $folder = Join-Path $PSScriptRoot "Delta.Phone\$made\$Configuration"
        if (Test-Path $folder) { Remove-Item $folder -Recurse -Force }
    }
    $env:DELTA_SIDELOAD = "1"
    try { dotnet build $project @props -t:Rebuild } finally { Remove-Item Env:DELTA_SIDELOAD }
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    $apk = Join-Path $PSScriptRoot "Delta.Phone\bin\$Configuration\net10.0-android\com.deltaagent.phone-Signed.apk"
    # What the app loads by name has to be in it: every font and raw asset of the project, and the splash.
    $zip = [IO.Compression.ZipFile]::OpenRead($apk)
    try { $inside = @($zip.Entries.FullName) } finally { $zip.Dispose() }
    $resources = Join-Path $PSScriptRoot "Delta.Phone\Resources"
    $wanted = @(Get-ChildItem (Join-Path $resources "Fonts") -File | ForEach-Object { "assets/$($_.Name)" }) +
        @(Get-ChildItem (Join-Path $resources "Raw") -File -Recurse | ForEach-Object { "assets/" + [IO.Path]::GetRelativePath((Join-Path $resources "Raw"), $_.FullName).Replace("\", "/") })
    $missing = @($wanted | Where-Object { $_ -notin $inside })
    if (-not ($inside -like "res/drawable*/splash.png")) { $missing += "the splash (splash.png)" }
    if ($missing) { throw "The APK is missing $($missing -join ', '). It isn't fit to install." }
    $dist = New-Item -ItemType Directory -Force (Join-Path $PSScriptRoot "dist")
    Copy-Item $apk (Join-Path $dist "Delta.apk") -Force
    Write-Host "Sideload APK: $(Join-Path $dist 'Delta.apk')"
} elseif ($Install) {
    dotnet build $project @props -t:Run
} else {
    dotnet build $project @props
}
exit $LASTEXITCODE

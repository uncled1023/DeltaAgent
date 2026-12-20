<#
  Builds the watch app for the Forerunner 955 / Solar (fr955).

    ./build.ps1           # compile bin/Delta.prg (strict type check)
    ./build.ps1 -Run      # compile, start the Connect IQ simulator, load the app
    ./build.ps1 -Release  # build an .iq package for sideloading/store (bin/Delta.iq)
    ./build.ps1 -Test     # run the (:test) unit tests in the simulator (message signing)

  Uses the SDK selected in the Connect IQ SDK Manager (%APPDATA%\Garmin\ConnectIQ\current-sdk.cfg)
  and the developer key at %USERPROFILE%\.garmin\developer_key.der (never commit it).
#>
param(
    [switch]$Run,
    [switch]$Release,
    [switch]$Test,
    [string]$Device = "fr955",
    [string]$Key = "$env:USERPROFILE\.garmin\developer_key.der"
)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

$sdk = (Get-Content "$env:APPDATA\Garmin\ConnectIQ\current-sdk.cfg" -Raw).Trim()
$jdk = (Get-ChildItem "C:\Program Files\Microsoft" -Directory -Filter "jdk-17*" -ErrorAction SilentlyContinue |
    Sort-Object Name -Descending | Select-Object -First 1).FullName
if ($jdk) { $env:PATH = "$jdk\bin;$env:PATH" }   # Connect IQ 9.x needs Java 17+

if (-not (Test-Path $Key)) {
    throw "Developer key not found at $Key. See docs/operations/setup.md."
}
New-Item -ItemType Directory -Force bin | Out-Null

if ($Release) {
    & "$sdk\bin\monkeyc.bat" -e -r -f monkey.jungle -o bin\Delta.iq -y $Key -l 3 -w
    exit $LASTEXITCODE
}

function Start-Simulator {
    if (-not (Get-Process simulator -ErrorAction SilentlyContinue)) {
        Start-Process "$sdk\bin\simulator.exe"
        Start-Sleep -Seconds 5
    }
}

if ($Test) {
    & "$sdk\bin\monkeyc.bat" -d $Device -f monkey.jungle -o bin\DeltaTest.prg -y $Key -l 3 -w --unit-test
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    Start-Simulator
    & "$sdk\bin\monkeydo.bat" bin\DeltaTest.prg $Device /t
    exit $LASTEXITCODE
}

& "$sdk\bin\monkeyc.bat" -d $Device -f monkey.jungle -o bin\Delta.prg -y $Key -l 3 -w
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if ($Run) {
    Start-Simulator
    & "$sdk\bin\monkeydo.bat" bin\Delta.prg $Device
}

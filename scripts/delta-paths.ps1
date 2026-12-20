<#
  Where Delta is on this machine, for the install scripts (dot-source it: . "$PSScriptRoot\delta-paths.ps1"). An install
  stays where it is: the folder the Delta service runs from, and the Delta:DataDirectory its appsettings.json names. With
  none yet: Program Files\Delta for the apps and ProgramData\Delta for the data. Pass -AppsDir/-DataDir (or -InstallDir) to
  a script for somewhere else; move-delta.ps1 moves an install.
#>
function Get-DeltaPaths {
    $apps = Join-Path $env:ProgramFiles "Delta"
    $data = Join-Path $env:ProgramData "Delta"
    $service = Get-CimInstance Win32_Service -Filter "Name='Delta'" -ErrorAction SilentlyContinue
    if ($service -and $service.PathName) {
        $app = Split-Path ($service.PathName.Trim() -replace '^"([^"]+)".*$', '$1' -replace '^(\S+)\s.*$', '$1')
        $apps = Split-Path $app -Parent
        $settings = Join-Path $app "appsettings.json"
        if (Test-Path $settings) {
            $configured = (Get-Content $settings -Raw | ConvertFrom-Json).Delta.DataDirectory
            if ($configured) { $data = $configured }
        }
    }
    [pscustomobject]@{ Apps = $apps; Data = $data }
}

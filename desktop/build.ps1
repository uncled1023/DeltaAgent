# Builds the desktop programs, each as one file to copy to a computer.
#   ./build.ps1              desktop\dist\Delta.exe, with .NET in it (about 48 MB)
#   ./build.ps1 -Small       desktop\dist\small\Delta.exe, a few MB, for a computer that has the .NET 10 Desktop Runtime
#   ./build.ps1 -Workspace   desktop\dist\DeltaWorkspace.exe: a workspace for a computer that isn't Delta's server (docs/workspaces.md)
param([switch]$Small, [switch]$Workspace)
$ErrorActionPreference = 'Stop'
if ($Small -and $Workspace) { throw 'The workspace comes with .NET in it only.' }
$project, $exe = $Workspace ? @('Delta.Workspace', 'DeltaWorkspace.exe') : @('Delta.Desktop', 'Delta.exe')
$dist = Join-Path $PSScriptRoot ($Small ? 'dist\small' : 'dist')
$kind = $Small ? @('--self-contained', 'false', '-p:EnableCompressionInSingleFile=false') : @('--self-contained', 'true')
dotnet publish (Join-Path $PSScriptRoot $project) -c Release -r win-x64 @kind -p:PublishSingleFile=true -o $dist -nologo -v quiet
if ($LASTEXITCODE) { throw "The build failed ($LASTEXITCODE)." }
Get-Item (Join-Path $dist $exe) | Select-Object FullName, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } }, LastWriteTime

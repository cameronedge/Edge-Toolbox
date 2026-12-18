<#
.SYNOPSIS
  Builds a tester package of Toolbox: a self-contained win-x64 folder plus a zip.
  Coworkers unzip it anywhere and run Toolbox.exe (no .NET install, no admin rights).

.EXAMPLE
  .\build\pack.ps1 -Version 0.2.0
  -> build\out\Toolbox-0.2.0-win-x64\  and  build\out\Toolbox-0.2.0-win-x64.zip

.NOTES
  Local only: this script never uploads or publishes anything.
  TODO(installer): Velopack per-user installer + dev/beta/stable channels. The app side is in place
  (Program.cs runs VelopackApp; Services\Updates has the folder / GitHub sources and channel mapping), but the
  `vpk pack --channel <channel>` step is not wired up yet. See docs\RELEASING.md when it is.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$')][string]$Version,
    [ValidateSet('Release', 'Debug')][string]$Configuration = 'Release',
    # Smaller package that needs the .NET 10 Desktop Runtime installed on each PC.
    [switch]$FrameworkDependent
)

$ErrorActionPreference = 'Stop'
$env:PATH = "C:\Program Files\dotnet;" + $env:PATH
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'src\Toolbox.App\Toolbox.App.csproj'
$out = Join-Path $PSScriptRoot 'out'
$name = "Toolbox-$Version-win-x64" + $(if ($FrameworkDependent) { '-fd' } else { '' })
$folder = Join-Path $out $name
$zip = "$folder.zip"

if (Test-Path $folder) { Remove-Item $folder -Recurse -Force }
if (Test-Path $zip) { Remove-Item $zip -Force }
New-Item -ItemType Directory -Force $out | Out-Null

$sc = if ($FrameworkDependent) { 'false' } else { 'true' }
Write-Host "Publishing $name ($Configuration, self-contained=$sc)..."
dotnet publish $project -c $Configuration -r win-x64 --self-contained $sc -o $folder `
    -p:Version=$Version -p:DebugType=none -p:GenerateDocumentationFile=false
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

# Tester notes next to the exe.
$testers = Join-Path $repo 'docs\TESTERS.md'
if (Test-Path $testers) { Copy-Item $testers (Join-Path $folder 'TESTERS.md') }

Write-Host "Zipping..."
Compress-Archive -Path (Join-Path $folder '*') -DestinationPath $zip -CompressionLevel Optimal

$folderMb = [math]::Round(((Get-ChildItem $folder -Recurse -File | Measure-Object Length -Sum).Sum) / 1MB, 1)
$zipMb = [math]::Round((Get-Item $zip).Length / 1MB, 1)
Write-Host ""
Write-Host "Folder: $folder ($folderMb MB)"
Write-Host "Zip:    $zip ($zipMb MB)"

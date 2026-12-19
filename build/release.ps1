<#
.SYNOPSIS
  Builds, tests and packages a Toolbox release, and copies it into the company release folder for its channel.
  Installed apps pick it up by themselves (check at start and every 4 hours, download in the background,
  "Update x.y.z ready - restart to apply"). Users never reinstall.

.EXAMPLE
  .\build\release.ps1 -Version 0.3.0-beta.2 -Channel beta -Notes "Hyperlinker now links the shop drawings to the archs."
  .\build\release.ps1 -Version 0.3.0 -Channel stable -NotesFile .\notes-0.3.0.md

.NOTES
  - beta = x.y.z-beta.n, built from dev (or beta); stable = x.y.z, built from main.
  - Refuses a dirty git tree or the wrong branch. Runs the build and the full tests first.
  - Feed: <FeedRoot>\<channel>\ (default Z:\Shared\Edge\Engineering\Drafting and Engineering\Special Projects\Toolbox\Releases).
    It holds Setup.exe (first install), the full and delta packages, and releases.<channel>.json.
  - Creates the git tag vX.Y.Z locally; prints the push command. Never pushes.
  - -GitHubRelease also creates a GitHub Release (needs gh and the pushed tag). Off by default; nothing is uploaded otherwise.
  - -Rehearsal: a local dry run against a test feed: no git checks, no tag (use with -FeedRoot).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][ValidateSet('beta', 'stable')][string]$Channel,
    [string]$Notes,
    [string]$NotesFile,
    [string]$FeedRoot = 'Z:\Shared\Edge\Engineering\Drafting and Engineering\Special Projects\Toolbox\Releases',
    [switch]$GitHubRelease,
    [switch]$Rehearsal,
    [switch]$SkipTests,
    [ValidateSet('Release', 'Debug')][string]$Configuration = 'Release',
    # Not "EdgeToolbox": that is the app's own data folder in %LOCALAPPDATA% (logs, work), which an uninstall would remove.
    [string]$PackId = 'EdgeToolbox.App',
    [int]$KeepReleases = 10
)

$ErrorActionPreference = 'Stop'
$env:PATH = "C:\Program Files\dotnet;" + $env:PATH
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

function Step($text) { Write-Host ""; Write-Host "== $text" -ForegroundColor Cyan }
function Fail($text) { Write-Host ""; Write-Host "REFUSED: $text" -ForegroundColor Red; exit 1 }
function Run($exe, [string[]]$argv) {
    & $exe @argv
    if ($LASTEXITCODE -ne 0) { Fail "$exe $($argv -join ' ') failed ($LASTEXITCODE)" }
}

$repo = Split-Path -Parent $PSScriptRoot
Set-Location $repo

# ---- 1. Version and channel ----
$pattern = if ($Channel -eq 'beta') { '^\d+\.\d+\.\d+-beta\.\d+$' } else { '^\d+\.\d+\.\d+$' }
if ($Version -notmatch $pattern) {
    Fail "Version '$Version' doesn't fit channel '$Channel' (beta: 1.2.3-beta.4, stable: 1.2.3)."
}
if ($NotesFile) { $Notes = Get-Content $NotesFile -Raw }
if ([string]::IsNullOrWhiteSpace($Notes)) { Fail "Give -Notes or -NotesFile: users see them once after updating." }
if ($SkipTests -and -not $Rehearsal) { Fail "-SkipTests is only for -Rehearsal." }
$tag = "v$Version"

# ---- 2. Git checks ----
if (-not $Rehearsal) {
    Step "Git checks"
    $dirty = git status --porcelain
    if ($dirty) { Fail "The git tree has uncommitted changes. Commit or stash them first." }
    $branch = (git rev-parse --abbrev-ref HEAD).Trim()
    $allowed = if ($Channel -eq 'beta') { @('dev', 'beta') } else { @('main') }
    if ($allowed -notcontains $branch) { Fail "Channel '$Channel' releases come from $($allowed -join ' or '); you're on '$branch'." }
    if (git tag --list $tag) { Fail "Tag $tag already exists. Pick the next version." }
    Write-Host "Branch $branch, clean tree, tag $tag is free."
}

$feed = Join-Path $FeedRoot $Channel
$out = Join-Path $PSScriptRoot "out\release"
$publish = Join-Path $out "publish-$Version"
$staging = Join-Path $out "$PackId-$Channel"

# ---- 3. Build and test ----
Step "Build"
Run dotnet @('build', 'Toolbox.slnx', '-c', 'Debug')
if (-not $SkipTests) {
    Step "Tests"
    Run dotnet @('test', 'Toolbox.slnx', '--blame-hang-timeout', '3m')
}

# ---- 4. Publish ----
Step "Publish $Version ($Configuration, self-contained win-x64)"
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
Run dotnet @('publish', 'src\Toolbox.App\Toolbox.App.csproj', '-c', $Configuration, '-r', 'win-x64', '--self-contained', 'true',
    '-o', $publish, "-p:Version=$Version", '-p:DebugType=none', '-p:GenerateDocumentationFile=false')

# "What's new" (shown once after updating) and the same notes for the package.
$notesText = "$($Notes.Trim())`r`n"
Set-Content -Path (Join-Path $publish 'WHATSNEW.md') -Value $notesText -Encoding UTF8
$notesPath = Join-Path $out "notes-$Version.md"
Set-Content -Path $notesPath -Value $notesText -Encoding UTF8
$testers = Join-Path $repo 'docs\TESTERS.md'
if (Test-Path $testers) { Copy-Item $testers (Join-Path $publish 'TESTERS.md') }

# ---- 5. Pack (delta against the newest release already in the feed) ----
Step "Pack ($PackId, channel $Channel)"
Run dotnet @('tool', 'restore')
New-Item -ItemType Directory -Force $staging | Out-Null
if (Test-Path (Join-Path $feed "releases.$Channel.json")) {
    Run dotnet @('vpk', 'download', 'local', '--path', $feed, '--channel', $Channel, '--outputDir', $staging, '--skip-updates')
}
Run dotnet @('vpk', 'pack', '--packId', $PackId, '--packVersion', $Version, '--packDir', $publish, '--mainExe', 'Toolbox.exe',
    '--packTitle', 'Edge Kit', '--packAuthors', 'Edge',
    '--icon', (Join-Path $repo 'src\Toolbox.App\Assets\Branding\EdgeKit.ico'), '--channel', $Channel, '--outputDir', $staging,
    '--releaseNotes', $notesPath, '--shortcuts', 'StartMenuRoot', '--skip-updates')

# ---- 6. Copy into the feed ----
Step "Copy to $feed"
New-Item -ItemType Directory -Force $feed | Out-Null
Run dotnet @('vpk', 'upload', 'local', '--path', $feed, '--channel', $Channel, '--outputDir', $staging,
    '--keepMaxReleases', "$KeepReleases", '--skip-updates')
Get-ChildItem $staging -Filter "*-$Channel-Setup.exe" | Copy-Item -Destination $feed -Force
Get-ChildItem $staging -Filter "*-$Channel-Portable.zip" | Copy-Item -Destination $feed -Force

# ---- 7. Tag (local only) ----
if (-not $Rehearsal) {
    Step "Tag"
    Run git @('tag', '-a', $tag, '-m', "Toolbox $Version ($Channel)`n`n$($Notes.Trim())")
    if ($GitHubRelease) {
        Write-Host "Creating the GitHub Release needs the tag on GitHub: git push origin $tag"
        $ghArgs = @('release', 'create', $tag, '--title', "Toolbox $Version", '--notes-file', $notesPath, '--verify-tag')
        if ($Channel -eq 'beta') { $ghArgs += '--prerelease' }
        $setup = Get-ChildItem $staging -Filter "*-$Channel-Setup.exe" | Select-Object -First 1
        if ($setup) { $ghArgs += $setup.FullName }
        Run gh $ghArgs
    }
}

Write-Host ""
Write-Host "Released $Version to channel $Channel." -ForegroundColor Green
Write-Host "  Feed:    $feed"
Write-Host "  Install: $(Join-Path $feed "$PackId-$Channel-Setup.exe") (first time only; later versions arrive by themselves)"
if (-not $Rehearsal) {
    Write-Host "  Tag:     $tag (local). Push it with:  git push origin $tag"
}

[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$')]
    [string]$Version,
    [string]$VcpkgRoot = $env:VCPKG_ROOT,
    [string]$NativeBuildDirectory,
    [string]$OutputDirectory,
    [string]$ReleaseNotes,
    [switch]$SkipNativeBuild,
    [switch]$LocalBuild,
    [switch]$LocalUpdateTest
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$packId = 'ImageReducer.Desktop'
$title = 'Image Reducer'
$channel = 'win-x64'
$outputBase = 'artifacts/velopack'
if ($LocalUpdateTest) {
    $packId = 'ImageReducer.UpdateTest'
    $title = 'Image Reducer Update Test'
    $channel = 'test-win-x64'
    $outputBase = 'artifacts/velopack-test'
}
if (!$OutputDirectory) { $OutputDirectory = Join-Path (Join-Path $repo $outputBase) $Version }
$OutputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $OutputDirectory) {
    if (!(Test-Path -LiteralPath $OutputDirectory -PathType Container) -or
        @(Get-ChildItem -LiteralPath $OutputDirectory -Force).Count -gt 0) {
        throw "Choose an empty installer output directory. Found files at $OutputDirectory"
    }
}
if ($ReleaseNotes) {
    $ReleaseNotes = (Get-Item -LiteralPath $ReleaseNotes).FullName
}

# Publish into a clean input directory so old worker binaries or notices cannot enter the installer.
$stageParent = New-Item -Path (Join-Path $repo 'artifacts/installer-input') -ItemType Directory -Force
$scratch = New-Item -Path (Join-Path $stageParent.FullName ([guid]::NewGuid().ToString('N'))) -ItemType Directory
try {
    $stage = New-Item -Path (Join-Path $scratch.FullName 'publish') -ItemType Directory
    $publish = @{
        Version = $Version
        OutputDirectory = $stage.FullName
        SkipNativeBuild = $SkipNativeBuild
        LocalBuild = $LocalBuild -or $LocalUpdateTest
    }
    if ($NativeBuildDirectory) { $publish.NativeBuildDirectory = $NativeBuildDirectory }
    if ($VcpkgRoot) { $publish.VcpkgRoot = $VcpkgRoot }
    & (Join-Path $PSScriptRoot 'Build-Windows.ps1') @publish | Out-Host

    if (!$LocalUpdateTest) {
        $portable = Join-Path $scratch.FullName "ImageReducer-$Version-win-x64-portable.zip"
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::CreateFromDirectory($stage.FullName, $portable,
            [IO.Compression.CompressionLevel]::Optimal, $false)
    }

    $manifest = Get-Content -LiteralPath (Join-Path $repo '.config/dotnet-tools.json') -Raw | ConvertFrom-Json
    $notices = Join-Path $repo "docs/licenses/Velopack/$($manifest.tools.vpk.version)/windows"
    if (!(Test-Path -LiteralPath $notices -PathType Container)) {
        throw "Missing Velopack installer notices at $notices"
    }
    $noticeDestination = Join-Path $stage.FullName 'licenses/velopack'
    Copy-Item -LiteralPath $notices -Destination $noticeDestination -Recurse

    $pack = @('pack', '--packId', $packId, '--packTitle', $title, '--packAuthors', 'attixray',
        '--packVersion', $Version, '--packDir', $stage.FullName, '--mainExe', 'ImageReducer.exe',
        '--icon', (Join-Path $repo 'src/ImageReducer.App/Assets/ImageReducer.ico'),
        '--runtime', 'win-x64', '--channel', $channel, '--outputDir', $OutputDirectory, '--noPortable')
    if ($ReleaseNotes) { $pack += @('--releaseNotes', $ReleaseNotes) }
    Push-Location -LiteralPath $repo
    try {
        & dotnet tool restore
        if ($LASTEXITCODE -ne 0) { throw "Restore the pinned Velopack tool failed ($LASTEXITCODE)." }
        & dotnet tool run vpk -- --skip-updates @pack
        if ($LASTEXITCODE -ne 0) { throw "Velopack packaging failed ($LASTEXITCODE)." }
        if (!$LocalUpdateTest) { Move-Item -LiteralPath $portable -Destination $OutputDirectory }
    }
    finally { Pop-Location }
}
finally {
    $resolvedScratch = (Resolve-Path -LiteralPath $scratch.FullName).ProviderPath
    if ([IO.Path]::GetDirectoryName($resolvedScratch) -eq $stageParent.FullName) {
        Remove-Item -LiteralPath $resolvedScratch -Recurse -Force
    }
}

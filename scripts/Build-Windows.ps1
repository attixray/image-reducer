[CmdletBinding()]
param(
    [string]$VcpkgRoot = $env:VCPKG_ROOT,
    [string]$NativeBuildDirectory,
    [string]$OutputDirectory,
    [switch]$SkipNativeBuild,
    [switch]$FrameworkDependent,
    [switch]$LocalBuild,
    [string]$Version
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$nativeManifest = Get-Content -LiteralPath (Join-Path $repo 'native/vcpkg.json') -Raw | ConvertFrom-Json
if (!$NativeBuildDirectory) { $NativeBuildDirectory = Join-Path $repo 'build/native' }
if (!$OutputDirectory) { $OutputDirectory = Join-Path $repo 'artifacts/win-x64' }
if (!$Version) {
    [xml]$buildProperties = Get-Content -LiteralPath (Join-Path $repo 'Directory.Build.props') -Raw
    $Version = $buildProperties.Project.PropertyGroup.Version
}
function Check-Exit($step) { if ($LASTEXITCODE -ne 0) { throw "$step failed ($LASTEXITCODE)" } }
if (!$SkipNativeBuild) {
    if (!$VcpkgRoot) { throw 'Set VCPKG_ROOT to a bootstrapped vcpkg checkout. See README.md.' }
    $expected = $nativeManifest.'builtin-baseline'
    $actual = git -C $VcpkgRoot rev-parse HEAD
    Check-Exit 'Read vcpkg revision'
    if ($actual -ne $expected) { throw "Use vcpkg revision $expected (found $actual)." }
    $cmake = (Get-Command cmake.exe -ErrorAction SilentlyContinue).Source
    if (!$cmake) {
        $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
        $vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
        $cmake = Join-Path $vs 'Common7/IDE/CommonExtensions/Microsoft/CMake/CMake/bin/cmake.exe'
    }
    $toolchain = Join-Path $VcpkgRoot 'scripts/buildsystems/vcpkg.cmake'
    $overlays = Join-Path $repo 'native/triplets'
    & $cmake -S (Join-Path $repo 'native') -B $NativeBuildDirectory -A x64 "-DCMAKE_TOOLCHAIN_FILE=$toolchain" "-DVCPKG_OVERLAY_TRIPLETS=$overlays" '-DVCPKG_TARGET_TRIPLET=x64-windows-imagereducer'
    Check-Exit 'Configure native worker'
    & $cmake --build $NativeBuildDirectory --config Release --parallel
    Check-Exit 'Build native worker'
}
$worker = @(Get-ChildItem -LiteralPath $NativeBuildDirectory -Filter ImageReducer.Worker.exe -File -Recurse |
    Where-Object { $_.FullName -notmatch '[\\/]Debug[\\/]' } | Sort-Object LastWriteTime -Descending)[0]
if (!$worker) { throw 'Build the native worker before packaging.' }
$share = Join-Path $NativeBuildDirectory 'vcpkg_installed/x64-windows-imagereducer/share'
if (!(Test-Path -LiteralPath $share -PathType Container)) { throw "Missing native notices at $share" }
if (Test-Path -LiteralPath (Join-Path $share 'exiv2') -PathType Container) {
    throw 'Use a native release build without the optional Exiv2 audit feature.'
}
function Get-VerifiedCodecVersion($codec) {
    $metadata = Get-Content -LiteralPath (Join-Path $share "$codec/vcpkg.spdx.json") -Raw | ConvertFrom-Json
    $port = $metadata.packages | Where-Object name -eq $codec | Select-Object -First 1
    if (!$port.versionInfo) { throw "Could not determine the installed $codec version." }
    $installed = ($port.versionInfo -split '#', 2)[0]
    $minimum = ($nativeManifest.dependencies | Where-Object name -eq $codec).'version>='
    if ([version]$installed -lt [version]$minimum) {
        throw "$codec $installed is older than the required $minimum. Rebuild the native worker before packaging."
    }
    return $installed
}
$jxlVersion = Get-VerifiedCodecVersion 'libjxl'
$null = Get-VerifiedCodecVersion 'brotli'
$jxlPatents = Join-Path $repo "docs/licenses/libjxl/$jxlVersion/PATENTS"
if (!(Test-Path -LiteralPath $jxlPatents -PathType Leaf)) { throw "Missing patent grant for libjxl $jxlVersion." }
$publishArgs = @('publish', (Join-Path $repo 'src/ImageReducer.App/ImageReducer.App.csproj'), '-c', 'Release', '-r', 'win-x64', '-o', $OutputDirectory, '-p:DebugType=None', '-p:DebugSymbols=false', '-p:UsedAvaloniaProducts=')
$publishArgs += "-p:Version=$Version"
if ($FrameworkDependent) { $publishArgs += '--no-self-contained' } else { $publishArgs += '--self-contained' }
& dotnet @publishArgs
Check-Exit 'Publish desktop'
Copy-Item -LiteralPath $worker.FullName -Destination $OutputDirectory -Force
foreach ($library in 'heif.dll', 'libde265.dll') {
    $dll = Join-Path (Split-Path -Parent $share) "bin/$library"
    if (!(Test-Path -LiteralPath $dll -PathType Leaf)) { throw "Missing native decoder library at $dll" }
    Copy-Item -LiteralPath $dll -Destination $OutputDirectory -Force
}
$licenses = Join-Path $OutputDirectory 'licenses'
New-Item -Path $licenses -ItemType Directory -Force | Out-Null
$nativePorts = 'brotli', 'dav1d', 'highway', 'lcms', 'libde265', 'libheif', 'libjpeg-turbo', 'libjxl', 'libpng', 'libwebp', 'nlohmann-json', 'zimg', 'zlib'
foreach ($port in $nativePorts) {
    $license = Join-Path $share "$port/copyright"
    if (!(Test-Path -LiteralPath $license -PathType Leaf)) { throw "Missing native notice at $license" }
    Copy-Item -LiteralPath $license -Destination (Join-Path $licenses "$port.txt") -Force
}
Copy-Item -LiteralPath $jxlPatents -Destination (Join-Path $licenses 'libjxl-PATENTS.txt') -Force

Copy-Item -LiteralPath (Join-Path $repo 'LICENSE') -Destination $OutputDirectory -Force
$noticePath = Join-Path $OutputDirectory 'NOTICE.txt'
Copy-Item -LiteralPath (Join-Path $repo 'NOTICE.txt') -Destination $noticePath -Force
if (!$LocalBuild) {
    $sourceTag = [Uri]::EscapeDataString("v$Version")
    @('', "Source for Image Reducer $Version is available at", "https://github.com/attixray/image-reducer/tree/$sourceTag") |
        Add-Content -LiteralPath $noticePath -Encoding UTF8
}
Copy-Item -LiteralPath (Join-Path $repo 'docs/ThirdParty.md') -Destination $licenses -Force
& (Join-Path $PSScriptRoot 'Collect-ManagedNotices.ps1') `
    -Assets (Join-Path $repo 'src/ImageReducer.App/obj/project.assets.json') `
    -Dependencies (Join-Path $OutputDirectory 'ImageReducer.deps.json') `
    -Destination $licenses
$previousSourceArchive = Join-Path $licenses 'ImageReducer-source.zip'
if (Test-Path -LiteralPath $previousSourceArchive -PathType Leaf) {
    Remove-Item -LiteralPath $previousSourceArchive -Force
}
Write-Output (Join-Path $OutputDirectory 'ImageReducer.exe')

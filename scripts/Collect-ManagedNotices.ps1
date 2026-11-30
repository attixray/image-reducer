[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Assets,
    [Parameter(Mandatory)][string]$Dependencies,
    [Parameter(Mandatory)][string]$Destination
)
$ErrorActionPreference = 'Stop'
$restore = Get-Content -LiteralPath $Assets -Raw | ConvertFrom-Json
$publish = Get-Content -LiteralPath $Dependencies -Raw | ConvertFrom-Json
$licenseSources = Join-Path (Split-Path -Parent $PSScriptRoot) 'docs/licenses'
$managed = Join-Path $Destination 'managed'
New-Item -ItemType Directory -Path $managed -Force | Out-Null

$entries = foreach ($library in $publish.libraries.PSObject.Properties) {
    $type = $library.Value.type
    if ($type -ne 'package' -and $type -ne 'runtimepack') { continue }

    $id, $version = $library.Name -split '/', 2
    if ($type -eq 'runtimepack') {
        $id = $id -replace '^runtimepack\.', ''
        $packagePath = "$($id.ToLowerInvariant())/$version"
    }
    else {
        $packagePath = $library.Value.path
    }
    $packageDir = foreach ($folder in $restore.packageFolders.PSObject.Properties.Name) {
        $candidate = Join-Path $folder $packagePath
        if (Test-Path -LiteralPath $candidate -PathType Container) {
            $candidate
            break
        }
    }
    if (!$packageDir) { throw "Could not locate $id $version in the publish package cache." }

    $specFile = Get-ChildItem -LiteralPath $packageDir -Filter '*.nuspec' -File | Select-Object -First 1
    if (!$specFile) { throw "Missing NuGet metadata for $id $version." }
    [xml]$spec = Get-Content -LiteralPath $specFile.FullName -Raw
    $metadata = $spec.package.metadata

    $noticeDirectory = Join-Path $managed $id
    if ($type -eq 'runtimepack') {
        $noticeDirectory = Join-Path (Join-Path $Destination 'dotnet') "$id/$version"
        foreach ($file in 'LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT') {
            if (!(Test-Path -LiteralPath (Join-Path $packageDir $file) -PathType Leaf)) {
                throw "Missing $file for the bundled .NET runtime $id $version."
            }
        }
    }

    $files = @(Get-ChildItem -LiteralPath $packageDir -File -Recurse | Where-Object {
        $_.Name -match '^(license|licence|notice|third.party.notices|copying)(\.|$)'
    })
    $fallbackId = $id
    if ($id -like 'Avalonia.*' -and $metadata.repository.url -match '^https://github\.com/AvaloniaUI/Avalonia/?$') {
        $fallbackId = 'Avalonia'
    }
    $fallbackPath = Join-Path $licenseSources "$fallbackId/$version"
    if (Test-Path -LiteralPath $fallbackPath -PathType Container) {
        $files += @(Get-ChildItem -LiteralPath $fallbackPath -File)
    }

    if (!($files | Where-Object { $_.Name -match '^(license|licence|copying)(\.|$)' })) {
        throw "Missing full license text for $id $version. Add its upstream license under docs/licenses/$fallbackId/$version."
    }

    $notices = foreach ($file in $files) {
        $relative = $file.Name
        if ($file.FullName.StartsWith($packageDir + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            $relative = $file.FullName.Substring($packageDir.Length + 1)
        }
        $to = Join-Path $noticeDirectory $relative
        New-Item -ItemType Directory -Path (Split-Path -Parent $to) -Force | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $to -Force

        $to.Substring($Destination.Length + 1).Replace('\', '/')
    }

    [PSCustomObject]@{
        package = $id
        version = $version
        license = [string]$metadata.license.InnerText
        project = [string]$metadata.projectUrl
        copyright = [string]$metadata.copyright
        notices = @($notices | Sort-Object -Unique)
    }
}
ConvertTo-Json -InputObject @($entries) -Depth 3 |
    Set-Content -LiteralPath (Join-Path $managed 'packages.json') -Encoding UTF8

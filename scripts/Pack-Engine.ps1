<#
.SYNOPSIS
    Packs the engine library (src/Helmsman) as the Helmsman.Engine NuGet package into a local feed.

.DESCRIPTION
    Runs dotnet pack in Release on src/Helmsman/Helmsman.csproj with the version in
    Directory.Build.props, writes Helmsman.Engine.<version>.nupkg into -Feed (created if missing)
    and prints the package path. A package already there under the same version is replaced.
    It publishes nothing anywhere else and changes no NuGet configuration: an app adds the feed to
    its own nuget.config. scripts/Test-EnginePackage.ps1 then proves that a consumer can use it.

.PARAMETER Feed
    The feed folder. Defaults to %USERPROFILE%\.nuget\local-feed.

.EXAMPLE
    ./scripts/Pack-Engine.ps1

.EXAMPLE
    ./scripts/Pack-Engine.ps1 -Feed D:\feeds\helmsman
#>
[CmdletBinding()]
param(
    [string]$Feed = (Join-Path $env:USERPROFILE '.nuget\local-feed')
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseCommon.ps1')

$packageId = 'Helmsman.Engine'
$root = Get-RepoRoot
$version = Get-PropsVersion $root
$project = Join-Path $root 'src/Helmsman/Helmsman.csproj'

if (-not (Test-Path -LiteralPath $Feed)) {
    New-Item -ItemType Directory -Path $Feed | Out-Null
}
$Feed = (Resolve-Path -LiteralPath $Feed).Path

Write-Host "Packing $packageId $version into $Feed"
& dotnet pack $project -c Release -o $Feed -nologo
if ($LASTEXITCODE -ne 0) {
    throw "dotnet pack failed with exit code $LASTEXITCODE."
}

$package = Join-Path $Feed "$packageId.$version.nupkg"
if (-not (Test-Path -LiteralPath $package -PathType Leaf)) {
    throw "dotnet pack succeeded but $package is not there."
}
Write-Host $package

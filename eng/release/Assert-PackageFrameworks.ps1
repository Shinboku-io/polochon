#Requires -Version 7.2
<#
.SYNOPSIS
    Fails when a package does not ship a build for every target framework the repository targets.

.DESCRIPTION
    Reads the target frameworks from Directory.Build.props (through MSBuild, on src/Polochon) and checks that
    every .nupkg in the directory has a lib/<framework>/ folder for each of them. Run after 'dotnet pack' and
    before pushing, so a release can never ship a package built for only some of the frameworks (e.g. packed
    by an SDK too old for one of them).

.PARAMETER PackagesDirectory
    The directory holding the .nupkg files to check.

.PARAMETER Project
    The project whose TargetFrameworks are expected. Defaults to src/Polochon/Polochon.csproj.

.EXAMPLE
    pwsh eng/release/Assert-PackageFrameworks.ps1 artifacts/nupkgs
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $PackagesDirectory,
    [string] $Project = 'src/Polochon/Polochon.csproj'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

Add-Type -AssemblyName System.IO.Compression.FileSystem

$expected = @((& dotnet msbuild $Project -nologo -getProperty:TargetFrameworks).Trim() -split ';' | Where-Object { $_ })
if ($expected.Count -eq 0) {
    throw "$Project declares no TargetFrameworks."
}

$packages = @(Get-ChildItem $PackagesDirectory -Filter '*.nupkg' | Where-Object Name -NotLike '*.symbols.nupkg')
if ($packages.Count -eq 0) {
    throw "No package found in $PackagesDirectory."
}

$failures = foreach ($package in $packages) {
    $archive = [IO.Compression.ZipFile]::OpenRead($package.FullName)
    try {
        $frameworks = @($archive.Entries | ForEach-Object { if ($_.FullName -match '^lib/(?<tfm>[^/]+)/') { $Matches.tfm } } | Sort-Object -Unique)
    }
    finally {
        $archive.Dispose()
    }

    $missing = @($expected | Where-Object { $_ -notin $frameworks })
    if ($missing.Count -gt 0) {
        "$($package.Name): no build for $($missing -join ', ') (has $($frameworks -join ', '))"
    }
    else {
        Write-Host "$($package.Name): $($frameworks -join ', ')"
    }
}

if ($failures) {
    throw "Packages missing a target framework:`n$($failures -join "`n")"
}

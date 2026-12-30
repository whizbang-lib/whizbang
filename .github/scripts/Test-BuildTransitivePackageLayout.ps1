# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

<#
.SYNOPSIS
    Fails unless every file a project keeps in buildTransitive is in its package.

.DESCRIPTION
    A package changes the build of the applications that use it through buildTransitive (#3142, #3391). NuGet imports only
    buildTransitive/<package id>.targets and .props, so a file that is not packed, or not under that name, reaches no
    application, and no build of this repository notices: its own projects reference each other, not the packages.

    For each src/<project>/buildTransitive folder this checks that the project's package is in the directory, that it
    carries every file of the folder, and that one of them has a name NuGet imports. The package id is the project name
    with the repository's prefix (PackageId in Directory.Build.props).

    The pack steps of reusable-pack.yml and nuget-publish.yml run it right after dotnet pack, where the packages and the
    source they came from are the same commit. verify-packages does not: a release promotes packages built earlier, and
    checks out no source. Each problem is a GitHub error annotation.

.PARAMETER Path
    The directory holding the .nupkg files.

.PARAMETER SourceRoot
    The folder holding the projects. Defaults to the repository's src.

.EXAMPLE
    pwsh .github/scripts/Test-BuildTransitivePackageLayout.ps1 -Path ./packages
#>
param(
  [string]$Path = './packages',
  [string]$SourceRoot = (Join-Path $PSScriptRoot '..' '..' 'src')
)

Set-StrictMode -Version Latest

function Test-BuildTransitivePackage {
  <#
  .SYNOPSIS
      The problems with one project's package, one string each; nothing when it is right.
  #>
  param([Parameter(Mandatory)][string]$Id, [Parameter(Mandatory)][string[]]$Files, [Parameter(Mandatory)][string]$Path)
  if (-not ($Files | Where-Object { $_ -in "$Id.targets", "$Id.props" })) {
    "$Id has buildTransitive files but neither $Id.targets nor $Id.props; NuGet imports only those"
  }
  $packages = @(Get-ChildItem -LiteralPath $Path -Filter "$Id.*.nupkg" -File |
      Where-Object { $_.Name -match "^$([regex]::Escape($Id))\.\d+\.\d+\.\d+(-.*)?\.nupkg$" })
  if ($packages.Count -eq 0) {
    "There is no $Id package in $Path"
    return
  }
  foreach ($package in $packages) {
    $zip = [System.IO.Compression.ZipFile]::OpenRead($package.FullName)
    try { $entries = @($zip.Entries | ForEach-Object { $_.FullName }) } finally { $zip.Dispose() }
    foreach ($file in $Files) {
      if ("buildTransitive/$file" -cnotin $entries) { "$($package.Name) does not carry buildTransitive/$file" }
    }
  }
}

function Invoke-BuildTransitivePackageLayoutCheck {
  <#
  .SYNOPSIS
      Checks the package of every project with a buildTransitive folder and returns the exit code: 0 or 1.
  #>
  param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$SourceRoot)
  $folders = @(Get-ChildItem -LiteralPath $SourceRoot -Directory |
      ForEach-Object { Join-Path $_.FullName 'buildTransitive' } | Where-Object { Test-Path -LiteralPath $_ })
  if ($folders.Count -eq 0) {
    Write-Host "::error::No project under $SourceRoot has a buildTransitive folder, so there is nothing to check."
    return 1
  }
  $problems = 0
  foreach ($folder in $folders) {
    $id = 'SoftwareExtravaganza.' + (Split-Path -Leaf (Split-Path -Parent $folder))
    $files = @(Get-ChildItem -LiteralPath $folder -File | ForEach-Object { $_.Name })
    foreach ($problem in @(Test-BuildTransitivePackage -Id $id -Files $files -Path $Path)) {
      Write-Host "::error::$problem"
      $problems++
    }
  }
  if ($problems -gt 0) { return 1 }
  Write-Host "$($folders.Count) packages checked: each carries every buildTransitive file of its project."
  return 0
}

if ($MyInvocation.InvocationName -eq '.') { return }

exit (Invoke-BuildTransitivePackageLayoutCheck -Path $Path -SourceRoot $SourceRoot)
